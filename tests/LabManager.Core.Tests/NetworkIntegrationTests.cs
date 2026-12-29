using System.Text.Json;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Core.Tests;

/// <summary>What the rest of the app is told: the Capabilities page, the map and the assistant.</summary>
public class NetworkIntegrationTests
{
    private static readonly Lab Lab1 = Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10"));

    private static readonly HostNetwork Healthy = Host.WithDefaultSwitch().WithSwitch("lab1", "192.168.100.1/24").WithNat("shared", "192.168.100.0/24");

    private static NetworkOverview View(HostNetwork network) => new(network with { Parts = HostNetworkParts.Picture }, Deployed(Lab1) with
    {
        Switches = network.Switches.Select(s => new HostVirtualSwitch { Id = s.Id, Name = s.Name, SwitchType = s.Type }).ToList(),
    });

    private static NetworkReadiness Readiness(HostNetwork network) => new(View(network), (id, repair) => new CapabilityFix
    {
        Id = id, Title = repair.Title,
        BuildPlanAsync = _ => Task.FromResult(HostNetworkPlan.Create(repair.Title, repair.Plan(View(network)))),
    });

    private static IReadOnlyList<NetworkFinding> Findings(HostNetwork network) => NetworkDiagnosis.Run(View(network), new AddressPlan([HostAddresses.From(View(network))]));

    // ---- capabilities ----

    [Fact]
    public async Task AnExternalSwitch_IsOfferedOnTheBestFreeAdapter()
    {
        var now = Healthy with
        {
            Interfaces =
            [
                .. Healthy.Interfaces, Adapter("Wi-Fi", index: 8) with { IsWireless = true, BitsPerSecond = 9_000_000_000 },
                Adapter("Ethernet 2", index: 9) with { IsConnected = false }, Adapter("Ethernet 3", index: 10) with { BitsPerSecond = 10_000_000_000 },
            ],
        };

        var report = Readiness(now).External();

        Assert.Equal(ReadinessState.NeedsSetup, report.State);
        var fix = Assert.Single(report.Fixes);
        Assert.Equal("Create an external switch on 'Ethernet 3'", fix.Title);
        Assert.Empty((await fix.BuildPlanAsync(default)).Blockers);

        Assert.Equal(ReadinessState.Ready, Readiness(Healthy.WithExternalSwitch()).External().State);
        Assert.Equal(ReadinessState.Limited, Readiness(Healthy.WithExternalSwitch() with { Platform = new HostPlatform { IsVirtualMachine = true } }).External().State);
        Assert.Contains("Network health", Readiness(Healthy.WithExternalSwitch(device: "") with { Interfaces = [] }).External().ManualAction);
    }

    [Fact]
    public void Nat_IsLimitedWhenContainersHaveTheOnlyNatNetwork_AndNeedsItsService()
    {
        Assert.Equal(ReadinessState.Ready, Readiness(Healthy).Nat().State);

        var containers = Host.WithNat("nat", "172.20.0.0/20") with
        {
            SystemNetworks = [new SystemNetwork { Id = IdOf("containers"), Name = "nat", Type = "NAT", Ranges = [P("172.20.0.0/20")] }],
        };
        Assert.Contains("belongs to WSL or containers", Readiness(containers).Nat().Summary);

        var stopped = Readiness(Healthy with { Services = [new HostService(HostService.WinNat, HostServiceState.Stopped)] }).Nat();
        Assert.Equal((ReadinessState.NeedsSetup, "Start Windows NAT"), (stopped.State, stopped.Fixes[0].Title));
    }

    [Fact]
    public void WhatThisHostCannotDo_IsUnsupportedWithTheReason_AndWhatIsUnknownIsNeverReady()
    {
        Assert.Contains("only on Windows Server", Readiness(Healthy).Dhcp().Summary);
        Assert.Equal(ReadinessState.Unsupported, Readiness(Healthy with { NameRulesComeFromPolicy = true }).Names([]).State);

        var blind = Readiness(Healthy with { Problems = [new HostNetworkProblem(HostNetworkParts.Switches | HostNetworkParts.Nat | HostNetworkParts.NameRules, "Access denied.")] });
        Assert.All([blind.Switches(), blind.External(), blind.Nat(), blind.Names([])], r => Assert.Equal((ReadinessState.Unknown, "Access denied."), (r.State, r.Summary)));
    }

    [Fact]
    public void Health_CountsWhatIsWrong_AndSomethingUncheckedIsNotHealthy()
    {
        var readiness = Readiness(Healthy);
        var broken = Findings(Host.WithDefaultSwitch().WithSwitch("lab1", null));

        Assert.Equal(ReadinessState.Ready, readiness.Health([]).State);
        Assert.Equal((ReadinessState.NeedsSetup, "This host has no address in the network of lab 'lab1'.", 1), (readiness.Health(broken).State, readiness.Health(broken).Summary, readiness.Health(broken).Fixes.Count));
        Assert.Equal(ReadinessState.Unknown, readiness.Health([new NetworkFinding { Id = "unknown", Severity = FindingSeverity.NotChecked, Title = "?" }]).State);
    }

    // ---- the map ----

    [Fact]
    public void TheMap_ShowsTheWayFromALabToTheOutside()
    {
        static string Edges(HostNetwork network) => string.Join(", ", NetworkMap.Build(View(network), View(network).Host).Edges.Select(e => $"{e.FromId}>{e.ToId}"));

        Assert.Equal("switch:lab1>network:nat:shared, network:nat:shared>network:host", Edges(Healthy));
        Assert.Equal("192.168.100.0/24", NetworkMap.Build(View(Healthy), View(Healthy).Host).Nodes.Single(n => n.Kind == GraphNodeKind.Gateway).IpAddress);

        // With an external switch, that switch is the way out.
        Assert.Equal("switch:lab1>network:nat:shared, network:nat:shared>switch:office", Edges(Healthy.WithExternalSwitch()));

        // Nobody uses NAT, so the network of the host leads nowhere on the map.
        Assert.Empty(NetworkMap.Build(View(Host.WithSwitch("lab1", "192.168.100.1/24")), View(Healthy).Host).Nodes);
    }

    [Fact]
    public void TheMap_DrawsNoLineToASwitchItDoesNotHave()
    {
        // The map can be a few seconds older or newer than the networks.
        var map = NetworkMap.Build(View(Healthy), new HostOverview());

        Assert.Empty(map.Edges);
        Assert.Empty(map.Nodes);
    }

    // ---- the assistant ----

    [Fact]
    public void TheAssistant_LearnsWhatUsesASwitch_WhatItMayNotTouch_AndWhichRepairsDelete()
    {
        var view = View(Healthy with { PortMappings = [Port(8080, "192.168.100.10", 80) with { NatName = "shared" }, Port(8443, "192.168.100.99", 443) with { NatName = "shared" }] });
        static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

        var switches = Json(NetworkReport.Describe(view)).GetProperty("switches").EnumerateArray().ToList();
        var lab1 = switches.Single(s => s.GetProperty("Name").GetString() == "lab1");
        Assert.Equal(("DC1", "lab1", "shared"), (lab1.GetProperty("machines")[0].GetString(), lab1.GetProperty("labs")[0].GetString(), lab1.GetProperty("nat").GetString()));
        Assert.Contains("Default Switch of Windows", switches.Single(s => s.GetProperty("Name").GetString() == "Default Switch").GetProperty("cannotBeChanged").GetString());

        var findings = NetworkDiagnosis.Run(view, new AddressPlan([HostAddresses.From(view)]));
        Assert.Equal("1. Delete the port mapping (deletes something)", Json(NetworkReport.Describe(findings, view)).GetProperty("findings")[0].GetProperty("repairs")[0].GetString());
        Assert.Equal("192.168.101.0/24", Json(NetworkReport.Describe(new AddressPlan([HostAddresses.From(view)]))).GetProperty("nextFree").GetString());
    }
}
