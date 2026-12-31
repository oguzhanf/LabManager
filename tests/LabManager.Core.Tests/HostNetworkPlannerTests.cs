using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Core.Tests;

public class HostNetworkPlannerTests
{
    private static readonly HostNetwork Lab1 = Host.WithDefaultSwitch().WithSwitch("lab1", "192.168.100.1/24");

    private static T Change<T>(NetworkPlanPart part) where T : NetworkChange
    {
        Assert.Empty(part.Blockers);
        var step = Assert.Single(part.Steps);
        return Assert.IsType<T>(part.Changes[step.Id]);
    }

    private static string Blocker(NetworkPlanPart part) => Assert.Single(part.Blockers);

    // ---- one NAT network for all labs ----

    [Fact]
    public void TheFirstLabWithNat_GetsANetworkThatIsNotNamedAfterTheLab()
    {
        var change = Change<NatChange>(HostNetworkPlanner.ShareNat(Lab1, P("192.168.100.0/24")));

        Assert.Empty(change.Before);
        Assert.Equal(NatChange.SharedName, change.After!.Name);
        Assert.Equal(P("192.168.100.0/24"), change.After.Range);
    }

    [Fact]
    public void ASecondLab_WidensTheNatNetwork_AndKeepsThePortMappings()
    {
        var now = Lab1.WithSwitch("lab2", "192.168.102.1/24").WithNat("lab1", "192.168.100.0/24", Port(8080, "192.168.100.40", 80));

        var part = HostNetworkPlanner.ShareNat(now, P("192.168.102.0/24"));
        var change = Change<NatChange>(part);

        Assert.Equal("lab1", Assert.Single(change.Before).Name);
        Assert.Equal(P("192.168.100.0/22"), change.After!.Range);
        Assert.Equal(Port(8080, "192.168.100.40", 80) with { NatName = NatChange.SharedName }, Assert.Single(change.After.Mappings));

        // A replacement, not a loss, but the review says what it does to running connections.
        Assert.False(part.Steps[0].IsDestructive);
        Assert.Contains("lose their open connections", Assert.Single(part.Warnings));
    }

    [Fact]
    public void ALabInsideTheExistingRange_NeedsNoChange()
    {
        var part = HostNetworkPlanner.ShareNat(Lab1.WithNat("shared", "192.168.96.0/20"), P("192.168.100.0/24"));

        Assert.Equal(ChangeAction.NoChange, Assert.Single(part.Steps).Action);
        Assert.Empty(part.Changes);
    }

    [Fact]
    public void SeveralNatNetworks_WhichWindowsDoesNotSupport_BecomeOne()
    {
        var now = Lab1.WithNat("lab1", "192.168.100.0/24").WithNat("lab2", "192.168.101.0/24");

        var change = Change<NatChange>(HostNetworkPlanner.ShareNat(now, P("192.168.101.0/24")));

        Assert.Equal(["lab1", "lab2"], change.Before.Select(b => b.Name));
        Assert.Equal(P("192.168.100.0/23"), change.After!.Range);
    }

    [Fact]
    public void ANatNetworkOfContainers_IsNeverReplaced()
    {
        var container = new SystemNetwork { Id = IdOf("docker"), Name = "nat", Type = "NAT", Ranges = [P("172.20.0.0/16")] };
        var now = Lab1.WithNat("H" + container.Id, "172.20.0.0/16") with { SystemNetworks = [.. Lab1.SystemNetworks, container] };

        var blocker = Blocker(HostNetworkPlanner.ShareNat(now, P("192.168.100.0/24")));

        Assert.Contains("container network 'nat'", blocker);
        Assert.Contains("one NAT network", blocker);
        Assert.Contains("container network 'nat'", Blocker(HostNetworkPlanner.DeleteNat(now, "H" + container.Id)));
    }

    [Fact]
    public void ANatNetworkThatSomeoneSharesWithContainers_IsNotReplacedEither()
    {
        var container = new SystemNetwork { Id = IdOf("docker"), Name = "nat", Type = "NAT", Ranges = [P("10.0.76.0/24")] };
        var now = Lab1.WithNat("SharedNAT", "10.0.0.0/17") with { SystemNetworks = [container] };

        Assert.Contains("container network", Blocker(HostNetworkPlanner.ShareNat(now, P("10.0.200.0/24"))));
    }

    [Fact]
    public void NetworksThatAreTooFarApart_AreRefused_InsteadOfTranslatingHalfTheInternet() =>
        Assert.Contains("no private range holds both",
            Blocker(HostNetworkPlanner.ShareNat(Lab1.WithNat("lab1", "192.168.100.0/24"), P("10.5.0.0/24"))));

    [Fact]
    public void ARangeThatWouldHoldTheHostsOwnNetwork_IsRefused()
    {
        // 192.168.1.0/24 is where the host lives, and 192.168.0.0/22 would swallow it.
        var part = HostNetworkPlanner.ShareNat(Host.WithNat("lab0", "192.168.0.0/24"), P("192.168.2.0/24"));

        Assert.Contains("'Ethernet' (192.168.1.0/24)", Blocker(part));
    }

    [Fact]
    public void ARangeThatWouldHoldTheDefaultSwitch_IsRefused() =>
        Assert.Contains("the Default Switch of Windows",
            Blocker(HostNetworkPlanner.ShareNat(Lab1.WithNat("lab1", "172.28.0.0/24"), P("172.28.200.0/24"))));

    [Fact]
    public void WhatCouldNotBeRead_BlocksThePlan_InsteadOfCountingAsAbsent()
    {
        var now = Lab1 with { Problems = [new HostNetworkProblem(HostNetworkParts.Nat, "The NAT networks could not be read: refused.")] };

        Assert.Contains("refused", Blocker(HostNetworkPlanner.ShareNat(now, P("192.168.100.0/24"))));
    }

    [Fact]
    public void WhenTheOwnersAreUnknown_AnExistingNatNetworkIsLeftAlone()
    {
        var now = Lab1.WithNat("lab1", "192.168.100.0/24") with
        {
            Problems = [new HostNetworkProblem(HostNetworkParts.SystemNetworks, "Access is denied.")],
        };

        Assert.Contains("Access is denied", Blocker(HostNetworkPlanner.DeleteNat(now, "lab1")));
    }

    [Fact]
    public void ASmallerNatRange_DropsThePortMappingsOutsideIt_AndSaysSo()
    {
        var now = Lab1.WithNat("wide", "192.168.0.0/16", Port(8080, "192.168.100.40", 80), Port(8081, "192.168.200.40", 80));

        var part = HostNetworkPlanner.SetNatRange(now, P("192.168.100.0/24"));

        Assert.Equal(8080, Assert.Single(Change<NatChange>(part).After!.Mappings).ExternalPort);
        Assert.Contains(part.Warnings, w => w.Contains("are lost: TCP 8081"));
        Assert.Equal(ChangeAction.NoChange, Assert.Single(HostNetworkPlanner.SetNatRange(now, P("192.168.0.0/16")).Steps).Action);
    }

    [Fact]
    public void AnotherNatRange_NamesTheSwitchesThatGetAWayOut_AndThoseThatLoseIt()
    {
        var now = Lab1.WithSwitch("isolated", "192.168.101.1/24").WithSwitch("lab2", "192.168.102.1/24").WithNat("lab1", "192.168.100.0/24");

        // Lab2 asked for it. The switch between the two labs did not.
        var wider = HostNetworkPlanner.ShareNat(now, P("192.168.102.0/24")).Warnings;
        Assert.Contains(wider, w => w.StartsWith("Machines on 'isolated' (192.168.101.0/24) can reach other networks too"));
        Assert.DoesNotContain(wider, w => w.Contains("lose their connection"));

        Assert.Contains(HostNetworkPlanner.SetNatRange(now, P("192.168.102.0/24")).Warnings,
            w => w.StartsWith("Machines on 'lab1' (192.168.100.0/24) lose their connection to other networks"));
    }

    [Fact]
    public void DeletingNat_IsDestructive_AndNamesTheSwitchesBehindIt()
    {
        var part = HostNetworkPlanner.DeleteNat(Lab1.WithNat("lab1", "192.168.100.0/24"), "lab1");

        Assert.True(Assert.Single(part.Steps).IsDestructive);
        Assert.Contains("'lab1' lose their connection", Assert.Single(part.Warnings));
        Assert.Equal("lab1", HostNetworkPlan.Create("Delete NAT", part).ConfirmationName);
    }

    [Fact]
    public void OldPortMappingsUnderTheSameName_GoWhenTheNatNetworkIsMadeAgain_AndTheReviewSaysSo()
    {
        var old = Port(8080, "192.168.100.40", 80) with { NatName = NatChange.SharedName };
        var other = old with { NatName = "other", ExternalPort = 8081 };
        var now = Lab1 with { LeftoverMappings = [old, other] };

        var part = HostNetworkPlanner.ShareNat(now, P("192.168.100.0/24"));
        Assert.EndsWith("are removed: TCP 8080.", Assert.Single(part.Warnings));

        var made = now.WithNat(NatChange.SharedName, "192.168.100.0/24");
        Assert.Equal(StepCheckState.NotApplied, Change<NatChange>(part).Check(made).State);
        Assert.Equal(StepCheckState.Applied, Change<NatChange>(part).Check(made with { LeftoverMappings = [other] }).State);

        // An old one does not take the port.
        var again = HostNetworkPlanner.SetPortMapping(made, Port(8080, "192.168.100.41", 80));
        Assert.Empty(again.Blockers);
        Assert.EndsWith("are removed: TCP 8080.", again.Warnings[^1]);
    }

    // ---- port mappings ----

    [Fact]
    public void APortMapping_FindsItsNatNetworkByTheAddress()
    {
        var now = Lab1.WithNat("lab1", "192.168.100.0/24");

        Assert.Equal("lab1", Change<PortMappingChange>(HostNetworkPlanner.SetPortMapping(now, Port(8080, "192.168.100.40", 80))).After!.NatName);
        Assert.Contains("No NAT network covers 192.168.110.40", Blocker(HostNetworkPlanner.SetPortMapping(now, Port(8080, "192.168.110.40", 80))));
    }

    [Fact]
    public void APortThatTheHostUsesItself_IsRefused_BecauseTheMappingWouldTakeItAway()
    {
        var now = Lab1.WithNat("lab1", "192.168.100.0/24") with { PortsInUse = [new HostPortInUse(PortProtocol.Tcp, default, 3389)] };

        Assert.Contains("TCP 3389", Blocker(HostNetworkPlanner.SetPortMapping(now, Port(3389, "192.168.100.40", 3389))));

        // UDP is another port.
        Assert.Empty(HostNetworkPlanner.SetPortMapping(now, Port(3389, "192.168.100.40", 3389) with { Protocol = PortProtocol.Udp }).Blockers);
    }

    [Fact]
    public void APortCanGoToOneMachineOnly_UnlessItsMappingIsBeingChanged()
    {
        var existing = Port(8080, "192.168.100.40", 80) with { NatName = "lab1" };
        var now = Lab1.WithNat("lab1", "192.168.100.0/24", existing);
        var wanted = Port(8080, "192.168.100.41", 80);

        Assert.Contains("already goes to 192.168.100.40", Blocker(HostNetworkPlanner.SetPortMapping(now, wanted)));

        var change = Change<PortMappingChange>(HostNetworkPlanner.SetPortMapping(now, wanted, replaces: existing));
        Assert.Equal([new PropertyChange("Goes to", "192.168.100.40:80", "192.168.100.41:80")], change.ToStep().Changes);
    }

    // ---- routes ----

    [Fact]
    public void ARoute_GoesThroughTheAdapterInTheRoutersNetwork()
    {
        var change = Change<RouteChange>(HostNetworkPlanner.SetRoute(Lab1, P("10.1.0.0/16"), A("192.168.100.4")));

        Assert.Equal("vEthernet (lab1)", change.After!.Interface.Name);
        Assert.Contains("no address in the network of 192.168.110.4",
            Blocker(HostNetworkPlanner.SetRoute(Lab1, P("10.1.0.0/16"), A("192.168.110.4"))));
    }

    [Fact]
    public void ARouteToANetworkTheHostIsIn_OrThatAVpnServes_IsRefused()
    {
        Assert.Contains("This host is in 192.168.1.0/24 itself", Blocker(HostNetworkPlanner.SetRoute(Lab1, P("192.168.1.0/24"), A("192.168.100.4"))));

        var vpn = Lab1 with
        {
            Interfaces = [.. Lab1.Interfaces, Adapter("Contoso VPN", "10.99.0.5/32", HostInterfaceKind.Other, index: 40)],
            Routes = [.. Lab1.Routes, new HostRoute { Destination = P("10.1.0.0/16"), NextHop = A("10.99.0.1"), InterfaceId = IdOf("Contoso VPN") }],
        };
        Assert.Contains("'Contoso VPN'", Blocker(HostNetworkPlanner.SetRoute(vpn, P("10.1.0.0/16"), A("192.168.100.4"))));

        // Most VPN connections name no router. That does not mean that this host is in the network itself.
        var direct = vpn with { Routes = vpn.Routes.Select(r => r.Destination == P("10.1.0.0/16") ? r with { NextHop = null } : r).ToList() };
        Assert.Contains("a VPN connection already sends 10.1.0.0/16 through 'Contoso VPN'", Blocker(HostNetworkPlanner.SetRoute(direct, P("10.1.0.0/16"), A("192.168.100.4"))));
        Assert.Contains("through 'Contoso VPN' already", Blocker(HostNetworkPlanner.SetHostAddress(direct, "lab1", Ipv4HostAddress.Parse("10.1.0.1/16"))));

        // Also when the VPN program saved it. Its adapter is left alone too.
        var saved = vpn with { Routes = vpn.Routes.Select(r => r.Destination == P("10.1.0.0/16") ? r with { IsSaved = true } : r).ToList() };
        Assert.Contains("'Contoso VPN'", Blocker(HostNetworkPlanner.SetRoute(saved, P("10.1.0.0/16"), A("192.168.100.4"))));
        Assert.Contains("does not change these", Blocker(HostNetworkPlanner.DeleteRoute(saved, P("10.1.0.0/16"), A("10.99.0.1"))));
        Assert.Contains("does not change these", Blocker(HostNetworkPlanner.SetAddresses(new NetworkOverview(saved, new LabManager.Core.Inventory.HostOverview()), IdOf("Contoso VPN"), new Ipv4Settings { UseDhcp = true })));
    }

    [Fact]
    public void ASavedRouteToTheSameNetwork_IsChanged_AndTheReviewSaysSo()
    {
        var now = Lab1 with
        {
            Routes = [.. Lab1.Routes, new HostRoute { Destination = P("10.1.0.0/16"), NextHop = A("192.168.100.9"), InterfaceId = IdOf("vEthernet (lab1)"), Metric = 256, IsSaved = true }],
        };

        var part = HostNetworkPlanner.SetRoute(now, P("10.1.0.0/16"), A("192.168.100.4"));

        Assert.Equal([new PropertyChange("Router", "192.168.100.9", "192.168.100.4")], Change<RouteChange>(part).ToStep().Changes);
        Assert.Contains("It is replaced", Assert.Single(part.Warnings));
        Assert.Equal(ChangeAction.NoChange, HostNetworkPlanner.SetRoute(now, P("10.1.0.0/16"), A("192.168.100.9")).Steps[0].Action);
    }

    [Fact]
    public void OnlySavedRoutesAreDeleted_BecauseOthersComeBack()
    {
        Assert.Contains("would come back", Blocker(HostNetworkPlanner.DeleteRoute(Lab1, P("0.0.0.0/0"), A("192.168.1.1"))));
        Assert.Contains("no such route", Blocker(HostNetworkPlanner.DeleteRoute(Lab1, P("10.1.0.0/16"), A("192.168.100.4"))));
    }

    // ---- the connections of the host ----

    private const string Promise = "the change is undone.";

    /// <summary>A host in a company network. Someone uses it from a PC there, and a colleague uses a share on it.</summary>
    private static readonly HostNetwork Office = (Lab1 with
        {
            Platform = new HostPlatform { IsRemoteSession = true },
            Interfaces = Lab1.Interfaces.Select(i => i.Name == "Ethernet" ? i with { DnsServers = [A("10.6.0.4")] } : i).ToList(),
        })
        .WithPeer("10.7.0.21", remoteDesktop: true).WithPeer("10.8.0.5", port: 445).WithPeer("10.9.0.9");

    private static NetworkPlanPart RouteToALab(HostNetwork now, string destination) =>
        HostNetworkPlanner.SetRoute(now, P(destination), A("192.168.100.4"));

    [Theory]
    [InlineData("10.6.0.0/16", "covers 10.6.0.4, which this host asks for names", CutOffNotice.WillBeUndone)]
    [InlineData("10.7.0.0/16", "covers 10.7.0.21, from where this host is used through Remote Desktop", CutOffNotice.WillBeUndone)]
    [InlineData("10.8.0.0/16", "covers 10.8.0.5, which this host is connected with now", CutOffNotice.WillBeUndone)]
    [InlineData("10.9.0.0/16", "covers 10.9.0.9, from where this host is used now", CutOffNotice.WillNotBeUndone)]
    public void ARouteToALab_NamesWhatElseItTakesAway_AndWhetherALossIsUndone(string destination, string expected, CutOffNotice notice)
    {
        var part = RouteToALab(Office, destination);

        Assert.Contains(expected, part.Warnings[0]);
        Assert.Equal(notice, Change<RouteChange>(part).Notice);
        Assert.Equal(notice == CutOffNotice.WillBeUndone, part.Warnings.Any(w => w.Contains(Promise)));
        Assert.All(RouteToALab(Office, "10.0.0.0/8").Warnings.Take(4), w => Assert.StartsWith("The route to 10.0.0.0/8 covers 10.", w));
    }

    [Fact]
    public void AnUndo_IsNotPromised_WhenALossWouldNotBeNoticed()
    {
        void Check(ConnectionTest? connection, string reason)
        {
            // Someone sits at this host. A remote session of their own would show the loss.
            var part = RouteToALab(Office with { Connection = connection, Platform = new HostPlatform() }, "10.7.0.0/16");

            Assert.Equal(CutOffNotice.WillNotBeUndone, Change<RouteChange>(part).Notice);
            Assert.Contains(reason, part.Warnings[^1]);
            Assert.DoesNotContain(part.Warnings, w => w.Contains(Promise));
        }

        Check(null, "was not tested");
        Check(new ConnectionTest(Gateway: false, Dns: false), "Neither the router nor a DNS server");
    }

    [Fact]
    public void WhenTheAddressOfARemoteUserIsUnknown_TheReviewSaysSo()
    {
        // For example a Cloud PC, where this host only knows the service in between.
        var now = Office with { KnowsRemoteUser = false };
        var part = RouteToALab(now, "10.1.0.0/16");

        Assert.Contains("the address you connect from could not be determined", part.Warnings[0]);

        // Their session shows the loss, also when nothing else does. That takes the whole time.
        Assert.Contains("the change is undone. That includes your own session, so stay connected", part.Warnings[1]);
        Assert.Equal(CutOffNotice.WillBeUndone, Change<RouteChange>(RouteToALab(now with { Connection = null }, "10.1.0.0/16")).Notice);
        Assert.True(part.Steps[0].ExpectedDuration > NetworkChange.ConnectionReturnTime);

        // Someone in front of the host, or a user whose address is known and not covered.
        Assert.Empty(RouteToALab(now with { Platform = new HostPlatform() }, "10.1.0.0/16").Warnings);
        Assert.Empty(RouteToALab(Office, "10.1.0.0/16").Warnings);

        // Nobody can use this host from an address that leads to a lab now.
        var withRoute = now with
        {
            Routes = [.. now.Routes, new HostRoute { Destination = P("10.1.0.0/16"), NextHop = A("192.168.100.4"), InterfaceId = IdOf("vEthernet (lab1)"), IsSaved = true }],
        };
        Assert.Empty(HostNetworkPlanner.DeleteRoute(withRoute, P("10.1.0.0/16"), A("192.168.100.4")).Warnings);
    }

    [Fact]
    public void ConnectionsThatKeepTheirWay_AreNotMentioned()
    {
        // One is in the lab, the other in the network of the host itself. Both have a smaller route of their own.
        var now = Lab1.WithPeer("192.168.100.40", port: 3389).WithPeer("192.168.1.20", port: 445);

        var part = RouteToALab(now, "192.168.0.0/16");

        Assert.Equal(CutOffNotice.None, Change<RouteChange>(part).Notice);
        Assert.Empty(part.Warnings);
    }

    [Fact]
    public void SomeoneWhoUsesThisHostFromALab_IsMentionedToo()
    {
        var part = RouteToALab(Lab1.WithPeer("192.168.100.40", remoteDesktop: true), "192.168.100.40/32");

        Assert.Contains("covers 192.168.100.40, from where this host is used through Remote Desktop", part.Warnings[0]);
        Assert.Equal(CutOffNotice.WillBeUndone, Change<RouteChange>(part).Notice);
    }

    [Fact]
    public void DeletingTheRouteThatLeadsToTheUser_IsARiskToo()
    {
        var now = Office with
        {
            Routes = [.. Office.Routes, new HostRoute { Destination = P("10.7.0.0/16"), NextHop = A("192.168.1.254"), InterfaceId = IdOf("Ethernet"), IsSaved = true }],
        };

        var part = HostNetworkPlanner.DeleteRoute(now, P("10.7.0.0/16"), A("192.168.1.254"));

        Assert.Contains("10.7.0.21", part.Warnings[0]);
        Assert.Equal(CutOffNotice.WillBeUndone, Change<RouteChange>(part).Notice);
    }

    [Fact]
    public void ANewDefaultRoute_PutsTheWholeConnectionAtRisk()
    {
        var part = RouteToALab(Office, "0.0.0.0/0");

        Assert.Equal("This host can lose its own network connection.", part.Warnings[0]);
        Assert.Contains("You use this host through a remote session, which can end.", part.Warnings);
        Assert.Contains(Promise, part.Warnings[^1]);
    }

    // ---- the address of the host in a lab ----

    private static NetworkPlanPart HostAddress(HostNetwork now, string switchName, string address) =>
        HostNetworkPlanner.SetHostAddress(now, switchName, Ipv4HostAddress.Parse(address));

    [Fact]
    public void TheHostGetsAnAddressOnALabSwitch_NextToTheOnesItHasThere()
    {
        var change = Change<Ipv4Change>(HostAddress(Lab1, "lab1", "192.168.110.1/24"));

        Assert.Equal(["192.168.100.1/24", "192.168.110.1/24"], change.After.Addresses.Select(a => a.ToString()));
        Assert.Equal("Give 'vEthernet (lab1)' the address 192.168.110.1/24", change.ToStep().Title);

        // Windows made up an address, because the switch has no DHCP server. It does not stay.
        var lab2 = Lab1.WithSwitch("lab2", null) with { };
        lab2 = lab2 with
        {
            Interfaces = lab2.Interfaces.Select(i => i.PortName != "lab2" ? i : i with
            {
                UsesDhcp = true, Addresses = [new InterfaceAddress(Ipv4HostAddress.Parse("169.254.10.20/16"), AddressOrigin.LinkLocal)],
            }).ToList(),
        };
        change = Change<Ipv4Change>(HostAddress(lab2, "lab2", "192.168.110.1/24"));

        Assert.True(change.Before!.UseDhcp);
        Assert.Equal(new Ipv4Settings { Addresses = [Ipv4HostAddress.Parse("192.168.110.1/24")] }, change.After);
    }

    [Fact]
    public void AnAddressTheHostHasAlready_StaysAsItIs_AndWithAnotherLengthItIsReplaced()
    {
        Assert.Equal(ChangeAction.NoChange, Assert.Single(HostAddress(Lab1, "lab1", "192.168.100.1/24").Steps).Action);
        Assert.Equal("192.168.100.1/25", Assert.Single(Change<Ipv4Change>(HostAddress(Lab1, "lab1", "192.168.100.1/25")).After.Addresses).ToString());
    }

    [Theory]
    [InlineData("lab9", "192.168.110.1/24", "no switch 'lab9'")]
    [InlineData("Default Switch", "192.168.110.1/24", "Default Switch")]
    [InlineData("isolated", "192.168.110.1/24", "private switch")]
    [InlineData("office", "192.168.110.1/24", "external switch")]
    [InlineData("lab1", "192.168.110.0/24", "first or last address")]
    [InlineData("lab1", "192.168.110.255/24", "first or last address")]
    [InlineData("lab1", "192.168.1.200/24", "overlaps 192.168.1.0/24, where this host is through 'Ethernet'")]
    [InlineData("lab1", "172.28.81.1/24", "overlaps 172.28.80.0/20")]
    [InlineData("lab1", "10.50.0.1/16", "through the router 192.168.1.254 already")]
    public void AnAddressThatCannotWork_IsRefusedWithTheReason(string switchName, string address, string reason)
    {
        var now = Lab1 with
        {
            Switches =
            [
                .. Lab1.Switches,
                new HostSwitch { Id = IdOf("isolated"), Name = "isolated", Type = SwitchType.Private },
                new HostSwitch { Id = IdOf("office"), Name = "office", Type = SwitchType.External },
            ],
            Routes = [.. Lab1.Routes, new HostRoute { Destination = P("10.50.0.0/16"), NextHop = A("192.168.1.254"), InterfaceId = IdOf("Ethernet"), IsSaved = true }],
        };

        Assert.Contains(reason, Blocker(HostAddress(now, switchName, address)));
    }

    [Fact]
    public void AnAddressWhoseNetworkHoldsTheUser_IsARisk()
    {
        var part = HostAddress(Office.WithPeer("192.168.110.7", remoteDesktop: true), "lab1", "192.168.110.1/24");

        Assert.StartsWith("The network 192.168.110.0/24 covers 192.168.110.7, from where", part.Warnings[0]);
        Assert.Equal(CutOffNotice.WillBeUndone, Change<Ipv4Change>(part).Notice);
    }

    // ---- name resolution ----

    private static NameRule Rule(string domain, string server, string comment = NameRule.OwnComment) => new()
    {
        Id = "{" + IdOf(domain) + "}", Namespaces = NameRuleChange.NamespacesOf(domain), Servers = [server], Comment = comment, DisplayName = "VPN client",
    };

    [Fact]
    public void ARuleForALabDomain_CoversTheDomainAndEverythingInIt()
    {
        var change = Change<NameRuleChange>(HostNetworkPlanner.SetNameRule(Lab1, " Contoso.com. ", [A("192.168.100.10")]));

        Assert.Equal("contoso.com", change.Domain);
        Assert.Equal([".contoso.com", "contoso.com"], NameRuleChange.NamespacesOf(change.Domain));
    }

    [Theory]
    [InlineData("fabrikam.com")]
    [InlineData("corp.fabrikam.com")]
    public void TheDomainOfTheHostItself_IsRefused_BecauseTheHostWouldAskTheLabForItsDomainControllers(string hostDomain)
    {
        var now = Lab1 with { Platform = new HostPlatform { DomainName = hostDomain } };

        Assert.Contains("wrong domain controllers", Blocker(HostNetworkPlanner.SetNameRule(now, "fabrikam.com", [A("192.168.100.10")])));
        Assert.Empty(HostNetworkPlanner.SetNameRule(now, "lab.fabrikam.com", [A("192.168.100.10")]).Blockers);
    }

    [Fact]
    public void ARuleOfAnotherProgram_IsNeitherChangedNorDeleted()
    {
        var now = Lab1 with { NameRules = [Rule("contoso.com", "10.0.0.1", comment: "")] };

        Assert.Contains("'VPN client'", Blocker(HostNetworkPlanner.SetNameRule(now, "contoso.com", [A("192.168.100.10")])));
        Assert.Contains("nothing it may delete", Blocker(HostNetworkPlanner.DeleteNameRule(now, "contoso.com")));
    }

    [Fact]
    public void UnderGroupPolicy_ALocalRuleIsRefused_BecauseWindowsWouldIgnoreIt() =>
        Assert.Contains("Group Policy", Blocker(HostNetworkPlanner.SetNameRule(
            Lab1 with { NameRulesComeFromPolicy = true }, "contoso.com", [A("192.168.100.10")])));

    // ---- the live state against both sides of a change ----

    [Fact]
    public void ANatChange_KnowsWhetherItIsStillToBeMade()
    {
        var before = Lab1.WithNat("lab1", "192.168.100.0/24", Port(8080, "192.168.100.40", 80));
        var change = Change<NatChange>(HostNetworkPlanner.ShareNat(before, P("192.168.101.0/24")));
        var moved = Port(8080, "192.168.100.40", 80);

        Assert.Equal(StepCheckState.NotApplied, change.Check(before).State);

        // Interrupted after the old one was removed, and again before the port mappings were made.
        Assert.Equal(StepCheckState.NotApplied, change.Check(Lab1).State);
        Assert.Equal(StepCheckState.NotApplied, change.Check(Lab1.WithNat(NatChange.SharedName, "192.168.100.0/23")).State);

        Assert.Equal(StepCheckState.Applied, change.Check(Lab1.WithNat(NatChange.SharedName, "192.168.100.0/23", moved)).State);

        // Undone, it is as it was.
        Assert.Equal(StepCheckState.Applied, change.Reverse()!.Check(before).State);
    }

    [Fact]
    public void ANatChange_StopsWhenTheHostIsNoLongerAsReviewed()
    {
        var before = Lab1.WithNat("lab1", "192.168.100.0/24");
        var change = Change<NatChange>(HostNetworkPlanner.ShareNat(before, P("192.168.101.0/24")));

        // Another NAT network, another range, or a port mapping that nobody reviewed and that would be lost.
        Assert.Throws<PlanOutOfDateException>(() => change.Check(before.WithNat("other", "10.0.0.0/24")));
        Assert.Throws<PlanOutOfDateException>(() => change.Check(Lab1.WithNat("lab1", "192.168.0.0/16")));
        Assert.Throws<PlanOutOfDateException>(() => change.Check(Lab1.WithNat("lab1", "192.168.100.0/24", Port(443, "192.168.100.41", 443))));
    }

    [Fact]
    public void ARouteChange_IsMadeOnlyWhenTheRouteIsSaved()
    {
        var change = Change<RouteChange>(HostNetworkPlanner.SetRoute(Lab1, P("10.1.0.0/16"), A("192.168.100.4")));
        HostNetwork With(params HostRoute[] routes) => Lab1 with { Routes = [.. Lab1.Routes, .. routes] };
        var route = new HostRoute { Destination = P("10.1.0.0/16"), NextHop = A("192.168.100.4"), InterfaceId = IdOf("vEthernet (lab1)"), Metric = 256 };

        Assert.Equal(StepCheckState.NotApplied, change.Check(Lab1).State);
        Assert.Equal(StepCheckState.NotApplied, change.Check(With(route)).State);
        Assert.Equal(StepCheckState.Applied, change.Check(With(route with { IsSaved = true })).State);

        Assert.Throws<PlanOutOfDateException>(() => change.Check(With(route with { NextHop = A("192.168.100.9"), IsSaved = true })));
        Assert.Throws<PlanOutOfDateException>(() => change.Check(Host));
    }

    [Fact]
    public void AnAddressChange_IsFinishedAfterAnInterruption_AndStopsWhenSomeoneElseSetAnAddress()
    {
        var change = Change<Ipv4Change>(HostAddress(Lab1, "lab1", "192.168.110.1/24"));
        HostNetwork With(params string[] addresses) => Lab1 with
        {
            Interfaces = Lab1.Interfaces.Select(i => i.PortName != "lab1" ? i : i with
            {
                Addresses = addresses.Select(a => new InterfaceAddress(Ipv4HostAddress.Parse(a), AddressOrigin.Manual)).ToList(),
            }).ToList(),
        };

        Assert.Equal(StepCheckState.NotApplied, change.Check(Lab1).State);
        Assert.Equal(StepCheckState.NotApplied, change.Check(With("192.168.110.1/24")).State);
        Assert.Equal(StepCheckState.Applied, change.Check(With("192.168.110.1/24", "192.168.100.1/24")).State);
        Assert.Throws<PlanOutOfDateException>(() => change.Check(With("192.168.100.1/24", "192.168.120.1/24")));
    }

    [Fact]
    public void ANameRuleChange_StopsWhenSomeoneElseMadeARuleMeanwhile()
    {
        var change = Change<NameRuleChange>(HostNetworkPlanner.SetNameRule(Lab1, "contoso.com", [A("192.168.100.10")]));

        Assert.Equal(StepCheckState.NotApplied, change.Check(Lab1).State);
        Assert.Equal(StepCheckState.Applied, change.Check(Lab1 with { NameRules = [Rule("contoso.com", "192.168.100.10")] }).State);
        Assert.Throws<PlanOutOfDateException>(() => change.Check(Lab1 with { NameRules = [Rule("contoso.com", "10.0.0.1")] }));
        Assert.Throws<PlanOutOfDateException>(() => change.Check(Lab1 with { NameRules = [Rule("contoso.com", "192.168.100.10", comment: "")] }));
    }

    // ---- in the plan of another feature ----

    [Fact]
    public void ChangesOfAllKinds_SurviveTheTripThroughThePayloadOfAnotherPlan()
    {
        var part = HostNetworkPlanner.ShareNat(Lab1.WithNat("lab1", "192.168.100.0/24", Port(8080, "192.168.100.40", 80)), P("192.168.101.0/24"))
            .Then(HostNetworkPlanner.SetRoute(Lab1, P("10.1.0.0/16"), A("192.168.100.4")))
            .Then(HostNetworkPlanner.SetNameRule(Lab1, "contoso.com", [A("192.168.100.10")]))
            .Then(HostNetworkPlanner.SetPortMapping(Lab1.WithNat("lab1", "192.168.100.0/24"), Port(443, "192.168.100.41", 443)))
            .Then(HostAddress(Office.WithPeer("192.168.110.7", remoteDesktop: true), "lab1", "192.168.110.1/24"))
            .Then(HostNetworkPlanner.DeleteLeftoverMappings(Lab1 with { LeftoverMappings = [Port(8081, "192.168.100.42", 80)] }))
            .Then(NetworkPlanPart.For(new SwitchChange { After = new SwitchSettings { Name = "lab2", Type = SwitchType.Internal, HostHasAccess = true } }))
            .Then(NetworkPlanPart.For(new HostAdapterChange { SwitchName = "lab2", After = new HostAdapterSettings { Name = "lab2", VlanId = 20 } }))
            .Then(NetworkPlanPart.For(new DnsClientChange
            {
                Interface = InterfaceRef.ToNewSwitch("lab2"), Before = new DnsClientSettings(), After = new DnsClientSettings { Servers = [A("192.168.110.10")], Suffix = "contoso.com" },
            }))
            .Then(NetworkPlanPart.For(new EnableAdapterChange { Interface = InterfaceRef.ToNewSwitch("lab2") }))
            .Then(NetworkPlanPart.For(new StartServiceChange { Name = HostService.WinNat, Title = "Windows NAT" }))
            .Then(NetworkPlanPart.For(new MachineVlanChange { MachineId = "m1", MachineName = "SRV1", AdapterId = "a1", AdapterName = "lab2", After = 20 }))
            .Then(NetworkPlanPart.For(new DhcpServerChange { After = ["vEthernet (lab1)"] }))
            .Then(NetworkPlanPart.For(new DhcpScopeChange { After = new DhcpScope { Network = P("192.168.100.0/24"), First = A("192.168.100.100"), Last = A("192.168.100.199") } }));

        var payload = PlanJson.ToElement(new { link = "lab1", network = part.Changes });
        var read = PlanJson.FromElement<Dictionary<string, NetworkChange>>(payload.GetProperty("network"));

        Assert.Equal(["nat", "route:10.1.0.0/16", "name:contoso.com", "port:tcp:443"], part.Steps.Take(4).Select(s => s.Id));
        Assert.Equal(typeof(NetworkChange).Assembly.GetTypes().Count(t => t.IsSubclassOf(typeof(NetworkChange))), part.Changes.Values.DistinctBy(c => c.GetType()).Count());
        Assert.Equal(CutOffNotice.WillBeUndone, read["address:vEthernet (lab1)"].Notice);
        Assert.Equal(part.Steps.Select(s => s.Id), read.Keys);
        Assert.Equal(PlanJson.ToElement(part.Changes).GetRawText(), PlanJson.ToElement<IReadOnlyDictionary<string, NetworkChange>>(read).GetRawText());
        Assert.Equal(part.Steps.Select(s => s.Title), read.Values.Select(c => c.ToStep().Title));
    }
}
