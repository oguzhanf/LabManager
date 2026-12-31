using LabManager.Core.Networking;

namespace LabManager.Hybrid.Model;

/// <summary>An Azure virtual network as it is now.</summary>
public sealed record NetworkFacts
{
    public const string GatewaySubnetName = "GatewaySubnet";

    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Location { get; init; }

    /// <summary>The IPv4 ranges. IPv6 ranges are left out, because links carry IPv4 only.</summary>
    public required IReadOnlyList<Ipv4Prefix> AddressSpace { get; init; }

    public IReadOnlyList<SubnetFacts> Subnets { get; init; } = [];
    public IReadOnlyList<PeeringFacts> Peerings { get; init; } = [];

    /// <summary>The network's own DNS servers. Empty when Azure's DNS is used.</summary>
    public IReadOnlyList<string> DnsServers { get; init; } = [];

    public SubnetFacts? GatewaySubnet =>
        Subnets.FirstOrDefault(s => s.Name.Equals(GatewaySubnetName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The subnets that can have machines in them.</summary>
    public IEnumerable<SubnetFacts> MachineSubnets => Subnets.Where(s => s != GatewaySubnet);

    /// <summary>The peered networks that use the gateway of this one, so a link reaches them as well.</summary>
    public IEnumerable<PeeringFacts> SharesGatewayWith => Peerings.Where(p => p.GatewayUse == GatewayUse.Yes);

    /// <summary>Every range that is reached through the gateway of this network. Its own come first.</summary>
    public IReadOnlyList<Ipv4Prefix> LinkedRanges => [.. AddressSpace.Concat(SharesGatewayWith.SelectMany(p => p.RemoteAddressSpace)).Distinct()];

    /// <summary>
    /// The ones among them with addresses of somebody on the internet. With a route to such a range, the lab sends what is
    /// meant for that owner into the tunnel, and everybody who may change one of these networks can add a range.
    /// </summary>
    public IReadOnlyList<PublicRange> PublicRanges =>
    [
        .. AddressSpace.Select(r => new PublicRange(r, Name))
            .Concat(SharesGatewayWith.SelectMany(p => p.RemoteAddressSpace, (p, r) => new PublicRange(r, ResourceIds.NameOf(p.RemoteNetworkId))))
            .Where(r => LabManager.Azure.Networking.NetworkRules.IsPublic(r.Range)).DistinctBy(r => r.Range),
    ];
}

/// <param name="Network">The name of the virtual network that has it.</param>
public sealed record PublicRange(Ipv4Prefix Range, string Network)
{
    /// <summary>For the start of a warning.</summary>
    public override string ToString() => $"The virtual network '{Network}' has the range {Range}, which is not private.";
}

public sealed record SubnetFacts
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<Ipv4Prefix> Prefixes { get; init; }
    public string? RouteTableId { get; init; }
    public string? SecurityGroupId { get; init; }

    /// <summary>What has an address in the subnet, by the id of its address configuration.</summary>
    public IReadOnlyList<string> UsedBy { get; init; } = [];
}

/// <summary>Whether a peered network uses the gateway of this one. Both sides of the peering have to be set for that.</summary>
public enum GatewayUse
{
    /// <summary>No, and nothing says that it should.</summary>
    No,

    /// <summary>This side allows it, and the other does not do it. Machines there then have no way back to the lab.</summary>
    OnlyAllowed,

    /// <summary>This side allows it, and the other could not be read.</summary>
    Unknown,

    Yes,
}

/// <summary>A peering with another virtual network.</summary>
public sealed record PeeringFacts
{
    public required string Name { get; init; }
    public required string RemoteNetworkId { get; init; }
    public IReadOnlyList<Ipv4Prefix> RemoteAddressSpace { get; init; } = [];

    public GatewayUse GatewayUse { get; init; }

    /// <summary>The name of the peering on the other side, when it was read.</summary>
    public string? OtherSide { get; init; }

    /// <summary>Why the other side is not known.</summary>
    public string? NotRead { get; init; }

    /// <summary>Why a link does not reach this network although it may use the gateway. Null when it does, and when nothing says that it should.</summary>
    public string? Obstacle => GatewayUse switch
    {
        GatewayUse.OnlyAllowed => $"The link does not reach '{ResourceIds.NameOf(RemoteNetworkId)}'. That network may use the gateway, but its own side of the peering does not, so its machines have no way back to the lab.",
        GatewayUse.Unknown => $"It is not known whether the link reaches '{ResourceIds.NameOf(RemoteNetworkId)}'. That network may use the gateway, but its own side of the peering could not be read. {NotRead}".TrimEnd(),
        _ => null,
    };
}

/// <summary>A gateway of a virtual network.</summary>
public sealed record GatewayFacts
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Location { get; init; }

    /// <summary>The network it is in, or an empty text when Azure does not say.</summary>
    public string VirtualNetworkId { get; init; } = "";

    /// <summary>The SKU name: "Basic", "VpnGw1AZ".</summary>
    public required string Size { get; init; }

    /// <summary>False for an ExpressRoute gateway.</summary>
    public required bool IsVpn { get; init; }

    /// <summary>False for a policy-based gateway, which Windows cannot connect to.</summary>
    public required bool IsRouteBased { get; init; }

    public bool IsActiveActive { get; init; }

    /// <summary>"Succeeded", "Updating", "Failed".</summary>
    public required string State { get; init; }

    public string? PublicIpId { get; init; }
    public string? PublicAddress { get; init; }

    /// <summary>True for a public IP of the retired Basic kind. Null when it could not be read.</summary>
    public bool? HasBasicPublicIp { get; init; }

    /// <summary>How far a migration to a Standard public IP has come: "PrepareSucceeded". Null when none was started.</summary>
    public string? MigrationPhase { get; init; }

    public string? MigrationError { get; init; }

    /// <summary>True when single computers also connect to it, with point-to-site VPN.</summary>
    public bool HasPointToSite { get; init; }

    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    public bool IsRetired => GatewaySizes.Find(Size)?.IsRetired == true;
}

public sealed record PublicIpFacts
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Address { get; init; }

    /// <summary>True for the retired Basic kind.</summary>
    public bool IsBasic { get; init; }

    /// <summary>What it belongs to, by the id of the address configuration. Null when nothing uses it.</summary>
    public string? UsedBy { get; init; }

    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();
}

/// <summary>A machine in Azure that answers DNS requests for the link.</summary>
/// <param name="State">"VM running", "VM deallocated".</param>
public sealed record AzureServerFacts(string MachineId, string State)
{
    public bool IsRunning => State.Equals("VM running", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A local network gateway: what Azure knows about the other end.</summary>
public sealed record LocalGatewayFacts
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Address { get; init; }
    public string? DnsName { get; init; }
    public required IReadOnlyList<Ipv4Prefix> Networks { get; init; }
    public required string State { get; init; }
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();
}

public enum KeyKind
{
    /// <summary>The key could not be read, for example because the account may not.</summary>
    Unknown,

    /// <summary>AutomatedLab's built-in key, which everyone can look up.</summary>
    BuiltIn,

    Own,
}

/// <summary>A site-to-site connection.</summary>
public sealed record ConnectionFacts
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Location { get; init; }
    public required string GatewayId { get; init; }
    public required string LocalGatewayId { get; init; }

    /// <summary>"Connected", "Connecting", "NotConnected", "Unknown".</summary>
    public required string Status { get; init; }

    public required string State { get; init; }

    /// <summary>From Azure to the lab.</summary>
    public long BytesOut { get; init; }

    /// <summary>From the lab to Azure.</summary>
    public long BytesIn { get; init; }

    /// <summary>The settings of its own, or null when Azure's default applies.</summary>
    public EncryptionSettings? Encryption { get; init; }

    /// <summary>"Default", "InitiatorOnly", "ResponderOnly".</summary>
    public string Mode { get; init; } = "Default";

    /// <summary>"IKEv2" or "IKEv1".</summary>
    public string Protocol { get; init; } = "IKEv2";

    /// <summary>True when Azure only accepts single pairs of ranges, which Windows does not propose.</summary>
    public bool UsesPolicySelectors { get; init; }

    public KeyKind Key { get; init; }

    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    public bool IsConnected => Status.Equals("Connected", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Another link of the same Azure gateway.</summary>
public sealed record OtherLinkFacts
{
    public required string ConnectionId { get; init; }
    public required string Name { get; init; }

    /// <summary>Its local network gateway, or null for a link to another virtual network.</summary>
    public string? LocalGatewayId { get; init; }

    public string? Address { get; init; }
    public IReadOnlyList<Ipv4Prefix> Networks { get; init; } = [];
}

public sealed record RouteTableFacts
{
    public required string Id { get; init; }
    public required string Name { get; init; }

    /// <summary>True when routes from gateways are not passed on to the subnets that use this table.</summary>
    public bool IgnoresGatewayRoutes { get; init; }

    public IReadOnlyList<RouteFacts> Routes { get; init; } = [];
}

/// <param name="Destination">The range the route is for, or null when it is a service tag.</param>
/// <param name="NextHop">"VirtualNetworkGateway", "VirtualAppliance", "None", "Internet", "VnetLocal".</param>
public sealed record RouteFacts(string Name, Ipv4Prefix? Destination, string NextHop, string? NextHopAddress = null);

public sealed record SecurityGroupFacts
{
    public required string Id { get; init; }
    public required string Name { get; init; }

    /// <summary>The rules of its own and the default rules.</summary>
    public IReadOnlyList<SecurityRuleFacts> Rules { get; init; } = [];
}

public sealed record SecurityRuleFacts
{
    public required string Name { get; init; }

    /// <summary>The lowest number decides.</summary>
    public required int Priority { get; init; }

    public required bool IsInbound { get; init; }
    public required bool Allows { get; init; }

    /// <summary>"*", "Tcp", "Udp", "Icmp".</summary>
    public string Protocol { get; init; } = "*";

    /// <summary>Ranges, addresses, service tags or "*".</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    public IReadOnlyList<string> Destinations { get; init; } = [];

    /// <summary>"*", "3389", "1000-2000".</summary>
    public IReadOnlyList<string> SourcePorts { get; init; } = [];

    public IReadOnlyList<string> DestinationPorts { get; init; } = [];

    /// <summary>True when the rule is about application security groups, so ranges alone do not tell whom it meets.</summary>
    public bool UsesApplicationGroups { get; init; }
}

/// <summary>A network adapter of an Azure machine.</summary>
public sealed record AzureAdapterFacts
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string SubnetId { get; init; }
    public string? MachineId { get; init; }
    public IReadOnlyList<Ipv4Address> Addresses { get; init; } = [];
    public string? SecurityGroupId { get; init; }

    /// <summary>The adapter's own DNS servers. Empty when it uses those of the network.</summary>
    public IReadOnlyList<string> DnsServers { get; init; } = [];

    public string? MachineName => MachineId is null ? null : ResourceIds.NameOf(MachineId);
}

/// <summary>What decides whether machines in the virtual network can be reached: routes, rules and adapters.</summary>
public sealed record AccessFacts
{
    public IReadOnlyList<RouteTableFacts> RouteTables { get; init; } = [];
    public IReadOnlyList<SecurityGroupFacts> SecurityGroups { get; init; } = [];
    public IReadOnlyList<AzureAdapterFacts> Adapters { get; init; } = [];

    /// <summary>What could not be read, so nobody takes a gap for "nothing blocks".</summary>
    public IReadOnlyList<string> NotRead { get; init; } = [];

    public RouteTableFacts? FindRouteTable(string? id) =>
        id is null ? null : RouteTables.FirstOrDefault(t => ResourceIds.Same(t.Id, id));

    public SecurityGroupFacts? FindSecurityGroup(string? id) =>
        id is null ? null : SecurityGroups.FirstOrDefault(g => ResourceIds.Same(g.Id, id));
}

/// <summary>What the signed-in account may do in the resource group of the link, or in the whole subscription.</summary>
public sealed record PermissionFacts
{
    /// <summary>The operations that a link needs where its network is, and what each is for.</summary>
    public static IReadOnlyList<(string Operation, string Purpose)> Needed { get; } =
    [
        ("Microsoft.Network/virtualNetworkGateways/write", "create VPN gateways"),
        ("Microsoft.Network/publicIPAddresses/write", "create public IP addresses"),
        ("Microsoft.Network/publicIPAddresses/join/action", "assign public IP addresses"),
        ("Microsoft.Network/virtualNetworks/subnets/write", "create subnets"),
        ("Microsoft.Network/virtualNetworks/subnets/join/action", "put a gateway into a subnet"),
        ("Microsoft.Network/localNetworkGateways/write", "create local network gateways"),
        ("Microsoft.Network/connections/write", "create connections"),
        ("Microsoft.Network/connections/sharedKey/action", "read the shared key of a connection"),
    ];

    /// <summary>The operations a link needs that the account does not have. Empty when it has all.</summary>
    public required IReadOnlyList<string> Missing { get; init; }
}
