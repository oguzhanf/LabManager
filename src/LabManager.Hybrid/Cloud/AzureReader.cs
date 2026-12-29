using System.Text.Json.Nodes;
using Azure;
using Azure.Core;
using Azure.ResourceManager;
using Azure.ResourceManager.Compute;
using Azure.ResourceManager.Network;
using Azure.ResourceManager.Network.Models;
using Azure.ResourceManager.Resources;
using LabManager.Core.Networking;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Cloud;

/// <summary>
/// Reads what a link consists of in Azure. "Null" always means that the resource does not exist. Everything else
/// that goes wrong throws, so that nobody takes "may not be read" for "is not there".
/// </summary>
internal sealed class AzureReader(ArmClient client)
{
    /// <summary>The operations a link needs in the resource group of the virtual network.</summary>
    private static readonly string[] NeededOperations =
    [
        "Microsoft.Network/virtualNetworkGateways/write",
        "Microsoft.Network/publicIPAddresses/write",
        "Microsoft.Network/publicIPAddresses/join/action",
        "Microsoft.Network/virtualNetworks/subnets/write",
        "Microsoft.Network/virtualNetworks/subnets/join/action",
        "Microsoft.Network/localNetworkGateways/write",
        "Microsoft.Network/connections/write",
        "Microsoft.Network/connections/sharedKey/action",
    ];

    private readonly ArmJson _json = new(client);

    // --- Links -----------------------------------------------------------------

    /// <summary>Every site-to-site connection of a subscription, whoever made it.</summary>
    public async Task<IReadOnlyList<ConnectionFacts>> ListConnectionsAsync(string subscriptionId, CancellationToken ct)
    {
        // There is no list of connections for a whole subscription, only the general list of resources, and that
        // has neither the state nor the traffic.
        var ids = new List<string>();
        var resources = Subscription(subscriptionId)
            .GetGenericResourcesAsync("resourceType eq 'Microsoft.Network/connections'", cancellationToken: ct);
        await foreach (var resource in resources) ids.Add(resource.Id.ToString());

        var connections = await ForEachAsync(ids, id => GetConnectionAsync(id, ct));
        return connections.OfType<ConnectionFacts>().ToList();
    }

    /// <summary>The ids of everything in a subscription that has a type a link creates, so a new one gets a free name.</summary>
    public async Task<IReadOnlyList<string>> ListLinkResourcesAsync(string subscriptionId, CancellationToken ct)
    {
        string[] types = ["virtualNetworkGateways", "publicIPAddresses", "localNetworkGateways", "connections"];
        var filter = string.Join(" or ", types.Select(t => $"resourceType eq 'Microsoft.Network/{t}'"));

        var ids = new List<string>();
        await foreach (var resource in Subscription(subscriptionId).GetGenericResourcesAsync(filter, cancellationToken: ct)) ids.Add(resource.Id.ToString());
        return ids;
    }

    /// <summary>A site-to-site connection. Null as well for a connection of another type, which is no link.</summary>
    public async Task<ConnectionFacts?> GetConnectionAsync(string id, CancellationToken ct, bool withKey = false)
    {
        var connection = client.GetVirtualNetworkGatewayConnectionResource(new ResourceIdentifier(id));
        var data = (await OrNull(() => connection.GetAsync(ct)))?.Data;
        if (data is null || data.ConnectionType != VirtualNetworkGatewayConnectionType.IPsec) return null;

        var policy = data.IPsecPolicies.FirstOrDefault();

        return new ConnectionFacts
        {
            Id = data.Id.ToString(),
            Name = data.Name,
            Location = data.Location?.Name ?? "",
            GatewayId = data.VirtualNetworkGateway1.Id.ToString(),
            LocalGatewayId = data.LocalNetworkGateway2?.Id?.ToString() ?? "",
            Status = data.ConnectionStatus?.ToString() ?? "Unknown",
            State = data.ProvisioningState?.ToString() ?? "",
            BytesOut = data.EgressBytesTransferred ?? 0,
            BytesIn = data.IngressBytesTransferred ?? 0,
            Encryption = policy is null ? null : new EncryptionSettings
            {
                IkeEncryption = policy.IkeEncryption.ToString(),
                IkeIntegrity = policy.IkeIntegrity.ToString(),
                DhGroup = policy.DhGroup.ToString(),
                IpsecEncryption = policy.IPsecEncryption.ToString(),
                IpsecIntegrity = policy.IPsecIntegrity.ToString(),
                PfsGroup = policy.PfsGroup.ToString(),
                LifetimeSeconds = policy.SaLifeTimeSeconds,
                LifetimeKilobytes = policy.SaDataSizeKilobytes,
            },
            Mode = data.ConnectionMode?.ToString() ?? "Default",
            Protocol = data.ConnectionProtocol?.ToString() ?? "IKEv2",
            UsesPolicySelectors = data.UsePolicyBasedTrafficSelectors ?? false,
            Key = withKey ? await GetKeyKindAsync(connection, ct) : KeyKind.Unknown,
            Tags = data.Tags.ToDictionary(),
        };
    }

    /// <summary>The key itself, or null when there is none. Handle with care: never log it or put it in a message.</summary>
    public async Task<string?> GetSharedKeyAsync(string connectionId, CancellationToken ct) =>
        (await OrNull(() => client.GetVirtualNetworkGatewayConnectionResource(new ResourceIdentifier(connectionId))
            .GetSharedKeyAsync(ct)))?.Value;

    private static async Task<KeyKind> GetKeyKindAsync(VirtualNetworkGatewayConnectionResource connection, CancellationToken ct)
    {
        try
        {
            var key = (await connection.GetSharedKeyAsync(ct)).Value.Value;
            return AutomatedLabLinks.IsBuiltInKey(key) ? KeyKind.BuiltIn : KeyKind.Own;
        }
        catch (RequestFailedException)
        {
            // Reading keys is a permission of its own. Without it, everything else about the link is still known.
            return KeyKind.Unknown;
        }
    }

    public async Task<LocalGatewayFacts?> GetLocalGatewayAsync(string id, CancellationToken ct)
    {
        var data = (await OrNull(() => client.GetLocalNetworkGatewayResource(new ResourceIdentifier(id)).GetAsync(ct)))?.Data;

        return data is null ? null : new LocalGatewayFacts
        {
            Id = data.Id.ToString(),
            Name = data.Name,
            Address = NullIfEmpty(data.GatewayIPAddress),
            DnsName = NullIfEmpty(data.Fqdn),
            Networks = Prefixes(data.LocalNetworkAddressSpace?.AddressPrefixes),
            State = data.ProvisioningState?.ToString() ?? "",
            Tags = data.Tags.ToDictionary(),
        };
    }

    // --- Networks and gateways ---------------------------------------------------

    public async Task<IReadOnlyList<NetworkFacts>> ListNetworksAsync(string subscriptionId, CancellationToken ct)
    {
        var networks = new List<NetworkFacts>();
        await foreach (var network in Subscription(subscriptionId).GetVirtualNetworksAsync(ct)) networks.Add(ToFacts(network.Data));
        return networks;
    }

    public async Task<NetworkFacts?> GetNetworkAsync(string id, CancellationToken ct)
    {
        var network = await OrNull(() => client.GetVirtualNetworkResource(new ResourceIdentifier(id)).GetAsync(cancellationToken: ct));
        return network is null ? null : ToFacts(network.Data);
    }

    /// <summary>The gateway of a network, or null when it has none. It is found by its address in the GatewaySubnet.</summary>
    public async Task<GatewayFacts?> FindGatewayAsync(NetworkFacts network, CancellationToken ct)
    {
        // A network can have a VPN gateway and an ExpressRoute gateway next to each other.
        GatewayFacts? other = null;

        foreach (var id in (network.GatewaySubnet?.UsedBy ?? []).Select(OwnerOf).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!id.Contains("/virtualNetworkGateways/", StringComparison.OrdinalIgnoreCase)) continue;

            var gateway = await GetGatewayAsync(id, ct);
            if (gateway?.IsVpn == true) return gateway;
            other ??= gateway;
        }

        return other;
    }

    public async Task<GatewayFacts?> GetGatewayAsync(string id, CancellationToken ct)
    {
        var data = (await OrNull(() => client.GetVirtualNetworkGatewayResource(new ResourceIdentifier(id)).GetAsync(ct)))?.Data;
        if (data is null) return null;

        var publicIpId = data.IPConfigurations.FirstOrDefault()?.PublicIPAddressId?.ToString();
        PublicIpFacts? publicIp = null;

        try
        {
            if (publicIpId is not null) publicIp = await GetPublicIpAsync(publicIpId, ct);
        }
        catch (RequestFailedException)
        {
            // The gateway knows its own addresses too, so the link can still be judged.
        }

        // Azure keeps the public IP of some Basic gateways to itself. Their address is only here.
        var tunnelAddress = data.BgpSettings?.BgpPeeringAddresses.SelectMany(a => a.TunnelIPAddresses).FirstOrDefault();
        var migration = data.VirtualNetworkGatewayMigrationStatus;

        return new GatewayFacts
        {
            Id = data.Id.ToString(),
            Name = data.Name,
            Location = data.Location?.Name ?? "",
            VirtualNetworkId = data.IPConfigurations.FirstOrDefault()?.SubnetId is { } subnet ? OwnerOf(subnet.ToString()) : "",
            Size = data.Sku?.Name?.ToString() ?? "",
            IsVpn = data.GatewayType == VirtualNetworkGatewayType.Vpn,
            IsRouteBased = data.VpnType == VpnType.RouteBased,
            IsActiveActive = data.IsActive ?? false,
            State = data.ProvisioningState?.ToString() ?? "",
            PublicIpId = publicIpId,
            PublicAddress = publicIp?.Address ?? NullIfEmpty(tunnelAddress),
            HasBasicPublicIp = publicIp?.IsBasic,
            MigrationPhase = migration?.Phase is { } phase && phase != VirtualNetworkGatewayMigrationPhase.None ? phase.ToString() : null,
            MigrationError = NullIfEmpty(migration?.ErrorMessage),
            HasPointToSite = data.VpnClientConfiguration is { } clients && (clients.VpnClientAddressPrefixes.Count > 0 || clients.VngClientConnectionConfigurations.Count > 0),
            Tags = data.Tags.ToDictionary(),
        };
    }

    public async Task<PublicIpFacts?> GetPublicIpAsync(string id, CancellationToken ct)
    {
        var data = (await OrNull(() => client.GetPublicIPAddressResource(new ResourceIdentifier(id)).GetAsync(cancellationToken: ct)))?.Data;

        return data is null ? null : new PublicIpFacts
        {
            Id = data.Id.ToString(),
            Name = data.Name,
            Address = NullIfEmpty(data.IPAddress),
            IsBasic = data.Sku?.Name is not { } sku || sku == PublicIPAddressSkuName.Basic,
            UsedBy = data.IPConfiguration?.Id?.ToString(),
            Tags = data.Tags.ToDictionary(),
        };
    }

    /// <summary>Whether a machine in Azure exists and runs. Null when it does not exist.</summary>
    public async Task<AzureServerFacts?> GetServerAsync(string machineId, CancellationToken ct)
    {
        var view = await OrNull(() => client.GetVirtualMachineResource(new ResourceIdentifier(machineId)).InstanceViewAsync(ct));
        return view is null ? null : new AzureServerFacts(machineId,
            view.Statuses.FirstOrDefault(s => s.Code?.StartsWith("PowerState/", StringComparison.OrdinalIgnoreCase) == true)?.DisplayStatus ?? "state not known");
    }

    /// <summary>The other connections of a gateway, with what their local network gateways say.</summary>
    public async Task<IReadOnlyList<OtherLinkFacts>> ListOtherLinksAsync(
        string gatewayId, string? connectionId, CancellationToken ct)
    {
        var connections = new List<VirtualNetworkGatewayConnectionListEntity>();
        var gateway = client.GetVirtualNetworkGatewayResource(new ResourceIdentifier(gatewayId));
        await foreach (var connection in gateway.GetConnectionsAsync(ct))
            if (!ResourceIds.Same(connection.Id?.ToString(), connectionId)) connections.Add(connection);

        return await ForEachAsync(connections, async connection =>
        {
            var localGatewayId = connection.LocalNetworkGateway2Id?.ToString();
            var localGateway = localGatewayId is null ? null : await GetLocalGatewayAsync(localGatewayId, ct);

            return new OtherLinkFacts
            {
                ConnectionId = connection.Id!.ToString(),
                Name = connection.Name ?? ResourceIds.NameOf(connection.Id!.ToString()),
                LocalGatewayId = localGatewayId,
                Address = localGateway?.Address,
                Networks = localGateway?.Networks ?? [],
            };
        });
    }

    // --- What decides whether machines are reached -----------------------------------

    /// <summary>The route tables, security groups and adapters of a network. What may not be read is listed.</summary>
    public async Task<AccessFacts> GetAccessAsync(NetworkFacts network, CancellationToken ct)
    {
        var notRead = new List<string>();
        var subscription = Subscription(ResourceIds.SubscriptionOf(network.Id));

        async Task<List<T>> List<T>(string what, Func<IAsyncEnumerable<T>> read)
        {
            var found = new List<T>();
            try
            {
                await foreach (var item in read()) found.Add(item);
            }
            catch (RequestFailedException ex)
            {
                notRead.Add($"{what}: {ErrorText.Of(ex)}");
            }
            return found;
        }

        // One list each for the whole subscription is a few requests. One request per adapter could be hundreds.
        var adapters = (await List("Network adapters", () => subscription.GetNetworkInterfacesAsync(ct)))
            .Select(a => ToFacts(a.Data))
            .Where(a => network.Subnets.Any(s => ResourceIds.Same(s.Id, a.SubnetId)))
            .ToList();

        var tableIds = network.Subnets.Select(s => s.RouteTableId).ToList();
        var groupIds = network.Subnets.Select(s => s.SecurityGroupId).Concat(adapters.Select(a => a.SecurityGroupId)).ToList();

        bool IsOneOf(List<string?> ids, string id) => ids.Any(i => ResourceIds.Same(i, id));

        var tables = !tableIds.Any(i => i is not null) ? [] :
            (await List("Route tables", () => subscription.GetRouteTablesAsync(ct)))
            .Select(t => ToFacts(t.Data)).Where(t => IsOneOf(tableIds, t.Id)).ToList();

        var groups = !groupIds.Any(i => i is not null) ? [] :
            (await List("Security groups", () => subscription.GetNetworkSecurityGroupsAsync(ct)))
            .Select(g => ToFacts(g.Data)).Where(g => IsOneOf(groupIds, g.Id)).ToList();

        // A list leaves out what the account may not see, without a word.
        foreach (var id in tableIds.Concat(groupIds).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            if (!tables.Any(t => ResourceIds.Same(t.Id, id)) && !groups.Any(g => ResourceIds.Same(g.Id, id)))
                notRead.Add($"'{ResourceIds.NameOf(id)}' is not visible to the signed-in account.");

        return new AccessFacts { RouteTables = tables, SecurityGroups = groups, Adapters = adapters, NotRead = notRead };
    }

    /// <summary>Which of the operations a link needs the account does not have in a resource group.</summary>
    public async Task<PermissionFacts> GetPermissionsAsync(string subscriptionId, string resourceGroup, CancellationToken ct)
    {
        var answer = await _json.GetAsync(
            $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.Authorization/permissions",
            ct, version: "2022-04-01");

        var permissions = (answer?["value"] as JsonArray ?? [])
            .Select(p => (
                Allowed: Patterns(p?["actions"]),
                Excluded: Patterns(p?["notActions"])))
            .ToList();

        return new PermissionFacts
        {
            Missing = NeededOperations
                .Where(o => !permissions.Any(p => p.Allowed.Any(a => Covers(a, o)) && !p.Excluded.Any(e => Covers(e, o))))
                .ToList(),
        };

        static List<string> Patterns(JsonNode? list) => (list as JsonArray ?? []).Select(a => (string?)a ?? "").ToList();
    }

    /// <summary>Compares an operation with a pattern such as "Microsoft.Network/*/write".</summary>
    internal static bool Covers(string pattern, string operation)
    {
        var parts = pattern.Split('*');
        if (parts.Length == 1) return pattern.Equals(operation, StringComparison.OrdinalIgnoreCase);

        if (!operation.StartsWith(parts[0], StringComparison.OrdinalIgnoreCase)) return false;
        var at = parts[0].Length;

        foreach (var part in parts[1..^1])
        {
            var next = operation.IndexOf(part, at, StringComparison.OrdinalIgnoreCase);
            if (next < 0) return false;
            at = next + part.Length;
        }

        return operation.Length - at >= parts[^1].Length && operation.EndsWith(parts[^1], StringComparison.OrdinalIgnoreCase);
    }

    // --- This host, when it is an Azure machine ----------------------------------------

    /// <summary>How this host gets to the internet, and whether its own network lets a tunnel out.</summary>
    /// <param name="gatewayAddress">The Azure gateway, or null when there is none yet.</param>
    public async Task<AzureHostFacts> GetHostAsync(string machineId, Ipv4Address? gatewayAddress, CancellationToken ct)
    {
        var host = new AzureHostFacts { MachineId = machineId };

        try
        {
            var machine = await OrNull(() => client.GetVirtualMachineResource(new ResourceIdentifier(machineId)).GetAsync(cancellationToken: ct));
            var adapterId = machine?.Data.NetworkProfile?.NetworkInterfaces
                .OrderByDescending(n => n.Primary == true).FirstOrDefault()?.Id;
            if (adapterId is null) return host with { NotRead = "This host's Azure machine was not found in the selected tenant." };

            var adapter = (await client.GetNetworkInterfaceResource(adapterId).GetAsync(cancellationToken: ct)).Value.Data;
            var address = adapter.IPConfigurations.OrderByDescending(c => c.Primary == true).First();
            var subnet = (await client.GetSubnetResource(address.Subnet.Id).GetAsync(cancellationToken: ct)).Value.Data;
            var network = await GetNetworkAsync(OwnerOf(address.Subnet.Id.ToString()), ct);

            var blocks = await FindHostBlocksAsync(adapter, address, subnet, network?.AddressSpace ?? [], gatewayAddress, ct);

            // A NAT gateway comes before a public IP on the adapter.
            if (subnet.NatGatewayId is { } natGatewayId)
                return host with { WayOut = AzureWayOut.NatGateway, PublicAddresses = await GetNatAddressesAsync(natGatewayId, ct), Blocks = blocks };

            if (address.PublicIPAddress?.Id is { } publicIpId)
            {
                var publicIp = (await client.GetPublicIPAddressResource(publicIpId).GetAsync(cancellationToken: ct)).Value.Data;
                return host with { WayOut = AzureWayOut.OwnPublicIp, PublicAddresses = Addresses([publicIp.IPAddress]), Blocks = blocks };
            }

            var isBehindLoadBalancer = address.LoadBalancerBackendAddressPools.Count > 0;
            return host with { WayOut = isBehindLoadBalancer ? AzureWayOut.Unknown : AzureWayOut.Default, Blocks = blocks };
        }
        catch (RequestFailedException ex)
        {
            return host with { NotRead = ErrorText.Of(ex) };
        }
    }

    private async Task<IReadOnlyList<Ipv4Address>> GetNatAddressesAsync(ResourceIdentifier natGatewayId, CancellationToken ct)
    {
        var gateway = (await client.GetNatGatewayResource(natGatewayId).GetAsync(cancellationToken: ct)).Value.Data;
        var addresses = new List<Ipv4Address>();

        foreach (var ip in gateway.PublicIPAddresses)
            addresses.AddRange(Addresses([(await client.GetPublicIPAddressResource(ip.Id).GetAsync(cancellationToken: ct)).Value.Data.IPAddress]));

        foreach (var reference in gateway.PublicIPPrefixes)
        {
            var text = (await client.GetPublicIPPrefixResource(reference.Id).GetAsync(cancellationToken: ct)).Value.Data.IPPrefix;
            if (Ipv4Prefix.TryParse(text, out var prefix))
                addresses.AddRange(Enumerable.Range(0, (int)prefix.AddressCount).Select(i => prefix.AddressAt(i)));
        }

        return addresses;
    }

    private async Task<IReadOnlyList<string>> FindHostBlocksAsync(
        NetworkInterfaceData adapter, NetworkInterfaceIPConfigurationData address, SubnetData subnet,
        IReadOnlyList<Ipv4Prefix> network, Ipv4Address? gatewayAddress, CancellationToken ct)
    {
        var blocks = new List<string>();
        if (!Ipv4Address.TryParse(address.PrivateIPAddress, out var from)) return blocks;

        // Without a gateway yet, any address on the internet gives the same answer.
        var source = Ipv4Prefix.Containing(from, 32);
        var target = Ipv4Prefix.Containing(gatewayAddress ?? Ipv4Address.Parse("20.0.0.1"), 32);

        foreach (var groupId in new[] { adapter.NetworkSecurityGroup?.Id, subnet.NetworkSecurityGroup?.Id }.OfType<ResourceIdentifier>())
        {
            var group = ToFacts((await client.GetNetworkSecurityGroupResource(groupId).GetAsync(cancellationToken: ct)).Value.Data);

            foreach (var port in new[] { 500, 4500 })
                if (NetworkRules.FindBlock(group, new Traffic(false, source, target, "Udp", port), network) is { } block)
                    blocks.Add($"Rule '{block.Rule.Name}' of the security group '{group.Name}' blocks UDP {port} from this host.");
        }

        if (subnet.RouteTable?.Id is { } tableId)
        {
            var table = ToFacts((await client.GetRouteTableResource(tableId).GetAsync(cancellationToken: ct)).Value.Data);
            var route = table.Routes
                .Where(r => r.Destination is { } to && to.Contains(target))
                .OrderByDescending(r => r.Destination!.Value.Length)
                .FirstOrDefault();

            if (route?.NextHop == "None")
                blocks.Add($"Route '{route.Name}' of the route table '{table.Name}' drops traffic from this host to the internet.");
            else if (route?.NextHop == "VirtualAppliance")
                blocks.Add($"Route '{route.Name}' sends traffic from this host through {route.NextHopAddress}. UDP 500 and 4500 must be allowed there.");
        }

        return blocks;
    }

    // --- Conversions --------------------------------------------------------------------

    private static NetworkFacts ToFacts(VirtualNetworkData data) => new()
    {
        Id = data.Id.ToString(),
        Name = data.Name,
        Location = data.Location?.Name ?? "",
        AddressSpace = Prefixes(data.AddressSpace?.AddressPrefixes),
        DnsServers = data.DhcpOptionsDnsServers.ToList(),
        Subnets = data.Subnets.Select(s => new SubnetFacts
        {
            Id = s.Id.ToString(),
            Name = s.Name,
            // A subnet has one prefix or a list of them, and Azure fills only one of the two properties.
            Prefixes = Prefixes(s.AddressPrefixes.Count > 0 ? s.AddressPrefixes : s.AddressPrefix is null ? [] : [s.AddressPrefix]),
            RouteTableId = s.RouteTable?.Id?.ToString(),
            SecurityGroupId = s.NetworkSecurityGroup?.Id?.ToString(),
            UsedBy = s.IPConfigurations.Select(c => c.Id.ToString()).ToList(),
        }).ToList(),
        Peerings = data.VirtualNetworkPeerings.Select(p => new PeeringFacts
        {
            Name = p.Name,
            RemoteNetworkId = p.RemoteVirtualNetworkId?.ToString() ?? "",
            RemoteAddressSpace = Prefixes(
                p.RemoteVirtualNetworkAddressSpace?.AddressPrefixes ?? p.RemoteAddressSpace?.AddressPrefixes),
        }).ToList(),
    };

    private static AzureAdapterFacts ToFacts(NetworkInterfaceData data) => new()
    {
        Id = data.Id.ToString(),
        Name = data.Name,
        SubnetId = data.IPConfigurations.FirstOrDefault()?.Subnet?.Id?.ToString() ?? "",
        MachineId = data.VirtualMachineId?.ToString(),
        Addresses = Addresses(data.IPConfigurations.Select(c => c.PrivateIPAddress)),
        SecurityGroupId = data.NetworkSecurityGroup?.Id?.ToString(),
        DnsServers = data.DnsSettings?.DnsServers.ToList() ?? [],
    };

    private static RouteTableFacts ToFacts(RouteTableData data) => new()
    {
        Id = data.Id.ToString(),
        Name = data.Name,
        IgnoresGatewayRoutes = data.DisableBgpRoutePropagation ?? false,
        Routes = data.Routes.Select(r => new RouteFacts(
            r.Name,
            Ipv4Prefix.TryParseHost(r.AddressPrefix, out _, out var to) ? to : null,
            r.NextHopType?.ToString() ?? "",
            NullIfEmpty(r.NextHopIPAddress))).ToList(),
    };

    private static SecurityGroupFacts ToFacts(NetworkSecurityGroupData data) => new()
    {
        Id = data.Id.ToString(),
        Name = data.Name,
        Rules = data.SecurityRules.Concat(data.DefaultSecurityRules).Select(r => new SecurityRuleFacts
        {
            Name = r.Name,
            Priority = r.Priority ?? int.MaxValue,
            IsInbound = r.Direction == SecurityRuleDirection.Inbound,
            Allows = r.Access == SecurityRuleAccess.Allow,
            Protocol = r.Protocol?.ToString() ?? "*",
            Sources = OneOrMany(r.SourceAddressPrefix, r.SourceAddressPrefixes),
            Destinations = OneOrMany(r.DestinationAddressPrefix, r.DestinationAddressPrefixes),
            SourcePorts = OneOrMany(r.SourcePortRange, r.SourcePortRanges),
            DestinationPorts = OneOrMany(r.DestinationPortRange, r.DestinationPortRanges),
            UsesApplicationGroups = r.SourceApplicationSecurityGroups.Count > 0 || r.DestinationApplicationSecurityGroups.Count > 0,
        }).ToList(),
    };

    private static IReadOnlyList<string> OneOrMany(string? one, IList<string> many) =>
        many.Count > 0 ? many.ToList() : string.IsNullOrEmpty(one) ? [] : [one];

    /// <summary>The IPv4 ranges among these. IPv6 ranges are left out, because links carry IPv4 only.</summary>
    private static List<Ipv4Prefix> Prefixes(IEnumerable<string>? texts) =>
        (texts ?? []).Select(t => Ipv4Prefix.TryParseHost(t, out _, out var p) ? p : (Ipv4Prefix?)null).OfType<Ipv4Prefix>().ToList();

    private static List<Ipv4Address> Addresses(IEnumerable<string?> texts) =>
        texts.Select(t => Ipv4Address.TryParse(t, out var a) ? a : (Ipv4Address?)null).OfType<Ipv4Address>().ToList();

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    /// <summary>The resource an id is inside of: the gateway of an address configuration, the network of a subnet.</summary>
    private static string OwnerOf(string id) => new ResourceIdentifier(id).Parent?.ToString() ?? id;

    private SubscriptionResource Subscription(string id) =>
        client.GetSubscriptionResource(SubscriptionResource.CreateResourceIdentifier(id));

    private static async Task<T?> OrNull<T>(Func<Task<Response<T>>> get) where T : class
    {
        try
        {
            return (await get()).Value;
        }
        catch (RequestFailedException ex) when (ArmJson.MeansAbsent(ex))
        {
            return null;
        }
    }

    /// <summary>Runs a few requests at a time and keeps the order.</summary>
    private static async Task<IReadOnlyList<TResult>> ForEachAsync<T, TResult>(
        IReadOnlyList<T> items, Func<T, Task<TResult>> read)
    {
        using var slots = new SemaphoreSlim(6);
        return await Task.WhenAll(items.Select(async item =>
        {
            await slots.WaitAsync();
            try { return await read(item); }
            finally { slots.Release(); }
        }));
    }
}
