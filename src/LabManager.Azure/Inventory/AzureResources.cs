using LabManager.Core.Models;

namespace LabManager.Azure.Inventory;

/// <summary>What every Azure resource has.</summary>
public abstract record AzureResource
{
    /// <summary>The full resource id.</summary>
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";

    /// <summary>The resource group.</summary>
    public string Group { get; init; } = "";

    /// <summary>The region's short name: "westeurope". Empty for a part of another resource.</summary>
    public string Location { get; init; } = "";

    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    /// <summary>"Succeeded", or what Azure is doing with it.</summary>
    public string State { get; init; } = "";
}

public sealed record AzureResourceGroup : AzureResource;

public sealed record AzureNetwork : AzureResource
{
    public IReadOnlyList<string> AddressSpace { get; init; } = [];

    /// <summary>The DNS servers its machines get. Empty means Azure's own.</summary>
    public IReadOnlyList<string> DnsServers { get; init; } = [];

    public IReadOnlyList<AzureSubnet> Subnets { get; init; } = [];
    public IReadOnlyList<AzurePeering> Peerings { get; init; } = [];

    /// <summary>True when a VPN or ExpressRoute gateway is in the network.</summary>
    public bool HasGateway => Subnets.Any(s => s.Name.Equals(AzureSubnet.Gateway, StringComparison.OrdinalIgnoreCase) && s.UsedBy.Count > 0);
}

public sealed record AzureSubnet : AzureResource
{
    public const string Gateway = "GatewaySubnet";
    public const string Bastion = "AzureBastionSubnet";

    /// <summary>Subnets that Azure recognises by name and that only take one kind of resource.</summary>
    private static readonly string[] Reserved = [Gateway, Bastion, "AzureFirewallSubnet", "AzureFirewallManagementSubnet", "RouteServerSubnet"];

    public IReadOnlyList<string> Prefixes { get; init; } = [];
    public string? SecurityGroupId { get; init; }
    public string? RouteTableId { get; init; }
    public string? NatGatewayId { get; init; }

    /// <summary>False: machines need an explicit way to the internet. Null: Azure's old default, which gives them one.</summary>
    public bool? DefaultOutboundAccess { get; init; }

    /// <summary>The ids of what is in the subnet, as Azure reports them: network adapters, gateways, Bastion hosts.</summary>
    public IReadOnlyList<string> UsedBy { get; init; } = [];

    /// <summary>Services the subnet is handed to: "Microsoft.Web/serverFarms".</summary>
    public IReadOnlyList<string> Delegations { get; init; } = [];

    public bool IsReserved => Reserved.Contains(Name, StringComparer.OrdinalIgnoreCase);
}

public sealed record AzurePeering : AzureResource
{
    public string RemoteNetworkId { get; init; } = "";

    /// <summary>"Connected", "Initiated" while the other side is missing, or "Disconnected" when it was deleted.</summary>
    public string PeeringState { get; init; } = "";

    /// <summary>False when the address ranges of one of the networks changed after they were peered.</summary>
    public bool IsInSync { get; init; } = true;

    /// <summary>This side is the one that does not know the present ranges of the other network.</summary>
    public bool HasOldRanges { get; init; }

    public bool AllowsForwardedTraffic { get; init; }
    public bool SharesItsGateway { get; init; }
    public bool UsesRemoteGateway { get; init; }
}

public sealed record AzureSecurityGroup : AzureResource
{
    public IReadOnlyList<AzureSecurityRule> Rules { get; init; } = [];
}

/// <summary>A rule of a network security group. Lists hold one entry even when Azure keeps a single value.</summary>
public sealed record AzureSecurityRule : AzureResource
{
    public int Priority { get; init; }
    public bool IsInbound { get; init; }
    public bool Allows { get; init; }

    /// <summary>"Tcp", "Udp", "Icmp" or "*".</summary>
    public string Protocol { get; init; } = "*";

    public IReadOnlyList<string> Sources { get; init; } = [];
    public IReadOnlyList<string> Destinations { get; init; } = [];

    /// <summary>Ports and ranges at the destination: "443", "5985-5986" or "*".</summary>
    public IReadOnlyList<string> Ports { get; init; } = [];
    public string Description { get; init; } = "";

    /// <summary>It names application security groups instead of addresses. The app shows such a rule and does not change it.</summary>
    public bool UsesApplicationGroups { get; init; }
}

public sealed record AzureRouteTable : AzureResource
{
    public IReadOnlyList<AzureRoute> Routes { get; init; } = [];

    /// <summary>False: routes learned from a VPN gateway are not used in the subnets.</summary>
    public bool UsesGatewayRoutes { get; init; } = true;
}

public sealed record AzureRoute : AzureResource
{
    public string Prefix { get; init; } = "";

    /// <summary>"VirtualAppliance", "VirtualNetworkGateway", "VnetLocal", "Internet" or "None".</summary>
    public string NextHop { get; init; } = "";
    public string? NextHopAddress { get; init; }
}

public sealed record AzureNatGateway : AzureResource
{
    public IReadOnlyList<string> PublicAddressIds { get; init; } = [];
    public int IdleTimeoutMinutes { get; init; }
}

public sealed record AzureBastionHost : AzureResource
{
    /// <summary>"Developer", "Basic", "Standard" or "Premium".</summary>
    public string Sku { get; init; } = "";

    /// <summary>The virtual network it serves.</summary>
    public string NetworkId { get; init; } = "";
    public string? PublicAddressId { get; init; }
    public int Instances { get; init; } = 2;

    /// <summary>True when Windows' own Remote Desktop client can connect through it.</summary>
    public bool AllowsNativeClients { get; init; }
}

public sealed record AzurePublicAddress : AzureResource
{
    /// <summary>Null while Azure has not given one out.</summary>
    public string? Address { get; init; }

    /// <summary>What uses it, or null when nothing does. It is billed either way.</summary>
    public string? UsedBy { get; init; }
}

public sealed record AzureLoadBalancer : AzureResource
{
    /// <summary>Load balancing and outbound rules, which are what is billed.</summary>
    public int BilledRules { get; init; }
}

public sealed record AzureDnsZone : AzureResource
{
    public int RecordCount { get; init; }
    public IReadOnlyList<AzureDnsZoneLink> Links { get; init; } = [];
}

public sealed record AzureDnsZoneLink : AzureResource
{
    public string NetworkId { get; init; } = "";

    /// <summary>Machines of the network get a record in the zone by themselves. One zone per network can do that.</summary>
    public bool RegistersMachines { get; init; }
}

public sealed record AzureDnsRecord : AzureResource
{
    /// <summary>"A", "CNAME" and so on.</summary>
    public string Type { get; init; } = "";
    public int TimeToLiveSeconds { get; init; }
    public IReadOnlyList<string> Values { get; init; } = [];

    /// <summary>Kept by Azure for a machine of a linked network. It cannot be edited.</summary>
    public bool IsAutomatic { get; init; }
}

public sealed record AzureDisk : AzureResource
{
    public int SizeGb { get; init; }
    public string Sku { get; init; } = "";

    /// <summary>The machine it is attached to, or null when nothing uses it. It is billed either way.</summary>
    public string? MachineId { get; init; }
}

public sealed record AzureAdapter : AzureResource
{
    /// <summary>The machine it belongs to, or null when nothing uses it.</summary>
    public string? MachineId { get; init; }
}

/// <summary>A copy of a disk at one time. AutomatedLab makes them as the checkpoints of a machine.</summary>
public sealed record AzureSnapshot : AzureResource
{
    public int SizeGb { get; init; }
    public string Sku { get; init; } = "";

    /// <summary>The disk it was made from, which may be gone.</summary>
    public string SourceId { get; init; } = "";
}

/// <summary>Everything that was read from one subscription at one time.</summary>
public sealed record AzureInventory
{
    public required string TenantId { get; init; }
    public required string SubscriptionId { get; init; }
    public required DateTimeOffset ReadAt { get; init; }

    public IReadOnlyList<AzureResourceGroup> Groups { get; init; } = [];
    public IReadOnlyList<AzureNetwork> Networks { get; init; } = [];
    public IReadOnlyList<AzureSecurityGroup> SecurityGroups { get; init; } = [];
    public IReadOnlyList<AzureRouteTable> RouteTables { get; init; } = [];
    public IReadOnlyList<AzureNatGateway> NatGateways { get; init; } = [];
    public IReadOnlyList<AzureBastionHost> BastionHosts { get; init; } = [];
    public IReadOnlyList<AzurePublicAddress> PublicAddresses { get; init; } = [];
    public IReadOnlyList<AzureLoadBalancer> LoadBalancers { get; init; } = [];
    public IReadOnlyList<AzureDnsZone> PrivateZones { get; init; } = [];
    public IReadOnlyList<AzureMachine> Machines { get; init; } = [];
    public IReadOnlyList<AzureAdapter> Adapters { get; init; } = [];
    public IReadOnlyList<AzureDisk> Disks { get; init; } = [];
    public IReadOnlyList<AzureSnapshot> Snapshots { get; init; } = [];

    /// <summary>What could not be read, ready to show. A list it names is empty because nobody knows, not because there is nothing.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>False when a missing machine cannot be told from one that was not read.</summary>
    public bool MachinesKnown { get; init; } = true;

    /// <summary>False when the virtual networks could not be read. Their addresses are in use all the same.</summary>
    public bool NetworksKnown { get; init; } = true;

    /// <summary>For joining it with the labs of this host. Null when the machines are not known.</summary>
    public AzureMachineView? ToMachineView() => MachinesKnown
        ? new AzureMachineView { SubscriptionId = SubscriptionId, Machines = Machines, ResourceGroups = [.. Groups.Select(g => g.Name)] }
        : null;

    public AzureNetwork? NetworkOfSubnet(string? subnetId) =>
        subnetId is null ? null : Networks.FirstOrDefault(n => subnetId.StartsWith(n.Id + "/", StringComparison.OrdinalIgnoreCase));

    /// <summary>The security groups a connection to the machine has to pass.</summary>
    public IReadOnlyList<AzureSecurityGroup> SecurityGroupsOf(AzureMachine machine)
    {
        var ofSubnet = NetworkOfSubnet(machine.SubnetId)?.Subnets.FirstOrDefault(s => Arm.ArmId.Same(s.Id, machine.SubnetId))?.SecurityGroupId;
        var ids = machine.SecurityGroupIds.Append(ofSubnet).ToList();
        return [.. SecurityGroups.Where(g => ids.Contains(g.Id, StringComparer.OrdinalIgnoreCase))];
    }
}
