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
    public void DeletingNat_IsDestructive_AndNamesTheSwitchesBehindIt()
    {
        var part = HostNetworkPlanner.DeleteNat(Lab1.WithNat("lab1", "192.168.100.0/24"), "lab1");

        Assert.True(Assert.Single(part.Steps).IsDestructive);
        Assert.Contains("'lab1' lose their connection", Assert.Single(part.Warnings));
        Assert.Equal("lab1", HostNetworkPlan.Create("Delete NAT", part).ConfirmationName);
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

    [Theory]
    [InlineData("0.0.0.0/0", true)]
    [InlineData("10.0.0.0/8", true)] // holds the DNS server
    [InlineData("10.1.0.0/16", false)]
    public void ARouteThatCanCutOffTheHost_SaysSoBeforehand(string destination, bool canCutOff)
    {
        var now = Lab1 with
        {
            Platform = new HostPlatform { IsRemoteSession = true },
            Interfaces = Lab1.Interfaces.Select(i => i.Name == "Ethernet" ? i with { DnsServers = [A("10.200.0.4")] } : i).ToList(),
        };

        var warnings = string.Join(" ", HostNetworkPlanner.SetRoute(now, P(destination), A("192.168.100.4")).Warnings);

        Assert.Equal(canCutOff, warnings.Contains("can lose its own network connection"));
        Assert.Equal(canCutOff, warnings.Contains("Remote Desktop"));
    }

    [Fact]
    public void OnlySavedRoutesAreDeleted_BecauseOthersComeBack()
    {
        Assert.Contains("would come back", Blocker(HostNetworkPlanner.DeleteRoute(Lab1, P("0.0.0.0/0"), A("192.168.1.1"))));
        Assert.Contains("no such route", Blocker(HostNetworkPlanner.DeleteRoute(Lab1, P("10.1.0.0/16"), A("192.168.100.4"))));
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
            .Then(HostNetworkPlanner.SetPortMapping(Lab1.WithNat("lab1", "192.168.100.0/24"), Port(443, "192.168.100.41", 443)));

        var payload = PlanJson.ToElement(new { link = "lab1", network = part.Changes });
        var read = PlanJson.FromElement<Dictionary<string, NetworkChange>>(payload.GetProperty("network"));

        Assert.Equal(["nat", "route:10.1.0.0/16", "name:contoso.com", "port:tcp:443"], part.Steps.Select(s => s.Id));
        Assert.Equal(part.Steps.Select(s => s.Id), read.Keys);
        Assert.Equal(PlanJson.ToElement(part.Changes).GetRawText(), PlanJson.ToElement<IReadOnlyDictionary<string, NetworkChange>>(read).GetRawText());
        Assert.Equal(part.Steps.Select(s => s.Title), read.Values.Select(c => c.ToStep().Title));
    }
}
