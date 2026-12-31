using LabManager.App.SampleData;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Labs;
using LabManager.Azure.Limits;
using LabManager.Azure.Networking;
using LabManager.Azure.Prices;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.Azure.Tests;

/// <summary>What the rest of the app sees of Azure: the map, the address plan, problems, capabilities and the assistant.</summary>
public sealed class AzureIntegrationTests : IDisposable
{
    private static readonly string Hub = InMemoryArm.Id("rg-hub", ArmTypes.VirtualNetworks, "hub");
    private static readonly string LabNetwork = InMemoryArm.Id("azlab1", ArmTypes.VirtualNetworks, "azlab1");
    private static readonly string LabGroup = InMemoryArm.Id("azlab1", ArmTypes.SecurityGroups, "nsg");

    private readonly InMemoryArm _azure = SampleAzure.Create();
    private readonly FakeAzureSession _session;
    private readonly TestLabStore _store = new();

    public AzureIntegrationTests() => _session = new FakeAzureSession(_azure);

    public void Dispose() => _store.Dispose();

    private async Task<AzureInventory> ReadAsync() => await AzureReader.ReadAsync(new ArmApi(_session.GetArmClient()), _session.Current);

    private HostOverview Overview(AzureInventory? azure) => LabInventoryBuilder.Build([_store.Definition], [], azure: azure?.ToMachineView());

    private sealed class Contributor(AzureInventory azure) : IGraphContributor
    {
        public CapabilityArea Area => CapabilityArea.Azure;
        public Task<GraphContribution> ContributeAsync(HostOverview overview, CancellationToken cancellationToken) => Task.FromResult(AzureMap.Build(azure, overview));
    }

    // ---- The map ----

    [Fact]
    public async Task TheMap_ShowsNetworksGatewaysAndMachines_EachOnce()
    {
        var azure = await ReadAsync();
        var map = await new GraphComposer([new Contributor(azure)], new FixedAccess(), TimeSpan.FromMinutes(1)).ComposeAsync(Overview(azure));

        Assert.Empty(map.Problems); // nothing is there twice, and no line leads to something that is not
        var nodes = map.Graph.Nodes.Where(n => n.Id.StartsWith("azure:")).ToDictionary(n => n.Label);
        Assert.Equal(["azlab1", "azlab1-CL1", "azlab1-DC1", "azlab1-WEB1", "hub", "nat-hub", "rg-hub"], nodes.Keys.Order(StringComparer.Ordinal));

        // The gateway stands inside its group. The machine that no lab defines still is in the group of the lab.
        Assert.Equal((nodes["rg-hub"].Cluster, "azlab1"), (nodes["nat-hub"].Cluster, nodes["azlab1-CL1"].Cluster));
        Assert.DoesNotContain(nodes.Values, n => n.Label.Contains("vpngw")); // the hybrid links draw it

        bool AreLinked(string from, string to) => map.Graph.Edges.Any(e => e.Kind == GraphEdgeKind.Link && e.FromId == nodes[from].Id && e.ToId == nodes[to].Id);
        Assert.All(["azlab1-DC1", "azlab1-WEB1", "azlab1-CL1"], machine => Assert.True(AreLinked(machine, "azlab1")));
        Assert.True(AreLinked("hub", "nat-hub"));

        var peering = Assert.Single(map.Graph.Edges, e => e.Kind == GraphEdgeKind.Tunnel);
        Assert.Equal(GraphLinkState.Up, peering.State);
    }

    [Fact]
    public async Task AMachineThatIsStillMissing_StandsInTheNetworkItsLabPlans()
    {
        _azure.Remove(InMemoryArm.Id("azlab1", ArmTypes.VirtualMachines, "azlab1-WEB1"));
        var azure = await ReadAsync();
        var overview = Overview(azure);
        var missing = Assert.Single(overview.DistinctMachines, m => m.IsMissing);

        var link = Assert.Single(AzureMap.Build(azure, overview).Edges, e => e.FromId == missing.IdentityKey);
        Assert.Equal(ArmId.MapNode(LabNetwork), link.ToId);
    }

    [Fact]
    public async Task AnotherFeature_LearnsWhereItsPartsBelong()
    {
        var azure = await ReadAsync();
        var overview = Overview(azure);

        Assert.Equal(ArmId.MapNode(Hub), AzureMap.FindNetwork(azure, Hub.ToUpperInvariant()));
        Assert.Null(AzureMap.FindNetwork(azure, Hub + "2"));
        Assert.Null(AzureMap.FindNetwork(null, Hub));

        Assert.Equal(ArmId.MapNode(InMemoryArm.Group("rg-hub")), AzureMap.FindCluster(azure, InMemoryArm.Group("rg-hub"), overview));
        Assert.Null(AzureMap.FindCluster(azure, InMemoryArm.Group("AutomatedLabSources"), overview)); // nothing in it is on the map
        Assert.Null(AzureMap.FindCluster(null, InMemoryArm.Group("rg-hub"), overview));

        // The lab is on the map with its definition, also after a sign-out.
        Assert.Equal("azlab1", AzureMap.FindCluster(azure, InMemoryArm.Group("azlab1"), overview));
        Assert.Equal("azlab1", AzureMap.FindCluster(null, InMemoryArm.Group("azlab1"), Overview(null)));
    }

    [Fact]
    public async Task ALineToABrokenPeering_IsDown()
    {
        _azure.Remove($"{Hub}/virtualNetworkPeerings/hubToazlab1");
        var azure = await ReadAsync();

        Assert.Equal(GraphLinkState.Down, Assert.Single(AzureMap.Build(azure, Overview(azure)).Edges, e => e.Kind == GraphEdgeKind.Tunnel).State);
    }

    // ---- The address plan ----

    [Fact]
    public async Task AddressesInAzure_AreInUse_AndPeeredNetworksBelongTogether()
    {
        var plan = new AddressPlan([AzureMap.Addresses(await ReadAsync())]);

        Assert.Equal(["10.10.0.0/16", "10.20.0.0/16"], plan.Claims.Select(c => $"{c.Range}"));

        // A network that would be linked to the lab also has to stay away from the hub behind it.
        var claim = new AddressClaim { Network = "new", Zone = "new", Range = Ipv4Prefix.Parse("10.10.8.0/24"), Owner = "a new network" };
        Assert.False(Assert.Single(plan.Check(claim)).IsConflict);
        var linked = new AddressPlan([AzureMap.Addresses(await ReadAsync()), new AddressContribution { Claims = [claim], Links = [new AddressLink("new", ArmId.MapNode(LabNetwork))] }]);
        Assert.True(Assert.Single(linked.Overlaps).IsConflict);
    }

    [Fact]
    public async Task NetworksThatCannotBeRead_DoNotCountAsNone()
    {
        _azure.Intercept = (_, path) => path.EndsWith("/virtualNetworks") ? InMemoryArm.Refuse(System.Net.HttpStatusCode.Forbidden, "AuthorizationFailed", "You may not read networks.") : null;
        var azure = await ReadAsync();

        Assert.Contains("You may not read networks.", Assert.Throws<InvalidOperationException>(() => AzureMap.Addresses(azure)).Message);
    }

    // ---- Problems ----

    [Fact]
    public async Task ASoundSubscription_HasNoFindings() => Assert.Empty(AzureNetworkDiagnosis.Run(await ReadAsync()));

    [Fact]
    public async Task AnOpenPort_IsAProblem_WhenAMachineCanBeReachedThere()
    {
        _azure.Add($"{LabGroup}/securityRules/NecessaryPorts",
            """{"properties":{"priority":100,"direction":"Inbound","access":"Allow","protocol":"Tcp","sourceAddressPrefix":"*","sourcePortRange":"*","destinationAddressPrefix":"*","destinationPortRanges":["22","3389"]}}""");

        var finding = Assert.Single(AzureNetworkDiagnosis.Run(await ReadAsync()));

        Assert.Equal(FindingSeverity.Problem, finding.Severity);
        Assert.Contains("port 22 (SSH), 3389 (Remote Desktop)", finding.Title);
        Assert.Contains("azlab1-CL1, azlab1-DC1, azlab1-WEB1", finding.Detail);
        Assert.Null(finding.Repair); // somebody has to say which addresses need it
    }

    public static TheoryData<string, string, FindingSeverity> Problems => new()
    {
        { "peering", "'azlab1' and 'hub' are not connected", FindingSeverity.Problem },
        { "ranges", "'azlab1' and 'hub' do not know all addresses of each other", FindingSeverity.Problem },
        { "gone", "A peering of 'hub' leads nowhere", FindingSeverity.Warning },
        { "address", "Nothing uses the public IP address 'pip-old'", FindingSeverity.Suggestion },
        { "nat", "No subnet uses the NAT gateway 'nat-hub'", FindingSeverity.Suggestion },
        { "internet", "Machines in 'shared' of 'hub' cannot reach the internet", FindingSeverity.Warning },
    };

    [Theory]
    [MemberData(nameof(Problems))]
    public async Task ARepair_LeavesNothingToFind(string problem, string title, FindingSeverity severity)
    {
        switch (problem)
        {
            case "peering": _azure.Remove($"{Hub}/virtualNetworkPeerings/hubToazlab1"); break;
            case "ranges": _azure.Add(Hub, _azure.Get(Hub)!.ToJsonString().Replace("10.10.0.0/16\"]", "10.10.0.0/16\",\"10.12.0.0/16\"]")); break;
            case "gone": _azure.Remove(InMemoryArm.Group("azlab1")); break;
            case "address": _azure.Add(InMemoryArm.Id("rg-hub", ArmTypes.PublicAddresses, "pip-old"), """{"location":"westeurope","properties":{"ipAddress":"198.51.100.77"}}"""); break;
            case "nat": _azure.Add($"{Hub}/subnets/shared", """{"properties":{"addressPrefix":"10.10.1.0/24"}}"""); break;
            case "internet":
                var adapter = InMemoryArm.Id("rg-hub", ArmTypes.NetworkInterfaces, "vm1-nic");
                _azure.Add($"{Hub}/subnets/shared", """{"properties":{"addressPrefix":"10.10.1.0/24","defaultOutboundAccess":false}}""");
                _azure.Remove(InMemoryArm.Id("rg-hub", ArmTypes.NatGateways, "nat-hub"));
                _azure.Remove(InMemoryArm.Id("rg-hub", ArmTypes.PublicAddresses, "pip-nat"));
                _azure.Add(adapter, """{"location":"westeurope","properties":{"ipConfigurations":[{"name":"a","properties":{"primary":true,"privateIPAddress":"10.10.1.4","subnet":{"id":"HUB/subnets/shared"}}}]}}""".Replace("HUB", Hub));
                _azure.Add(InMemoryArm.Id("rg-hub", ArmTypes.VirtualMachines, "vm1"), """{"location":"westeurope","properties":{"networkProfile":{"networkInterfaces":[{"id":"ADAPTER"}]}}}""".Replace("ADAPTER", adapter), "running");
                break;
        }

        var finding = Assert.Single(AzureNetworkDiagnosis.Run(await ReadAsync()));
        Assert.Equal((title, severity), (finding.Title, finding.Severity));

        var limits = new AzureLimits(_session);
        var plan = await finding.Repair!.PlanAsync(new AzureNetworkPlans(_session, limits, new AzurePrices(new SamplePrices())), default);
        var result = await new PlanRunner(new FixedAccess()).RunAsync(plan, new PlanApproval(plan.Id, plan.ConfirmationName), new ArmPlanExecutor(_session, client => new ArmApi(client, (_, _) => Task.CompletedTask)));
        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(AzureNetworkDiagnosis.Run(await ReadAsync()));
    }

    [Fact]
    public async Task DnsServersOutsideOfAzure_AreAProblemForTheGateway()
    {
        _azure.Add(Hub, _azure.Get(Hub)!.ToJsonString().Replace("\"addressSpace\"", "\"dhcpOptions\":{\"dnsServers\":[\"10.20.1.10\",\"192.168.100.5\"]},\"addressSpace\""));

        Assert.Contains("192.168.100.5 cannot reach", Assert.Single(AzureNetworkDiagnosis.Run(await ReadAsync())).Detail);
    }

    // ---- The assistant ----

    [Fact]
    public async Task ANameFindsItsResource_AndABadOneHelps()
    {
        _azure.Add(InMemoryArm.Id("azlab1", ArmTypes.VirtualNetworks, "hub"), """{"location":"westeurope","properties":{"addressSpace":{"addressPrefixes":["10.77.0.0/16"]}}}""");
        var azure = await ReadAsync();
        string Find(string text) => AzureLookup.Find(azure.Networks, n => n.Id, text, "virtual network").Group;

        Assert.Equal("azlab1", Find("azlab1"));
        Assert.Equal("rg-hub", Find("RG-HUB/hub"));
        Assert.Contains("azlab1/hub or rg-hub/hub", Assert.Throws<ArgumentException>(() => Find("hub")).Message);
        Assert.Contains("There is azlab1, hub", Assert.Throws<ArgumentException>(() => Find("nothing")).Message);

        Assert.Equal("servers", AzureLookup.FindPart(azure.Networks, n => n.Subnets, "azlab1/servers", "virtual network", "subnet").Child.Name);
        Assert.Contains("It has servers, clients", Assert.Throws<ArgumentException>(() => AzureLookup.FindPart(azure.Networks, n => n.Subnets, "azlab1/x", "virtual network", "subnet")).Message);
        Assert.Contains("together with its virtual network", Assert.Throws<ArgumentException>(() => AzureLookup.FindPart(azure.Networks, n => n.Subnets, "servers", "virtual network", "subnet")).Message);
    }

    [Fact]
    public async Task TheNameToType_FitsNoOtherResource()
    {
        var second = InMemoryArm.Id("azlab1", ArmTypes.VirtualNetworks, "hub");
        _azure.Add(second, """{"location":"westeurope","properties":{"addressSpace":{"addressPrefixes":["10.77.0.0/16"]}}}""");
        var azure = await ReadAsync();
        string Name(string id) => AzureLookup.NameFor(id, azure);

        Assert.All(azure.Networks, n => Assert.Same(n, AzureLookup.Find(azure.Networks, o => o.Id, Name(n.Id), "virtual network")));
        Assert.All(azure.Networks.SelectMany(n => n.Subnets), s => Assert.Same(s, AzureLookup.FindPart(azure.Networks, n => n.Subnets, Name(s.Id), "virtual network", "subnet").Child));
        Assert.Equal(["azlab1", "azlab1/servers", "rg-hub/hub", "rg-hub/hub/shared"],
            new[] { InMemoryArm.Id("azlab1", ArmTypes.VirtualNetworks, "azlab1"), InMemoryArm.Id("azlab1", ArmTypes.VirtualNetworks, "azlab1") + "/subnets/servers", Hub, $"{Hub}/subnets/shared" }.Select(Name));
        Assert.Equal("cloud.contoso.com/A/files", Name(InMemoryArm.Id("rg-hub", ArmTypes.PrivateZones, "cloud.contoso.com") + "/A/files"));
        Assert.Equal("azlab-old", Name(ArmId.Group(InMemoryArm.Subscription, "azlab-old")));

        var plan = await new AzureNetworkPlans(_session, new AzureLimits(_session), new AzurePrices(new SamplePrices())).DeleteNetworkAsync(second, default);
        Assert.Equal(("hub", "azlab1/hub"), (plan.ConfirmationName, AzureLookup.WithFullName(plan, second, azure).ConfirmationName));
    }

    [Fact]
    public async Task WhatTheAssistantReads_FitsIntoAnAnswer()
    {
        const int longest = 6000; // the agent loop cuts off the rest
        var azure = await ReadAsync();
        object[] answers = [AzureReport.Describe(_session.Current, azure), AzureReport.DescribeNetworks(azure), AzureReport.DescribeNetworks(azure, "hub"), AzureReport.DescribeMachines(azure)];

        Assert.All(answers, a => Assert.InRange(System.Text.Json.JsonSerializer.Serialize(a).Length, 100, longest));
        Assert.Contains("nsg-shared/allow-https: 200 in allow Tcp 443 from Internet", System.Text.Json.JsonSerializer.Serialize(answers[2]));
    }

    // ---- Capabilities ----

    [Fact]
    public void TheSignIn_SaysWhatToDoNext()
    {
        CapabilityReport Of(AzureSessionState state) => AzureReadiness.SignIn(isSetUp: true, _session.Current with { State = state });

        Assert.Equal(ReadinessState.Ready, Of(AzureSessionState.SignedIn).State);
        Assert.Contains("sign in again", Of(AzureSessionState.Expired).ManualAction);
        Assert.Contains("choose one", Of(AzureSessionState.NoSubscription).ManualAction);
        Assert.Equal(ReadinessState.NeedsSetup, AzureReadiness.SignIn(isSetUp: false, AzureSessionInfo.SignedOut).State);
    }

    [Fact]
    public async Task AServiceThatIsOff_CanBeTurnedOn()
    {
        _azure.Providers["Microsoft.DevTestLab"] = "NotRegistered";
        var limits = new AzureLimits(_session);

        var report = AzureReadiness.Providers(await limits.GetProvidersAsync(AzureProviders.All), ct => AzureReadiness.PlanRegistrationAsync(_session, limits, ct));

        Assert.Contains("automatic shutdown", report.Summary);
        var plan = await Assert.Single(report.Fixes).BuildPlanAsync(default);
        Assert.Equal("Turn on automatic shutdown in the subscription", Assert.Single(plan.Steps).Title);
        Assert.Empty(plan.Blockers);
    }

    [Fact]
    public void AModuleCounts_InTheNewestVersionOfAnyFolder()
    {
        var (one, two) = (Path.Combine(_store.Root, "one"), Path.Combine(_store.Root, "two"));
        foreach (var folder in new[] { Path.Combine(one, "Az.Accounts", "2.10.0"), Path.Combine(two, "Az.Accounts", "5.5.3"), Path.Combine(one, "Az.Compute", "4.30.0"), Path.Combine(one, "Az.Compute", "en-US") })
            Directory.CreateDirectory(folder);

        var modules = AzureModules.FindIn([one, two, Path.Combine(_store.Root, "missing")]).ToDictionary(m => m.Name);

        Assert.Equal((true, new Version(5, 5, 3)), (modules["Az.Accounts"].IsReady, modules["Az.Accounts"].Installed));
        Assert.Equal((false, new Version(4, 30, 0)), (modules["Az.Compute"].IsReady, modules["Az.Compute"].Installed));
        Assert.Null(modules["Az.Network"].Installed);

        var fix = new CapabilityFix { Id = "x", Title = "Install", BuildPlanAsync = _ => throw new NotSupportedException() };
        Assert.Contains("Az.Compute, Az.Network", AzureReadiness.Modules([.. modules.Values], fix).Summary);
    }

    [Fact]
    public async Task TheQuotaOfTheRegionInUse_DecidesAboutRoom()
    {
        var quotas = await new AzureLimits(_session).GetMachineQuotasAsync(SampleAzure.Region);

        Assert.Equal(ReadinessState.Ready, AzureReadiness.Quota([("West Europe", quotas)]).State);
        Assert.Equal(ReadinessState.Limited, AzureReadiness.Quota([("West Europe", [new AzureQuota("cores", "Total", 19, 20)])]).State);
    }
}
