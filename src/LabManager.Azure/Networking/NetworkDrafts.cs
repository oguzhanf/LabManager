using LabManager.Azure.Inventory;

namespace LabManager.Azure.Networking;

/// <summary>Where a new resource goes.</summary>
/// <param name="Group">The resource group. It is created when it does not exist.</param>
/// <param name="Region">"westeurope"</param>
public sealed record AzurePlace(string Group, string Region);

/// <summary>How a virtual network should be.</summary>
public sealed record AzureNetworkDraft
{
    /// <summary>The network to change. Null for a new one.</summary>
    public string? Id { get; init; }

    public string Name { get; init; } = "";

    /// <summary>For a new network.</summary>
    public AzurePlace Place { get; init; } = new("", "");

    public IReadOnlyList<string> AddressSpace { get; init; } = [];

    /// <summary>The DNS servers its machines get. Empty means Azure's own.</summary>
    public IReadOnlyList<string> DnsServers { get; init; } = [];

    /// <summary>For a new network. The subnets of an existing one are changed one by one.</summary>
    public IReadOnlyList<SubnetDraft> Subnets { get; init; } = [];

    /// <summary>For a new network: a NAT gateway for its subnets. Without one, their machines cannot reach the internet.</summary>
    public bool HasNatGateway { get; init; }

    public static AzureNetworkDraft From(AzureNetwork network) => new()
    {
        Id = network.Id, Name = network.Name, Place = new(network.Group, network.Location), AddressSpace = network.AddressSpace, DnsServers = network.DnsServers,
    };
}

/// <summary>How a subnet should be.</summary>
public sealed record SubnetDraft
{
    /// <summary>The subnet to change. Null for a new one.</summary>
    public string? Id { get; init; }

    public string Name { get; init; } = "";
    public string Prefix { get; init; } = "";
    public string? SecurityGroupId { get; init; }
    public string? RouteTableId { get; init; }
    public string? NatGatewayId { get; init; }

    /// <summary>
    /// True for Azure's old way out: machines without any other get a public address that nobody chose and that can
    /// change. New subnets do without it.
    /// </summary>
    public bool HasDefaultOutbound { get; init; }

    public static SubnetDraft From(AzureSubnet subnet) => new()
    {
        Id = subnet.Id, Name = subnet.Name, Prefix = subnet.Prefixes.FirstOrDefault() ?? "", SecurityGroupId = subnet.SecurityGroupId,
        RouteTableId = subnet.RouteTableId, NatGatewayId = subnet.NatGatewayId, HasDefaultOutbound = subnet.DefaultOutboundAccess != false,
    };
}

/// <summary>How a rule of a network security group should be.</summary>
public sealed record RuleDraft
{
    /// <summary>The rule to change. Null for a new one.</summary>
    public string? Id { get; init; }

    public string Name { get; init; } = "";
    public int Priority { get; init; } = 100;
    public bool IsInbound { get; init; } = true;
    public bool Allows { get; init; } = true;

    /// <summary>"Tcp", "Udp", "Icmp" or "*".</summary>
    public string Protocol { get; init; } = "Tcp";

    /// <summary>Addresses, ranges, one service tag such as "VirtualNetwork", or "*".</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];
    public IReadOnlyList<string> Destinations { get; init; } = ["*"];

    /// <summary>"443", "5985-5986" or "*".</summary>
    public IReadOnlyList<string> Ports { get; init; } = [];
    public string Description { get; init; } = "";

    public static RuleDraft From(AzureSecurityRule rule) => new()
    {
        Id = rule.Id, Name = rule.Name, Priority = rule.Priority, IsInbound = rule.IsInbound, Allows = rule.Allows, Protocol = rule.Protocol,
        Sources = rule.Sources, Destinations = rule.Destinations, Ports = rule.Ports, Description = rule.Description,
    };

    internal AzureSecurityRule ToRule() => new()
    {
        Name = Name, Priority = Priority, IsInbound = IsInbound, Allows = Allows, Protocol = Protocol, Sources = Sources, Destinations = Destinations, Ports = Ports,
    };
}

/// <summary>A new network security group.</summary>
public sealed record SecurityGroupDraft(string Name, AzurePlace Place)
{
    public IReadOnlyList<RuleDraft> Rules { get; init; } = [];

    /// <summary>The subnets it protects from the start.</summary>
    public IReadOnlyList<string> SubnetIds { get; init; } = [];
}

/// <summary>How a route should be.</summary>
public sealed record RouteDraft
{
    /// <summary>The route to change. Null for a new one.</summary>
    public string? Id { get; init; }

    public string Name { get; init; } = "";

    /// <summary>Where the traffic goes: "10.50.0.0/16", or "0.0.0.0/0" for everything without a better route.</summary>
    public string Prefix { get; init; } = "";

    /// <summary>One of <see cref="NetworkRules.NextHops"/>.</summary>
    public string NextHop { get; init; } = "";

    /// <summary>For "VirtualAppliance": the address of the machine that routes.</summary>
    public string? NextHopAddress { get; init; }

    public static RouteDraft From(AzureRoute route) => new()
    {
        Id = route.Id, Name = route.Name, Prefix = route.Prefix, NextHop = route.NextHop, NextHopAddress = route.NextHopAddress,
    };
}

/// <summary>A new route table.</summary>
public sealed record RouteTableDraft(string Name, AzurePlace Place)
{
    public IReadOnlyList<RouteDraft> Routes { get; init; } = [];
    public IReadOnlyList<string> SubnetIds { get; init; } = [];

    /// <summary>False: the subnets do not use the routes a VPN gateway learns from the other side.</summary>
    public bool UsesGatewayRoutes { get; init; } = true;
}

/// <summary>Whose VPN gateway both networks of a peering use.</summary>
public enum SharedGateway
{
    None,

    /// <summary>The gateway of the network the peering is looked at from.</summary>
    Local,

    /// <summary>The gateway of the other network.</summary>
    Remote,
}

/// <summary>A connection between two virtual networks. Azure keeps it as one peering in each of them.</summary>
public sealed record PeeringDraft(string NetworkId, string RemoteNetworkId)
{
    /// <summary>Also lets in what the other network only passes on, such as traffic from a third network or a VPN.</summary>
    public bool AllowsForwardedTraffic { get; init; } = true;

    public SharedGateway Gateway { get; init; }
}

/// <summary>A new NAT gateway. It gives the machines of its subnets one common way to the internet, and nothing comes in through it.</summary>
/// <param name="SubnetIds">Subnets of one virtual network.</param>
public sealed record NatGatewayDraft(string Name, IReadOnlyList<string> SubnetIds)
{
    /// <summary>After this many minutes without traffic a connection is closed. 4 to 120.</summary>
    public int IdleTimeoutMinutes { get; init; } = 4;
}

/// <summary>A Bastion host: Remote Desktop and SSH to machines without a public address, through the Azure portal.</summary>
public sealed record BastionDraft
{
    /// <summary>The host to change. Null for a new one.</summary>
    public string? Id { get; init; }

    public string Name { get; init; } = "";
    public string NetworkId { get; init; } = "";

    /// <summary>One of <see cref="Tiers"/>.</summary>
    public string Tier { get; init; } = "Basic";

    /// <summary>2 to 50. Only Standard and Premium take more than 2.</summary>
    public int Instances { get; init; } = 2;

    /// <summary>Also lets Windows' own Remote Desktop client connect. Standard and Premium only.</summary>
    public bool AllowsNativeClients { get; init; }

    /// <summary>For a new host in a network without the subnet "AzureBastionSubnet": its range. Null for the first free one.</summary>
    public string? SubnetPrefix { get; init; }

    /// <summary>What a host can be, the smallest first. It can go up later and never down.</summary>
    public static IReadOnlyList<string> Tiers { get; } = ["Developer", "Basic", "Standard", "Premium"];
}

/// <param name="RegistersMachines">The machines of the network get a record in the zone by themselves.</param>
public sealed record ZoneLinkDraft(string NetworkId, bool RegistersMachines);

/// <summary>A new private DNS zone. Only networks linked to it can look up its names.</summary>
public sealed record ZoneDraft(string Name, AzurePlace Place)
{
    public IReadOnlyList<ZoneLinkDraft> Links { get; init; } = [];
}

/// <summary>How a record of a private DNS zone should be.</summary>
public sealed record RecordDraft
{
    /// <summary>The record to change. Null for a new one.</summary>
    public string? Id { get; init; }

    public string ZoneId { get; init; } = "";

    /// <summary>"files", "*", or "@" for the zone itself.</summary>
    public string Name { get; init; } = "";

    /// <summary>One of <see cref="NetworkRules.RecordTypes"/>.</summary>
    public string Type { get; init; } = "A";
    public int TimeToLiveSeconds { get; init; } = 3600;
    public IReadOnlyList<string> Values { get; init; } = [];
}
