using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Core.Tests;

/// <summary>Requests for switches, adapters of the host and what labs need from it.</summary>
public class HostNetworkPlannerSwitchTests
{
    private static readonly HostNetwork Lab1Host = Host.WithDefaultSwitch().WithSwitch("lab1", "192.168.100.1/24");

    private static readonly Lab Lab1 = Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10"), ("SRV1", "192.168.100.11"));

    private static NetworkOverview View(HostNetwork? network = null, HostOverview? labs = null) =>
        new((network ?? Lab1Host) with { Parts = HostNetworkParts.Picture }, labs ?? Deployed(Lab1));

    private static string SwitchId(string name) => IdOf("switch " + name);

    /// <summary>What a plan does, or what stops it.</summary>
    private static string Outcome(NetworkPlanPart part) => part.Blockers.Count > 0 ? string.Join(" ", part.Blockers) : string.Join(", ", part.Steps.Select(s => $"{s.Action} {s.Id}"));

    // ---- a network for machines ----

    [Fact]
    public void ANewNetwork_IsASwitch_AnAddressOfTheHost_AndNat()
    {
        var part = HostNetworkPlanner.CreateNetwork(View(), new NewNetwork { Name = " lab2 ", Range = P("192.168.101.0/24") });

        Assert.Equal("Create switch:lab2, Create address:vEthernet (lab2), Create nat", Outcome(part));
        Assert.Equal("192.168.101.1/24", ((Ipv4Change)part.Changes["address:vEthernet (lab2)"]).After.ToString());

        var alone = HostNetworkPlanner.CreateNetwork(View(), new NewNetwork { Name = "lab2", Range = P("192.168.101.0/24"), HostAddress = A("192.168.101.254"), UseNat = false });
        Assert.Equal(2, alone.Steps.Count);
        Assert.Equal("192.168.101.254/24", ((Ipv4Change)alone.Changes["address:vEthernet (lab2)"]).After.ToString());
    }

    [Theory]
    [InlineData("LAB1", "192.168.101.0/24", null, "This host has a switch 'LAB1' already")]
    [InlineData("a/b", "192.168.101.0/24", null, "cannot have these characters")]
    [InlineData(" ", "192.168.101.0/24", null, "needs a name")]
    [InlineData("lab2", "192.168.101.0/30", null, "no room for machines")]
    [InlineData("lab2", "192.168.101.0/24", "192.168.102.1", "is not in 192.168.101.0/24")]
    [InlineData("lab2", "192.168.100.0/25", null, "use the same addresses")]
    [InlineData("lab2", "192.168.0.0/23", null, "use the same addresses")]
    public void ANetworkThatCannotWork_IsRefusedWithTheReason(string name, string range, string? hostAddress, string reason) =>
        Assert.Contains(reason, Outcome(HostNetworkPlanner.CreateNetwork(View(),
            new NewNetwork { Name = name, Range = P(range), HostAddress = hostAddress is null ? null : A(hostAddress) })));

    [Fact]
    public void ANetworkWithTheAddressesOfAnAzureNetwork_IsRefusedOnlyWhenTheyAreLinked()
    {
        var wanted = new NewNetwork { Name = "lab2", Range = P("192.168.101.0/24") };
        var azure = new AddressContribution { Claims = [new AddressClaim { Network = "azure:hub", Zone = "azure:hub", Range = P("192.168.101.0/24"), Owner = "virtual network 'hub'" }] };
        AddressPlan Plan(params AddressLink[] links) => new([HostAddresses.From(View()), azure with { Links = links }]);

        var apart = HostNetworkPlanner.CreateNetwork(View(), wanted, Plan());
        Assert.Empty(apart.Blockers);
        Assert.Contains("cannot be linked", Assert.Single(apart.Warnings));

        Assert.Contains("are linked", Outcome(HostNetworkPlanner.CreateNetwork(View(), wanted, Plan(new AddressLink("azure:hub", AddressClaim.HostZone)))));
    }

    [Fact]
    public void TheNetworkThatThePlanProposes_CanBeCreated_AgainAndAgain()
    {
        var now = Lab1Host.WithNat("shared", "192.168.100.0/24");

        for (var i = 2; i <= 20; i++)
        {
            var plan = new AddressPlan([HostAddresses.From(View(now))]);
            var wanted = new NewNetwork { Name = $"lab{i}", Range = plan.FindFreeOnHost()!.Value };

            var part = HostNetworkPlanner.CreateNetwork(View(now), wanted, plan);
            Assert.Empty(part.Blockers);

            now = now.WithSwitch(wanted.Name, $"{wanted.Range.FirstUsable}/24");
            if (part.Changes.GetValueOrDefault("nat") is NatChange { After: { } nat }) now = now with { NatNetworks = [new NatNetwork { Name = nat.Name, Range = nat.Range }] };
        }

        // The smallest range that holds 20 networks and the first one.
        Assert.Equal("192.168.96.0/19", Assert.Single(now.NatNetworks).Range.ToString());
    }

    [Fact]
    public void ANetworkBelongsInTheNatNetworkItShares_AndInNoOther()
    {
        string Create(HostNetwork now, string? range, bool withNat)
        {
            var plan = new AddressPlan([HostAddresses.From(View(now))]);
            return Outcome(HostNetworkPlanner.CreateNetwork(View(now),
                new NewNetwork { Name = "lab2", Range = range is null ? plan.FindFreeOnHost(withNat: withNat)!.Value : P(range), UseNat = withNat }, plan));
        }

        var shared = Lab1Host.WithNat("shared", "192.168.100.0/22");
        Assert.Equal("Create switch:lab2, Create address:vEthernet (lab2), NoChange nat", Create(shared, "192.168.103.0/24", withNat: true));
        Assert.Contains("does not belong in it", Create(shared, "192.168.103.0/24", withNat: false));
        Assert.Equal("Create switch:lab2, Create address:vEthernet (lab2)", Create(shared, null, withNat: false));

        var containers = Lab1Host.WithNat("nat", "192.168.64.0/20") with
        {
            SystemNetworks = [.. Lab1Host.SystemNetworks, new SystemNetwork { Id = IdOf("containers"), Name = "nat", Type = "NAT", Ranges = [P("192.168.64.0/24")] }],
        };
        Assert.Contains("does not belong in it", Create(containers, "192.168.65.0/24", withNat: true));
        Assert.Equal("Create switch:lab2, Create address:vEthernet (lab2)", Create(containers, null, withNat: false));
    }

    // ---- switches ----

    [Fact]
    public void AnExternalSwitch_OnTheConnectionOfTheHost_SaysWhatCanHappen_AndKeepsTheHostOnIt()
    {
        var wanted = new SwitchSettings { Name = "office", Type = SwitchType.External, Device = "Contoso Ethernet", HostHasAccess = true };

        var part = HostNetworkPlanner.CreateSwitch(View(), wanted);
        Assert.Contains("This host can lose its own network connection.", part.Warnings);
        Assert.Equal(CutOffNotice.WillBeUndone, part.Changes["switch:office"].Notice);

        Assert.Contains("Keep this host on the switch", Outcome(HostNetworkPlanner.CreateSwitch(View(), wanted with { HostHasAccess = false })));
        Assert.Contains("no physical adapter 'Fabrikam'", Outcome(HostNetworkPlanner.CreateSwitch(View(), wanted with { Device = "Fabrikam" })));
        Assert.Contains("belongs to the switch 'office'", Outcome(HostNetworkPlanner.CreateSwitch(View(Lab1Host.WithExternalSwitch()), wanted with { Name = "office2" })));
    }

    [Fact]
    public void AnExternalSwitch_OnWifi_OrInAVirtualMachine_WarnsAboutTheMachinesOnIt()
    {
        var now = Lab1Host with
        {
            Platform = new HostPlatform { IsVirtualMachine = true },
            Interfaces = [.. Lab1Host.Interfaces, Adapter("Wi-Fi") with { IsWireless = true }],
        };

        var part = HostNetworkPlanner.CreateSwitch(View(now), new SwitchSettings { Name = "air", Type = SwitchType.External, Device = "Contoso Wi-Fi", HostHasAccess = true });

        Assert.Contains(part.Warnings, w => w.Contains("is Wi-Fi"));
        Assert.Contains(part.Warnings, w => w.Contains("virtual machine itself"));
        Assert.Equal(CutOffNotice.None, part.Changes["switch:air"].Notice);
    }

    [Fact]
    public void ASwitchOfWindows_IsNeitherChangedNorDeleted()
    {
        var wanted = new SwitchSettings { Name = "mine", Type = SwitchType.Internal };

        Assert.Contains("belongs to the Default Switch", Outcome(HostNetworkPlanner.ChangeSwitch(View(), DefaultSwitchId, wanted)));
        Assert.Contains("belongs to the Default Switch", Outcome(HostNetworkPlanner.DeleteSwitch(View(), DefaultSwitchId)));
        Assert.Contains("belongs to the Default Switch", Outcome(HostNetworkPlanner.AddHostAdapter(View(), DefaultSwitchId, new HostAdapterSettings { Name = "x" })));
        Assert.Contains("belongs to the Default Switch", Outcome(HostNetworkPlanner.SetAddresses(View(), IdOf("vEthernet (Default Switch)"), new Ipv4Settings())));
    }

    [Fact]
    public void AChangedSwitch_NamesTheLabsAndTheAddressesThatDependOnIt()
    {
        var view = View(Lab1Host.WithNat("shared", "192.168.100.0/24"));
        var settings = new SwitchSettings { Name = "lab1", Type = SwitchType.Internal };

        Assert.Equal("NoChange switch:lab1", Outcome(HostNetworkPlanner.ChangeSwitch(view, SwitchId("lab1"), settings)));
        Assert.Contains("The definition of lab 'lab1' names the switch 'lab1'", Assert.Single(HostNetworkPlanner.ChangeSwitch(view, SwitchId("lab1"), settings with { Name = "renamed" }).Warnings));

        var isolated = HostNetworkPlanner.ChangeSwitch(view, SwitchId("lab1"), settings with { Type = SwitchType.Private });
        Assert.Contains(isolated.Warnings, w => w.Contains("loses its address 192.168.100.1/24"));
        Assert.Contains(isolated.Warnings, w => w.Contains("NAT network 'shared' needs this host"));
    }

    [Fact]
    public void AnExternalSwitchThatLostItsAdapter_GetsAnotherOne_WhichNothingCanTakeAwayAgain()
    {
        var part = HostNetworkPlanner.ChangeSwitch(View(Lab1Host.WithExternalSwitch(device: "")), SwitchId("office"),
            new SwitchSettings { Name = "office", Type = SwitchType.External, Device = "Contoso Ethernet", HostHasAccess = true });

        Assert.Equal("Update switch:office", Outcome(part));
        Assert.Null(part.Changes["switch:office"].Reverse());
        Assert.Contains("Nothing undoes this change by itself.", part.Warnings);
    }

    [Fact]
    public void DeletingTheLastSwitchBehindNat_DeletesEverythingThatOnlyServedIt()
    {
        var now = Lab1Host.WithNat("shared", "192.168.100.0/24", Port(8080, "192.168.100.10", 80));
        now = now with { Routes = [.. now.Routes, new HostRoute { Destination = P("10.40.0.0/16"), NextHop = A("192.168.100.11"), InterfaceId = IdOf("vEthernet (lab1)"), IsSaved = true }] };

        var part = HostNetworkPlanner.DeleteSwitch(View(now), SwitchId("lab1"));

        Assert.Equal("Delete nat, Delete route:10.40.0.0/16, Delete switch:lab1", Outcome(part));
        Assert.Equal(["DC1, SRV1 lose this network.", "The definition of lab 'lab1' names this switch. The next deployment creates it again."], part.Warnings);
        Assert.Equal(2, ((SwitchChange)part.Changes["switch:lab1"]).MachineAdapters);
        Assert.True(HostNetworkPlan.Create("Delete lab1", part, confirm: "lab1") is { IsDestructive: true, ConfirmationName: "lab1" });
    }

    [Fact]
    public void DeletingOneOfTwoSwitchesBehindNat_KeepsTheNatNetwork_WithoutThePortsOfItsMachines()
    {
        var now = Lab1Host.WithSwitch("lab2", "192.168.101.1/24").WithNat("shared", "192.168.100.0/23", Port(8080, "192.168.100.10", 80), Port(8081, "192.168.101.10", 80));

        Assert.Equal("Delete port:tcp:8080, Delete switch:lab1", Outcome(HostNetworkPlanner.DeleteSwitch(View(now), SwitchId("lab1"))));
    }

    [Fact]
    public void ALabThatOthersCanChange_TakesNothingAlongWithASwitch_ButItCanKeepNat()
    {
        // It says that the network of lab1 is on another switch.
        var guest = Untrusted(Lab("other", "192.168.100.0/24"), "guest");
        var labs = Deployed(Lab1, guest);
        var now = Lab1Host.WithSwitch("other", null).WithNat("shared", "192.168.100.0/24", Port(8080, "192.168.100.10", 80));

        Assert.Equal("Delete switch:other", Outcome(HostNetworkPlanner.DeleteSwitch(View(now, labs), SwitchId("other"))));
        Assert.Equal("Delete port:tcp:8080, Delete switch:lab1", Outcome(HostNetworkPlanner.DeleteSwitch(View(now, labs), SwitchId("lab1"))));

        // It is the only one that says what a NAT network is for.
        var unknown = Host.WithSwitch("other", null).WithNat("shared", "192.168.100.0/24");
        Assert.Equal("Delete switch:other", Outcome(HostNetworkPlanner.DeleteSwitch(View(unknown, Deployed(guest)), SwitchId("other"))));
    }

    [Fact]
    public void ASwitchIsNotDeleted_WhenItIsUnknownWhichMachinesUseIt() =>
        Assert.Contains("was not read: Machines", Outcome(HostNetworkPlanner.DeleteSwitch(
            View(labs: LabInventoryBuilder.Build([Lab1], [], hostStateKnown: false)), SwitchId("lab1"))));

    [Fact]
    public void MoreMachinesOnASwitchThanReviewed_StopItsDeletion()
    {
        var change = HostNetworkPlanner.DeleteSwitch(View(), SwitchId("lab1")).Changes["switch:lab1"];
        HostNetwork With(int machines) => Lab1Host with
        {
            Machines = Enumerable.Range(0, machines).Select(i => new HostVirtualMachine { Id = $"{i}", Name = $"{i}", NetworkAdapters = [new HostNetworkAdapter { SwitchId = SwitchId("lab1") }] }).ToList(),
        };

        Assert.Equal(StepCheckState.NotApplied, change.Check(With(2)).State);
        Assert.Throws<PlanOutOfDateException>(() => change.Check(With(3)));
        Assert.Equal(StepCheckState.Applied, change.Check(Host).State);
    }

    // ---- adapters of the host ----

    [Fact]
    public void AnAdapterOfTheHost_IsAdded_MovedToAVlan_AndDeleted()
    {
        var view = View();
        var id = IdOf("vEthernet (lab1)");

        Assert.Equal("Create adapter:lab1/backup", Outcome(HostNetworkPlanner.AddHostAdapter(view, SwitchId("lab1"), new HostAdapterSettings { Name = "backup", VlanId = 20 })));
        Assert.Contains("has an adapter 'lab1'", Outcome(HostNetworkPlanner.AddHostAdapter(view, SwitchId("lab1"), new HostAdapterSettings { Name = "lab1" })));

        Assert.Equal("Update adapter:lab1/lab1", Outcome(HostNetworkPlanner.SetHostAdapterVlan(view, id, 20)));
        Assert.Equal("NoChange adapter:lab1/lab1", Outcome(HostNetworkPlanner.SetHostAdapterVlan(view, id, null)));
        Assert.Contains("from 1 to 4094", Outcome(HostNetworkPlanner.SetHostAdapterVlan(view, id, 4095)));

        var deleted = HostNetworkPlanner.DeleteHostAdapter(view, id);
        Assert.Equal("Delete adapter:lab1/lab1", Outcome(deleted));
        Assert.Equal(["This host loses its address 192.168.100.1/24.", "DC1, SRV1 use it as the way to other networks."], deleted.Warnings);
    }

    [Fact]
    public void TheAdapterThatConnectsTheHost_IsNotDeleted_BecauseItsAddressesWouldBeGone() =>
        Assert.Contains("has no connection", Outcome(HostNetworkPlanner.DeleteHostAdapter(View(Lab1Host.WithExternalSwitch()), IdOf("vEthernet (office)"))));

    [Fact]
    public void TheAddressOfTheConnection_CanBeSetByHand_AndTheReviewSaysWhoLosesIt()
    {
        var part = HostNetworkPlanner.SetAddresses(View(), IdOf("Ethernet"), new Ipv4Settings { Addresses = [Ipv4HostAddress.Parse("192.168.1.20/24")], Gateway = A("192.168.1.1") });

        Assert.Equal("Update address:Ethernet", Outcome(part));
        Assert.Contains("Others no longer reach this host at 192.168.1.10.", part.Warnings);
        Assert.Equal(CutOffNotice.WillBeUndone, part.Changes["address:Ethernet"].Notice);

        // The address that came from DHCP, now set by hand. Nobody loses anything but the connection for a moment.
        var kept = HostNetworkPlanner.SetAddresses(View(), IdOf("Ethernet"), new Ipv4Settings { Addresses = [Ipv4HostAddress.Parse("192.168.1.10/24")], Gateway = A("192.168.1.1") });
        Assert.DoesNotContain(kept.Warnings, w => w.Contains("no longer reach"));
    }

    [Theory]
    [InlineData("192.168.100.1/24", "10.0.0.1", "has to be another computer in the network")]
    [InlineData("192.168.100.1/24", "192.168.100.1", "has to be another computer in the network")]
    [InlineData("192.168.1.77/24", null, "overlaps 192.168.1.0/24")]
    [InlineData("192.168.110.255/24", null, "first or last address")]
    public void AddressesThatCannotWork_AreRefused(string address, string? gateway, string reason) =>
        Assert.Contains(reason, Outcome(HostNetworkPlanner.SetAddresses(View(), IdOf("vEthernet (lab1)"),
            new Ipv4Settings { Addresses = [Ipv4HostAddress.Parse(address)], Gateway = gateway is null ? null : A(gateway) })));

    [Fact]
    public void TheAdapterBehindASwitch_HasNoAddress_AndTheReasonPointsToTheOneThatHas() =>
        Assert.Contains("belongs to the switch 'office'", Outcome(HostNetworkPlanner.SetAddresses(View(Lab1Host.WithExternalSwitch()), IdOf("Ethernet"), new Ipv4Settings { UseDhcp = true })));

    [Fact]
    public void AGatewayOnALabSwitch_IsARiskForTheConnectionOfTheHost()
    {
        var part = HostNetworkPlanner.SetAddresses(View(), IdOf("vEthernet (lab1)"),
            new Ipv4Settings { Addresses = [Ipv4HostAddress.Parse("192.168.100.1/24")], Gateway = A("192.168.100.11") });

        Assert.Contains("This host can lose its own network connection.", part.Warnings);
    }

    [Fact]
    public void ALabDnsServerOnAnAdapter_WarnsThatItIsAskedForEverything()
    {
        var part = HostNetworkPlanner.SetDnsClient(View(), IdOf("vEthernet (lab1)"), new DnsClientSettings { Servers = [A("192.168.100.10")], Suffix = "contoso.com." });

        Assert.Equal("Update dns:vEthernet (lab1)", Outcome(part));
        Assert.Contains("for all names", Assert.Single(part.Warnings));
        Assert.Equal("contoso.com", ((DnsClientChange)Assert.Single(part.Changes.Values)).After.Suffix);
        Assert.Contains("is not a domain name", Outcome(HostNetworkPlanner.SetDnsClient(View(), IdOf("vEthernet (lab1)"), new DnsClientSettings { Suffix = "not a domain" })));
    }

    [Fact]
    public void AServiceThatSomeoneDisabled_IsNotStarted()
    {
        NetworkOverview With(HostServiceState state, bool disabled) => View(Lab1Host with { Services = [new HostService(HostService.WinNat, state, disabled)] });

        Assert.Equal("Update service:WinNat", Outcome(HostNetworkPlanner.StartService(With(HostServiceState.Stopped, false), HostService.WinNat)));
        Assert.Contains("is disabled", Outcome(HostNetworkPlanner.StartService(With(HostServiceState.Stopped, true), HostService.WinNat)));
        Assert.Contains("not installed", Outcome(HostNetworkPlanner.StartService(With(HostServiceState.NotInstalled, false), HostService.WinNat)));
    }

    /// <summary>On a real host, WSL reached nothing after Windows NAT had stopped and started again.</summary>
    [Fact]
    public void StartingWindowsNat_SaysWhichNetworksOfWindowsMayStayWithoutAConnection()
    {
        IReadOnlyList<string> Warnings(HostNetwork host) => HostNetworkPlanner.StartService(View(host with { Services = [new HostService(HostService.WinNat, HostServiceState.Stopped, false)] }), HostService.WinNat).Warnings;

        Assert.StartsWith("When it stopped, the Default Switch of Windows lost the connection to other networks.", Assert.Single(Warnings(Lab1Host)));
        Assert.Empty(Warnings(Lab1Host with { SystemNetworks = [] }));
    }

    [Fact]
    public void TheVlanOfAMachine_NeedsTheMachinesAreaToo()
    {
        var machine = Deployed(Lab1).DistinctMachines.Single(m => m.Name == "DC1");
        var part = HostNetworkPlanner.SetMachineVlan(View(), machine, machine.Host!.NetworkAdapters[0], 20);

        Assert.Equal("Update vlan:DC1/nic", Outcome(part));
        Assert.Equal([CapabilityArea.Network, CapabilityArea.Machines], HostNetworkPlan.Create("VLAN", part).Areas);
        Assert.Equal([CapabilityArea.Network], HostNetworkPlan.Create("Nothing", NetworkPlanPart.Empty).Areas);
    }

    // ---- DHCP ----

    private static readonly DhcpScope Scope = new()
    {
        Network = P("192.168.100.0/24"), First = A("192.168.100.100"), Last = A("192.168.100.199"), Router = A("192.168.100.1"), DnsServers = [A("192.168.100.10")], DnsSuffix = "contoso.com",
    };

    private static HostNetwork Server(HostServiceState state = HostServiceState.NotInstalled, params string[] adapters) => Lab1Host with
    {
        Platform = new HostPlatform { IsServer = true }, Services = [new HostService(HostService.DhcpServer, state)], DhcpAdapters = adapters,
    };

    [Fact]
    public void AClientEditionOfWindows_SaysWhyItCannotGiveOutAddresses() =>
        Assert.Contains("only on Windows Server", Outcome(HostNetworkPlanner.SetDhcpScope(View(), SwitchId("lab1"), Scope)));

    [Fact]
    public void ANewDhcpServer_AnswersOnTheLabOnly_AndOneThatIsThereKeepsItsAdapters()
    {
        var part = HostNetworkPlanner.SetDhcpScope(View(Server()), SwitchId("lab1"), Scope);
        Assert.Equal("Create dhcp, Create dhcp:192.168.100.0/24", Outcome(part));
        Assert.Equal(["vEthernet (lab1)"], ((DhcpServerChange)part.Changes["dhcp"]).After);

        part = HostNetworkPlanner.SetDhcpScope(View(Server(HostServiceState.Running, "Ethernet")), SwitchId("lab1"), Scope);
        Assert.Equal(["Ethernet", "vEthernet (lab1)"], ((DhcpServerChange)part.Changes["dhcp"]).After);

        part = HostNetworkPlanner.SetDhcpScope(View(Server(HostServiceState.Running, "vEthernet (lab1)")), SwitchId("lab1"), Scope);
        Assert.Equal("Create dhcp:192.168.100.0/24", Outcome(part));
    }

    [Theory]
    [InlineData("192.168.100.1", "192.168.100.199", "192.168.100.1 is the address of this host")]
    [InlineData("192.168.100.5", "192.168.100.199", "DC1, SRV1 have fixed addresses in this range")]
    [InlineData("192.168.100.200", "192.168.100.100", "in this order")]
    [InlineData("192.168.100.100", "192.168.100.255", "belong to no computer")]
    [InlineData("192.168.101.100", "192.168.101.199", "have to be in 192.168.100.0/24")]
    public void AddressesThatOthersHave_AreNotGivenOut(string first, string last, string reason) =>
        Assert.Contains(reason, Outcome(HostNetworkPlanner.SetDhcpScope(View(Server()), SwitchId("lab1"), Scope with { First = A(first), Last = A(last) })));

    [Fact]
    public void AMachineInAzure_WithAnAddressOfTheLab_StandsInNobodysWay()
    {
        var labs = Deployed(Lab1, AzureLab("lab1", "192.168.100.0/24", ("AZDC1", "192.168.100.150")));

        Assert.Equal("Create dhcp, Create dhcp:192.168.100.0/24", Outcome(HostNetworkPlanner.SetDhcpScope(View(Server(), labs), SwitchId("lab1"), Scope)));

        var moved = HostNetworkPlanner.SetAddresses(View(labs: labs), IdOf("vEthernet (lab1)"), new Ipv4Settings { Addresses = [Ipv4HostAddress.Parse("192.168.100.2/24")] });
        Assert.Contains("DC1, SRV1 use it as the way to other networks.", moved.Warnings);
    }

    [Fact]
    public void ADhcpScope_IsOnlyWhereThisHostHasAnAddress_AndInADomainSomeoneHasToAuthorizeIt()
    {
        Assert.Contains("has no address in 192.168.77.0/24", Outcome(HostNetworkPlanner.SetDhcpScope(View(Server()), SwitchId("lab1"),
            Scope with { Network = P("192.168.77.0/24"), First = A("192.168.77.10"), Last = A("192.168.77.20"), Router = null })));

        var inDomain = Server() with { Platform = new HostPlatform { IsServer = true, DomainName = "fabrikam.com" } };
        Assert.Contains("authorized", Assert.Single(HostNetworkPlanner.SetDhcpScope(View(inDomain), SwitchId("lab1"), Scope).Warnings));
    }

    [Fact]
    public void AScopeThatIsSetUpButStillOff_IsAnInterruptedChange()
    {
        var change = new DhcpScopeChange { After = Scope };
        HostNetwork With(params DhcpScope[] scopes) => Server(HostServiceState.Running) with { DhcpScopes = scopes };

        Assert.Equal(StepCheckState.NotApplied, change.Check(With()).State);
        Assert.Equal(StepCheckState.NotApplied, change.Check(With(Scope with { IsActive = false, Router = null })).State);
        Assert.Equal(StepCheckState.Applied, change.Check(With(Scope with { DnsServers = [A("192.168.100.10")] })).State);
        Assert.Throws<PlanOutOfDateException>(() => change.Check(With(Scope with { Last = A("192.168.100.150") })));
    }

    // ---- labs ----

    [Fact]
    public void WhatALabNeedsFromTheHost_ComesFromItsDefinition_UnlessOthersCanChangeThatFile()
    {
        var now = Host.WithSwitch("lab1", null);
        NetworkPlanPart Prepare(Lab lab, HostNetwork network)
        {
            var view = new NetworkOverview(network, Deployed(lab));
            return HostNetworkPlanner.PrepareLab(view, Assert.Single(view.LabNetworks));
        }

        Assert.Equal("Update address:vEthernet (lab1), Create nat", Outcome(Prepare(Lab1, now)));
        Assert.Equal("NoChange address:vEthernet (lab1), Create nat", Outcome(Prepare(Lab1, Host.WithSwitch("lab1", "192.168.100.77/24"))));

        Assert.Contains("somebody besides administrators can change it. Lab.xml", Outcome(Prepare(Untrusted(Lab1), now)));
    }

    [Fact]
    public void ALabThatOthersCanChange_HasNoSayInTheAddressOfThisHost_AndTheReviewNamesIt()
    {
        var guest = Untrusted(Lab("lab1", "192.168.100.0/24", ("ROGUE", "192.168.100.1")), "guest");
        var view = View(Host.WithSwitch("lab1", null), Deployed(Lab1, guest));

        var part = HostNetworkPlanner.PrepareLab(view, view.LabNetworks.Single(n => n.Lab.Name == "lab1"));

        Assert.Equal("192.168.100.1/24", ((Ipv4Change)part.Changes["address:vEthernet (lab1)"]).After.ToString());
        Assert.Contains("Lab 'guest' gives 192.168.100.1 to ROGUE. This does not count, because somebody besides administrators can change that lab.", part.Warnings);
    }
}
