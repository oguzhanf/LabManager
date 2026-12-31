using System.Text.Json.Nodes;
using LabManager.Agent.Tools;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Core.Tests;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;
using static LabManager.Core.Tests.SampleNetwork;
using static LabManager.Hybrid.Tests.SampleLink;

namespace LabManager.Hybrid.Tests;

public class LinkCapabilityTests : IDisposable
{
    private readonly SimulatedWorld _world = new();

    public void Dispose() => _world.Dispose();

    private async Task<IReadOnlyList<CapabilityStatus>> CheckAsync()
    {
        var signIn = new CapabilityProvider(new CapabilityDefinition { Id = "signin", Title = "Azure sign-in", Description = "", Area = CapabilityArea.Azure },
            _ => Task.FromResult(_world.Azure.Current.IsSignedIn ? CapabilityReport.Ready("Signed in.") : CapabilityReport.NeedsSetup("Nobody is signed in to Azure.")));

        using var service = new CapabilityService([signIn, .. LinkCapabilities.Create(_world.Service, _world.Sources, signIn.Definition.Id)], _world);
        return await service.CheckAllAsync();
    }

    [Fact]
    public async Task AWorkingLink_MakesEverythingReady()
    {
        await _world.LinkedAsync();

        var all = await CheckAsync();

        Assert.All(all, c => Assert.True(c.State == ReadinessState.Ready, $"{c.Definition.Id}: {c.State} {c.Report.Summary}"));
        Assert.Contains(all.Single(c => c.Definition.Id == "hybrid.wayout").Report.Evidence, e => e is { Label: "lab1 (192.168.100.0/24)", Value: "Uses the NAT of this host" });
    }

    [Fact]
    public async Task ALinkThatIsDown_OffersItsRepair_AndTheRepairIsAPlan()
    {
        await _world.LinkedAsync();
        _world.PublicAddress = "198.51.100.20";
        _world.Redial();

        var links = (await CheckAsync()).Single(c => c.Definition.Id == "hybrid.links");

        Assert.Equal((ReadinessState.Limited, "The link is not connected."), (links.State, links.Report.Summary));
        var fix = Assert.Single(links.Report.Fixes);
        Assert.Equal("Repair 'lab1 to hub'", fix.Title);
        var plan = await fix.BuildPlanAsync(default);
        Assert.Contains("azure:local-gateway", plan.Changing());
        Assert.Equal("The public address of the Hyper-V end is 198.51.100.20 now, and Azure still expects 198.51.100.7.", plan.Summary);
    }

    [Fact]
    public async Task WithoutASignIn_TheLinksAreBlockedByIt()
    {
        _world.Azure.Current = LabManager.Azure.AzureSessionInfo.SignedOut;

        var all = await CheckAsync();

        Assert.All(["hybrid.azure", "hybrid.links"], id => Assert.Equal(["signin"], all.Single(c => c.Definition.Id == id).BlockedBy));
    }

    [Fact]
    public async Task AnAccountThatMayNotCreateGateways_IsTold()
    {
        _world.Azure.Arm.Permissions = [new JsonObject { ["actions"] = new JsonArray("*"), ["notActions"] = new JsonArray("Microsoft.Network/virtualNetworkGateways/*") }];

        var azure = (await CheckAsync()).Single(c => c.Definition.Id == "hybrid.azure");

        Assert.Equal((ReadinessState.Limited, "Your account may not create VPN gateways in this subscription."), (azure.State, azure.Report.Summary));
        Assert.Equal("Create VPN gateways", Assert.Single(azure.Report.Evidence, e => e.Outcome == EvidenceOutcome.Warning).Label);
    }

    [Fact]
    public void AHostWhoseAddressAzureCanChange_IsLimited_AndOneWithoutNatNeedsSetup()
    {
        var inAzure = new HostFacts { Network = HostWithNat, IsInAzure = true, Azure = new AzureHostFacts { MachineId = "m", WayOut = AzureWayOut.Default } };
        Assert.Equal(ReadinessState.Limited, LinkCapabilities.CheckWayOut(inAzure, Healthy.LabNetworks).State);

        var withoutNat = new HostFacts { Network = HostWithNat with { Services = [new HostService(HostService.WinNat, HostServiceState.NotInstalled)] } };
        Assert.Equal(ReadinessState.NeedsSetup, LinkCapabilities.CheckWayOut(withoutNat, Healthy.LabNetworks).State);
    }
}

public class LinkMapTests : IDisposable
{
    private readonly SimulatedWorld _world = new();

    public void Dispose() => _world.Dispose();

    private HostOverview Overview => LabInventoryBuilder.Build(_world.ReadAllLabs(), _world.GetVirtualMachines(),
        [new HostVirtualSwitch { Id = IdOf("switch lab1"), Name = "lab1", SwitchType = SwitchType.Internal }], new HyperVHostInfo { ComputerName = "HOST1" });

    /// <summary>With more time than in the app. A busy computer can need it, and then the links would be missing here.</summary>
    private async Task<ComposedGraph> ComposeAsync(LinkMap map)
    {
        var composed = await new GraphComposer([map], _world, TimeSpan.FromMinutes(1)).ComposeAsync(Overview);
        Assert.Empty(composed.Problems);
        return composed;
    }

    [Fact]
    public async Task ATunnel_LeadsFromTheGatewayMachineToTheGatewayInAzure_WithItsState()
    {
        await _world.LinkedAsync();
        var service = _world.Service;
        await service.ListAsync(default);

        var graph = await ComposeAsync(new LinkMap(service));

        var tunnel = Assert.Single(graph.Graph.Edges, e => e.Kind == GraphEdgeKind.Tunnel);
        Assert.Equal(("lab1 to hub", GraphLinkState.Up), (tunnel.Label, tunnel.State));
        Assert.Equal("lab1-GW1", graph.Graph.Nodes.Single(n => n.Id == tunnel.FromId).Label);

        var gateway = graph.Graph.Nodes.Single(n => n.Id == tunnel.ToId);
        Assert.Equal((GraphNodeKind.Gateway, GraphPlatform.Azure, LinkMap.PageTag), (gateway.Kind, gateway.Platform, gateway.PageTag));
        var network = graph.Graph.Nodes.Single(n => n.Id == graph.Graph.Edges.Single(e => e.ToId == gateway.Id && e.Kind != GraphEdgeKind.Tunnel).FromId);
        Assert.Equal((GraphNodeKind.Switch, "vnet-hub", $"{AzureRange}"), (network.Kind, network.Label, string.Join(", ", network.Subnets)));
    }

    [Fact]
    public async Task ANetworkThatAnotherFeatureDraws_IsNotDrawnAgain_AndTheGatewayStandsInItsResourceGroup()
    {
        await _world.LinkedAsync();
        var service = _world.Service;
        await service.ListAsync(default);

        var drawn = await new LinkMap(service, id => $"network {id}", (id, _) => $"group {id}").ContributeAsync(Overview, default);

        var gateway = Assert.Single(drawn.Nodes);
        Assert.Equal($"group {Hub.Gateway[..Hub.Gateway.IndexOf("/providers", StringComparison.Ordinal)]}", gateway.Cluster);
        Assert.Contains(drawn.Edges, e => (e.FromId, e.ToId) == ($"network {Hub.Network}", gateway.Id));
    }

    [Fact]
    public async Task ALinkOfTheUsersOwnRouter_StartsAtTheSwitchOfTheLab()
    {
        _world.Save(KnownLink with { Link = Link with { HyperV = Link.HyperV with { Gateway = null } } });
        var service = _world.Service;
        await service.ListAsync(default);

        var tunnel = Assert.Single((await ComposeAsync(new LinkMap(service))).Graph.Edges, e => e.Kind == GraphEdgeKind.Tunnel);

        Assert.Equal(("switch:lab1", GraphLinkState.Down), (tunnel.FromId, tunnel.State));
    }

    [Fact]
    public async Task TheMapNeverWaits_AndIsToldWhenTheListWasReadInTheBackground()
    {
        await _world.LinkedAsync();
        var map = new LinkMap(_world.Service);
        var changed = new TaskCompletionSource();
        map.Changed += () => changed.TrySetResult();

        Assert.DoesNotContain((await ComposeAsync(map)).Graph.Edges, e => e.Kind == GraphEdgeKind.Tunnel);

        await changed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains((await ComposeAsync(map)).Graph.Edges, e => e.Kind == GraphEdgeKind.Tunnel);
    }
}

public class LinkAddressTests : IDisposable
{
    private readonly SimulatedWorld _world = new();

    public void Dispose() => _world.Dispose();

    [Fact]
    public async Task ALinkedNetworkWithTheAddressesOfALab_IsAConflict_WithoutASignIn()
    {
        _world.Azure.Current = LabManager.Azure.AzureSessionInfo.SignedOut;
        _world.Save(KnownLink with { Link = Link with { Azure = Link.Azure with { Networks = [AzureRange, P("192.168.0.0/16")] } } });
        var lab = new AddressContribution { Claims = [new AddressClaim { Network = "switch:lab1", Range = LabRange, Owner = "lab 'lab1'" }] };

        var linked = await new LinkAddresses(_world, _world.Service).ContributeAsync(default);

        Assert.All(linked.Claims, c => Assert.Equal($"azure:{Hub.Network.ToLowerInvariant()}", c.Network));
        var overlap = Assert.Single(new AddressPlan([lab, linked]).Overlaps);
        Assert.True(overlap.IsConflict);
        Assert.Contains("virtual network 'vnet-hub' (192.168.0.0/16)", overlap.Text, StringComparison.OrdinalIgnoreCase);

        // What cannot be read must not count as free.
        await Assert.ThrowsAsync<InvalidOperationException>(() => new LinkAddresses(new DamagedStore(), _world.Service).ContributeAsync(default));
    }

    [Fact]
    public async Task ALinkThatIsInNoFile_IsAnnounced_WhenTheListWasReadInTheBackground()
    {
        _world.Gateway.Role = "Routing";
        await _world.LinkedAsync();
        _world.Links.Clear();
        var addresses = new LinkAddresses(_world, _world.Service);
        var changed = new TaskCompletionSource();
        addresses.Changed += () => changed.TrySetResult();

        await addresses.ContributeAsync(default);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var link = Assert.Single((await addresses.ContributeAsync(default)).Links);
        Assert.Equal(new AddressLink($"azure:{Hub.Network.ToLowerInvariant()}", AddressClaim.HostZone), link);
    }

    private sealed class DamagedStore : ILinkStore
    {
        public StoredLinks Load() => new([], ["The saved link in link-1.json was not used. It is damaged."]);
        public void Save(LinkRecord record) { }
        public void Delete(Guid linkId) { }
    }
}

public class LinkToolTests : IDisposable
{
    private readonly SimulatedWorld _world = new();
    private readonly ToolRegistry _registry = new();
    private readonly List<(ChangePlan Plan, PlanApproval Approval)> _started = [];

    public LinkToolTests() => new LinkTools(_world.Service, (plan, approval, _) =>
    {
        _started.Add((plan, approval));
        return Task.FromResult("job-1");
    }).Add(_registry);

    public void Dispose() => _world.Dispose();

    private static ToolArgs Args(params (string Name, string Value)[] values) => ToolArgs.Parse(System.Text.Json.JsonSerializer.Serialize(values.ToDictionary(v => v.Name, v => v.Value)));

    private async Task<System.Text.Json.JsonElement> CallAsync(string tool, params (string Name, string Value)[] values)
    {
        var result = await _registry.Find(tool)!.Handler(Args(values), new ToolContext(), default);
        Assert.False(result.IsError, result.Content);
        return System.Text.Json.JsonDocument.Parse(result.Content).RootElement;
    }

    [Fact]
    public async Task ABrokenLink_IsFoundPlannedAndRepaired_WithWhatThePlanSaysOnTheApprovalCard()
    {
        await _world.LinkedAsync();
        _world.Gateway.Interfaces["Azure-hub"].Key = "another-key-of-this-test";
        _world.Redial();

        Assert.Equal("Not connected", (await CallAsync("list_links")).GetProperty("links")[0].GetProperty("status").GetString());
        Assert.Equal("shared-key", (await CallAsync("diagnose_link", ("name", "lab1 to hub"))).GetProperty("likelyCause").GetString());

        var id = (await CallAsync("plan_link_repair", ("name", "LAB1 to hub"))).GetProperty("planId").GetString()!;
        var apply = _registry.Find("apply_link_plan")!;
        Assert.Null(await apply.PreCheck!(Args(("planId", id)), default));
        Assert.Contains(apply.Describe!(Args(("planId", id))).Fields!, f => f.Value.Contains("Replace the shared key of 'cn-lab1'", StringComparison.Ordinal));

        await CallAsync("apply_link_plan", ("planId", id));
        Assert.True((await _world.RunAsync(Assert.Single(_started).Plan)).Succeeded);

        // A plan is applied once. For another try the model has to look again.
        Assert.Contains("no such plan", await apply.PreCheck!(Args(("planId", id)), default));
    }

    [Fact]
    public async Task RemovingALink_NeedsItsNameTyped_AndTheOtherToolRefusesIt()
    {
        await _world.LinkedAsync();
        var id = (await CallAsync("plan_link_removal", ("name", "lab1 to hub"))).GetProperty("planId").GetString()!;
        var remove = _registry.Find("remove_link")!;

        Assert.Equal((ToolRisk.Destructive, "lab1 to hub"), (remove.Risk, remove.ConfirmTarget!(Args(("planId", id)))));
        Assert.Contains("Use remove_link", await _registry.Find("apply_link_plan")!.PreCheck!(Args(("planId", id)), default));

        await CallAsync("remove_link", ("planId", id));
        Assert.Equal("lab1 to hub", Assert.Single(_started).Approval.TypedConfirmation);
    }

    [Fact]
    public async Task ANewLink_IsPlannedByName_AndABlockedPlanIsNotApplied()
    {
        var plan = await CallAsync("plan_new_link", ("lab", "lab1"), ("virtualNetwork", "vnet-hub"));
        Assert.Contains("29.93 USD", plan.GetProperty("monthlyCost").GetString());
        Assert.Null(await _registry.Find("apply_link_plan")!.PreCheck!(Args(("planId", plan.GetProperty("planId").GetString()!)), default));

        _world.Gateway.Unreachable = "No credential is stored.";
        var blocked = await CallAsync("plan_new_link", ("lab", "lab1"), ("virtualNetwork", "vnet-hub"), ("gatewayMachine", "lab1-GW1"));
        Assert.Contains("No credential is stored.", await _registry.Find("apply_link_plan")!.PreCheck!(Args(("planId", blocked.GetProperty("planId").GetString()!)), default));
    }

    [Fact]
    public void EveryToolThatOnlyReads_IsOfferedAtView_AndTheOthersAtManage()
    {
        _world.Level = AccessLevel.View;
        Assert.DoesNotContain(_registry.ToSpecs(_world), t => t.Name is "apply_link_plan" or "remove_link");

        _world.Level = AccessLevel.Manage;
        Assert.Equal(7, _registry.ToSpecs(_world).Count);
    }
}
