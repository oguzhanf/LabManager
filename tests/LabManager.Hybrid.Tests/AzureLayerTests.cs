using System.Net;
using System.Text.Json.Nodes;
using Azure;
using LabManager.Core.Networking;
using LabManager.Hybrid.Cloud;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Tests;

/// <summary>Resources that tests put into the simulator.</summary>
internal static class Hub
{
    public static readonly string Network = SimulatedAzure.Id("virtualNetworks", "vnet-hub");
    public static readonly string Gateway = SimulatedAzure.Id("virtualNetworkGateways", "vpngw-hub");
    public static readonly string PublicIp = SimulatedAzure.Id("publicIPAddresses", "pip-vpngw-hub");
    public static readonly string LocalGateway = SimulatedAzure.Id("localNetworkGateways", "lgw-lab1");
    public static readonly string Connection = SimulatedAzure.Id("connections", "cn-lab1");

    /// <summary>10.0.0.0/16 with a subnet for machines and room for a GatewaySubnet.</summary>
    public static void AddNetwork(ArmSimulator arm, string space = "10.0.0.0/16", string subnet = "10.0.1.0/24", bool withGatewaySubnet = false) =>
        arm.Add("virtualNetworks", "vnet-hub", $$"""
            {
              "location": "westeurope",
              "tags": { "owner": "lab team" },
              "properties": {
                "addressSpace": { "addressPrefixes": ["{{space}}", "fd00:1::/48"] },
                "aPropertyThisVersionDoesNotKnow": { "keep": true },
                "subnets": [
                  { "name": "machines", "properties": { "addressPrefix": "{{subnet}}", "delegations": [], "ipConfigurations": [ { "id": "{{SimulatedAzure.Id("networkInterfaces", "nic-web1")}}/ipConfigurations/ipconfig1" } ] } }
                  {{(withGatewaySubnet ? """, { "name": "GatewaySubnet", "properties": { "addressPrefix": "10.0.255.0/27" } }""" : "")}}
                ]
              }
            }
            """);

    public static void AddGateway(ArmSimulator arm, string size = "VpnGw1AZ", string publicIpSize = "Standard", bool withPublicIp = true)
    {
        if (withPublicIp)
            arm.Add("publicIPAddresses", "pip-vpngw-hub", $$"""
                {
                  "location": "westeurope", "sku": { "name": "{{publicIpSize}}", "tier": "Regional" },
                  "properties": { "ipAddress": "203.0.113.10", "publicIPAllocationMethod": "Static", "ipConfiguration": { "id": "{{Gateway}}/ipConfigurations/default" } }
                }
                """);

        arm.Add("virtualNetworkGateways", "vpngw-hub", $$"""
            {
              "location": "westeurope",
              "properties": {
                "gatewayType": "Vpn", "vpnType": "RouteBased", "activeActive": false, "enableBgp": false,
                "sku": { "name": "{{size}}", "tier": "{{size}}", "capacity": 2 },
                "bgpSettings": { "asn": 65515, "bgpPeeringAddresses": [ { "ipconfigurationId": "{{Gateway}}/ipConfigurations/default", "tunnelIpAddresses": ["203.0.113.10"] } ] },
                "ipConfigurations": [ { "id": "{{Gateway}}/ipConfigurations/default", "name": "default", "properties": {
                  "subnet": { "id": "{{Network}}/subnets/GatewaySubnet" }{{(withPublicIp ? $$""", "publicIPAddress": { "id": "{{PublicIp}}" }""" : "")}} } } ]
              }
            }
            """);

        var subnets = arm[Network]!["properties"]!["subnets"]!.AsArray();
        subnets.Single(s => (string)s!["name"]! == "GatewaySubnet")!["properties"]!["ipConfigurations"] =
            new JsonArray(new JsonObject { ["id"] = $"{Gateway}/ipConfigurations/default" });
    }

    public static void AddConnection(ArmSimulator arm, string status = "Connected", string key = "a-key-of-this-test", string extra = "",
        string address = "198.51.100.7", string networks = "\"192.168.100.0/24\"")
    {
        arm.Add("localNetworkGateways", "lgw-lab1", $$"""
            { "location": "westeurope", "properties": { "gatewayIpAddress": "{{address}}", "localNetworkAddressSpace": { "addressPrefixes": [{{networks}}] } } }
            """);

        arm.Add("connections", "cn-lab1", $$"""
            {
              "location": "westeurope",
              "properties": {
                "connectionType": "IPsec", "connectionStatus": "{{status}}", "connectionProtocol": "IKEv2", "connectionMode": "Default",
                "egressBytesTransferred": 1000, "ingressBytesTransferred": 2000,
                "virtualNetworkGateway1": { "id": "{{Gateway}}" }, "localNetworkGateway2": { "id": "{{LocalGateway}}" }{{extra}}
              }
            }
            """);
        arm.Keys[Connection] = key;
    }
}

public class AzureReaderTests
{
    private readonly SimulatedAzure _azure = new();
    private AzureReader Reader => new(_azure.GetArmClient());

    [Fact]
    public async Task ALink_IsReadWithBothItsEndsInAzure()
    {
        Hub.AddNetwork(_azure.Arm, withGatewaySubnet: true);
        Hub.AddGateway(_azure.Arm);
        Hub.AddConnection(_azure.Arm, extra: """
            , "ipsecPolicies": [ { "saLifeTimeSeconds": 3600, "saDataSizeKilobytes": 2048, "ipsecEncryption": "GCMAES256", "ipsecIntegrity": "GCMAES256",
              "ikeEncryption": "AES256", "ikeIntegrity": "SHA256", "dhGroup": "DHGroup14", "pfsGroup": "PFS2048" } ]
            """);

        var connection = Assert.Single(await Reader.ListConnectionsAsync(SimulatedAzure.SubscriptionId, default));
        var network = (await Reader.GetNetworkAsync(Hub.Network, default))!;
        var gateway = (await Reader.FindGatewayAsync(network, default))!;
        var localGateway = (await Reader.GetLocalGatewayAsync(connection.LocalGatewayId, default))!;

        Assert.True(connection.IsConnected);
        Assert.Equal((1000, 2000), (connection.BytesOut, connection.BytesIn));
        Assert.Equal(EncryptionSettings.Strong with { LifetimeSeconds = 3600, LifetimeKilobytes = 2048 }, connection.Encryption);

        Assert.Equal([Ipv4Prefix.Parse("10.0.0.0/16")], network.AddressSpace);
        Assert.Equal(["machines"], network.MachineSubnets.Select(s => s.Name));

        Assert.Equal(Hub.Gateway, gateway.Id);
        Assert.Equal(("VpnGw1AZ", "203.0.113.10", false), (gateway.Size, gateway.PublicAddress, gateway.HasBasicPublicIp));
        Assert.True(gateway is { IsVpn: true, IsRouteBased: true, IsRetired: false, IsActiveActive: false });

        Assert.Equal("198.51.100.7", localGateway.Address);
        Assert.Equal([Ipv4Prefix.Parse("192.168.100.0/24")], localGateway.Networks);
    }

    [Fact]
    public async Task AGatewayWithoutAPublicIpOfItsOwn_StillHasAnAddress()
    {
        Hub.AddNetwork(_azure.Arm, withGatewaySubnet: true);
        Hub.AddGateway(_azure.Arm, "Basic", withPublicIp: false);

        var gateway = (await Reader.GetGatewayAsync(Hub.Gateway, default))!;

        Assert.Equal("203.0.113.10", gateway.PublicAddress);
        Assert.Null(gateway.HasBasicPublicIp);
    }

    [Theory]
    [InlineData("Somepass1", KeyKind.BuiltIn)]
    [InlineData("another-key", KeyKind.Own)]
    public async Task TheBuiltInKey_IsRecognisedWithoutKeepingTheKey(string key, KeyKind expected)
    {
        Hub.AddNetwork(_azure.Arm, withGatewaySubnet: true);
        Hub.AddGateway(_azure.Arm);
        Hub.AddConnection(_azure.Arm, key: key);

        var connection = (await Reader.GetConnectionAsync(Hub.Connection, default, withKey: true))!;

        Assert.Equal(expected, connection.Key);
        Assert.DoesNotContain(key, connection.ToString());
    }

    [Fact]
    public async Task WhatDoesNotExist_IsNull_AndWhatMayNotBeRead_IsNot()
    {
        Assert.Null(await Reader.GetGatewayAsync(Hub.Gateway, default));

        _azure.Arm.Refuse["GET"] = (HttpStatusCode.Forbidden, "AuthorizationFailed", "The client has no authorization to perform this action.");
        await Assert.ThrowsAsync<RequestFailedException>(() => Reader.GetGatewayAsync(Hub.Gateway, default));

        // Azure answers this with 404 too, but it does not mean that the gateway is not there.
        _azure.Arm.Refuse["GET"] = (HttpStatusCode.NotFound, "SubscriptionNotFound", "The subscription could not be found.");
        await Assert.ThrowsAsync<RequestFailedException>(() => Reader.GetGatewayAsync(Hub.Gateway, default));
    }

    [Fact]
    public async Task AnErrorFromAzure_IsShownWithoutHeadersAndBody()
    {
        _azure.Arm.Refuse["GET"] = (HttpStatusCode.Forbidden, "AuthorizationFailed", "The client has no authorization to perform this action.");

        var reading = await Reading.TryAsync(() => Reader.GetNetworkAsync(Hub.Network, default));

        Assert.False(reading.IsKnown);
        Assert.Equal("The signed-in account has no permission for this. The client has no authorization to perform this action.", reading.Problem);
    }

    [Fact]
    public async Task RoutesRulesAndAdapters_AreReadForTheSubnetsOfTheNetworkOnly()
    {
        Hub.AddNetwork(_azure.Arm);
        var machines = _azure.Arm[Hub.Network]!["properties"]!["subnets"]![0]!;
        machines["properties"]!["routeTable"] = new JsonObject { ["id"] = SimulatedAzure.Id("routeTables", "rt-machines") };
        machines["properties"]!["networkSecurityGroup"] = new JsonObject { ["id"] = SimulatedAzure.Id("networkSecurityGroups", "nsg-hidden") };

        _azure.Arm.Add("routeTables", "rt-machines", """
            { "location": "westeurope", "properties": { "disableBgpRoutePropagation": true, "routes": [
              { "name": "to-firewall", "properties": { "addressPrefix": "192.168.0.0/16", "nextHopType": "VirtualAppliance", "nextHopIpAddress": "10.0.0.4" } } ] } }
            """);
        _azure.Arm.Add("routeTables", "rt-elsewhere", """{ "location": "westeurope", "properties": {} }""");

        foreach (var (name, subnet) in new[] { ("nic-web1", $"{Hub.Network}/subnets/machines"), ("nic-other", SimulatedAzure.Id("virtualNetworks", "vnet-other") + "/subnets/default") })
            _azure.Arm.Add("networkInterfaces", name, $$"""
                { "location": "westeurope", "properties": { "virtualMachine": { "id": "/subscriptions/{{SimulatedAzure.SubscriptionId}}/resourceGroups/rg-hub/providers/Microsoft.Compute/virtualMachines/web1" },
                  "dnsSettings": { "dnsServers": ["10.0.1.5"] },
                  "ipConfigurations": [ { "name": "ipconfig1", "properties": { "privateIPAddress": "10.0.1.4", "subnet": { "id": "{{subnet}}" } } } ] } }
                """);

        var access = await Reader.GetAccessAsync((await Reader.GetNetworkAsync(Hub.Network, default))!, default);

        var table = Assert.Single(access.RouteTables);
        Assert.True(table.IgnoresGatewayRoutes);
        Assert.Equal(new RouteFacts("to-firewall", Ipv4Prefix.Parse("192.168.0.0/16"), "VirtualAppliance", "10.0.0.4"), Assert.Single(table.Routes));

        var adapter = Assert.Single(access.Adapters);
        Assert.Equal(("nic-web1", "web1", "10.0.1.5"), (adapter.Name, adapter.MachineName, Assert.Single(adapter.DnsServers)));

        Assert.Equal("'nsg-hidden' is not visible to the signed-in account.", Assert.Single(access.NotRead));
    }

    [Theory]
    [InlineData("*", "Microsoft.Network/connections/write", true)]
    [InlineData("Microsoft.Network/*", "Microsoft.Network/connections/write", true)]
    [InlineData("microsoft.network/*/write", "Microsoft.Network/virtualNetworks/subnets/write", true)]
    [InlineData("*/read", "Microsoft.Network/connections/write", false)]
    [InlineData("Microsoft.Compute/*", "Microsoft.Network/connections/write", false)]
    [InlineData("Microsoft.Network/connections/write", "Microsoft.Network/connections/write", true)]
    [InlineData("Microsoft.Network/connections/write*/write", "Microsoft.Network/connections/write", false)]
    public void APermission_CoversWhatItsPatternMeans(string pattern, string operation, bool expected) =>
        Assert.Equal(expected, AzureReader.Covers(pattern, operation));

    [Fact]
    public async Task AnExcludedOperation_IsMissing_UnlessAnotherRoleHasIt()
    {
        _azure.Arm.Permissions = [Role(["*"], ["Microsoft.Network/virtualNetworkGateways/*"])];
        Assert.Equal(["Microsoft.Network/virtualNetworkGateways/write"], (await Permissions()).Missing);

        _azure.Arm.Permissions.Add(Role(["Microsoft.Network/virtualNetworkGateways/write"], []));
        Assert.Empty((await Permissions()).Missing);

        Task<PermissionFacts> Permissions() => Reader.GetPermissionsAsync(SimulatedAzure.SubscriptionId, SimulatedAzure.Group, default);
        static JsonNode Role(string[] actions, string[] notActions) => new JsonObject
        {
            ["actions"] = new JsonArray([.. actions.Select(a => JsonValue.Create(a))]),
            ["notActions"] = new JsonArray([.. notActions.Select(a => JsonValue.Create(a))]),
        };
    }

    [Fact]
    public async Task AHostInAzure_ShowsWhereItsAddressComesFrom_AndWhatStopsTheTunnel()
    {
        const string vm = $"/subscriptions/{SimulatedAzure.SubscriptionId}/resourceGroups/rg-hub/providers/Microsoft.Compute/virtualMachines/host1";
        _azure.Arm.Add("Microsoft.Compute/virtualMachines", "host1", $$"""
            { "location": "westeurope", "properties": { "networkProfile": { "networkInterfaces": [ { "id": "{{SimulatedAzure.Id("networkInterfaces", "nic-host1")}}" } ] } } }
            """);
        _azure.Arm.Add("virtualNetworks", "vnet-host", $$"""
            { "location": "westeurope", "properties": { "addressSpace": { "addressPrefixes": ["10.9.0.0/16"] }, "subnets": [
              { "name": "hosts", "properties": { "addressPrefix": "10.9.0.0/24", "networkSecurityGroup": { "id": "{{SimulatedAzure.Id("networkSecurityGroups", "nsg-host")}}" } } } ] } }
            """);
        _azure.Arm.Add("networkInterfaces", "nic-host1", $$"""
            { "location": "westeurope", "properties": { "ipConfigurations": [ { "name": "ipconfig1", "properties": {
              "privateIPAddress": "10.9.0.4", "primary": true, "subnet": { "id": "{{SimulatedAzure.Id("virtualNetworks", "vnet-host")}}/subnets/hosts" } } } ] } }
            """);
        _azure.Arm.Add("networkSecurityGroups", "nsg-host", """
            { "location": "westeurope", "properties": {
              "securityRules": [ { "name": "DenyNatTraversal", "properties": { "priority": 200, "direction": "Outbound", "access": "Deny", "protocol": "Udp",
                "sourceAddressPrefix": "*", "sourcePortRange": "*", "destinationAddressPrefix": "Internet", "destinationPortRange": "4500" } } ],
              "defaultSecurityRules": [ { "name": "AllowInternetOutBound", "properties": { "priority": 65001, "direction": "Outbound", "access": "Allow", "protocol": "*",
                "sourceAddressPrefix": "*", "sourcePortRange": "*", "destinationAddressPrefix": "Internet", "destinationPortRange": "*" } } ] } }
            """);

        var host = await Reader.GetHostAsync(vm, Ipv4Address.Parse("203.0.113.10"), default);

        Assert.Null(host.NotRead);
        Assert.Equal(AzureWayOut.Default, host.WayOut);
        Assert.Equal("Rule 'DenyNatTraversal' of the security group 'nsg-host' blocks UDP 4500 from this host.", Assert.Single(host.Blocks));
    }
}

public class AzureWriterTests
{
    private readonly SimulatedAzure _azure = new();
    private readonly List<string> _progress = [];
    private AzureWriter Writer => new(_azure.GetArmClient(), (_, _) => Task.CompletedTask);

    [Fact]
    public async Task ChangingAVirtualNetwork_KeepsItsSubnetsAndWhatThisVersionDoesNotKnow()
    {
        Hub.AddNetwork(_azure.Arm);

        await Writer.ChangeAsync(Hub.Network,
            n => n["properties"]!["addressSpace"]!["addressPrefixes"]!.AsArray().Add("10.1.0.0/27"), null, default);

        var network = _azure.Arm[Hub.Network]!;
        Assert.Equal(["10.0.0.0/16", "fd00:1::/48", "10.1.0.0/27"],
            network["properties"]!["addressSpace"]!["addressPrefixes"]!.AsArray().Select(p => (string)p!));
        Assert.Equal("machines", (string?)network["properties"]!["subnets"]!.AsArray().Single()!["name"]);
        Assert.True((bool?)network["properties"]!["aPropertyThisVersionDoesNotKnow"]!["keep"]);
        Assert.Equal("lab team", (string?)network["tags"]!["owner"]);
    }

    [Fact]
    public async Task AChangeThatSomeoneElseMadeInBetween_IsNotOverwritten()
    {
        Hub.AddNetwork(_azure.Arm);
        _azure.Arm.BeforeRequest = request =>
        {
            if (!request.StartsWith("PUT", StringComparison.Ordinal)) return;
            _azure.Arm[Hub.Network]!["etag"] = "W/\"someone-else\"";
        };

        var error = await Assert.ThrowsAsync<AzureOperationException>(() => Writer.ChangeAsync(Hub.Network,
            n => n["properties"]!["addressSpace"]!["addressPrefixes"]!.AsArray().Add("10.1.0.0/27"), null, default));

        Assert.Contains("Someone else changed 'vnet-hub'", error.Message);
        Assert.Equal(2, _azure.Arm[Hub.Network]!["properties"]!["addressSpace"]!["addressPrefixes"]!.AsArray().Count);
    }

    [Fact]
    public async Task ASlowChange_IsFollowedToItsEnd_AndAFailureHasItsReason()
    {
        Hub.AddNetwork(_azure.Arm, withGatewaySubnet: true);
        Hub.AddGateway(_azure.Arm);
        static void Resize(JsonObject gateway) => gateway["properties"]!["sku"]!["name"] = "VpnGw2AZ";

        await Writer.ChangeAsync(Hub.Gateway, Resize, _progress.Add, default);

        Assert.Equal("Succeeded", AzureWriter.StateOf(_azure.Arm[Hub.Gateway]));
        Assert.StartsWith("Azure: InProgress", _progress[0]);

        _azure.Arm.FailLater["vpngw-hub"] = "The subnet has no free address.";
        var error = await Assert.ThrowsAsync<AzureOperationException>(() => Writer.ChangeAsync(Hub.Gateway, Resize, null, default));
        Assert.Equal("Azure could not complete the change to 'vpngw-hub': The subnet has no free address. (OperationFailed)", error.Message);
    }

    [Fact]
    public async Task AShortOutageWhileWaiting_IsNoFailure_AndALongOneIs()
    {
        Hub.AddNetwork(_azure.Arm, withGatewaySubnet: true);
        Hub.AddGateway(_azure.Arm);
        var looks = 0;
        _azure.Arm.BeforeRequest = request =>
        {
            if (!request.Contains("/operations/")) return;
            if (++looks < 5) _azure.Arm.Refuse["/operations/"] = (HttpStatusCode.ServiceUnavailable, "ServiceUnavailable", "The service is unavailable.");
            else _azure.Arm.Refuse.Clear();
        };
        static void Resize(JsonObject gateway) => gateway["properties"]!["sku"]!["name"] = "VpnGw2AZ";

        await Writer.ChangeAsync(Hub.Gateway, Resize, _progress.Add, default);

        Assert.Contains(_progress, p => p.Contains("no answer at the moment"));

        looks = int.MinValue;
        await Assert.ThrowsAsync<RequestFailedException>(() => Writer.ChangeAsync(Hub.Gateway, Resize, null, default));
    }

    [Fact]
    public async Task WorkThatAnEarlierRunStarted_IsWaitedFor()
    {
        Hub.AddNetwork(_azure.Arm, withGatewaySubnet: true);
        Hub.AddGateway(_azure.Arm, "Basic");
        _azure.Arm[Hub.Gateway]!["properties"]!["provisioningState"] = "Updating";
        var looks = 0;
        _azure.Arm.BeforeRequest = _ =>
        {
            if (++looks == 3) _azure.Arm[Hub.Gateway]!["properties"]!["provisioningState"] = "Succeeded";
        };

        await Writer.WaitUntilReadyAsync(Hub.Gateway, null, default);

        Assert.Equal(3, looks);
        Assert.Empty(_azure.Arm.Changes);
    }

    [Fact]
    public async Task ADelete_EndsWhenTheResourceIsGone()
    {
        Hub.AddNetwork(_azure.Arm, withGatewaySubnet: true);
        Hub.AddGateway(_azure.Arm);

        await Writer.DeleteAsync(Hub.Gateway, null, default);
        await Writer.DeleteAsync(Hub.Gateway, null, default); // Already gone.

        Assert.Null(_azure.Arm[Hub.Gateway]);
    }

    [Fact]
    public async Task AMigration_IsFollowedThroughItsPhases()
    {
        Hub.AddNetwork(_azure.Arm, withGatewaySubnet: true);
        Hub.AddGateway(_azure.Arm, "VpnGw1", publicIpSize: "Basic");

        foreach (var phase in new[] { "prepare", "execute", "commit" })
            await Writer.MigrateGatewayAsync(Hub.Gateway, phase, null, default, TimeSpan.FromHours(1));

        var gateway = (await new AzureReader(_azure.GetArmClient()).GetGatewayAsync(Hub.Gateway, default))!;
        Assert.Equal(("VpnGw1AZ", "CommitSucceeded", false), (gateway.Size, gateway.MigrationPhase, gateway.HasBasicPublicIp));
    }
}
