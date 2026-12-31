using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Core.Tests;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;
using static LabManager.Core.Tests.SampleNetwork;
using static LabManager.Hybrid.Tests.SampleLink;

namespace LabManager.Hybrid.Tests;

public class LinkPlannerTests
{
    private static ChangePlan Plan(LinkFacts facts, LinkRecord? known = null, LinkDefinition? wanted = null, LinkAspects aspects = LinkAspects.Link) =>
        LinkPlanner.Plan(Request(facts, known, wanted) with { Aspects = aspects });

    private static readonly string Dc1Routes = $"routes:{Dc.Id:N}";

    // ---- creating ----

    [Fact]
    public void ANewLink_SetsUpBothEnds_AndWhatIsSlowAndCostsMoneyComesAfterWhatCanFailEarly()
    {
        var plan = Plan(Unlinked);

        Assert.Equal(
        [
            "link", "machine:vpn-role", "machine:vpn-service",
            "azure:gateway-subnet", "azure:public-ip", "azure:gateway", "azure:local-gateway", "azure:connection",
            "machine:interface", "machine:keep-open", Dc1Routes, "link:done", "machine:connect",
        ], plan.Changing());
        Assert.Empty(plan.Blockers);
        Assert.Null(PlanGuard.FindDefect(plan));
        Assert.Equal([CapabilityArea.Hybrid, CapabilityArea.Azure, CapabilityArea.Guests], plan.Areas);
        Assert.Equal($"hybrid:{Hub.Network.ToLowerInvariant()}", plan.Scope);

        // Basic and a Standard public IP for 730 hours.
        Assert.Equal(29.93m, plan.Cost!.MonthlyTotal);
        Assert.False(plan.IsDestructive);

        // The job looks again before it creates anything.
        Assert.Equal(A("198.51.100.7"), plan.Payload().SeenAddress);
    }

    [Fact]
    public void WhatThePlanMakes_IsWrittenDownInItsFirstStep_AsUnfinishedUntilEverythingIsThere()
    {
        var plan = Plan(Unlinked);

        var record = Assert.IsType<SaveLink>(plan.Payload().Operations["link"]).Record;
        Assert.Equal(KnownLink.Owned.OrderBy(o => o.ToString()), record.Owned.OrderBy(o => o.ToString()));
        Assert.Equal([AzureRange], record.Link.Azure.Networks);
        Assert.True(record.IsUnfinished);
        Assert.True((record with { IsUnfinished = false }).HasSameContentAs(Assert.IsType<SaveLink>(plan.Payload().Operations["link:done"]).Record));

        // Nothing is missing any more, so the only thing left to do is to say so.
        Assert.Equal(["link:done"], Plan(Healthy, KnownLink with { IsUnfinished = true }).Changing());
        Assert.False(Plan(Healthy, KnownLink with { IsUnfinished = true }, aspects: LinkAspects.MachineRoutes).HasChanges);
    }

    [Fact]
    public void ARandomKey_IsNotAskedFor_AndAnEnteredOneIsAPlanSecret()
    {
        Assert.Empty(Plan(Unlinked).Secrets);

        var entered = LinkPlanner.Plan(Request(Unlinked) with { Key = KeySource.Entered });
        Assert.Equal(SharedKeys.SecretName, Assert.Single(entered.Secrets).Name);
    }

    [Fact]
    public void ATunnelThatNothingKeepsOpen_GetsAPing_AndIsNotInterruptedForThat()
    {
        LinkFacts With(params string[] addresses) =>
            Healthy.With((GatewayMachineFacts m) => m with { Pings = [.. addresses.Select(a => new TunnelPing(TunnelPing.TaskOf("azure-HUB"), A(a)))] });

        var plan = Plan(With(), KnownLink);
        Assert.Equal(["machine:keep-open"], plan.Changing());
        Assert.Equal(new KeepTunnelOpen(ScriptSandbox.Machine, "Azure-hub", A("10.0.0.4")), plan.Payload().Operations["machine:keep-open"]);

        // One that no longer leads to Azure does not help. Any other address there does.
        Assert.Equal(["machine:keep-open"], Plan(With("10.99.0.4"), KnownLink).Changing());
        Assert.Empty(Plan(With("10.0.1.9"), KnownLink).Changing());
    }

    [Fact]
    public void AGatewayThatIsThere_IsUsed_AndCostsNothingMore()
    {
        var facts = Healthy.With((GatewayMachineFacts m) => m with { Interfaces = [] }) with
        {
            Connection = Reading.Of<ConnectionFacts>(null), LocalGateway = Reading.Of<LocalGatewayFacts>(null),
        };

        var plan = Plan(facts);

        Assert.Equal(["link", "azure:local-gateway", "azure:connection", "machine:interface", "link:done", "machine:connect"], plan.Changing());
        Assert.Contains(plan.Steps, s => s is { Id: "azure:gateway", Action: ChangeAction.NoChange });
        Assert.Null(plan.Cost);

        // Someone else made the gateway, so the link does not own it.
        var record = Assert.IsType<SaveLink>(plan.Payload().Operations["link"]).Record;
        Assert.False(record.Owns(OwnedKind.AzureResource, Hub.Gateway));
    }

    [Fact]
    public void AMachineWithoutAWayOut_GetsTheHostsNat_BeforeAnythingIsCreatedInAzure()
    {
        var facts = Unlinked.WithHost(Host.WithSwitch("lab1", "192.168.100.1/24")).With((GatewayMachineFacts m) => m with { DefaultGateway = null });
        facts = facts with { PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.7")], Source = PublicAddressSource.Host }) };
        var wanted = Link with { HyperV = Link.HyperV with { PublicEndpoint = Link.HyperV.PublicEndpoint with { Source = PublicAddressSource.Host } } };

        var plan = Plan(facts, wanted: wanted);

        Assert.Empty(plan.Blockers);
        Assert.Equal(["link", "nat", "machine:way-out", "machine:vpn-role"], plan.Changing().Take(4));
        Assert.Equal([CapabilityArea.Hybrid, CapabilityArea.Azure, CapabilityArea.Network, CapabilityArea.Guests], plan.Areas);
        Assert.Equal(new OpenWayOut(ScriptSandbox.Machine, A("192.168.100.1"), null, A("198.51.100.7")), plan.Payload().Operations["machine:way-out"]);
        Assert.IsType<NatChange>(plan.Payload().Network["nat"]);
        Assert.Null(plan.Payload().SeenAddress);

        // The removal of the link has to tell what was set up here. The address of the host was there before.
        Assert.Equal([WayOutParts.Nat(LabRange), WayOutParts.DefaultGateway(ScriptSandbox.Machine, A("192.168.100.1"))], WayOutOf(plan));
        Assert.Empty(WayOutOf(Plan(Unlinked)));
    }

    private static IEnumerable<OwnedItem> WayOutOf(ChangePlan plan) =>
        Assert.IsType<SaveLink>(plan.Payload().Operations["link"]).Record.Owned.Where(o => o.Kind == OwnedKind.WayOut);

    [Fact]
    public void AHostWithoutAnAddressInTheLab_GetsOne_ThenNat_AndItsOwnRouteComesLast()
    {
        var facts = Unlinked.WithHost(Host.WithSwitch("lab1", null)).With((GatewayMachineFacts m) => m with { DefaultGateway = null }) with
        {
            PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.7")], Source = PublicAddressSource.Host }),
        };
        static Ipv4Address? RouterOf(ChangePlan plan) => Assert.IsType<OpenWayOut>(plan.Payload().Operations["machine:way-out"]).Router;

        var plan = Plan(facts, wanted: Link with { HostUsesLink = true });

        Assert.Empty(plan.Blockers);
        Assert.Equal(["link", "address:vEthernet (lab1)", "nat", "machine:way-out"], plan.Changing().Take(4));
        Assert.Equal(["machine:connect", "route:10.0.0.0/16"], plan.Changing().TakeLast(2));
        Assert.Equal(A("192.168.100.1"), RouterOf(plan));
        Assert.Equal(["Address 192.168.100.1/24", "NAT for 192.168.100.0/24", "Default gateway 192.168.100.1"], WayOutOf(plan).Select(o => o.Title));

        // The definition of the lab names the address of the host, or the machine already waits for one.
        var defined = facts with { LabNetworks = [facts.LabNetworks[0] with { HostAddress = A("192.168.100.254") }] };
        Assert.Equal(A("192.168.100.254"), RouterOf(Plan(defined)));
        Assert.Null(RouterOf(Plan(facts.With((GatewayMachineFacts m) => m with { DefaultGateway = A("192.168.100.2") }))));
    }

    [Fact]
    public void AnExternalSwitchInAzure_IsRefusedWithTheWayThatWorks()
    {
        var external = Host with { Switches = [new HostSwitch { Id = IdOf("switch lab1"), Name = "lab1", Type = SwitchType.External }] };
        var facts = Unlinked.With((HostFacts _) => new HostFacts { Network = external, IsInAzure = true }) with { PublicAddress = Reading.Of<PublicAddressFacts>(null) };

        Assert.Contains(Plan(facts).Blockers, b => b.Contains(WayOut.NoExternalSwitchInAzure) && b.Contains("one adapter, on the switch of its lab"));
    }

    [Fact]
    public void AMachineThatGetsNoAnswer_AlthoughItsWayOutLooksRight_IsRefusedWithWhatWindowsSaidThere()
    {
        var facts = Unlinked with
        {
            PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.7")], Source = PublicAddressSource.Host, MachineProblem = "An existing connection was forcibly closed by the remote host." }),
        };

        Assert.Contains("'lab1-GW1' does not reach the internet, although its way out through the NAT of this host looks right. It asked api.ipify.org for its public address, and " +
                        "Windows said: An existing connection was forcibly closed by the remote host. Check its firewall and the network of this host.", Plan(facts).Blockers);
    }

    [Fact]
    public void ABlockedAddressService_StopsNeitherAUserWhoKnowsTheAddress_NorATunnelThatIsUp()
    {
        var silent = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.7")], Source = PublicAddressSource.Host, MachineProblem = "The operation has timed out." });
        var entered = Link with { HyperV = Link.HyperV with { PublicEndpoint = new PublicEndpoint { Address = A("198.51.100.7"), Source = PublicAddressSource.Entered } } };

        var plan = Plan(Unlinked with { PublicAddress = silent }, wanted: entered);
        Assert.Empty(plan.Blockers);
        Assert.Contains("azure:gateway", plan.Changing());
        Assert.Contains("It is not known whether 'lab1-GW1' reaches the internet. Its way out through the NAT of this host looks right. It asked api.ipify.org for its public address, and " +
                        "Windows said: The operation has timed out. The plan goes on, because you entered the public address.", plan.Warnings);

        // A firewall that opens encrypted connections answers in its place.
        Assert.Empty(Plan(Unlinked with { PublicAddress = Reading.Unknown<PublicAddressFacts>("Something answered in its place.") }, wanted: entered).Blockers);

        Assert.Empty(Plan(Healthy with { PublicAddress = silent }, KnownLink).Blockers);
    }

    [Theory]
    [InlineData("Microsoft Windows 11 Enterprise", false, 26100, "needs Windows Server")]
    [InlineData("Microsoft Windows Server 2012 R2 Datacenter", true, 9600, "Windows Server 2016 or later")]
    public void AMachineThatCannotEndATunnel_IsRefused(string os, bool isServer, int build, string reason)
    {
        var plan = Plan(Unlinked.With((GatewayMachineFacts m) => m with { OperatingSystem = os, IsWindowsServer = isServer, Build = build }));

        Assert.Contains(reason, Assert.Single(plan.Blockers));
    }

    // ---- address ranges ----

    [Fact]
    public void AFullVirtualNetwork_GetsOneMoreRange_ThatTouchesNothingAtEitherEnd()
    {
        var full = Unlinked.With((NetworkFacts n) => n with { Subnets = [n.Subnets[0] with { Prefixes = [AzureRange] }] });

        var plan = Plan(full);

        Assert.Equal(["link", "machine:vpn-role", "machine:vpn-service", "azure:range", "azure:gateway-subnet"], plan.Changing().Take(5));
        var range = Assert.IsType<AddAddressRange>(plan.Payload().Operations["azure:range"]).Range;
        Assert.Equal(27, range.Length);
        Assert.False(range.Overlaps(AzureRange));
        Assert.Equal(range, Assert.IsType<CreateGatewaySubnet>(plan.Payload().Operations["azure:gateway-subnet"]).Range);

        // The new range is part of the network, so the tunnel and the lab have to know it too.
        Assert.Equal([AzureRange, range], Assert.IsType<SetVpnInterface>(plan.Payload().Operations["machine:interface"]).Routes);
        Assert.Equal([AzureRange, range], Assert.IsType<SetMachineRoutes>(plan.Payload().Operations[Dc1Routes]).Ranges);

        var peered = full.With((NetworkFacts n) => n with { Peerings = [new PeeringFacts { Name = "p", RemoteNetworkId = "/x/vnet-spoke", RemoteAddressSpace = [P("10.9.0.0/16")] }] });
        Assert.Contains(Plan(peered).Blockers, b => b.Contains("'vnet-spoke'"));
    }

    [Fact]
    public void ASmallNetwork_UsesASmallerSubnetForBasicOnly()
    {
        // 10.0.1.0/24 with 10.0.1.0/25, /26 and /27 in use leaves a /27, and without that only a /28.
        LinkFacts Small(params string[] used) => Unlinked.With((NetworkFacts n) => n with
        {
            AddressSpace = [P("10.0.1.0/24")], Subnets = [.. used.Select((u, i) => n.Subnets[0] with { Name = $"s{i}", Id = $"s{i}", Prefixes = [P(u)] })],
        });
        static Ipv4Prefix? SubnetOf(ChangePlan plan) => (plan.Payload().Operations.GetValueOrDefault("azure:gateway-subnet") as CreateGatewaySubnet)?.Range;
        var larger = Link with { Azure = Link.Azure with { GatewaySize = "VpnGw1AZ" } };

        Assert.Equal(P("10.0.1.224/27"), SubnetOf(Plan(Small("10.0.1.0/25", "10.0.1.128/26", "10.0.1.192/27"))));
        Assert.Equal(P("10.0.1.240/28"), SubnetOf(Plan(Small("10.0.1.0/25", "10.0.1.128/26", "10.0.1.192/27", "10.0.1.224/28"))));
        Assert.Contains("azure:range", Plan(Small("10.0.1.0/25", "10.0.1.128/26", "10.0.1.192/27", "10.0.1.224/28"), wanted: larger).Changing());
    }

    [Fact]
    public void RangesThatOverlap_BlockThePlan_WhereverTheyMeet()
    {
        var other = new OtherLinkFacts { ConnectionId = "c", Name = "branch", Networks = [P("192.168.100.0/25")] };
        var peer = new PeeringFacts { Name = "p", RemoteNetworkId = "/x/vnet-spoke", RemoteAddressSpace = [P("192.168.0.0/16")] };
        var secondAdapter = new MachineAdapterFacts { Name = "Ethernet 2", Index = 9, Addresses = [Ipv4HostAddress.Parse("10.0.7.4/24")] };

        AssertOverlap("the virtual network 'vnet-hub'", Unlinked.With((NetworkFacts n) => n with { AddressSpace = [P("192.168.0.0/16")], Subnets = [] }));
        AssertOverlap("'vnet-spoke'", Unlinked.With((NetworkFacts n) => n with { Peerings = [peer] }));
        AssertOverlap("the link 'branch'", Healthy with { Connection = Reading.Of<ConnectionFacts>(null), OtherLinks = [other] });
        AssertOverlap("'Ethernet 2' of the gateway machine", Unlinked.With((GatewayMachineFacts m) => m with { Adapters = [.. m.Adapters, secondAdapter] }));

        static void AssertOverlap(string where, LinkFacts facts) => Assert.Contains(Plan(facts).Blockers, b => b.Contains("overlaps") && b.Contains(where));
    }

    [Fact]
    public void ARepair_IsBlockedToo_WhenItWouldSendTrafficForTheLabIntoTheTunnel()
    {
        // Somebody has given the virtual network the range of the lab since then.
        var facts = Healthy.With((NetworkFacts n) => n with { AddressSpace = [AzureRange, LabRange] });

        foreach (var aspects in new[] { LinkAspects.Interface, LinkAspects.MachineRoutes, LinkAspects.Link })
            Assert.Contains(Plan(facts, KnownLink, aspects: aspects).Blockers, b => b.Contains("192.168.100.0/24 (the lab network 'lab1') overlaps"));

        // A new key changes no route, and the review would not show one.
        var key = Plan(facts, KnownLink, aspects: LinkAspects.Key);
        Assert.Empty(key.Blockers);
        Assert.Equal([AzureRange], Assert.IsType<SetVpnInterface>(key.Payload().Operations["machine:interface"]).Routes);
    }

    [Fact]
    public void APublicRangeInAzure_IsNamedInTheReview_WithTheNetworkThatHasIt()
    {
        var spoke = new PeeringFacts { Name = "p", RemoteNetworkId = "/x/vnet-spoke", RemoteAddressSpace = [P("10.9.0.0/16"), P("51.4.0.0/16")], GatewayUse = GatewayUse.Yes };
        var plan = Plan(Unlinked.With((NetworkFacts n) => n with { AddressSpace = [AzureRange, P("20.0.0.0/8")], Peerings = [spoke] }), wanted: Link with { HostUsesLink = true });

        Assert.Empty(plan.Blockers);
        Assert.Equal([AzureRange, P("20.0.0.0/8"), P("10.9.0.0/16"), P("51.4.0.0/16")], Assert.IsType<SetVpnInterface>(plan.Payload().Operations["machine:interface"]).Routes);
        Assert.Equal(2, plan.Warnings.Count(w => w.Contains("not private")));
        Assert.Contains(plan.Warnings, w => w.StartsWith("The virtual network 'vnet-hub' has the range 20.0.0.0/8, which is not private. What the lab and this host send"));
        Assert.Contains(plan.Warnings, w => w.StartsWith("The virtual network 'vnet-spoke' has the range 51.4.0.0/16"));
    }

    [Fact]
    public void ARepair_DoesNotStartToUseAPublicRange_AndKeepsOneThatTheLinkUses()
    {
        var added = P("20.0.0.0/8");
        var link = Link with { HostUsesLink = true };
        // The machine has lost its route, so there is something to repair.
        var facts = Healthy.With((NetworkFacts n) => n with { AddressSpace = [AzureRange, added] }) with { LabMachines = [DcFacts with { Routes = [] }] };
        ChangePlan Repair(LinkFacts now, LinkRecord known) => LinkPlanner.Plan(Request(now, known, link) with { IsRepair = true });
        static IEnumerable<Ipv4Prefix> RoutesOf(ChangePlan plan) => Assert.IsType<SetMachineRoutes>(plan.Payload().Operations[Dc1Routes]).Ranges;

        var repair = Repair(facts, KnownLink with { Link = link });
        Assert.Equal([AzureRange], RoutesOf(repair));
        Assert.DoesNotContain("machine:interface", repair.Changing());
        Assert.DoesNotContain(repair.Steps, s => s.Title.Contains($"{added}") || s.Changes.Any(c => c.After?.Contains($"{added}") == true));
        Assert.Contains(repair.Warnings, w => w.Contains("'vnet-hub' has the range 20.0.0.0/8") && w.Contains("a repair does not change that"));

        // The user wants it: the review says what that means, and from then on it belongs to the link.
        var change = Plan(facts, KnownLink with { Link = link }, link);
        Assert.Equal([AzureRange, added], RoutesOf(change));
        Assert.Contains(change.Warnings, w => w.Contains("'vnet-hub' has the range 20.0.0.0/8") && w.Contains("goes into the tunnel"));

        Assert.Equal([AzureRange, added], RoutesOf(Repair(facts.WithInterface(i => i with { Routes = [AzureRange, added] }), KnownLink with { Link = link })));
        // Without the VPN service, nobody sees the interface. What the link has made tells then.
        var stopped = facts.With((GatewayMachineFacts m) => m with { Interfaces = [], Service = m.Service with { ServiceState = "Stopped" } });
        var known = KnownLink with { Link = link, Owned = [.. KnownLink.Owned, new(OwnedKind.MachineRoute, $"{added}", Dc, "192.168.100.4")] };
        Assert.Equal([AzureRange, added], Assert.IsType<SetVpnInterface>(Repair(stopped, known).Payload().Operations["machine:interface"]).Routes);
        Assert.Equal([AzureRange], Assert.IsType<SetVpnInterface>(Repair(stopped, KnownLink with { Link = link }).Payload().Operations["machine:interface"]).Routes);
    }

    [Fact]
    public void AnAzureRangeThatCoversTheHostsOwnNetwork_IsAWarning()
    {
        var plan = Plan(Unlinked.With((NetworkFacts n) => n with { AddressSpace = [P("192.168.0.0/22")] }));

        Assert.Empty(plan.Blockers);
        Assert.Contains(plan.Warnings, w => w.Contains("192.168.1.0/24, a network of this host"));
    }

    // ---- the public address ----

    [Fact]
    public void AnAddressAzureCannotUse_BlocksThePlan()
    {
        LinkDefinition At(string? address, PublicAddressSource source = PublicAddressSource.Machine) =>
            Link with { HyperV = Link.HyperV with { PublicEndpoint = new PublicEndpoint { Address = address is null ? null : A(address), Source = source } } };
        var changing = Unlinked with { PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.7"), A("198.51.100.8")], Source = PublicAddressSource.Machine }) };
        var sameAddress = Healthy with { Connection = Reading.Of<ConnectionFacts>(null), OtherLinks = [new OtherLinkFacts { ConnectionId = "c", Name = "branch", Address = "198.51.100.7" }] };

        Assert.Contains(Plan(Unlinked, wanted: At(null)).Blockers, b => b.Contains("not known"));
        Assert.Contains(Plan(Unlinked, wanted: At("100.72.1.1", PublicAddressSource.Entered)).Blockers, b => b.Contains("private address"));
        Assert.Contains(Plan(changing).Blockers, b => b.Contains("changes from request to request"));
        Assert.Contains(Plan(sameAddress).Blockers, b => b.Contains("'branch'") && b.Contains("add the lab to that link"));
    }

    [Fact]
    public void AnEnteredAddressThatIsNotSeen_IsTheUsersDecision()
    {
        var plan = Plan(Unlinked, wanted: Link with
        {
            HyperV = Link.HyperV with { PublicEndpoint = new PublicEndpoint { Address = A("198.51.100.99"), Source = PublicAddressSource.Entered } },
        });

        Assert.Empty(plan.Blockers);
        Assert.Contains(plan.Warnings, w => w.Contains("You entered 198.51.100.99") && w.Contains("198.51.100.7"));
        Assert.Null(plan.Payload().SeenAddress);
    }

    // ---- changing and repairing ----

    [Fact]
    public void AHealthyLink_NeedsNothing()
    {
        var plan = Plan(Healthy, KnownLink);

        Assert.False(plan.HasChanges);
        Assert.Empty(plan.Blockers);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void ANewPublicAddress_ChangesTheLocalNetworkGatewayAndReconnects()
    {
        var wanted = Link with { HyperV = Link.HyperV with { PublicEndpoint = new PublicEndpoint { Address = A("198.51.100.20"), Source = PublicAddressSource.Machine } } };
        var facts = Healthy with { PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.20")], Source = PublicAddressSource.Machine }) };

        var plan = Plan(facts, KnownLink, wanted);

        Assert.Equal(["link", "azure:local-gateway", "link:done", "machine:connect"], plan.Changing());
        Assert.Equal(new PropertyChange("Address of the Hyper-V end", "198.51.100.7", "198.51.100.20"), Assert.Single(plan.Steps.Single(s => s.Id == "azure:local-gateway").Changes));
    }

    [Fact]
    public void ANewKey_IsSetOnBothEnds_AndNeverShown()
    {
        var plan = Plan(Healthy, KnownLink, aspects: LinkAspects.Key);

        Assert.Equal(["azure:key", "machine:interface", "machine:connect"], plan.Changing());
        Assert.Equal(Hub.Connection, Assert.IsType<SetVpnInterface>(plan.Payload().Operations["machine:interface"]).KeyOf);
        Assert.All(plan.Steps.Take(2), s => Assert.Contains(PropertyChange.Secret("Shared key", existsNow: true), s.Changes));
    }

    [Fact]
    public void AnInterfaceIsCorrected_WithoutTouchingItsKey()
    {
        var plan = Plan(Healthy.WithInterface(i => i with { Destinations = ["203.0.113.99"], Routes = [], StaysConnected = false }), KnownLink);

        var operation = Assert.IsType<SetVpnInterface>(plan.Payload().Operations["machine:interface"]);
        Assert.Null(operation.KeyOf);
        Assert.Null(operation.Encryption);
        Assert.Equal(["Connects to", "Routes", "Stays connected"], plan.Steps.Single(s => s.Id == "machine:interface").Changes.Select(c => c.Name));
    }

    [Fact]
    public void EncryptionThatFits_IsLeftAlone_AlsoWhenTheAppWouldChooseAnother()
    {
        Assert.False(Plan(Healthy.WithInterface(i => i with { Encryption = null }), KnownLink).HasChanges);

        // Unclear settings are only touched while the tunnel does not work.
        Assert.False(Plan(Healthy.WithInterface(i => i with { Encryption = null, IsEncryptionUnclear = true }), KnownLink).HasChanges);
        Assert.Contains("machine:interface", Plan(Healthy.WithInterface(i => i with { Encryption = null, IsEncryptionUnclear = true, State = "Disconnected" }), KnownLink).Changing());

        var mismatch = Plan(Healthy.WithInterface(i => i with { Encryption = EncryptionSettings.Strong }), KnownLink);
        Assert.Equal(EncryptionSettings.AzureDefault, Assert.IsType<SetVpnInterface>(mismatch.Payload().Operations["machine:interface"]).Encryption);
    }

    [Fact]
    public void ARetiredGateway_MovesBeforeAnythingElseInAzureChanges()
    {
        var wanted = Link with { HyperV = Link.HyperV with { PublicEndpoint = new PublicEndpoint { Address = A("198.51.100.20") } } };
        var standard = Healthy.With((GatewayFacts g) => g with { Size = "VpnGw1", HasBasicPublicIp = false });
        var basic = Healthy.With((GatewayFacts g) => g with { Size = "VpnGw1", HasBasicPublicIp = true });

        Assert.Equal(["link", "azure:gateway", "azure:local-gateway", "link:done", "machine:connect"], Plan(standard, KnownLink, wanted).Changing());
        Assert.Equal(new ResizeGateway(Hub.Gateway, "VpnGw1AZ"), Plan(standard, KnownLink, wanted).Payload().Operations["azure:gateway"]);

        var migration = Plan(basic, KnownLink, wanted);
        Assert.Equal(["link", "azure:migrate-prepare", "azure:migrate-execute", "azure:migrate-commit", "azure:local-gateway", "link:done", "machine:connect"], migration.Changing());
        Assert.False(migration.Steps.Single(s => s.Id == "azure:migrate-commit").IsReversible);

        // A migration that someone started already is finished, not started again.
        var half = basic.With((GatewayFacts g) => g with { MigrationPhase = "ExecuteSucceeded" });
        Assert.Equal(["azure:migrate-commit"], Plan(half, KnownLink).Changing().Where(id => id.StartsWith("azure:migrate")));

        Assert.Contains(Plan(standard, KnownLink, wanted, LinkAspects.LocalGateway).Blockers, b => b.Contains("retired size VpnGw1"));
    }

    [Fact]
    public void AnOldKeyExchange_MeansANewConnectionWithANewKey_UnlessTheUsersOwnRouterEndsTheTunnel()
    {
        var old = Healthy.With((ConnectionFacts c) => c with { Protocol = "IKEv1", Status = "NotConnected" });

        Assert.Equal(["azure:connection", "machine:interface", "machine:connect"], Plan(old, KnownLink).Changing());
        Assert.True(Assert.IsType<SetConnection>(Plan(old, KnownLink).Payload().Operations["azure:connection"]).ReplaceOldVersion);

        var router = Link with { HyperV = Link.HyperV with { Gateway = null } };
        Assert.DoesNotContain("azure:connection", Plan(old, KnownLink with { Link = router }, router).Changing());
    }

    [Fact]
    public void WhenTheServiceIsStopped_ItsInterfaceIsComparedOnceItRuns()
    {
        var facts = Healthy.With((GatewayMachineFacts m) => m with
        {
            Interfaces = [], Service = m.Service with { ServiceState = "Stopped", StartType = "Disabled" },
        });

        var plan = Plan(facts, KnownLink);

        Assert.Equal(["machine:vpn-service", "machine:interface", "machine:connect"], plan.Changing());
        Assert.Equal(ChangeAction.Update, plan.Steps.Single(s => s.Id == "machine:interface").Action);
    }

    [Fact]
    public void LabMachines_GetOnlyTheRoutesTheyMiss_AndTheOnesThatAreOffAreNamed()
    {
        var off = new LabMachineFacts { Machine = new MachineRef(Guid.NewGuid(), "lab1-CL1", "lab1"), NotRead = "It is not running." };
        var viaGateway = DcFacts with { Machine = Dc with { Id = Guid.NewGuid(), Name = "lab1-FS1" }, Routes = [], DefaultGateway = GatewayMachine };
        var wrong = DcFacts with { Routes = [new MachineRouteFacts(AzureRange, A("192.168.100.9"))] };

        var plan = Plan(Healthy with { LabMachines = [wrong, viaGateway, off] }, KnownLink);

        Assert.Equal([Dc1Routes], plan.Changing());
        Assert.Equal(A("192.168.100.9"), Assert.IsType<SetMachineRoutes>(plan.Payload().Operations[Dc1Routes]).Replaces);
        Assert.Contains("'lab1-CL1': It is not running.", Assert.Single(plan.Warnings));

        // A route that is lost at the next restart is not good enough.
        var temporary = DcFacts with { Routes = [new MachineRouteFacts(AzureRange, GatewayMachine, SurvivesRestart: false)] };
        Assert.Equal([Dc1Routes], Plan(Healthy with { LabMachines = [temporary] }, KnownLink).Changing());
    }

    [Fact]
    public void ASecondLab_JoinsTheLink_WithAnAdapterOfTheGatewayMachine()
    {
        var lab2 = P("192.168.110.0/24");
        var wanted = Link with { Labs = ["lab1", "lab2"], HyperV = Link.HyperV with { Networks = [LabRange, lab2] } };
        var second = new LabMachineFacts
        {
            Machine = new MachineRef(Guid.Parse("6f1c8a52-0c1b-4b6e-9f1e-0a5d6c1f0020"), "lab2-DC1", "lab2"), Addresses = [Ipv4HostAddress.Parse("192.168.110.10/24")],
            DefaultGateway = A("192.168.110.1"),
        };
        // The highest address belongs to a machine that is off, which only the definition of the lab tells.
        var facts = Healthy.WithHost(HostWithNat.WithSwitch("lab2", "192.168.110.1/24")) with
        {
            LabMachines = [DcFacts, second], LabNetworks = [Healthy.LabNetworks[0], Healthy.LabNetworks[1] with { UsedAddresses = [A("192.168.110.253")] }],
        };

        var plan = Plan(facts, KnownLink, wanted);

        Assert.Empty(plan.Blockers);
        Assert.Equal(["link", "machine:adapter:lab2", "azure:local-gateway", $"routes:{second.Machine.Id:N}", "link:done", "machine:connect"], plan.Changing());
        Assert.Contains(CapabilityArea.Machines, plan.Areas);

        var address = Assert.IsType<AddGatewayAdapter>(plan.Payload().Operations["machine:adapter:lab2"]).Address;
        Assert.Equal("192.168.110.252/24", address.ToString());
        Assert.Equal(address.Address, Assert.IsType<SetMachineRoutes>(plan.Payload().Operations[$"routes:{second.Machine.Id:N}"]).NextHop);
    }

    // ---- links that something else made ----

    [Fact]
    public void TakingOverALinkOfConnectLab_MarksItsResources_AndOwnsItsGateway()
    {
        string Id(string type, string name) => SimulatedAzure.Id(type, name);
        var facts = Healthy
            .With((GatewayFacts g) => g with { Id = Id("virtualNetworkGateways", "s2sgw"), Name = "s2sgw", PublicIpId = Id("publicIPAddresses", "s2sip"), Tags = new Dictionary<string, string>() })
            .With((PublicIpFacts p) => p with { Id = Id("publicIPAddresses", "s2sip"), Name = "s2sip", Tags = new Dictionary<string, string>() })
            .With((ConnectionFacts c) => c with { Id = Id("connections", "s2sconnection"), Name = "s2sconnection", Tags = new Dictionary<string, string>(), Key = KeyKind.BuiltIn })
            .With((LocalGatewayFacts l) => l with { Id = Id("localNetworkGateways", "onpremgw"), Name = "onpremgw", Tags = new Dictionary<string, string>() });
        var wanted = Link with
        {
            Azure = Link.Azure with { GatewayId = Id("virtualNetworkGateways", "s2sgw"), ConnectionId = Id("connections", "s2sconnection"), LocalGatewayId = Id("localNetworkGateways", "onpremgw") },
        };

        var plan = Plan(facts, known: null, wanted, LinkAspects.Key);

        Assert.Equal(["link", "azure:key", "azure:mark", "machine:interface", "link:done", "machine:connect"], plan.Changing());
        Assert.Equal(["s2sconnection", "onpremgw", "s2sgw", "s2sip"], Assert.IsType<MarkResources>(plan.Payload().Operations["azure:mark"]).Ids.Select(ResourceIds.NameOf));

        // Without AutomatedLab's name, the gateway belongs to whoever made it.
        var foreign = Plan(facts.With((GatewayFacts g) => g with { Name = "vpngw-company" }), known: null, wanted, LinkAspects.Key);
        Assert.Equal(["s2sconnection", "onpremgw"], Assert.IsType<MarkResources>(foreign.Payload().Operations["azure:mark"]).Ids.Select(ResourceIds.NameOf));
    }

    // ---- what belongs to someone else ----

    private static readonly Dictionary<string, string> NoTags = [];

    [Fact]
    public void AResourceOfTheSameNameThatSomethingElseMade_BlocksThePlan()
    {
        // The list was saved before anything was made, and then someone else used the same name.
        var untagged = Healthy.With((ConnectionFacts c) => c with { Tags = NoTags });
        var ofAnother = Healthy.With((ConnectionFacts c) => c with { Tags = new Dictionary<string, string> { [LinkTags.Name] = "lab9 to hub" } });
        var localGateway = Healthy.With((LocalGatewayFacts l) => l with { Tags = NoTags }) with { Connection = Reading.Of<ConnectionFacts>(null) };

        Assert.Contains("connection 'cn-lab1' in 'rg-hub' that does not carry the tag lab-manager-link", Assert.Single(Plan(untagged, KnownLink).Blockers));
        Assert.Contains("belongs to the link 'lab9 to hub'", Assert.Single(Plan(ofAnother, KnownLink).Blockers));
        Assert.Contains("local network gateway 'lgw-lab1'", Assert.Single(Plan(localGateway, KnownLink).Blockers));

        // One that was there when the link was taken over never had the tag, and gets it now.
        var takenOver = KnownLink with { Owned = [.. KnownLink.Owned.Select(o => o.Kind == OwnedKind.AzureResource ? o with { Value = Ownership.TakenOver } : o)] };
        Assert.Empty(Plan(untagged, takenOver).Blockers);
        Assert.Equal([Hub.Connection], Assert.IsType<MarkResources>(Plan(untagged, takenOver).Payload().Operations["azure:mark"]).Ids);
    }

    [Fact]
    public void OtherLinksThatCannotBeRead_BlockANewLink_BecauseTheirRangesAreNotKnown()
    {
        const string problem = "The signed-in account has no permission for this.";
        var facts = Healthy.With((GatewayMachineFacts m) => m with { Interfaces = [] }) with
        {
            Connection = Reading.Of<ConnectionFacts>(null), LocalGateway = Reading.Of<LocalGatewayFacts>(null), OtherLinksProblem = problem,
        };

        Assert.Contains(problem, Assert.Single(Plan(facts).Blockers));
        Assert.Empty(Plan(Healthy with { OtherLinksProblem = problem }, KnownLink).Blockers);
    }

    [Fact]
    public void TheInterfaceOfAnotherLink_IsNeverChanged_AndANewLinkGetsAFreeName()
    {
        // The service does not run, so only the phone book knows the interface.
        var facts = Unlinked.With((GatewayMachineFacts m) => m with { SavedInterfaces = [new SavedInterfaceFacts("Azure-hub", "203.0.113.99")] });
        Assert.Contains("'Azure-hub' that belongs to something else", Assert.Single(Plan(facts).Blockers));

        var free = LinkDrafter.WithFreeInterface(Link, facts, []);
        Assert.Equal("Azure-hub-2", free.HyperV.InterfaceName);
        Assert.Empty(Plan(facts, wanted: free).Blockers);

        // A link in the list has its name before it has its interface.
        Assert.Equal("Azure-hub-3", LinkDrafter.WithFreeInterface(Link, facts, [KnownLink with { Link = free }]).HyperV.InterfaceName);
    }

    [Fact]
    public void AGatewayThatWasThereBefore_KeepsItsSize()
    {
        var resized = Healthy.With((GatewayFacts g) => g with { Size = "VpnGw2AZ" });
        var wanted = Link with { Azure = Link.Azure with { GatewaySize = "VpnGw1AZ" } };
        var shared = KnownLink with { Link = wanted, Owned = [.. KnownLink.Owned.Where(o => o.Id != Hub.Gateway && o.Id != Hub.PublicIp)] };

        Assert.False(Plan(resized.With((GatewayFacts g) => g with { Tags = NoTags }), shared, wanted).HasChanges);
        Assert.Contains("azure:gateway", Plan(resized, KnownLink with { Link = wanted }, wanted).Changing());
    }

    [Fact]
    public void ThePublicIpThatAGatewayGotWhenItMoved_IsWrittenDown_BecauseItCostsMoney()
    {
        var moved = SimulatedAzure.Id("publicIPAddresses", "pip-moved");

        var plan = Plan(Healthy.With((GatewayFacts g) => g with { PublicIpId = moved }).With((PublicIpFacts p) => p with { Id = moved }), KnownLink);

        Assert.Equal(["link"], plan.Changing());
        Assert.True(Assert.IsType<SaveLink>(plan.Payload().Operations["link"]).Record.Owns(OwnedKind.AzureResource, moved));
    }

    // ---- Azure routes and rules, names, this host ----

    [Fact]
    public void TheGatewaySubnet_LosesOnlyWhatAzureDoesNotSupportThere()
    {
        var (nsg, table) = (SimulatedAzure.Id("networkSecurityGroups", "nsg-all"), SimulatedAzure.Id("routeTables", "rt-gateway"));
        LinkFacts With(string? group, params RouteFacts[] routes) => Healthy
            .With((NetworkFacts n) => n with { Subnets = [n.Subnets[0], n.Subnets[1] with { SecurityGroupId = group, RouteTableId = table }] })
            .With((AccessFacts _) => new AccessFacts { RouteTables = [new RouteTableFacts { Id = table, Name = "rt-gateway", Routes = routes }] });
        var toFirewall = new RouteFacts("to-spoke", P("10.9.0.0/16"), "VirtualAppliance", "10.0.0.4");

        // Traffic of the VPN can go through a firewall on purpose.
        Assert.False(Plan(With(null, toFirewall), KnownLink).HasChanges);
        var group = Plan(With(nsg, toFirewall), KnownLink);
        Assert.Equal(new CleanGatewaySubnet($"{Hub.Network}/subnets/GatewaySubnet", TakesSecurityGroup: true, TakesRouteTable: false), group.Payload().Operations["azure:gateway-subnet-clean"]);

        var bad = Plan(With(null, toFirewall, new RouteFacts("all", P("0.0.0.0/0"), "VirtualAppliance", "10.0.0.4")), KnownLink);
        Assert.True(Assert.IsType<CleanGatewaySubnet>(bad.Payload().Operations["azure:gateway-subnet-clean"]).TakesRouteTable);
        Assert.Contains(bad.Warnings, w => w.Contains("no longer apply to the traffic of the gateway: 'to-spoke' (10.9.0.0/16)."));
    }

    [Fact]
    public void ARuleForTheLab_LetsEveryNetworkOfTheLinkIn_AndFollowsThem()
    {
        var (lab2, nsg) = (P("192.168.110.0/24"), SimulatedAzure.Id("networkSecurityGroups", "nsg-web"));
        SecurityRuleFacts Rule(string name, int priority, bool allows, params Ipv4Prefix[] sources) => new()
        {
            Name = name, Priority = priority, IsInbound = true, Allows = allows, Sources = [.. sources.Select(s => s.ToString())], Destinations = ["10.0.0.0/16"], SourcePorts = ["*"], DestinationPorts = ["*"],
        };
        LinkFacts With(params SecurityRuleFacts[] rules) => Healthy
            .With((NetworkFacts n) => n with { Subnets = [n.Subnets[0] with { SecurityGroupId = nsg }, .. n.Subnets.Skip(1)] })
            .With((LocalGatewayFacts l) => l with { Networks = [LabRange, lab2] })
            .With((AccessFacts _) => new AccessFacts { SecurityGroups = [new SecurityGroupFacts { Id = nsg, Name = "nsg-web", Rules = rules }] });
        static AllowLabTraffic RuleOf(ChangePlan plan) => Assert.IsType<AllowLabTraffic>(plan.Payload().Operations["azure:rule:nsg-web:in"]);
        var both = Link with { Labs = ["lab1", "lab2"], HyperV = Link.HyperV with { Networks = [LabRange, lab2] } };

        // Only one of the two is blocked, but the next repair must not lock the other out.
        var repair = Plan(With(Rule("DenyLab2", 4000, false, lab2)), KnownLink with { Link = both }, both, LinkAspects.AzureAccess);
        var rule = RuleOf(repair);
        Assert.Equal([LabRange, lab2], rule.Sources);
        Assert.Equal("LabManager-from-lab-0b0e7f43", rule.Name);

        var known = Assert.IsType<SaveLink>(repair.Payload().Operations["link:done"]).Record;
        var facts = With(Rule("DenyLab2", 4000, false, lab2), Rule(rule.Name, 3999, true, LabRange, lab2));
        Assert.DoesNotContain("azure:rule:nsg-web:in", Plan(facts, known, both).Changing());
        Assert.Equal([LabRange], RuleOf(Plan(facts, known, Link)).Sources);
    }

    [Fact]
    public void AnAdapterInAzureThatCannotBeRead_BlocksThePlan_AndOneThatIsGoneIsPassedOver()
    {
        var wanted = Link with { Names = new NameResolution { AzureAdapters = [new AzureAdapterDns(SimulatedAzure.Id("networkInterfaces", "nic-web1"), [A("192.168.100.10")])] } };

        var unread = Plan(Healthy.With((AccessFacts a) => a with { NotRead = ["The network adapters could not be read."] }), KnownLink, wanted);
        Assert.Contains("The network adapters could not be read.", Assert.Single(unread.Blockers));

        var gone = Plan(Healthy, KnownLink, wanted);
        Assert.Empty(gone.Blockers);
        Assert.Contains("'nic-web1' is no longer in this virtual network", Assert.Single(gone.Warnings));
    }

    [Fact]
    public void RulesThatKeepMachinesApart_AreOnlyChangedWhenAskedFor()
    {
        var nsg = $"{SimulatedAzure.Id("networkSecurityGroups", "nsg-web")}";
        var table = $"{SimulatedAzure.Id("routeTables", "rt-web")}";
        var deny = new SecurityRuleFacts { Name = "DenyAll", Priority = 4000, IsInbound = true, Allows = false, Sources = ["*"], Destinations = ["*"], SourcePorts = ["*"], DestinationPorts = ["*"] };
        LinkFacts Blocked(LinkFacts facts) => facts
            .With((NetworkFacts n) => n with { Subnets = [n.Subnets[0] with { SecurityGroupId = nsg, RouteTableId = table }, .. n.Subnets.Skip(1)] })
            .With((AccessFacts _) => new AccessFacts
            {
                SecurityGroups = [new SecurityGroupFacts { Id = nsg, Name = "nsg-web", Rules = [deny] }],
                RouteTables = [new RouteTableFacts { Id = table, Name = "rt-web", Routes = [new RouteFacts("to-firewall", LabRange, "VirtualAppliance", "10.0.0.4")] }],
            });

        var creating = Plan(Blocked(Unlinked));
        Assert.DoesNotContain(creating.Changing(), id => id.StartsWith("azure:rule") || id.StartsWith("azure:route"));
        Assert.Contains(creating.Warnings, w => w.Contains("Rule 'DenyAll' of the security group 'nsg-web'"));

        var repairing = Plan(Blocked(Healthy), KnownLink, aspects: LinkAspects.AzureAccess);
        Assert.Equal(["link", "azure:route:rt-web:to-firewall", "azure:rule:nsg-web:in", "link:done"], repairing.Changing());
        var rule = Assert.IsType<AllowLabTraffic>(repairing.Payload().Operations["azure:rule:nsg-web:in"]);
        Assert.Equal(3999, rule.Priority);
        Assert.Equal([LabRange], rule.Sources);
    }

    [Fact]
    public void NamesAreForwarded_WhereTheUserChose()
    {
        var wanted = Link with
        {
            Names = new NameResolution
            {
                Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")])],
                AzureAdapters = [new AzureAdapterDns(SimulatedAzure.Id("networkInterfaces", "nic-web1"), [A("192.168.100.10")])],
            },
        };

        var adapter = new AzureAdapterFacts { Id = SimulatedAzure.Id("networkInterfaces", "nic-web1"), Name = "nic-web1", SubnetId = "s" };
        var plan = Plan(Healthy.With((AccessFacts a) => a with { Adapters = [adapter] }), KnownLink, wanted);

        Assert.Equal(["link", $"dns:{Dc.Id:N}:azure.contoso.com", "dns:nic-web1", "link:done"], plan.Changing());

        // Azure's own DNS stays as the last one, or the machine resolves nothing while the tunnel is down.
        Assert.Equal(["192.168.100.10", "168.63.129.16"], Assert.IsType<SetAzureDns>(plan.Payload().Operations["dns:nic-web1"]).Servers);
    }

    [Fact]
    public void ThisHost_CanUseTheLinkToo_AndStopsWhenTheOptionIsTurnedOff()
    {
        var wanted = Link with { HostUsesLink = true, Names = new NameResolution { Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")])] } };
        var known = DcFacts with { Forwarders = [new ForwarderFacts("azure.contoso.com", ["10.0.1.5"])] };
        var facts = Healthy with { LabMachines = [known] };

        var on = Plan(facts, KnownLink, wanted);
        Assert.Equal(["link", "route:10.0.0.0/16", "name:azure.contoso.com"], on.Changing());
        Assert.Equal(GatewayMachine, Assert.IsType<RouteChange>(on.Payload().Network["route:10.0.0.0/16"]).After!.NextHop);

        var withRoute = facts.WithHost(HostWithNat with
        {
            Routes = [.. HostWithNat.Routes, new HostRoute { Destination = AzureRange, NextHop = GatewayMachine, InterfaceId = IdOf("vEthernet (lab1)"), IsSaved = true }],
        });
        var record = Assert.IsType<SaveLink>(on.Payload().Operations["link"]).Record;
        Assert.Equal(["link", "route:10.0.0.0/16", "link:done"], Plan(withRoute, record, wanted with { HostUsesLink = false }).Changing());

        // The page names such a route when the link did not make it. The default route covers Azure too, but leads elsewhere.
        Assert.Equal([AzureRange], withRoute.ReachedFromHost);
        Assert.Empty(facts.ReachedFromHost);

        var covered = facts.With((NetworkFacts n) => n with { AddressSpace = [AzureRange, P("192.168.1.0/24")] });
        Assert.Contains(Plan(covered, KnownLink, wanted).Blockers, b => b.Contains("Turn that option off"));
    }

    // ---- what is not known ----

    [Fact]
    public void WhatCouldNotBeRead_IsNeverTakenForMissing()
    {
        var plan = Plan(Unlinked with { Gateway = Reading.Unknown<GatewayFacts>("The signed-in account has no permission for this.") });
        Assert.DoesNotContain("azure:gateway", plan.Changing());
        Assert.Contains(plan.Blockers, b => b.Contains("no permission"));

        plan = Plan(Healthy with { Connection = Reading.Unknown<ConnectionFacts>("Azure could not be reached.") }, KnownLink);
        Assert.DoesNotContain("azure:connection", plan.Changing());
        Assert.Contains(plan.Blockers, b => b.Contains("Azure could not be reached."));

        plan = Plan(Healthy with { Machine = Reading.Unknown<GatewayMachineFacts>("'lab1-GW1' is not running (Off).") }, KnownLink);
        Assert.Contains(plan.Blockers, b => b.Contains("not running"));
    }

    [Fact]
    public void AUsersOwnRouter_NeedsNothingOnThisHost()
    {
        var wanted = Link with { Labs = [], HyperV = Link.HyperV with { Gateway = null, InterfaceName = "" } };

        var plan = Plan(Unlinked with { Machine = Reading.Of<GatewayMachineFacts>(null), LabMachines = [] }, wanted: wanted);

        Assert.Empty(plan.Blockers);
        Assert.Equal(["link", "azure:gateway-subnet", "azure:public-ip", "azure:gateway", "azure:local-gateway", "azure:connection", "link:done"], plan.Changing());
        Assert.Equal([CapabilityArea.Hybrid, CapabilityArea.Azure], plan.Areas);
    }

    [Fact]
    public void ANetworkThatSharesTheGateway_IsReachedToo()
    {
        PeeringFacts Peer(string name, string range, GatewayUse use) => new() { Name = name, RemoteNetworkId = $"/x/{name}", RemoteAddressSpace = [P(range)], GatewayUse = use };
        var plan = Plan(Unlinked.With((NetworkFacts n) => n with
        {
            Peerings = [Peer("vnet-lab", "10.9.0.0/16", GatewayUse.Yes), Peer("vnet-other", "10.8.0.0/16", GatewayUse.No), Peer("vnet-idle", "10.7.0.0/16", GatewayUse.OnlyAllowed), Peer("vnet-hidden", "10.6.0.0/16", GatewayUse.Unknown)],
        }));
        var operations = plan.Payload().Operations;

        Assert.Equal([AzureRange, P("10.9.0.0/16")], Assert.IsType<SetVpnInterface>(operations["machine:interface"]).Routes);
        Assert.Equal([AzureRange, P("10.9.0.0/16")], Assert.IsType<SetMachineRoutes>(operations[Dc1Routes]).Ranges);
        Assert.Equal([AzureRange], Assert.IsType<SaveLink>(operations["link"]).Record.Link.Azure.Networks);
        Assert.Contains(plan.Warnings, w => w.StartsWith("The link does not reach 'vnet-idle'."));
        Assert.Contains(plan.Warnings, w => w.StartsWith("It is not known whether the link reaches 'vnet-hidden'."));
    }

    [Fact]
    public void MoreLinksThanThePriceOfAGatewayCovers_CostMore_AndMoreThanItCanHaveAreRefused()
    {
        ChangePlan PlanWith(int others, string size) => Plan(Unlinked with
        {
            Network = Healthy.Network, Gateway = Reading.Of(Healthy.Gateway.Value! with { Size = size }), PublicIp = Healthy.PublicIp,
            OtherLinks = [.. Enumerable.Range(1, others).Select(i => new OtherLinkFacts { ConnectionId = $"c{i}", Name = $"branch{i}", Address = $"203.0.113.{100 + i}" })],
        });

        Assert.Null(PlanWith(9, GatewaySizes.VpnGw1AZ).Cost);
        var eleventh = PlanWith(10, GatewaySizes.VpnGw1AZ);
        Assert.Equal(("", 10.95m), (string.Join(" ", eleventh.Blockers), eleventh.Cost!.MonthlyTotal));

        Assert.Contains(PlanWith(10, GatewaySizes.Basic).Blockers, b => b.Contains("already has 10 links"));
        Assert.Contains(PlanWith(30, GatewaySizes.VpnGw1AZ).Blockers, b => b.Contains("already has 30 links"));
    }

    [Fact]
    public void ANameThatAnotherLinkHas_IsRefused()
    {
        var other = KnownLink with { Link = Link with { Id = Guid.NewGuid(), Name = "LAB1 to hub" } };

        Assert.Contains(LinkPlanner.Plan(Request(Unlinked) with { OtherLinks = [other] }).Blockers, b => b.Contains("Another link is called"));
    }
}
