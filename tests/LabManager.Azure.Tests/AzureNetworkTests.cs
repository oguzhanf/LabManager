using System.ClientModel.Primitives;
using System.Text.Json.Nodes;
using Azure.ResourceManager.Network;
using Azure.ResourceManager.PrivateDns;
using LabManager.App.SampleData;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Networking;
using LabManager.Azure.Prices;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.Azure.Tests;

/// <summary>
/// Network plans against the sample subscription: "hub" (10.10.0.0/16) has a gateway, a Bastion host and a NAT gateway, and is
/// peered with the lab network "azlab1" (10.20.0.0/16), whose subnets have machines in them.
/// </summary>
public sealed class AzureNetworkTests
{
    private static readonly string Hub = InMemoryArm.Id("rg-hub", ArmTypes.VirtualNetworks, "hub");
    private static readonly string Lab = InMemoryArm.Id("azlab1", ArmTypes.VirtualNetworks, "azlab1");
    private static readonly string LabGroup = InMemoryArm.Id("azlab1", ArmTypes.SecurityGroups, "nsg");
    private static readonly string HubGroup = InMemoryArm.Id("rg-hub", ArmTypes.SecurityGroups, "nsg-shared");
    private static readonly string HubNat = InMemoryArm.Id("rg-hub", ArmTypes.NatGateways, "nat-hub");
    private static readonly string HubRoutes = InMemoryArm.Id("rg-hub", ArmTypes.RouteTables, "rt-shared");
    private static readonly string Zone = InMemoryArm.Id("rg-hub", ArmTypes.PrivateZones, "cloud.contoso.com");
    private static readonly AzurePlace NewPlace = new("rg-new", "westeurope");

    private readonly InMemoryArm _azure = SampleAzure.Create();
    private readonly FakeAzureSession _session;
    private readonly AzureNetworkPlans _plans;

    public AzureNetworkTests()
    {
        _session = new FakeAzureSession(_azure);
        _plans = new AzureNetworkPlans(_session, new AzureLimits(_session), new AzurePrices(new SamplePrices()));
    }

    private Task<PlanResult> ApplyAsync(ChangePlan plan) => new PlanRunner(new FixedAccess()).RunAsync(
        plan, new PlanApproval(plan.Id, plan.ConfirmationName), new ArmPlanExecutor(_session, client => new ArmApi(client, (_, _) => Task.CompletedTask)));

    /// <summary>Applies a plan, and makes sure that a second run finds nothing left to do.</summary>
    private async Task DoAsync(ChangePlan plan)
    {
        Assert.Empty(plan.Blockers);
        Assert.NotEmpty(plan.Steps);
        var result = await ApplyAsync(plan);
        Assert.True(result.Succeeded, result.Error);

        // What was created here and deleted later in the same plan would be missing again.
        Assert.All((await ApplyAsync(plan)).Steps, s => Assert.Equal(StepStatus.AlreadyApplied, s.Status));
    }

    private async Task<AzureInventory> ReadAsync() => await AzureReader.ReadAsync(new ArmApi(_session.GetArmClient()), _session.Current);

    private async Task<AzureNetwork> NetworkAsync(string id) => (await ReadAsync()).Networks.Single(n => ArmId.Same(n.Id, id));

    private static string Subnet(string network, string name) => $"{network}/subnets/{name}";

    private static AzureNetworkDraft NewNetwork(string space = "10.40.0.0/16", params SubnetDraft[] subnets) =>
        new() { Name = "vnet-new", Place = NewPlace, AddressSpace = [space], Subnets = subnets };

    private static RuleDraft Rdp(params string[] sources) => new() { Name = "allow-rdp", Priority = 300, Sources = sources, Ports = ["3389"] };

    // ---- Virtual networks and subnets ----

    [Fact]
    public async Task ANewNetwork_HasSubnetsWithACommonWayOut_AndSaysWhatItCosts()
    {
        var plan = await _plans.SaveNetworkAsync(NewNetwork(subnets: [new() { Name = "servers", Prefix = "10.40.1.0/24" }, new() { Name = "GatewaySubnet", Prefix = "10.40.255.0/27" }]) with { HasNatGateway = true });

        Assert.Equal(["Resource group", "Public IP address", "NAT gateway", "Virtual network", "Subnet", "Subnet"], plan.Steps.Select(s => s.Resource.Kind));
        Assert.Equal(["NAT gateway 'nat-vnet-new'", "Public IP address 'pip-nat-vnet-new'"], plan.Cost!.Lines.Select(l => l.Item).Order());
        Assert.Empty(plan.Warnings);

        await DoAsync(plan);

        var network = (await ReadAsync()).Networks.Single(n => n.Name == "vnet-new");
        var servers = network.Subnets.Single(s => s.Name == "servers");
        Assert.Equal(("nat-vnet-new", false), (ArmId.NameOf(servers.NatGatewayId!), servers.DefaultOutboundAccess));
        Assert.Null(network.Subnets.Single(s => s.Name == "GatewaySubnet").NatGatewayId); // Azure does not support it there
    }

    [Fact]
    public async Task ASubnetWithoutAWayOut_SaysWhatThatMeans()
    {
        var plan = await _plans.SaveSubnetAsync(Hub, new SubnetDraft { Name = "quiet", Prefix = "10.10.7.0/24" });

        Assert.Contains("Windows cannot activate", Assert.Single(plan.Warnings));
        Assert.Contains("251 addresses", plan.Steps[0].Changes[0].After); // Azure keeps five
    }

    [Fact]
    public async Task ChangingANetwork_KeepsWhatTheAppDoesNotKnow()
    {
        var plan = await _plans.SaveNetworkAsync(AzureNetworkDraft.From(await NetworkAsync(Hub)) with { DnsServers = ["10.10.1.4"] });
        Assert.Contains(plan.Warnings, w => w.Contains("168.63.129.16") && w.Contains("VPN gateway"));

        // Hybrid links adds a subnet between the review and the change.
        _azure.Add(Subnet(Hub, "added-later"), """{"properties":{"addressPrefix":"10.10.9.0/24"}}""");
        await DoAsync(plan);

        var hub = await NetworkAsync(Hub);
        Assert.Equal(["10.10.1.4"], hub.DnsServers);
        Assert.Equal(["AzureBastionSubnet", "GatewaySubnet", "added-later", "shared"], hub.Subnets.Select(s => s.Name).Order(StringComparer.Ordinal));
        Assert.Single(hub.Peerings);
    }

    [Fact]
    public async Task APeeredNetwork_LearnsTheNewRanges()
    {
        var draft = AzureNetworkDraft.From(await NetworkAsync(Hub)) with { AddressSpace = ["10.10.0.0/16", "10.11.0.0/16"] };
        var plan = await _plans.SaveNetworkAsync(draft);

        Assert.Equal(["update", "sync"], plan.Steps.Select(s => s.Id.Split(':')[0]));
        Assert.Equal("azlab1Tohub", plan.Steps[1].Resource.Name); // the copy of the ranges is on the other side
        await DoAsync(plan);

        Assert.All((await ReadAsync()).Networks.SelectMany(n => n.Peerings), p => Assert.True(p.IsInSync));
    }

    [Theory]
    [InlineData("10.20.0.0/17", "10.20.128.0/17", "overlaps 10.20.0.0/16 of 'azlab1'")]
    [InlineData("10.10.1.0/24", null, "The subnet 'GatewaySubnet' (10.10.255.0/27) would be outside")]
    [InlineData("10.10.0.5/16", null, "is an address in a network")]
    [InlineData("169.254.0.0/16", null, "addresses that Azure does not allow")]
    public async Task ARangeThatDoesNotWork_IsRefusedBeforeTheReview(string first, string? second, string expected)
    {
        var plan = await _plans.SaveNetworkAsync(AzureNetworkDraft.From(await NetworkAsync(Hub)) with { AddressSpace = second is null ? [first] : ["10.10.0.0/16", first, second] });

        Assert.Contains(plan.Blockers, b => b.Contains(expected));
    }

    [Fact]
    public async Task ARangeThatIsInUseElsewhere_IsAWarning_AndSoIsWhatWasNotCompared()
    {
        var lab = new AddressClaim { Network = "switch:lab1", Range = Ipv4Prefix.Parse("192.168.100.0/24"), Owner = "lab 'lab1'" };
        var addresses = new AddressPlan([new AddressContribution { Claims = [lab] }], ["The networks of Hybrid links are missing."]);

        var plan = await _plans.SaveNetworkAsync(NewNetwork("192.168.0.0/16"), addresses);

        Assert.Empty(plan.Blockers);
        Assert.Contains(plan.Warnings, w => w.Contains("lab 'lab1'") && w.Contains("192.168.100.0/24"));
        Assert.Contains(plan.Warnings, w => w.Contains("The networks of Hybrid links are missing."));
        Assert.Contains("not a private range", Assert.Single((await _plans.SaveNetworkAsync(NewNetwork("9.0.0.0/16"))).Warnings));
    }

    [Fact]
    public async Task WhatIsInUse_CannotBeDeletedOrMoved()
    {
        Assert.Contains("virtual machine 'azlab1-CL1'", Assert.Single((await _plans.DeleteSubnetAsync(Subnet(Lab, "clients"))).Blockers));

        var move = await _plans.SaveSubnetAsync(Lab, SubnetDraft.From((await NetworkAsync(Lab)).Subnets.Single(s => s.Name == "clients")) with { Prefix = "10.20.9.0/24" });
        Assert.Contains("in use: virtual machine 'azlab1-CL1'", Assert.Single(move.Blockers));

        var hub = await _plans.DeleteNetworkAsync(Hub);
        Assert.Equal(2, hub.Blockers.Count);
        Assert.Contains(hub.Blockers, b => b.Contains("VPN gateway 'vpngw-hub'"));
    }

    [Fact]
    public async Task ANetworkGoes_WithWhatOthersKeepOfIt()
    {
        await DoAsync(await _plans.SaveNetworkAsync(NewNetwork(subnets: new SubnetDraft { Name = "servers", Prefix = "10.40.1.0/24" })));
        var id = ArmId.Of(InMemoryArm.Subscription, "rg-new", ArmTypes.VirtualNetworks, "vnet-new");
        await DoAsync(await _plans.ConnectAsync(new PeeringDraft(Hub, id)));
        await DoAsync(await _plans.LinkZoneAsync(Zone, new ZoneLinkDraft(id, RegistersMachines: false)));

        var plan = await _plans.DeleteNetworkAsync(id);

        Assert.Equal(["DNS zone link", "Peering", "Virtual network"], plan.Steps.Select(s => s.Resource.Kind));
        Assert.Equal("vnet-new", plan.ConfirmationName);
        await DoAsync(plan);
        Assert.DoesNotContain((await NetworkAsync(Hub)).Peerings, p => ArmId.Same(p.RemoteNetworkId, id));
    }

    [Fact]
    public async Task PartsOfASubnet_HaveToFit()
    {
        var gateway = await _plans.SaveSubnetAsync(Hub, SubnetDraft.From((await NetworkAsync(Hub)).Subnets.Single(s => s.Name == "GatewaySubnet")) with { SecurityGroupId = HubGroup });
        Assert.Contains("Azure does not support a network security group on the subnet 'GatewaySubnet'", Assert.Single(gateway.Blockers));

        var lab = await _plans.SaveSubnetAsync(Lab, SubnetDraft.From((await NetworkAsync(Lab)).Subnets.Single(s => s.Name == "clients")) with { NatGatewayId = HubNat });
        Assert.Contains("serves the network 'hub', and one gateway cannot serve two", Assert.Single(lab.Blockers));
    }

    [Fact]
    public async Task PartsOfASubnet_CanBeTakenAway()
    {
        var plan = await _plans.SaveSubnetAsync(Hub, SubnetDraft.From((await NetworkAsync(Hub)).Subnets.Single(s => s.Name == "shared")) with { NatGatewayId = null, RouteTableId = null });

        Assert.Contains("cannot reach the internet", Assert.Single(plan.Warnings));
        await DoAsync(plan);

        var shared = (await NetworkAsync(Hub)).Subnets.Single(s => s.Name == "shared");
        Assert.Equal((null, null, HubGroup), (shared.NatGatewayId, shared.RouteTableId, shared.SecurityGroupId));
    }

    // ---- Security rules ----

    [Fact]
    public async Task NoChange_OpensAManagementPortToEveryone()
    {
        _azure.Add($"{HubGroup}/securityRules/deny-rdp", """{"properties":{"priority":100,"direction":"Inbound","access":"Deny","protocol":"*","sourceAddressPrefix":"*","sourcePortRange":"*","destinationAddressPrefix":"*","destinationPortRange":"3389"}}""");
        _azure.Add($"{HubGroup}/securityRules/allow-all", """{"properties":{"priority":4000,"direction":"Inbound","access":"Allow","protocol":"*","sourceAddressPrefix":"*","sourcePortRange":"*","destinationAddressPrefix":"*","destinationPortRange":"3389"}}""");

        var open = new[]
        {
            await _plans.SaveRuleAsync(LabGroup, Rdp("*")),
            await _plans.SaveRuleAsync(LabGroup, Rdp("Internet") with { Ports = ["3000-4000"], Protocol = "*" }),
            await _plans.SaveRuleAsync(LabGroup, Rdp("0.0.0.0/1", "128.0.0.0/1")),
            await _plans.DeleteRuleAsync($"{HubGroup}/securityRules/deny-rdp"),
            await _plans.CreateSecurityGroupAsync(new SecurityGroupDraft("nsg-new", NewPlace) { Rules = [Rdp("*")] }),
        };

        Assert.All(open, p => Assert.Contains("everyone on the internet try passwords on port 3389 (Remote Desktop)", Assert.Single(p.Blockers)));
        Assert.Empty((await _plans.SaveRuleAsync(LabGroup, Rdp("203.0.113.10"))).Blockers);
        Assert.Empty((await _plans.SaveRuleAsync(LabGroup, Rdp("*") with { Ports = ["8443"] })).Blockers); // a web server may be public
    }

    [Fact]
    public async Task ANewRule_IsShownInWords_AndWithoutWhatIsEmpty()
    {
        var changes = Assert.Single((await _plans.SaveRuleAsync(HubGroup, Rdp("203.0.113.10"))).Steps).Changes;

        Assert.Equal(["Action", "Ports", "From", "To", "Priority"], changes.Select(c => c.Name));
        Assert.Equal("Every machine behind the group", changes[3].After);
    }

    [Fact]
    public void AFormSaysAtOnce_ThatARuleIsTooOpen()
    {
        Assert.Contains("Port 22 (SSH), 3389 (Remote Desktop) must not be open to everyone", NetworkRules.CheckExposure(Rdp("Internet") with { Ports = ["22", "3000-4000"] }));

        Assert.Null(NetworkRules.CheckExposure(Rdp("203.0.113.10")));
        Assert.Null(NetworkRules.CheckExposure(Rdp("*") with { Allows = false }));
        Assert.Null(NetworkRules.CheckExposure(Rdp("*") with { Ports = ["443"] }));
    }

    [Fact]
    public async Task ASubnet_DoesNotGetAGroupThatLetsEveryoneIn()
    {
        _azure.Add($"{HubGroup}/securityRules/open", """{"properties":{"priority":100,"direction":"Inbound","access":"Allow","protocol":"Tcp","sourceAddressPrefix":"*","sourcePortRange":"*","destinationAddressPrefix":"*","destinationPortRange":"22"}}""");

        Assert.Contains("port 22 (SSH)", Assert.Single((await _plans.SaveSubnetAsync(Hub, new SubnetDraft { Name = "new", Prefix = "10.10.7.0/24", NatGatewayId = HubNat, SecurityGroupId = HubGroup })).Blockers));
    }

    [Fact]
    public async Task ARule_CanChangeFromOneAddressToSeveral_AndBack()
    {
        await DoAsync(await _plans.SaveRuleAsync(LabGroup, Rdp("203.0.113.10")));

        foreach (var sources in new string[][] { ["203.0.113.10", "203.0.113.64/26"], ["203.0.113.99"] })
        {
            var rule = (await ReadAsync()).SecurityGroups.Single(g => g.Name == "nsg").Rules.Single(r => r.Name == "allow-rdp");
            var plan = await _plans.SaveRuleAsync(LabGroup, RuleDraft.From(rule) with { Sources = sources });
            Assert.Equal("From", Assert.Single(Assert.Single(plan.Steps).Changes).Name);
            await DoAsync(plan);
            Assert.Equal(sources, (await ReadAsync()).SecurityGroups.Single(g => g.Name == "nsg").Rules.Single(r => r.Name == "allow-rdp").Sources);
        }
    }

    [Fact]
    public async Task WhoMayConnectToALab_IsChangedInOneStep()
    {
        var plan = await _plans.LimitAccessAsync(LabGroup, ["203.0.113.77"]);

        Assert.Equal("NecessaryPorts", Assert.Single(plan.Steps).Resource.Name); // not the rule for a web server
        Assert.Contains("part of the lab 'azlab1'", Assert.Single(plan.Warnings));
        await DoAsync(plan);

        Assert.Equal(["203.0.113.77"], SecurityRules.WhoCanReach([(await ReadAsync()).SecurityGroups.Single(g => g.Name == "nsg")], 3389));
        Assert.Contains("up to /16", Assert.Single((await _plans.LimitAccessAsync(LabGroup, ["203.0.0.0/8"])).Blockers));
    }

    public static TheoryData<RuleDraft, string> BadRules => new()
    {
        { Rdp("203.0.113.10") with { Priority = 100 }, "The rule 'NecessaryPorts' already has the priority 100" },
        { Rdp("203.0.113.10") with { Priority = 50 }, "from 100 to 4096" },
        { Rdp("203.0.113.10") with { Name = "necessaryports" }, "There is already a rule 'NecessaryPorts'" },
        { Rdp("203.0.113.10") with { Ports = ["70000"] }, "'70000' is not a port" },
        { Rdp("203.0.113.10") with { Ports = ["20-10"] }, "'20-10' is not a port" },
        { Rdp("203.0.113.300"), "'203.0.113.300' is not an address" },
        { Rdp("VirtualNetwork", "203.0.113.10"), "Use a rule of its own for VirtualNetwork" },
        { Rdp() , "at least one source" },
        { Rdp("203.0.113.10") with { Protocol = "Icmp" }, "ICMP has no ports" },
    };

    [Theory]
    [MemberData(nameof(BadRules))]
    public async Task ARuleAzureWouldRefuse_IsExplained(RuleDraft rule, string expected) =>
        Assert.Contains((await _plans.SaveRuleAsync(LabGroup, rule)).Blockers, b => b.Contains(expected));

    // ---- Routes ----

    [Fact]
    public async Task Routes_CanBeAddedChangedAndDeleted_AndADefaultRouteIsAWarning()
    {
        var added = await _plans.SaveRouteAsync(HubRoutes, new RouteDraft { Name = "all", Prefix = "0.0.0.0/0", NextHop = "VirtualAppliance", NextHopAddress = "10.10.1.4" });
        Assert.Contains("the machines lose the internet", Assert.Single(added.Warnings));
        await DoAsync(added);

        var route = (await ReadAsync()).RouteTables.Single().Routes.Single(r => r.Name == "all");
        await DoAsync(await _plans.SaveRouteAsync(HubRoutes, RouteDraft.From(route) with { Prefix = "10.60.0.0/16", NextHop = "None" }));
        route = (await ReadAsync()).RouteTables.Single().Routes.Single(r => r.Name == "all");
        Assert.Equal(("10.60.0.0/16", "None", null), (route.Prefix, route.NextHop, route.NextHopAddress));

        await DoAsync(await _plans.DeleteRouteAsync(route.Id));
        Assert.Contains("already leads to 192.168.100.0/24", Assert.Single((await _plans.SaveRouteAsync(HubRoutes, new RouteDraft { Name = "x", Prefix = "192.168.100.0/24", NextHop = "None" })).Blockers));
        Assert.Contains("Subnets of 'hub' use it: shared", Assert.Single((await _plans.DeleteRouteTableAsync(HubRoutes)).Blockers));
    }

    // ---- Peerings ----

    private async Task<string> AddNetworkAsync(string space = "10.40.0.0/16")
    {
        await DoAsync(await _plans.SaveNetworkAsync(NewNetwork(space)));
        return ArmId.Of(InMemoryArm.Subscription, "rg-new", ArmTypes.VirtualNetworks, "vnet-new");
    }

    [Fact]
    public async Task ConnectingTwoNetworks_MakesBothSides_AndOffersTheGatewayFirst()
    {
        var id = await AddNetworkAsync();

        var plan = await _plans.ConnectAsync(new PeeringDraft(id, Hub) { Gateway = SharedGateway.Remote });

        Assert.Equal(["hub", "vnet-new"], plan.Steps.Select(s => ArmId.NameOf(ArmId.ParentOf(s.Resource.Id!)))); // the owner of the gateway comes first
        await DoAsync(plan);
        var sides = (await ReadAsync()).Networks.SelectMany(n => n.Peerings).Where(p => p.Name.StartsWith("to-")).ToDictionary(p => p.Name);
        Assert.All(sides.Values, p => Assert.Equal("Connected", p.PeeringState));
        Assert.True(sides["to-vnet-new"].SharesItsGateway && sides["to-hub"].UsesRemoteGateway);

        // Taking it back goes the other way round.
        var back = await _plans.ChangePeeringAsync(sides["to-hub"].Id, allowsForwardedTraffic: false, SharedGateway.None);
        Assert.Equal(["to-hub", "to-vnet-new"], back.Steps.Select(s => s.Resource.Name));
        await DoAsync(back);
    }

    [Fact]
    public async Task NetworksThatCannotBeConnected_AreExplained()
    {
        var id = await AddNetworkAsync("10.20.128.0/17");

        Assert.Contains("Both networks use the same addresses: 10.20.128.0/17", Assert.Single((await _plans.ConnectAsync(new PeeringDraft(id, Lab))).Blockers));
        Assert.Contains("already have a peering", Assert.Single((await _plans.ConnectAsync(new PeeringDraft(Lab, Hub))).Blockers));
        Assert.Contains((await _plans.ConnectAsync(new PeeringDraft(id, Hub) { Gateway = SharedGateway.Local })).Blockers, b => b.Contains("'vnet-new' has no VPN gateway to share"));
    }

    [Theory]
    [InlineData("missing", "create")]
    [InlineData("deleted", "delete,create,create")]
    [InlineData("old", "sync")]
    [InlineData("alone", "delete")]
    public async Task ABrokenPeering_CanBeRepaired(string how, string steps)
    {
        var id = await AddNetworkAsync();
        await DoAsync(await _plans.ConnectAsync(new PeeringDraft(id, Hub)));
        var (here, there) = ($"{id}/virtualNetworkPeerings/to-hub", $"{Hub}/virtualNetworkPeerings/to-vnet-new");
        switch (how)
        {
            case "missing":
                _azure.Remove(there);
                _azure.Remove(here);
                _azure.Add(here, new JsonObject { ["properties"] = new JsonObject { ["remoteVirtualNetwork"] = new JsonObject { ["id"] = Hub }, ["allowForwardedTraffic"] = true } }.ToJsonString());
                break;
            case "deleted": _azure.Remove(there); break;
            case "old": _azure.Add(Hub, _azure.Get(Hub)!.ToJsonString().Replace("10.10.0.0/16\"]", "10.10.0.0/16\",\"10.12.0.0/16\"]")); break;
            case "alone": _azure.Remove(id); here = there; break;
        }

        var plan = await _plans.RepairPeeringAsync(here);
        Assert.Equal(steps, string.Join(',', plan.Steps.Select(s => s.Id.Split(':')[0])));
        await DoAsync(plan);

        Assert.All((await ReadAsync()).Networks.SelectMany(n => n.Peerings).Where(p => p.Name.StartsWith("to-")), p => Assert.Equal(("Connected", true), (p.PeeringState, p.IsInSync)));
    }

    [Fact]
    public async Task DeletingAPeering_DeletesBothSides()
    {
        var plan = await _plans.DisconnectAsync($"{Hub}/virtualNetworkPeerings/hubToazlab1");

        Assert.Equal(["azlab1Tohub", "hubToazlab1"], plan.Steps.Select(s => s.Resource.Name)); // the user of the gateway goes first
        Assert.Contains(plan.Warnings, w => w.Contains("'azlab1' also loses the VPN gateway of 'hub'"));
        await DoAsync(plan);
        Assert.Empty((await ReadAsync()).Networks.SelectMany(n => n.Peerings));
    }

    // ---- NAT gateways and Bastion hosts ----

    [Fact]
    public async Task ANatGateway_ServesTheSubnets_AndGoesWithItsAddress()
    {
        await DoAsync(await _plans.CreateNatGatewayAsync(new NatGatewayDraft("nat-lab", [Subnet(Lab, "servers"), Subnet(Lab, "clients")])));
        Assert.All((await NetworkAsync(Lab)).Subnets, s => Assert.Equal("nat-lab", ArmId.NameOf(s.NatGatewayId!)));

        var plan = await _plans.DeleteNatGatewayAsync(HubNat);
        Assert.Equal(["Subnet", "NAT gateway", "Public IP address"], plan.Steps.Select(s => s.Resource.Kind));
        Assert.Contains("Machines in 'shared' cannot reach the internet any more", Assert.Single(plan.Warnings));
        await DoAsync(plan);
        Assert.Null(_azure.Get(InMemoryArm.Id("rg-hub", ArmTypes.PublicAddresses, "pip-nat")));

        Assert.Contains("does not support a NAT gateway", Assert.Single((await _plans.CreateNatGatewayAsync(new NatGatewayDraft("nat-x", [Subnet(Hub, "GatewaySubnet")]))).Blockers));
    }

    [Fact]
    public async Task ABastionHost_GetsItsSubnetAndAddress()
    {
        var plan = await _plans.SaveBastionAsync(new BastionDraft { Name = "bas-lab", NetworkId = Lab, Tier = "Standard", AllowsNativeClients = true });

        Assert.Equal(["Subnet", "Public IP address", "Bastion host"], plan.Steps.Select(s => s.Resource.Kind));
        Assert.DoesNotContain("for machines", plan.Steps[0].Changes[0].After); // no machine can be in that subnet
        Assert.StartsWith("10.20.0.0/26", plan.Steps[0].Changes[0].After); // the first free range
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("internet"));
        await DoAsync(plan);

        var id = InMemoryArm.Id("azlab1", ArmTypes.BastionHosts, "bas-lab");
        var bigger = await _plans.SaveBastionAsync(new BastionDraft { Id = id, Name = "bas-lab", NetworkId = Lab, Tier = "Premium", Instances = 4, AllowsNativeClients = true });
        Assert.Equal([("Tier", "Standard", "Premium"), ("Instances", "2", "4")], bigger.Steps.Single().Changes.Select(c => (c.Name, c.Before!, c.After!)));
        await DoAsync(bigger);

        Assert.Contains("does not change a Bastion host from Premium to Basic", Assert.Single((await _plans.SaveBastionAsync(new BastionDraft { Id = id, NetworkId = Lab })).Blockers));
        Assert.Contains("already has the Bastion host 'bastion-hub'", Assert.Single((await _plans.SaveBastionAsync(new BastionDraft { Name = "bas2", NetworkId = Hub })).Blockers));
    }

    [Fact]
    public async Task TheFreeBastion_NeedsNothingElse()
    {
        var plan = await _plans.SaveBastionAsync(new BastionDraft { Name = "bas-lab", NetworkId = Lab, Tier = "Developer" });

        Assert.Equal("Bastion host", Assert.Single(plan.Steps).Resource.Kind);
        Assert.Equal(0, plan.Cost!.MonthlyTotal);
        await DoAsync(plan);
        Assert.Equal(Lab, (await ReadAsync()).BastionHosts.Single(b => b.Name == "bas-lab").NetworkId);
    }

    // ---- Private DNS ----

    [Fact]
    public async Task AZone_IsLinkedAndFilled()
    {
        await DoAsync(await _plans.CreateZoneAsync(new ZoneDraft("lab.contoso.com", NewPlace) { Links = [new(Lab, RegistersMachines: true)] }));
        var zone = ArmId.Of(InMemoryArm.Subscription, "rg-new", ArmTypes.PrivateZones, "lab.contoso.com");
        _azure.Answer("/privateDnsZones/lab.contoso.com/ALL$", () => new JsonObject { ["value"] = new JsonArray([.. _azure.Children(zone).Where(r => !((string)r["type"]!).EndsWith("Links"))]) }.ToJsonString());

        await DoAsync(await _plans.SaveRecordAsync(new RecordDraft { ZoneId = zone, Name = "files", Values = ["10.20.1.30"] }));
        await DoAsync(await _plans.SaveRecordAsync(new RecordDraft { Id = $"{zone}/A/files", ZoneId = zone, Name = "files", Values = ["10.20.1.30", "10.20.1.31"], TimeToLiveSeconds = 60 }));
        Assert.Contains("There is already a record 'files' of the type A.", Assert.Single((await _plans.SaveRecordAsync(new RecordDraft { ZoneId = zone, Name = "files", Values = ["10.20.1.32"] })).Blockers));
        Assert.Contains("takes no other", Assert.Single((await _plans.SaveRecordAsync(new RecordDraft { ZoneId = zone, Name = "files", Type = "CNAME", Values = ["x.contoso.com"] })).Blockers));

        var plan = await _plans.DeleteZoneAsync(zone);
        Assert.Equal(["DNS zone link", "Private DNS zone"], plan.Steps.Select(s => s.Resource.Kind));
        Assert.Contains("files (A)", plan.Steps[1].ReversalNote);
        await DoAsync(plan);
    }

    [Fact]
    public async Task ANetwork_RegistersItsMachinesInOneZoneOnly()
    {
        const string refusal = "already register in 'cloud.contoso.com'";
        var draft = new ZoneDraft("other.contoso.com", NewPlace) { Links = [new(Hub, RegistersMachines: true)] };
        Assert.Contains(refusal, Assert.Single((await _plans.CreateZoneAsync(draft)).Blockers));

        // The same for a network that is linked already.
        await DoAsync(await _plans.CreateZoneAsync(draft with { Links = [new(Hub, RegistersMachines: false)] }));
        var other = ArmId.Of(InMemoryArm.Subscription, "rg-new", ArmTypes.PrivateZones, draft.Name);
        Assert.Contains(refusal, Assert.Single((await _plans.LinkZoneAsync(other, new ZoneLinkDraft(Hub, RegistersMachines: true))).Blockers));

        await DoAsync(await _plans.LinkZoneAsync(Zone, new ZoneLinkDraft(Hub, RegistersMachines: false)));
        await DoAsync(await _plans.LinkZoneAsync(other, new ZoneLinkDraft(Hub, RegistersMachines: true)));
    }

    [Theory]
    [InlineData("A", "files", "10.20.1.300", "is not a value for A")]
    [InlineData("MX", "@", "mail.contoso.com", "such as 10 mail.contoso.com")]
    [InlineData("SRV", "_ldap._tcp", "0 100 389", "is not a value for SRV")]
    [InlineData("CNAME", "@", "x.contoso.com", "The zone itself cannot have a CNAME")]
    [InlineData("A", "a..b", "10.20.1.3", "cannot be the name of a record")]
    public void ARecordAzureWouldRefuse_IsExplained(string type, string name, string value, string expected) =>
        Assert.Contains(NetworkRules.CheckRecord(new RecordDraft { Type = type, Name = name, Values = [value] }), p => p.Contains(expected));

    // ---- All of them ----

    [Fact]
    public async Task WhatAHybridLinkCreated_IsNotChangedHere()
    {
        var group = _azure.Get(HubGroup)!;
        group["tags"] = new JsonObject { [AzureTags.Link] = "lab1" };
        _azure.Add(HubGroup, group.ToJsonString());

        Assert.Contains("part of the hybrid link 'lab1'", Assert.Single((await _plans.SaveRuleAsync(HubGroup, Rdp("203.0.113.10"))).Blockers));
    }

    [Fact]
    public async Task AMissingPermission_IsNamed()
    {
        _azure.Answer("/resourceGroups/rg-hub/providers/Microsoft.Authorization/permissions$", """{"value":[{"actions":["*/read","Microsoft.Network/virtualNetworks/*"],"notActions":[]}]}""");

        Assert.Contains("the resource group 'rg-hub': Microsoft.Network/networkSecurityGroups/securityRules/write", Assert.Single((await _plans.SaveRuleAsync(HubGroup, Rdp("203.0.113.10"))).Blockers));
        Assert.Empty((await _plans.SaveSubnetAsync(Hub, new SubnetDraft { Name = "new", Prefix = "10.10.7.0/24", NatGatewayId = HubNat })).Blockers);
    }

    /// <summary>
    /// Microsoft's own models forget properties they do not know when they write a resource back. So whatever is
    /// missing afterwards is misspelled or in the wrong place, and Azure would ignore it without a word.
    /// </summary>
    [Fact]
    public async Task EveryPropertyThePlansSend_IsKnownToAzure()
    {
        var id = await AddNetworkAsync();
        var lab = await NetworkAsync(Lab);
        ChangePlan[] plans =
        [
            await _plans.SaveNetworkAsync(NewNetwork("10.50.0.0/16", new SubnetDraft { Name = "a", Prefix = "10.50.1.0/24", SecurityGroupId = HubGroup, RouteTableId = HubRoutes }) with { Name = "vnet-b", DnsServers = ["10.50.1.4"], HasNatGateway = true }),
            await _plans.SaveNetworkAsync(AzureNetworkDraft.From(lab) with { AddressSpace = ["10.20.0.0/16", "10.21.0.0/16"], DnsServers = [] }),
            await _plans.SaveSubnetAsync(Hub, SubnetDraft.From((await NetworkAsync(Hub)).Subnets.Single(s => s.Name == "shared")) with { HasDefaultOutbound = true, SecurityGroupId = null, Prefix = "10.10.2.0/24" }),
            await _plans.CreateSecurityGroupAsync(new SecurityGroupDraft("nsg-b", NewPlace) { Rules = [Rdp("203.0.113.10"), Rdp("203.0.113.10", "203.0.113.11") with { Name = "b", Priority = 301, Ports = ["22", "80-81"], Destinations = ["10.40.1.4", "10.40.1.5"], Description = "x", Allows = false, IsInbound = false, Protocol = "*" }] }),
            await _plans.LimitAccessAsync(LabGroup, ["203.0.113.10", "203.0.113.11"]),
            await _plans.CreateRouteTableAsync(new RouteTableDraft("rt-b", NewPlace) { UsesGatewayRoutes = false, Routes = [new() { Name = "r", Prefix = "10.60.0.0/16", NextHop = "VirtualAppliance", NextHopAddress = "10.40.1.4" }] }),
            await _plans.ConnectAsync(new PeeringDraft(id, Hub) { Gateway = SharedGateway.Remote }),
            await _plans.CreateNatGatewayAsync(new NatGatewayDraft("nat-b", [Subnet(Lab, "servers")]) { IdleTimeoutMinutes = 10 }),
            await _plans.SaveBastionAsync(new BastionDraft { Name = "bas-b", NetworkId = Lab, Tier = "Standard", Instances = 3, AllowsNativeClients = true }),
            await _plans.SaveBastionAsync(new BastionDraft { Name = "bas-c", NetworkId = Lab, Tier = "Developer" }),
            await _plans.CreateZoneAsync(new ZoneDraft("b.contoso.com", NewPlace) { Links = [new(Lab, true)] }),
            .. await Task.WhenAll(new (string Type, string Value)[] { ("A", "10.1.1.1"), ("AAAA", "fd00::1"), ("CNAME", "x.contoso.com"), ("MX", "10 mail.contoso.com"), ("PTR", "x.contoso.com"), ("SRV", "0 100 389 dc1.contoso.com"), ("TXT", new string('x', 300)) }
                .Select(r => _plans.SaveRecordAsync(new RecordDraft { ZoneId = Zone, Name = "new", Type = r.Type, Values = [r.Value] }))),
        ];

        var bodies = plans.SelectMany(p => PlanJson.FromElement<ArmPlanPayload>(p.Payload!.Value).Changes).Where(c => c.Body is not null).ToList();
        Assert.All(plans, p => Assert.Empty(p.Blockers));
        const int networkTypes = 12, recordTypes = 7;
        Assert.Equal(networkTypes + recordTypes, bodies.Select(b => ArmId.TypeOf(b.ResourceId)).Where(t => t != ArmTypes.ResourceGroups).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(bodies, change => Assert.Equal([], Forgotten(change.Body!, AsMicrosoftWritesIt(ArmId.TypeOf(change.ResourceId), change.Body!)).Select(p => $"{ArmId.TypeOf(change.ResourceId)}: {p}")));
    }

    private static JsonNode AsMicrosoftWritesIt(string type, JsonObject body)
    {
        JsonNode As<T>() where T : IPersistableModel<T> =>
            JsonNode.Parse(ModelReaderWriter.Write(ModelReaderWriter.Read<T>(BinaryData.FromString(body.ToJsonString()))!, new ModelReaderWriterOptions("W")))!;

        return type.Split('/', 2)[1].ToLowerInvariant() switch
        {
            "resourcegroups" => body, // not a part of these packages, and only a region is sent
            "virtualnetworks" => As<VirtualNetworkData>(),
            "virtualnetworks/subnets" => As<SubnetData>(),
            "virtualnetworks/virtualnetworkpeerings" => As<VirtualNetworkPeeringData>(),
            "networksecuritygroups" => As<NetworkSecurityGroupData>(),
            "networksecuritygroups/securityrules" => As<SecurityRuleData>(),
            "routetables" => As<RouteTableData>(),
            "routetables/routes" => As<RouteData>(),
            "natgateways" => As<NatGatewayData>(),
            "publicipaddresses" => As<PublicIPAddressData>(),
            "bastionhosts" => As<BastionHostData>(),
            "privatednszones" => As<PrivateDnsZoneData>(),
            "privatednszones/virtualnetworklinks" => As<VirtualNetworkLinkData>(),
            "privatednszones/a" => As<PrivateDnsARecordData>(),
            "privatednszones/aaaa" => As<PrivateDnsAaaaRecordData>(),
            "privatednszones/cname" => As<PrivateDnsCnameRecordData>(),
            "privatednszones/mx" => As<PrivateDnsMXRecordData>(),
            "privatednszones/ptr" => As<PrivateDnsPtrRecordData>(),
            "privatednszones/srv" => As<PrivateDnsSrvRecordData>(),
            "privatednszones/txt" => As<PrivateDnsTxtRecordData>(),
            _ => throw new NotSupportedException(type),
        };
    }

    /// <summary>The paths of values that are in one JSON and not in the other. What is empty or removed does not count.</summary>
    private static IEnumerable<string> Forgotten(JsonNode? sent, JsonNode? known, string path = "") => sent switch
    {
        JsonObject fields => fields.SelectMany(f => Forgotten(f.Value, (known as JsonObject)?[f.Key], $"{path}.{f.Key}")),
        JsonArray list => list.SelectMany((item, i) => Forgotten(item, known is JsonArray { } other && i < other.Count ? other[i] : null, $"{path}[{i}]")),
        JsonValue value when known is null || !string.Equals(value.ToString(), known.ToString(), StringComparison.OrdinalIgnoreCase) => [$"{path} = {value}, not {known?.ToJsonString() ?? "known"}"],
        _ => [],
    };
}
