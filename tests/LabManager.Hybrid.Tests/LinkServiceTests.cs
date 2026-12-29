using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Tests;
using LabManager.Azure.Tests;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;
using static LabManager.Core.Tests.SampleNetwork;
using static LabManager.Hybrid.Tests.SampleLink;

namespace LabManager.Hybrid.Tests;

public class LinkServiceTests : IDisposable
{
    private readonly SimulatedWorld _world = new();
    private readonly SimulatedMachine _router = new(new MachineRef(Guid.Parse("6f1c8a52-0c1b-4b6e-9f1e-0a5d6c1f0021"), "lab2-RT1", "lab2"), IdOf("switch lab2"), "192.168.110.4/24")
    {
        DefaultGateway = "192.168.110.1", Role = "Routing", HasVpnRole = true, HasSiteToSite = true,
    };

    private ArmSimulator Arm => _world.Azure.Arm;

    public void Dispose() => _world.Dispose();

    /// <summary>What Connect-Lab leaves behind for 'lab2': its names, its key, a retired gateway with a Basic public IP.</summary>
    private void AddConnectLabLink()
    {
        _world.Machines.Add(_router);
        _world.Network = _world.Network.WithSwitch("lab2", "192.168.110.1/24");
        string Id(string type, string name) => SimulatedAzure.Id(type, name);
        var network = Id("virtualNetworks", "azlab");

        Arm.Add("virtualNetworks", "azlab", $$"""
            { "location": "westeurope", "properties": { "addressSpace": { "addressPrefixes": ["10.50.0.0/16"] }, "subnets": [
              { "name": "default", "properties": { "addressPrefix": "10.50.0.0/24" } },
              { "name": "GatewaySubnet", "properties": { "addressPrefix": "10.50.255.0/27", "ipConfigurations": [ { "id": "{{Id("virtualNetworkGateways", "s2sgw")}}/ipConfigurations/s2sipconfig" } ] } } ] } }
            """);
        Arm.Add("publicIPAddresses", "s2sip", $$"""
            { "location": "westeurope", "sku": { "name": "Basic" }, "properties": { "ipAddress": "203.0.113.50", "ipConfiguration": { "id": "{{Id("virtualNetworkGateways", "s2sgw")}}/ipConfigurations/s2sipconfig" } } }
            """);
        Arm.Add("virtualNetworkGateways", "s2sgw", $$"""
            { "location": "westeurope", "properties": { "gatewayType": "Vpn", "vpnType": "RouteBased", "sku": { "name": "VpnGw1", "tier": "VpnGw1" }, "ipConfigurations": [ {
              "name": "s2sipconfig", "properties": { "subnet": { "id": "{{network}}/subnets/GatewaySubnet" }, "publicIPAddress": { "id": "{{Id("publicIPAddresses", "s2sip")}}" } } } ] } }
            """);
        Arm.Add("localNetworkGateways", "onpremgw", """{ "location": "westeurope", "properties": { "gatewayIpAddress": "198.51.100.7", "localNetworkAddressSpace": { "addressPrefixes": ["192.168.110.0/24"] } } }""");
        Arm.Add("connections", "s2sconnection", $$"""
            { "location": "westeurope", "properties": { "connectionType": "IPsec", "connectionProtocol": "IKEv2", "connectionMode": "Default", "connectionStatus": "Connected",
              "virtualNetworkGateway1": { "id": "{{Id("virtualNetworkGateways", "s2sgw")}}" }, "localNetworkGateway2": { "id": "{{Id("localNetworkGateways", "onpremgw")}}" } } }
            """);
        Arm.Keys[Id("connections", "s2sconnection")] = "Somepass1";

        // With a plain address as the destination, the interface gets this name instead of 'AzureS2S'.
        _router.Interfaces["ALS2S"] = new SimulatedInterface { Destination = "203.0.113.50", Routes = ["10.50.0.0/16:100"], Key = "Somepass1", IsConnected = true };
    }

    // ---- the list ----

    [Fact]
    public async Task TheList_HasEveryLinkOfTheSubscription_AndSaysWhereItComesFrom()
    {
        await _world.LinkedAsync();
        AddConnectLabLink();
        Arm.Add("localNetworkGateways", "lgw-office", """{ "location": "westeurope", "properties": { "gatewayIpAddress": "192.0.2.77", "localNetworkAddressSpace": { "addressPrefixes": ["172.16.0.0/16"] } } }""");
        Arm.Add("connections", "cn-office", $$"""
            { "location": "westeurope", "properties": { "connectionType": "IPsec", "connectionStatus": "Connected", "virtualNetworkGateway1": { "id": "{{Hub.Gateway}}" }, "localNetworkGateway2": { "id": "{{SimulatedAzure.Id("localNetworkGateways", "lgw-office")}}" } } }
            """);

        var list = await _world.Service.ListAsync(default);

        Assert.Empty(list.Problems);
        Assert.Equal([("lab1 to hub", LinkOrigin.LabManager), ("lab2 to azlab", LinkOrigin.AutomatedLab), ("cn-office", LinkOrigin.Other)], list.Links.Select(l => (l.Link.Name, l.Origin)));
        Assert.All(list.Links, l => Assert.True(l.Connection!.IsConnected));

        var connectLab = list.Links[1].Link;
        Assert.Equal(["lab2"], connectLab.Labs);
        Assert.Equal(_router.Ref, connectLab.HyperV.Gateway);
        Assert.True(list.Links[1].IsOurs);

        // The link of the office only passes by here.
        Assert.False(list.Links[2].IsOurs);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _world.Service.PlanRemovalAsync(list.Links[2], null, default));
    }

    [Fact]
    public async Task WithoutASignIn_TheLinksThatAreWrittenDownAreStillThere_AndNotCalledUnfinished()
    {
        await _world.LinkedAsync();
        _world.Azure.Current = LabManager.Azure.AzureSessionInfo.SignedOut;

        var list = await _world.Service.ListAsync(default);

        var link = Assert.Single(list.Links);
        Assert.False(link.IsUnfinished);
        Assert.Contains("Sign in to Azure first.", link.Problem);
        Assert.Contains("Sign in to Azure first.", Assert.Single(list.Problems));
    }

    [Fact]
    public async Task ALinkWithoutItsConnection_IsUnfinished()
    {
        _world.Save(KnownLink);

        Assert.True(Assert.Single((await _world.Service.ListAsync(default)).Links).IsUnfinished);
    }

    [Fact]
    public async Task AllOfIt_NeedsAtLeastView()
    {
        _world.Level = AccessLevel.Off;
        await Assert.ThrowsAsync<AccessDeniedException>(() => _world.Service.ListAsync(default));

        _world.Level = AccessLevel.View;
        await _world.Service.ListAsync(default);
        await Assert.ThrowsAsync<AccessDeniedException>(() => _world.Service.GetSharedKeyAsync(Link, default));
    }

    // ---- links of Connect-Lab ----

    [Fact]
    public async Task ALinkOfConnectLab_IsDiagnosed_TakenOverWithANewKey_AndRemovedCompletely()
    {
        AddConnectLabLink();
        var before = Assert.Single((await _world.Service.ListAsync(default)).Links);

        var report = await _world.Service.DiagnoseAsync(before, null, default);
        Assert.Equal("ALS2S", report.Link.HyperV.InterfaceName);
        Assert.True(report.Diagnosis.IsConnected);
        Assert.Equal(["gateway", "shared-key"], report.Diagnosis.Checks.Where(c => c.Result == CheckResult.Warning).Select(c => c.Id));

        // Azure refuses a new key while the gateway has a retired size, so the plan moves it first.
        var repair = await _world.Service.PlanRepairAsync(before, LinkAspects.Key, KeySource.Generated, null, default);
        Assert.Empty(repair.Blockers);
        Assert.Contains("built-in key", repair.Summary);
        var result = await _world.RunAsync(repair);
        Assert.True(result.Succeeded, result.Error);

        var after = Assert.Single((await _world.Service.ListAsync(default)).Links);
        Assert.Equal((LinkOrigin.LabManager, before.Link.Id), (after.Origin, after.Link.Id));
        Assert.NotEqual("Somepass1", _router.Interfaces["ALS2S"].Key);
        Assert.Equal(Arm.Keys[after.Link.Azure.ConnectionId], _router.Interfaces["ALS2S"].Key);

        var removal = await _world.RunAsync(await _world.Service.PlanRemovalAsync(after, null, default));
        Assert.True(removal.Succeeded, removal.Error);
        Assert.Equal(["azlab", "vnet-hub"], Arm.Ids.Select(ResourceIds.NameOf).Order());
        Assert.Empty(_router.Interfaces);
    }

    [Fact]
    public async Task ALinkOfConnectLab_CanBeRemovedWithoutTakingItOverFirst()
    {
        AddConnectLabLink();
        var entry = Assert.Single((await _world.Service.ListAsync(default)).Links);

        var plan = await _world.Service.PlanRemovalAsync(entry, null, default);

        Assert.DoesNotContain("link", plan.Changing());
        Assert.Equal("lab2 to azlab", plan.ConfirmationName);
        Assert.True((await _world.RunAsync(plan)).Succeeded);
        Assert.Equal(["azlab", "vnet-hub"], Arm.Ids.Select(ResourceIds.NameOf).Order());
    }

    // ---- a new link ----

    [Fact]
    public async Task ChoicesForANewLink_BecomeAPlanWithFreeNames()
    {
        // The lab has a router, a domain controller and a gateway candidate, and Azure an AutomatedLab lab with its own domain.
        _world.Machines.Add(new SimulatedMachine(new MachineRef(Guid.NewGuid(), "lab1-RT1", "lab1"), IdOf("switch lab1"), "192.168.100.3/24") { Role = "Routing" });
        _world.AzureLabs.Add(new Lab
        {
            Name = "azlab", DirectoryPath = "", DefaultVirtualizationEngine = "Azure", Networks = [new VirtualNetworkDefinition { Name = "vnet-hub", AddressSpace = "10.0.0.0/16" }],
            Machines = [new LabMachine { Name = "az-DC1", DomainName = "azure.contoso.com", Roles = [new MachineRole { Name = "RootDC" }] }],
        });
        Arm.Add("networkInterfaces", "az-DC1-nic", $$"""
            { "location": "westeurope", "properties": { "virtualMachine": { "id": "/subscriptions/{{FakeAzureSession.SubscriptionId}}/resourceGroups/rg-hub/providers/Microsoft.Compute/virtualMachines/az-DC1" },
              "ipConfigurations": [ { "name": "ipconfig1", "properties": { "privateIPAddress": "10.0.1.5", "subnet": { "id": "{{Hub.Network}}/subnets/machines" } } } ] } }
            """);
        Arm.Add("Microsoft.Compute/virtualMachines", "az-DC1", """{ "location": "westeurope", "properties": {} }""");
        Arm.Add("publicIPAddresses", "pip-vpngw-vnet-hub", """{ "location": "westeurope", "properties": {} }""");
        _world.Save(KnownLink with { Link = Link with { Id = Guid.NewGuid(), Name = "lab1 to vnet-hub", Azure = Link.Azure with { VirtualNetworkId = "x", ConnectionId = "/subscriptions/00000000-0000-0000-0000-000000000009/x" } } });

        var labs = await _world.Service.ReadLabsAsync(default);
        var lab1 = labs.Single(l => l.Name == "lab1");
        var network = await _world.Service.ReadNetworkAsync((await _world.Service.ListNetworksAsync(default)).Single().Id, default);
        var address = await _world.Service.FindPublicAddressAsync(lab1.Machines[0].Machine, default);

        // The router first, the domain controller last.
        Assert.Equal(["lab1-RT1", "lab1-GW1", "lab1-DC1"], lab1.Machines.Select(m => m.Machine.Name));
        Assert.Equal(PublicAddressSource.Machine, address!.Source);

        var choices = new LinkChoices
        {
            Network = network, Labs = [lab1], Gateway = lab1.Machines[0].Machine, PublicEndpoint = new PublicEndpoint { Address = address.Single, Source = address.Source },
            Names = LinkDrafter.SuggestNames([lab1], network),
        };
        var plan = await _world.Service.PlanCreateAsync(choices, KeySource.Generated, null, default);

        Assert.Empty(plan.Blockers);
        var link = plan.Payload().Link;
        Assert.Equal("lab1 to vnet-hub (2)", link.Name);
        Assert.Equal("pip-vpngw-vnet-hub-2", ResourceIds.NameOf(link.Azure.PublicIpId));
        Assert.Equal("cn-lab1-to-vnet-hub", ResourceIds.NameOf(link.Azure.ConnectionId));
        Assert.Equal(["azure.contoso.com"], link.Names.Lab.Select(f => f.Zone));
        Assert.Equal([("lab1.contoso.com", A("192.168.100.10"))], link.Names.Azure.Select(f => (f.Zone, f.Servers.Single())));

        var result = await _world.RunAsync(plan);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["10.0.1.5"], _world.Dc.Forwarders["azure.contoso.com"]);
        Assert.Equal(["192.168.100.10"], _world.AzureForwarders["lab1.contoso.com"]);
    }

    // ---- the user's own router ----

    [Fact]
    public async Task TheSettingsForARouter_HaveEverythingButTheKey()
    {
        var link = Link with { HyperV = Link.HyperV with { Gateway = null, InterfaceName = "", PublicEndpoint = new PublicEndpoint { DnsName = "lab.contoso.com" } } };
        Hub.AddNetwork(Arm, withGatewaySubnet: true);
        Hub.AddGateway(Arm, "Basic");
        Hub.AddConnection(Arm);
        _world.Save(KnownLink with { Link = link });
        var entry = Assert.Single((await _world.Service.ListAsync(default)).Links);

        var text = await _world.Service.ExportAsync(entry, default);

        Assert.All(new[] { "203.0.113.10", "lab.contoso.com", "10.0.0.0/16", "192.168.100.0/24", "AES256, SHA256, DHGroup2, lifetime 28800 seconds", "1360 bytes" }, part => Assert.Contains(part, text));
        Assert.DoesNotContain("a-key-of-this-test", text);
        Assert.Equal("a-key-of-this-test", await _world.Service.GetSharedKeyAsync(link, default));
    }
}
