using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Core.Tests;
using LabManager.HyperV.Guest;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;
using static LabManager.Core.Tests.SampleNetwork;
using static LabManager.Hybrid.Tests.SampleLink;

namespace LabManager.Hybrid.Tests;

public class RemovalTests : IDisposable
{
    private const string DnsServer = $"/subscriptions/{SimulatedAzure.SubscriptionId}/resourceGroups/rg-hub/providers/Microsoft.Compute/virtualMachines/dns1";
    private static readonly string WebAdapter = SimulatedAzure.Id("networkInterfaces", "nic-web1");

    private readonly SimulatedWorld _world = new();
    private ArmSimulator Arm => _world.Azure.Arm;

    public void Dispose() => _world.Dispose();

    private static ChangePlan Plan(LinkFacts facts, LinkRecord? known = null, params LinkRecord[] others) =>
        RemovalPlanner.Plan(new RemovalRequest { Known = known ?? KnownLink, Facts = facts, OtherLinks = others, Now = Now });

    [Fact]
    public async Task ARemovedLink_LeavesTheNetworkAndTheLabAsTheyWere()
    {
        Arm.Add("Microsoft.Compute/virtualMachines", "dns1", """{ "location": "westeurope", "properties": {} }""");
        Arm.Add("networkInterfaces", "nic-web1", $$"""
            { "location": "westeurope", "properties": { "dnsSettings": { "dnsServers": ["10.0.1.9"] },
              "ipConfigurations": [ { "name": "ipconfig1", "properties": { "privateIPAddress": "10.0.1.4", "subnet": { "id": "{{Hub.Network}}/subnets/machines" } } } ] } }
            """);
        var link = Link with
        {
            Names = new NameResolution
            {
                Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")])],
                Azure = [new AzureForwarder(DnsServer, "lab1.contoso.com", [A("192.168.100.10")])],
                AzureAdapters = [new AzureAdapterDns(WebAdapter, [A("192.168.100.10")])],
            },
        };
        var created = await _world.RunAsync(await _world.PlanAsync(link));
        Assert.True(created.Succeeded, created.Error);

        var plan = await _world.PlanRemovalAsync(link.Id);
        var result = await _world.RunAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("lab1 to hub", plan.ConfirmationName);
        Assert.StartsWith("Saves about 29.93 USD a month.", plan.Summary);

        // The connection and what costs money go first, and Lab Manager forgets the link only when all is done.
        Assert.Equal(["link:leaving", "azure:delete:connection", "azure:delete:local-network-gateway", "azure:delete:vpn-gateway", "azure:delete:public-ip-address", "azure:delete:subnet"], plan.Changing().Take(6));
        Assert.Equal("link", plan.Changing().Last());

        Assert.Equal(["dns1", "nic-web1", "vnet-hub"], Arm.Ids.Select(ResourceIds.NameOf).Order());
        Assert.Equal(["machines"], Arm[Hub.Network]!["properties"]!["subnets"]!.AsArray().Select(s => (string)s!["name"]!));
        Assert.Equal(["10.0.1.9"], Arm[WebAdapter]!["properties"]!["dnsSettings"]!["dnsServers"]!.AsArray().Select(s => (string)s!));
        Assert.Empty(_world.AzureForwarders);
        Assert.Empty(_world.Gateway.Interfaces);
        Assert.Empty(_world.Gateway.Pings);
        Assert.Empty(_world.Dc.Routes);
        Assert.Empty(_world.Dc.Forwarders);
        Assert.Empty(_world.Links);

        // Other machines may need these.
        Assert.True(_world.Gateway.HasVpnRole);
        Assert.NotEmpty(_world.Network.NatNetworks);
    }

    [Fact]
    public async Task ALinkWhoseGatewayIsStillBeingCreated_IsRemovedWhenAzureIsDone()
    {
        var plan = await _world.PlanAsync(Link);
        using var cancel = new CancellationTokenSource();
        await _world.RunAsync(plan, ct: cancel.Token, onEvent: e => { if (e is PlanEvent.StepProgress { Step.Id: "azure:gateway" }) cancel.Cancel(); });

        var removal = await _world.PlanRemovalAsync(Link.Id);
        var result = await _world.RunAsync(removal);

        Assert.Contains(removal.Warnings, w => w.Contains("Azure is still working on the gateway"));
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["vnet-hub"], Arm.Ids.Select(ResourceIds.NameOf));
    }

    [Fact]
    public async Task AnInterruptedRemoval_IsPlannedAgainWithWhatIsLeft_AndThePublicIpIsNotForgotten()
    {
        await _world.LinkedAsync();
        Arm.Refuse["DELETE /subscriptions"] = (System.Net.HttpStatusCode.Forbidden, "AuthorizationFailed", "No permission.");
        Arm.BeforeRequest = r => { if (r.Contains("virtualNetworkGateways") || r.Contains("connections") || r.Contains("localNetworkGateways")) Arm.Refuse.Clear(); else if (r.StartsWith("DELETE")) Arm.Refuse["DELETE"] = (System.Net.HttpStatusCode.Forbidden, "AuthorizationFailed", "No permission."); };
        Assert.Contains("no permission", (await _world.RunAsync(await _world.PlanRemovalAsync(Link.Id))).Error);
        Assert.Null(Arm[Hub.Gateway]);
        Assert.NotNull(Arm[Hub.PublicIp]);
        Arm.BeforeRequest = null;
        Arm.Refuse.Clear();

        var rest = await _world.PlanRemovalAsync(Link.Id);

        Assert.StartsWith("Saves about 3.65 USD a month.", rest.Summary);
        Assert.Equal("azure:delete:public-ip-address", rest.Changing().First());
        Assert.True((await _world.RunAsync(rest)).Succeeded);
        Assert.Equal(["vnet-hub"], Arm.Ids.Select(ResourceIds.NameOf));
    }

    [Fact]
    public async Task APublicIpThatTheGatewayNoLongerUses_GoesToo()
    {
        await _world.LinkedAsync();

        // Azure moved the gateway to another public IP. The one that was made for the link still costs money.
        var moved = SimulatedAzure.Id("publicIPAddresses", "pip-moved");
        Arm.Add("publicIPAddresses", "pip-moved", $$"""
            { "location": "westeurope", "sku": { "name": "Standard" }, "properties": { "ipAddress": "203.0.113.77", "ipConfiguration": { "id": "{{Hub.Gateway}}/ipConfigurations/default" } } }
            """);
        Arm[Hub.Gateway]!["properties"]!["ipConfigurations"]![0]!["properties"]!["publicIPAddress"]!["id"] = moved;
        Arm[Hub.PublicIp]!["properties"]!.AsObject().Remove("ipConfiguration");

        var plan = await _world.PlanRemovalAsync(Link.Id);
        var result = await _world.RunAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["azure:delete:public-ip-address", "azure:delete:public-ip-address:2"], plan.Changing().Where(id => id.Contains("public-ip")));
        Assert.Equal(["vnet-hub"], Arm.Ids.Select(ResourceIds.NameOf));
    }

    // ---- what stays ----

    [Fact]
    public void ARouteOfThisHostThatTheLinkDidNotMake_Stays_AndThePlanSaysSo()
    {
        var facts = Healthy.WithHost(HostWithNat with
        {
            Routes = [.. HostWithNat.Routes, new HostRoute { Destination = AzureRange, NextHop = GatewayMachine, InterfaceId = IdOf("vEthernet (lab1)"), IsSaved = true }],
        });

        var plan = Plan(facts);
        Assert.Contains(plan.Warnings, w => w.StartsWith("This host keeps its route to 10.0.0.0/16 through 'lab1-GW1'"));
        Assert.DoesNotContain("route:10.0.0.0/16", plan.Changing());

        var made = Plan(facts, KnownLink with { Owned = [.. KnownLink.Owned, HostParts.Route(AzureRange, GatewayMachine)] });
        Assert.DoesNotContain(made.Warnings, w => w.StartsWith("This host keeps"));
        Assert.Contains("route:10.0.0.0/16", made.Changing());
    }

    private static readonly OwnedItem[] WayOutOfTheLink =
        [WayOutParts.HostAddress(Ipv4HostAddress.Parse("192.168.100.1/24")), WayOutParts.Nat(LabRange), WayOutParts.DefaultGateway(ScriptSandbox.Machine, A("192.168.100.1"))];

    private static readonly LinkRecord WithWayOut = KnownLink with { Owned = [.. KnownLink.Owned, .. WayOutOfTheLink] };

    private static string? WayOutIn(ChangePlan plan) => plan.Warnings.SingleOrDefault(w => w.Contains("the internet"));

    [Fact]
    public void AWayOutThatTheLinkHasSetUp_Stays_AndThePlanSaysWhatToDelete()
    {
        var own = Healthy.WithHost((HostWithNat with { NatNetworks = [] }).WithNat("LabManager-NAT", "192.168.100.0/24"));

        Assert.Equal("'lab1-GW1' still reaches the internet through this host, because this link has set that up. If nothing else needs that, delete the address 192.168.100.1/24 of " +
                     "this host and the NAT network 'LabManager-NAT' on the Networks page, and the default gateway in 'lab1-GW1'.", WayOutIn(Plan(own, WithWayOut)));
        Assert.Equal(Plan(own).Changing(), Plan(own, WithWayOut).Changing());

        // Other labs share the NAT by now.
        Assert.Contains("and 192.168.100.0/24 from the range of the NAT network 'LabManager-NAT' on the Networks page", WayOutIn(Plan(Healthy, WithWayOut)));

        // It was there before the link.
        Assert.Null(WayOutIn(Plan(own)));
    }

    [Fact]
    public void AWayOutThatSomebodyHasTakenAway_IsNotNamed_AndNeitherIsAPartOfIt()
    {
        var withoutNat = Healthy.WithHost(HostWithNat with { NatNetworks = [] });
        Assert.Equal("This link has set up a way to the internet for 'lab1-GW1', and a part of it stays. If nothing else needs that, delete the address 192.168.100.1/24 of this host " +
                     "on the Networks page, and the default gateway in 'lab1-GW1'.", WayOutIn(Plan(withoutNat, WithWayOut)));

        var gone = Healthy.WithHost(Host.WithSwitch("lab1", null) with { Machines = HostWithNat.Machines }).With((GatewayMachineFacts m) => m with { DefaultGateway = null });
        Assert.Null(WayOutIn(Plan(gone, WithWayOut)));

        var withoutMachine = Healthy.WithHost(HostWithNat with { Machines = [OnHost(Dc)] }) with { Machine = Reading.Unknown<GatewayMachineFacts>("'lab1-GW1' does not exist on this host.") };
        Assert.StartsWith("This link has set up a way to the internet for 'lab1-GW1', and a part of it stays.", WayOutIn(Plan(withoutMachine, WithWayOut)));
        Assert.DoesNotContain("default gateway", WayOutIn(Plan(withoutMachine, WithWayOut)));
    }

    [Fact]
    public void AWayOutThatAnotherLinkNeeds_GoesToThatLink()
    {
        LinkRecord Other(MachineRef gateway) => KnownLink with { Link = Link with { Id = Guid.NewGuid(), Name = "lab1 to spoke", HyperV = Link.HyperV with { Gateway = gateway } }, Owned = [] };

        var sameMachine = Other(ScriptSandbox.Machine);
        var plan = Plan(Healthy, WithWayOut, sameMachine);
        Assert.Null(WayOutIn(plan));
        Assert.Equal(WayOutOfTheLink, Assert.IsType<SaveLink>(plan.Payload().Operations[$"link:{sameMachine.Link.Id:N}"]).Record.Owned);

        // Another machine of the lab needs the NAT and the address of the host, but not the default gateway of this one.
        var sameLab = Other(Dc);
        plan = Plan(Healthy, WithWayOut, sameLab);
        Assert.Equal(WayOutOfTheLink.Take(2), Assert.IsType<SaveLink>(plan.Payload().Operations[$"link:{sameLab.Link.Id:N}"]).Record.Owned);
        Assert.EndsWith("If nothing else needs that, delete the default gateway in 'lab1-GW1'.", WayOutIn(plan));
    }

    [Fact]
    public void WhatSomethingElseMadeUnderTheSameName_IsNotDeleted_AndThePlanSaysWhatItCosts()
    {
        var foreign = new Dictionary<string, string>();
        var facts = Healthy.With((ConnectionFacts c) => c with { Tags = foreign }).With((LocalGatewayFacts l) => l with { Tags = foreign }).With((GatewayFacts g) => g with { Tags = foreign });

        var plan = Plan(facts);

        Assert.DoesNotContain(plan.Changing(), id => id.StartsWith("azure:"));
        Assert.Contains("The connection 'cn-lab1' stays, because it does not carry the tag lab-manager-link, so something else made it.", plan.Warnings);
        Assert.Contains(plan.Warnings, w => w.StartsWith("The local network gateway 'lgw-lab1' stays"));
        Assert.Contains(plan.Warnings, w => w.StartsWith("The VPN gateway 'vpngw-hub' does not carry the tag") && w.Contains("29.93 USD"));

        // An address that nothing uses costs as much as one in use.
        var used = Plan(Healthy with { Gateway = Reading.Of<GatewayFacts>(null), PublicIp = Reading.Of(Healthy.PublicIp.Value! with { UsedBy = "/x/loadBalancers/lb1/y" }) });
        Assert.Contains(used.Warnings, w => w.Contains("'pip-vpngw-hub' stays, because something else uses it by now. It keeps costing about 3.65 USD a month."));
    }

    [Fact]
    public void AGatewayThatWasThereBefore_Stays_AndThePlanSaysWhatItCosts()
    {
        var plan = Plan(Healthy, KnownLink with { Owned = [.. KnownLink.Owned.Where(o => o.Kind != OwnedKind.AzureSubnet && o.Id != Hub.Gateway && o.Id != Hub.PublicIp)] });

        Assert.DoesNotContain(plan.Changing(), id => id is "azure:delete:vpn-gateway" or "azure:delete:public-ip-address" or "azure:delete:subnet");
        Assert.Contains("The VPN gateway 'vpngw-hub' was there before this link, so it stays. It keeps costing about 29.93 USD a month with its public IP address.", plan.Warnings);
        Assert.DoesNotContain("Saves", plan.Summary);
    }

    [Fact]
    public void AGatewayThatAnotherLinkUses_GoesToThatLink()
    {
        var other = KnownLink with
        {
            Link = Link with { Id = Guid.NewGuid(), Name = "lab9 to hub", Azure = Link.Azure with { ConnectionId = Hub.Connection + "-9" } }, Owned = [new(OwnedKind.AzureResource, Hub.Connection + "-9")],
        };
        var facts = Healthy with { OtherLinks = [new OtherLinkFacts { ConnectionId = Hub.Connection + "-9", Name = "cn-lab9" }] };

        var plan = Plan(facts, null, other);

        var handed = Assert.IsType<SaveLink>(plan.Payload().Operations[$"link:{other.Link.Id:N}"]);
        Assert.True(handed.Record.Owns(OwnedKind.AzureResource, Hub.Gateway) && handed.Record.Owns(OwnedKind.AzureResource, Hub.PublicIp) && handed.Record.Owns(OwnedKind.AzureResource, Hub.Connection + "-9"));
        Assert.Equal(other.ChangedAt, handed.BasedOn);
        Assert.Equal("lab9 to hub", Assert.IsType<MarkResources>(plan.Payload().Operations["azure:mark"]).Mark);
        Assert.DoesNotContain("azure:delete:vpn-gateway", plan.Changing());

        // Nobody in Lab Manager's list uses it, but someone does. The mark goes, so it does not name a link that is gone.
        var stranger = Plan(facts);
        Assert.Contains(stranger.Warnings, w => w.Contains("is still used by 'cn-lab9', so it stays") && w.Contains("29.93 USD"));
        Assert.Null(Assert.IsType<MarkResources>(stranger.Payload().Operations["azure:mark"]).Mark);
    }

    [Fact]
    public void PointToSiteUsers_KeepTheGateway()
    {
        var plan = Plan(Healthy.With((GatewayFacts g) => g with { HasPointToSite = true }));

        Assert.DoesNotContain("azure:delete:vpn-gateway", plan.Changing());
        Assert.Contains(plan.Warnings, w => w.Contains("point-to-site"));
    }

    [Fact]
    public void WhatSomeoneElseChanged_IsLeftAlone()
    {
        var link = Link with
        {
            Names = new NameResolution { Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")])], AzureAdapters = [new AzureAdapterDns(WebAdapter, [A("192.168.100.10")])] },
        };
        var known = KnownLink with
        {
            Link = link, Owned = [new(OwnedKind.LabForwarder, "azure.contoso.com", Dc, Set: "10.0.1.5"), new(OwnedKind.AzureAdapterDns, WebAdapter, Value: "", Set: "192.168.100.10,168.63.129.16")],
        };
        var facts = (Healthy with { LabMachines = [DcFacts with { Forwarders = [new ForwarderFacts("azure.contoso.com", ["10.0.1.77"])] }] })
            .With((AccessFacts a) => a with { Adapters = [new AzureAdapterFacts { Id = WebAdapter, Name = "nic-web1", SubnetId = "s", DnsServers = ["10.0.1.77"] }] });

        var plan = Plan(facts, known);

        Assert.Equal(["link:leaving", "link"], plan.Changing());
        Assert.Contains(plan.Warnings, w => w.Contains("keeps its forwarder for azure.contoso.com, because it was changed"));
        Assert.Contains(plan.Warnings, w => w.Contains("keeps its DNS servers 10.0.1.77"));
    }

    [Fact]
    public void AnInterfaceThatSomebodyHasDeleted_StillLeavesItsPing()
    {
        var deleted = Healthy.With((GatewayMachineFacts m) => m with { Interfaces = [] });
        var step = $"remove:interface:{ScriptSandbox.Machine.Id:N}";

        Assert.Equal("Delete the task in 'lab1-GW1' that sends a ping into the tunnel", Plan(deleted).Steps.Single(s => s.Id == step).Title);
        Assert.DoesNotContain(step, Plan(deleted.With((GatewayMachineFacts m) => m with { Pings = [] })).Changing());
    }

    // ---- what cannot be reached ----

    [Fact]
    public void AMachineThatIsGone_NeedsNothing_AndOneThatIsOffIsNamed()
    {
        var gone = Plan(Healthy.WithHost(HostWithNat with { Parts = HostNetworkParts.Machines, Machines = [] }) with
        {
            Machine = Reading.Unknown<GatewayMachineFacts>("'lab1-GW1' does not exist on this host."), LabMachines = [],
        });
        Assert.DoesNotContain(CapabilityArea.Guests, gone.Areas);
        Assert.DoesNotContain(gone.Warnings, w => w.Contains("lab1"));

        var off = Plan(Healthy with
        {
            Machine = Reading.Unknown<GatewayMachineFacts>("'lab1-GW1' is not running (Off)."), LabMachines = [DcFacts with { NotRead = "It is not running." }],
        });
        Assert.DoesNotContain(CapabilityArea.Guests, off.Areas);
        Assert.Contains(off.Warnings, w => w.StartsWith("'lab1-GW1' keeps the VPN interface 'Azure-hub'. 'lab1-GW1' is not running (Off)."));
        Assert.Contains(off.Warnings, w => w.StartsWith("'lab1-DC1' keeps its routes to Azure. It is not running."));
        Assert.Contains("azure:delete:vpn-gateway", off.Changing());
    }

    [Fact]
    public void ARouteOrRuleThatCannotBeRead_IsNamed_ButAMachineMustNotLoseItsDnsServers()
    {
        var route = new OwnedItem(OwnedKind.AzureRoute, $"{SimulatedAzure.Id("routeTables", "rt-web")}/routes/to-lab", Value: "192.168.100.0/24");
        var rule = new OwnedItem(OwnedKind.AzureSecurityRule, $"{SimulatedAzure.Id("networkSecurityGroups", "nsg-web")}/securityRules/from-lab");
        var dns = new OwnedItem(OwnedKind.AzureAdapterDns, WebAdapter, Value: "10.0.1.9", Set: "192.168.100.10,168.63.129.16");
        var unread = Healthy.With((AccessFacts a) => a with { NotRead = ["The signed-in account has no permission for this."] });
        LinkRecord With(params OwnedItem[] more) => KnownLink with { Owned = [.. KnownLink.Owned, .. more] };

        var plan = Plan(unread, With(route, rule));
        Assert.Empty(plan.Blockers);
        Assert.Contains("The route 'to-lab' stays in Azure as it is, because it could not be read. The signed-in account has no permission for this.", plan.Warnings);
        Assert.Contains(plan.Warnings, w => w.StartsWith("The rule 'from-lab' stays"));

        // Without the tunnel, it would ask DNS servers that it cannot reach, and nobody would know the earlier ones.
        Assert.Contains("'nic-web1'", Assert.Single(Plan(unread, With(dns)).Blockers));

        // When no subnet uses the table any more, the route can still be there. The step looks first.
        Assert.Contains("remove:route:rt-web:to-lab", Plan(Healthy, With(route)).Changing());
    }

    [Fact]
    public void AnAzureEndThatCannotBeRead_BlocksTheRemoval_BecauseItCostsMoney()
    {
        var plan = Plan(Healthy with { Gateway = Reading.Unknown<GatewayFacts>("Sign in to Azure first."), PublicIp = Reading.Unknown<PublicIpFacts>("Sign in to Azure first.") });

        Assert.Contains("Sign in to Azure first.", Assert.Single(plan.Blockers));
    }

    // ---- changing a link ----

    /// <summary>Links lab1 and lab2, and returns the only machine of lab2.</summary>
    private async Task<SimulatedMachine> LinkBothLabsAsync()
    {
        await _world.LinkedAsync();
        var client = new SimulatedMachine(new MachineRef(Guid.NewGuid(), "lab2-SRV1", "lab2"), IdOf("switch lab2"), "192.168.110.10/24") { DefaultGateway = "192.168.110.1" };
        _world.Machines.Add(client);
        _world.Network = _world.Network.WithSwitch("lab2", "192.168.110.1/24");
        var both = Link with { Labs = ["lab1", "lab2"], HyperV = Link.HyperV with { Networks = [LabRange, P("192.168.110.0/24")] } };
        Assert.True((await _world.RunAsync(await _world.PlanAsync(both))).Succeeded);
        return client;
    }

    [Fact]
    public async Task ALabThatLeavesTheLink_TakesItsRoutesAndTheAdapterWithIt()
    {
        var client = await LinkBothLabsAsync();

        var plan = await _world.PlanAsync(Link);
        var result = await _world.RunAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["link", "azure:local-gateway", "remove:adapter:lab2", $"remove:routes:{client.Ref.Id:N}:192.168.110.253", "link:done", "machine:connect"], plan.Changing());
        Assert.Single(_world.Gateway.Adapters);
        Assert.Empty(_world.Gateway.RememberedAddresses);
        Assert.Empty(client.Routes);
        Assert.Equal("192.168.100.4", _world.Dc.Routes["10.0.0.0/16"]);
        Assert.False((await _world.PlanAsync(Link)).HasChanges);
    }

    [Fact]
    public async Task AChangeThatStopped_StillKnowsWhatItHadToRemove()
    {
        var client = await LinkBothLabsAsync();
        _world.BeforeScript = script => { if (script == "lab2-SRV1 RemoveRoute") throw new GuestException(GuestErrorCode.Timeout, "It did not answer in time."); };
        Assert.Contains("It did not answer in time.", (await _world.RunAsync(await _world.PlanAsync(Link))).Error);
        _world.BeforeScript = null;
        var entry = Assert.Single((await _world.Service.ListAsync(default)).Links);
        Assert.True(entry.IsUnfinished);

        var rest = await _world.RunAsync(await _world.Service.PlanFinishAsync(entry, null, default));

        Assert.True(rest.Succeeded, rest.Error);
        Assert.Empty(client.Routes);
        Assert.DoesNotContain(_world.Links[Link.Id].Owned, o => o.Machine == client.Ref || o.Kind == OwnedKind.MachineAdapter);
        Assert.False(Assert.Single((await _world.Service.ListAsync(default)).Links).IsUnfinished);
    }

    [Fact]
    public async Task WhatCannotBeReachedNow_StaysWrittenDown_UntilAPlanCanRemoveIt()
    {
        var client = await LinkBothLabsAsync();
        client.Unreachable = "No credential is stored.";

        var plan = await _world.PlanAsync(Link);
        Assert.Contains(plan.Warnings, w => w.StartsWith("'lab2-SRV1' keeps its routes to Azure."));
        Assert.True((await _world.RunAsync(plan)).Succeeded);
        Assert.Contains(_world.Links[Link.Id].Owned, o => o.Kind == OwnedKind.MachineRoute && o.Machine == client.Ref);

        client.Unreachable = null;
        Assert.True((await _world.RunAsync(await _world.PlanAsync(Link))).Succeeded);
        Assert.Empty(client.Routes);
        Assert.False((await _world.PlanAsync(Link)).HasChanges);
    }

    [Fact]
    public async Task TheDomainController_CanTakeOverAsTheGatewayMachine_AndForwardsNames()
    {
        await _world.LinkedAsync();
        var wanted = Link with { HyperV = Link.HyperV with { Gateway = Dc }, Names = new NameResolution { Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")])] } };

        var result = await _world.RunAsync(await _world.PlanAsync(wanted));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["10.0.1.5"], _world.Dc.Forwarders["azure.contoso.com"]);
        Assert.Equal("192.168.100.10", _world.Gateway.Routes["10.0.0.0/16"]);

        // The route it had as a lab machine would send everything back to the old gateway machine.
        Assert.Empty(_world.Dc.Routes);
        Assert.False((await _world.PlanAsync(wanted)).HasChanges);
    }

    [Fact]
    public async Task AnotherGatewayMachine_TakesOver_AndTheOldOneLosesItsInterfaceBeforeTheNewOneDials()
    {
        await _world.LinkedAsync();
        var second = new SimulatedMachine(new MachineRef(Guid.NewGuid(), "lab1-GW2", "lab1"), IdOf("switch lab1"), "192.168.100.5/24");
        _world.Machines.Add(second);

        var plan = await _world.PlanAsync(Link with { HyperV = Link.HyperV with { Gateway = second.Ref } });
        var result = await _world.RunAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(_world.Gateway.Interfaces);
        Assert.Equal(Arm.Keys[Hub.Connection], second.Interfaces["Azure-hub"].Key);
        Assert.Equal("192.168.100.5", _world.Dc.Routes["10.0.0.0/16"]);
        Assert.Equal(["machine:connect"], plan.Changing().TakeLast(1));
    }

    [Fact]
    public void AnotherGatewayMachine_KeepsTheNatOfTheLab_AndOnlyTheOldDefaultGatewayIsNamed()
    {
        var facts = Healthy.With((GatewayMachineFacts m) => m with { Machine = Dc, Interfaces = [], Adapters = [m.Adapters[0] with { Addresses = [Ipv4HostAddress.Parse("192.168.100.10/24")] }] });

        var plan = LinkPlanner.Plan(Request(facts, WithWayOut, Link with { HyperV = Link.HyperV with { Gateway = Dc } }));

        Assert.EndsWith("If nothing else needs that, delete the default gateway in 'lab1-GW1'.", WayOutIn(plan));
        Assert.Equal(WayOutOfTheLink.Take(2), Assert.IsType<SaveLink>(plan.Payload().Operations["link:done"]).Record.Owned.Where(o => o.Kind == OwnedKind.WayOut));
    }
}
