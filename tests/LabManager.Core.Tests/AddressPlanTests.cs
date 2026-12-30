using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Core.Tests;

public class AddressPlanTests
{
    private static readonly HostNetwork Lab1 = Host.WithDefaultSwitch().WithSwitch("lab1", "192.168.100.1/24");

    private static AddressPlan Plan(NetworkOverview overview, params AddressContribution[] others) => new([HostAddresses.From(overview), .. others]);

    private static AddressPlan Plan(HostNetwork network, params AddressContribution[] others) => Plan(new NetworkOverview(network, new HostOverview()), others);

    private static HostNetwork WithRoute(HostNetwork network, string destination, string hop, string adapter = "Ethernet") => network with
    {
        Routes = [.. network.Routes, new HostRoute { Destination = P(destination), NextHop = A(hop), InterfaceId = IdOf(adapter) }],
    };

    /// <summary>A VPN connection sends networks through its adapter without naming a router.</summary>
    private static HostNetwork WithVpn(HostNetwork network, params string[] destinations) => network with
    {
        Interfaces = [.. network.Interfaces, Adapter("Contoso VPN", "10.99.0.5/32", HostInterfaceKind.Other, index: 40)],
        Routes = [.. network.Routes, .. destinations.Select(d => new HostRoute { Destination = P(d), InterfaceId = IdOf("Contoso VPN") })],
    };

    // ---- who uses what ----

    [Fact]
    public void ASwitch_KnowsItsMachines_ItsLabAndItsNat()
    {
        var overview = new NetworkOverview(Lab1.WithNat("shared", "192.168.100.0/23"), Deployed(Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10"))));
        var lab1 = overview.Network.Switches.Single(s => s.Name == "lab1");

        Assert.Equal("DC1", Assert.Single(overview.MachinesOn(lab1)).Name);
        Assert.Equal("lab1", Assert.Single(overview.LabNetworksOn("LAB1")).Lab.Name);
        Assert.Equal([P("192.168.100.0/24")], overview.RangesOn(lab1));
        Assert.Equal("shared", overview.FindNat(lab1)!.Name);
        Assert.Equal([lab1], overview.SwitchesBehind(overview.Network.NatNetworks[0]));
    }

    [Fact]
    public void TheHostGetsTheFirstAddressOfALab_ThatNoMachineHas_LikeInAutomatedLab()
    {
        Ipv4HostAddress? Expected(params (string, string)[] machines)
        {
            var overview = new NetworkOverview(Lab1, Deployed(Lab("lab1", "192.168.100.0/24", machines)));
            return overview.FindHostAddress(overview.LabNetworks[0]);
        }

        Assert.Equal("192.168.100.1/24", Expected(("DC1", "192.168.100.10")).ToString());
        Assert.Equal("192.168.100.3/24", Expected(("DC1", "192.168.100.1"), ("SRV1", "192.168.100.2")).ToString());
    }

    [Fact]
    public void AMachineIsFoundByTheAddressItReports_BeforeTheOneItsLabPlans()
    {
        var overview = Deployed(Lab("lab1", "192.168.100.0/24", ("OLD", "192.168.100.10"), ("NEW", "192.168.100.11")));
        overview = overview with
        {
            Labs = overview.Labs.Select(l => l with
            {
                Machines = l.Machines.Select(m => m.Name != "NEW" ? m : m with { Host = m.Host! with { GuestIpAddresses = ["192.168.100.10"] } }).ToList(),
            }).ToList(),
        };

        Assert.Equal("NEW", new NetworkOverview(Lab1, overview).FindMachine(A("192.168.100.10"))!.Name);
        Assert.Null(new NetworkOverview(Lab1, overview).FindMachine(A("192.168.100.99")));
    }

    // ---- labs in Azure ----

    [Fact]
    public void AnAzureNetworkWithTheNameOfASwitch_IsNotUsageOfTheSwitch()
    {
        var overview = new NetworkOverview(Lab1, Deployed(
            Lab("lab1", "192.168.100.0/24", ("A", "192.168.100.1"), ("B", "192.168.100.2"), ("C", "192.168.100.3")),
            AzureLab("lab1", "192.168.96.0/20", ("AZDC1", "192.168.100.4"))));
        var lab1 = overview.Network.Switches.Single(s => s.Name == "lab1");

        Assert.Equal("lab1", Assert.Single(overview.LabNetworksOn("lab1")).Lab.Name);
        Assert.Equal([P("192.168.100.0/24")], overview.RangesOn(lab1));
        Assert.Equal(["A", "B", "C"], overview.MachinesOn(lab1).Select(m => m.Name));
        Assert.Empty(overview.Domains);

        // So the address of a machine there is free here.
        Assert.Null(overview.FindMachine(A("192.168.100.4")));
        Assert.Equal("192.168.100.4/24", overview.FindHostAddress(overview.LabNetworks[0]).ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALabInAzure_IsNotComparedWithItsOwnNetwork(bool isLinked)
    {
        var overview = new NetworkOverview(Lab1, Deployed(Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10")), AzureLab("lab1", "10.10.0.0/16", ("AZDC1", "10.10.1.4"))));

        var plan = Plan(overview, new AddressContribution
        {
            Claims = [new AddressClaim { Network = "azure:vnet", Zone = "azure:vnet", Range = P("10.10.0.0/16"), Owner = "virtual network 'lab1'" }],
            Links = isLinked ? [new AddressLink("azure:vnet", AddressClaim.HostZone)] : [],
        });

        Assert.Empty(plan.Overlaps);
        Assert.Equal("azure:vnet", Assert.Single(plan.Claims, c => c.Range == P("10.10.0.0/16")).Network);
    }

    // ---- labs that other people can change ----

    [Fact]
    public void ALabThatOthersCanChange_KeepsItsNetworks_AndHidesNothingOfAnotherLab()
    {
        // It names the machine of lab1 and one more. Of two such labs, the larger one is normally the original.
        var lab1 = Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10"));
        var guest = Untrusted(Lab("guest", "192.168.110.0/24", ("DC1", "192.168.110.10"), ("SRV1", "192.168.110.11")));

        var overview = new NetworkOverview(Lab1, Deployed(guest, lab1));

        Assert.Equal(["lab1", "guest"], overview.LabNetworks.Select(n => n.Lab.Name));
        Assert.Contains(Plan(overview).Claims, c => c.Network == "switch:guest" && c.Range == P("192.168.110.0/24"));
        Assert.Equal("lab1", overview.FindMachine(A("192.168.100.10"))?.LabName);

        Assert.Equal(["lab1"], overview.Trusted.LabNetworks.Select(n => n.Lab.Name));
        Assert.Null(overview.FindDistrust("lab1"));
        Assert.Contains("lab 'guest' is not used, because other people can change it. Lab.xml", overview.FindDistrust("GUEST"));
    }

    [Theory]
    [InlineData(null, "192.168.100.2/24")]
    [InlineData("Lab.xml can be written by Users.", "192.168.100.1/24")]
    public void AnotherLabOnTheSwitch_TakesTheFirstAddress_UnlessOthersCanChangeIt(string? trustProblem, string expected)
    {
        var lab1 = Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10"));
        var other = Copy(Lab("lab1", "192.168.100.0/24", ("ROUTER", "192.168.100.1")), "other", trustProblem);

        var overview = new NetworkOverview(Lab1, Deployed(lab1, other));

        Assert.Equal(expected, overview.FindHostAddress(overview.LabNetworks.Single(n => n.Lab.Name == "lab1")).ToString());
    }

    [Fact]
    public void TheAddressOfAMachine_ComesFromTheMachine_OrFromALabThatOthersCannotChange()
    {
        static HostVirtualMachine Machine(string name, params string[] reports) => new() { Id = IdOf(name), Name = name, GuestIpAddresses = reports };

        var lab1 = Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10"), ("SRV1", "192.168.100.11"));
        var guest = Untrusted(new Lab
        {
            Name = "guest", DirectoryPath = "",
            Machines = [.. Lab("guest", "192.168.100.0/24", ("OFF", "192.168.100.66"), ("ON", "192.168.100.66")).Machines, new LabMachine { Name = "ROUTER", FriendlyName = "OTHER" }],
        });
        var overview = new NetworkOverview(Lab1, LabInventoryBuilder.Build([lab1, guest],
            [Machine("DC1"), Machine("SRV1", "192.168.100.21"), Machine("OFF"), Machine("ON", "192.168.100.31"), Machine("OTHER", "192.168.100.66"), Machine("ROUTER", "192.168.100.41")]));

        Assert.Equal("192.168.100.10", overview.FindAddressOf("dc1").ToString());
        Assert.Equal("192.168.100.21", overview.FindAddressOf("SRV1").ToString());
        Assert.Equal("192.168.100.31", overview.FindAddressOf("ON").ToString());
        Assert.Contains("lab 'guest' is not used", Assert.Throws<InvalidOperationException>(() => overview.FindAddressOf("OFF")).Message);
        Assert.Null(overview.FindAddressOf("NONE"));

        // The lab gives the name of one machine to another one.
        Assert.Equal("192.168.100.41", overview.FindAddressOf("ROUTER").ToString());
        Assert.Equal("192.168.100.66", overview.FindAddressOf("OTHER").ToString());
    }

    // ---- conflicts ----

    [Fact]
    public void ALab_TheHostInIt_AndTheNatNetworkAroundIt_BelongTogether()
    {
        var plan = Plan(new NetworkOverview(Lab1.WithNat("shared", "192.168.100.0/23"), Deployed(Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10")))));

        Assert.Empty(plan.Overlaps);
        Assert.Equal(["172.28.80.0/20", "192.168.1.0/24", "192.168.100.0/23", "192.168.100.0/24"], plan.Claims.Select(c => c.Range.ToString()).Distinct());
    }

    [Fact]
    public void TwoLabsWithTheSameAddresses_AreAConflict_BeforeTheSecondIsDeployed()
    {
        var plan = Plan(new NetworkOverview(Lab1, LabInventoryBuilder.Build([Lab("lab1", "192.168.100.0/24"), Lab("lab2", "192.168.100.0/25")], [])));

        // One line, although lab1 is there twice: as defined and as it is.
        var overlap = Assert.Single(plan.Overlaps);
        Assert.True(overlap.IsConflict);
        Assert.Equal(P("192.168.100.0/25"), overlap.Range);
        Assert.Contains("lab 'lab2'", overlap.Text);
        Assert.False(plan.Claims.Single(c => c.Network == "switch:lab2").Exists);
    }

    [Fact]
    public void ANatRangeThatCoversTheNetworkOfTheHost_IsAConflict()
    {
        var overlap = Assert.Single(Plan(Lab1.WithNat("wide", "192.168.0.0/16")).Overlaps);

        Assert.True(overlap.IsConflict);
        Assert.Contains("NAT network 'wide' (192.168.0.0/16) also covers the network of 'Ethernet' (192.168.1.0/24)", overlap.Text);
    }

    [Fact]
    public void AnAzureNetwork_ConflictsWithALabOnlyWhenTheyAreLinked_AlsoOverAnotherNetwork()
    {
        static AddressClaim Azure(string name, string range) => new() { Network = $"azure:{name}", Zone = $"azure:{name}", Range = P(range), Owner = $"virtual network '{name}'" };

        var hub = new AddressContribution { Claims = [Azure("hub", "10.10.0.0/16"), Azure("spoke", "192.168.100.0/22")] };
        Assert.False(Assert.Single(Plan(Lab1, hub).Overlaps).IsConflict);

        // The lab reaches the hub through a VPN, and the hub is peered with the other network.
        var links = new AddressContribution { Links = [new AddressLink("azure:spoke", "azure:hub"), new AddressLink("azure:hub", AddressClaim.HostZone)] };
        var overlap = Assert.Single(Plan(Lab1, hub, links).Overlaps);
        Assert.True(overlap.IsConflict);
        Assert.Contains("are linked and use the same addresses", overlap.Text);
    }

    [Theory]
    [InlineData("192.168.0.0/16", false)] // only computers there with the addresses of the lab are lost
    [InlineData("192.168.100.128/25", true)] // the route takes a part of the lab away
    public void ANetworkBehindARoute_IsAConflictWhenTheLabLoses(string destination, bool isConflict) =>
        Assert.Equal(isConflict, Assert.Single(Plan(WithRoute(Lab1, destination, "192.168.1.254")).Overlaps, o => o.Second.Network == "switch:lab1").IsConflict);

    [Fact]
    public void ALabInTheNetworkBehindAVpn_IsAConflict_AlthoughTheRouteNamesNoRouter()
    {
        var overlap = Assert.Single(Plan(WithVpn(Lab1, "192.168.100.0/24")).Overlaps);

        Assert.True(overlap.IsConflict);
        Assert.Contains("the network behind 'Contoso VPN' (192.168.100.0/24)", overlap.Text);
    }

    [Fact]
    public void TheAddressOfThisHostInAVpn_IsAPartOfTheNetworkBehindIt()
    {
        var plan = Plan(WithVpn(Lab1, "10.99.0.0/16"));

        Assert.Empty(plan.Overlaps);
        Assert.DoesNotContain(plan.Claims, c => c.Range == P("10.99.0.5/32"));
    }

    [Fact]
    public void ALabThatCoversTheDnsServerOfTheHost_IsAConflict()
    {
        var now = Lab1.WithSwitch("lab2", "10.6.0.1/24");
        now = now with { Interfaces = now.Interfaces.Select(i => i.Name == "Ethernet" ? i with { DnsServers = [A("192.168.1.1"), A("10.6.0.4")] } : i).ToList() };

        var overlap = Assert.Single(Plan(now).Overlaps);

        Assert.True(overlap.IsConflict);
        Assert.Contains("a DNS server of this host (10.6.0.4/32)", overlap.Text);
    }

    // ---- the next free network ----

    [Fact]
    public void ANewNetwork_StaysNearTheOtherLabs_AndAwayFromEverythingInUse()
    {
        Assert.Equal("192.168.64.0/24", Plan(Lab1).FindFree().ToString());
        Assert.Equal("10.64.0.0/16", Plan(Lab1).FindFree(16).ToString());

        // An Azure network counts although nothing links to it yet, and so does a server this host uses.
        var azure = new AddressContribution { Claims = [new AddressClaim { Network = "azure:a", Zone = "azure:a", Range = P("192.168.64.0/23"), Owner = "a" }] };
        Assert.Equal("192.168.67.0/24", Plan(Lab1.WithPeer("192.168.66.9", port: 445), azure).FindFree().ToString());
        Assert.Equal("192.168.65.0/24", Plan(Lab1).FindFree(24, also: [P("192.168.64.0/24")]).ToString());
    }

    [Fact]
    public void WhatANatNetworkHasLeft_IsFree_ButTheNetworkBehindAVpnIsNot()
    {
        Assert.Equal("192.168.64.0/24", Plan(Lab1.WithNat("shared", "192.168.64.0/18")).FindFree().ToString());
        Assert.Equal("10.64.0.0/24", Plan(WithRoute(Lab1, "192.168.0.0/16", "192.168.1.254")).FindFree().ToString());
    }

    [Theory]
    [InlineData("192.168.11.0/24", "192.168.10.0/24")] // the first one AutomatedLab picks. A range up to 192.168.64.0/24 would cover the network of this host
    [InlineData("172.20.0.0/24", "172.20.1.0/24")] // nothing outside this block can share the range
    public void TheNextNetwork_IsOneThatTheNatNetworkOfThisHostCanTakeIn(string lab, string next)
    {
        var now = Host.WithDefaultSwitch().WithSwitch("lab1", $"{P(lab).FirstUsable}/24").WithNat("lab1", lab);
        var free = Plan(now).FindFreeOnHost();

        Assert.Equal(next, free.ToString());
        Assert.Empty(HostNetworkPlanner.ShareNat(now, free!.Value).Blockers);

        // A network somewhere else has no reason to be close to it.
        Assert.Equal("192.168.64.0/24", Plan(now).FindFree().ToString());
    }

    [Fact]
    public void InAWideNatRange_TheRangesOfHomeRoutersComeLast()
    {
        // This host is in 10.5.0.0/24, so all of 192.168.0.0/16 can be behind NAT.
        var elsewhere = Host with { Interfaces = [Adapter("Ethernet", "10.5.0.10/24")], Routes = [new HostRoute { Destination = P("10.5.0.0/24"), InterfaceId = IdOf("Ethernet") }] };
        var plan = Plan(elsewhere.WithSwitch("lab1", "192.168.100.1/24").WithNat("shared", "192.168.0.0/16"));

        Assert.Equal("192.168.64.0/24", plan.FindFreeOnHost().ToString());
        Assert.Equal("192.168.128.0/24", plan.FindFreeOnHost(also: [P("192.168.64.0/18")]).ToString());

        // They are still used before the NAT range has to grow.
        Assert.Equal("192.168.0.0/24", plan.FindFreeOnHost(also: [P("192.168.64.0/18"), P("192.168.128.0/17")]).ToString());
    }

    [Fact]
    public void ANatNetworkThatCannotGrow_HasNoSayInWhereTheNextNetworkGoes()
    {
        // One step more, and it covers the network of this host.
        var full = Host.WithSwitch("lab1", "192.168.2.1/23").WithNat("lab1", "192.168.2.0/23");
        Assert.Equal("192.168.64.0/24", Plan(full).FindFreeOnHost().ToString());

        var containers = Host.WithNat("nat", "172.20.0.0/20") with
        {
            SystemNetworks = [new SystemNetwork { Id = IdOf("containers"), Name = "nat", Type = "NAT", Ranges = [P("172.20.0.0/20")] }],
        };
        Assert.Equal("192.168.64.0/24", Plan(containers).FindFreeOnHost().ToString());
    }

    [Fact]
    public void AVpnThatTakesAllTraffic_LeavesPrivateAddressesFree()
    {
        // Two halves win over the default route. The third route is the way to the VPN server itself.
        var plan = Plan(WithRoute(WithVpn(Lab1, "0.0.0.0/1", "128.0.0.0/1"), "203.0.113.9/32", "192.168.1.1"));

        Assert.Empty(plan.Overlaps);
        Assert.Equal("192.168.64.0/24", plan.FindFree().ToString());
    }

    [Fact]
    public void APlannedNetwork_CanBeCheckedBeforeItExists()
    {
        AddressClaim Planned(string range) => new() { Network = "switch:new", Range = P(range), Owner = "the new lab" };

        Assert.Empty(Plan(Lab1).Check(Planned("192.168.90.0/24")));
        Assert.Contains("The new lab (192.168.0.0/23)", Assert.Single(Plan(Lab1).Check(Planned("192.168.0.0/23"))).Text);

        // One line, although the network is there as defined and as it is.
        Assert.Single(Plan(new NetworkOverview(Lab1, Deployed(Lab("lab1", "192.168.100.0/24")))).Check(Planned("192.168.100.0/25")));
    }

    // ---- contributions of other features ----

    private sealed class Contributor(CapabilityArea area, Func<Task<AddressContribution>> answer) : IAddressPlanContributor
    {
        public CapabilityArea Area => area;
        public event Action? Changed;
        public Task<AddressContribution> ContributeAsync(CancellationToken cancellationToken) => answer();
        public void HasNews() => Changed?.Invoke();
    }

    private sealed class Access(params CapabilityArea[] off) : IAccessPolicy
    {
        public AccessLevel GetLevel(CapabilityArea area) => off.Contains(area) ? AccessLevel.Off : AccessLevel.View;
        public event EventHandler<AccessLevelChangedEventArgs>? Changed { add { } remove { } }
    }

    [Fact]
    public async Task WhatAFeatureCannotAnswer_IsNamed_BecauseItsAddressesMayBeInUse()
    {
        var network = new AddressClaim { Network = "azure:a", Zone = "azure:a", Range = P("10.10.0.0/16"), Owner = "a" };
        var overview = new NetworkOverview(Lab1, new HostOverview());

        async Task<AddressPlan> Build(Func<Task<AddressContribution>> answer, TimeSpan? timeout = null, params CapabilityArea[] off) =>
            await new AddressPlanner([new Contributor(CapabilityArea.Azure, answer), new Contributor(CapabilityArea.Hybrid, () => Task.FromResult(new AddressContribution { Claims = [network] }))],
                new Access(off), timeout).BuildAsync(overview);

        Assert.Contains("Not signed in.", Assert.Single((await Build(() => throw new InvalidOperationException("Not signed in."))).Problems));
        Assert.Contains("the area is off", Assert.Single((await Build(() => throw new InvalidOperationException("Asked."), off: CapabilityArea.Azure)).Problems));

        // On a busy computer the other feature can be too late for this as well.
        var silent = await Build(() => new TaskCompletionSource<AddressContribution>().Task, TimeSpan.FromMilliseconds(200));
        Assert.Contains(silent.Problems, p => p.Contains("Azure") && p.Contains("no answer yet"));

        // The rest of the plan is there all the same.
        Assert.Contains((await Build(() => throw new InvalidOperationException())).Claims, c => c.Network == "azure:a");
    }

    private static readonly NetworkOverview OneLab = new(Lab1, new HostOverview());

    private static AddressContribution InAzure(string range) => new() { Claims = [new AddressClaim { Network = "azure:a", Zone = "azure:a", Range = P(range), Owner = "a" }] };

    private static string? AzureIn(AddressPlan plan) => plan.Claims.SingleOrDefault(c => c.Network == "azure:a")?.Range.ToString();

    [Fact]
    public async Task ASlowFeature_DoesNotHoldUpAPage_AndItsAnswerIsAddedLater()
    {
        var questions = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource<AddressContribution>()).ToList();
        var asked = 0;
        var answered = new SemaphoreSlim(0);

        var planner = new AddressPlanner([new Contributor(CapabilityArea.Azure, () => questions[Interlocked.Increment(ref asked) - 1].Task)], new Access());
        planner.Answered += () => answered.Release();

        async Task<AddressPlan> Ask()
        {
            var before = Volatile.Read(ref asked);
            var plan = await planner.BuildAsync(OneLab, patience: TimeSpan.FromMilliseconds(20));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref asked) > before, TimeSpan.FromSeconds(30)));
            return plan;
        }

        async Task Answer(int question, string range)
        {
            questions[question].SetResult(InAzure(range));
            Assert.True(await answered.WaitAsync(TimeSpan.FromSeconds(30)));
        }

        var first = await Ask();
        Assert.True(first.IsWaiting);
        Assert.Contains("no answer yet", Assert.Single(first.Problems));

        await Answer(0, "10.10.0.0/16");
        Assert.False(planner.Build(OneLab).IsWaiting);
        Assert.Equal("10.10.0.0/16", AzureIn(planner.Build(OneLab)));

        // Busy again. What it said last still counts, so nothing is missing.
        var second = await Ask();
        Assert.True(second.IsWaiting);
        Assert.Equal("10.10.0.0/16", AzureIn(second));
        Assert.Empty(second.Problems);

        // The answer to an earlier question comes last, and is older.
        await Ask();
        await Answer(2, "10.30.0.0/16");
        await Answer(1, "10.20.0.0/16");
        Assert.Equal("10.30.0.0/16", AzureIn(planner.Build(OneLab)));
    }

    [Fact]
    public async Task AFeatureThatHasNews_IsAskedAgain()
    {
        var range = "10.10.0.0/16";
        var azure = new Contributor(CapabilityArea.Azure, () => Task.FromResult(InAzure(range)));
        var planner = new AddressPlanner([azure], new Access());
        var answered = new TaskCompletionSource();
        planner.Answered += answered.SetResult;

        Assert.Equal("10.10.0.0/16", AzureIn(await planner.BuildAsync(OneLab)));

        range = "10.20.0.0/16";
        azure.HasNews();
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("10.20.0.0/16", AzureIn(planner.Build(OneLab)));
    }

    [Fact]
    public async Task APartOfTheHostThatCouldNotBeRead_IsNamedToo()
    {
        var now = Lab1 with { Problems = [new HostNetworkProblem(HostNetworkParts.Switches, "Access denied.")] };

        var plan = await new AddressPlanner([], new Access()).BuildAsync(new NetworkOverview(now, new HostOverview()));

        Assert.Contains("Access denied.", Assert.Single(plan.Problems));
    }
}
