using Azure.Core;

namespace LabManager.Azure.Arm;

/// <summary>What the app knows about one type of Azure resource.</summary>
/// <param name="Name">What the user calls it: "Virtual network".</param>
/// <param name="ApiVersion">
/// The version every request for this type uses. One place, because the meaning of a request can change with it.
/// </param>
public sealed record ArmType(string Type, string Name, string ApiVersion)
{
    /// <summary>
    /// True when an update sends only the changed values (PATCH). Otherwise the whole resource is read, changed and
    /// sent back (PUT), because PATCH only changes the tags of these types.
    /// </summary>
    public bool UpdatesWithPatch { get; init; }

    /// <summary>
    /// Properties that a whole-resource update leaves out: values Azure only reports, and lists that Azure keeps
    /// when they are missing but replaces when they are there.
    /// </summary>
    public IReadOnlyList<string> LeftOut { get; init; } = [];

    /// <summary>How long Azure usually takes to create one, for types where that is worth saying.</summary>
    public TimeSpan? CreationTime { get; init; }

    /// <summary>True when a deleted one cannot be made again: it held data, or a value that only Azure can choose.</summary>
    public bool IsLostForGood { get; init; }
}

/// <summary>The resource types the app works with.</summary>
public static class ArmTypes
{
    private const string Network = "2024-07-01";
    private const string Compute = "2024-11-01";
    private const string Disks = "2024-03-02";
    private const string PrivateDns = "2024-06-01";

    public const string ResourceGroups = "Microsoft.Resources/resourceGroups";
    public const string Providers = "Microsoft.Resources/providers";
    public const string VirtualNetworks = "Microsoft.Network/virtualNetworks";
    public const string Subnets = VirtualNetworks + "/subnets";
    public const string Peerings = VirtualNetworks + "/virtualNetworkPeerings";
    public const string SecurityGroups = "Microsoft.Network/networkSecurityGroups";
    public const string SecurityRules = SecurityGroups + "/securityRules";
    public const string RouteTables = "Microsoft.Network/routeTables";
    public const string Routes = RouteTables + "/routes";
    public const string NatGateways = "Microsoft.Network/natGateways";
    public const string PublicAddresses = "Microsoft.Network/publicIPAddresses";
    public const string BastionHosts = "Microsoft.Network/bastionHosts";
    public const string LoadBalancers = "Microsoft.Network/loadBalancers";
    public const string InboundRules = LoadBalancers + "/inboundNatRules";
    public const string NetworkInterfaces = "Microsoft.Network/networkInterfaces";
    public const string VpnGateways = "Microsoft.Network/virtualNetworkGateways";
    public const string PrivateZones = "Microsoft.Network/privateDnsZones";
    public const string PrivateZoneLinks = PrivateZones + "/virtualNetworkLinks";
    public const string VirtualMachines = "Microsoft.Compute/virtualMachines";
    public const string MachineExtensions = VirtualMachines + "/extensions";
    public const string ManagedDisks = "Microsoft.Compute/disks";
    public const string Snapshots = "Microsoft.Compute/snapshots";
    public const string Schedules = "Microsoft.DevTestLab/schedules";
    public const string StorageAccounts = "Microsoft.Storage/storageAccounts";

    private static readonly Dictionary<string, ArmType> ByType = new ArmType[]
    {
        new(ResourceGroups, "Resource group", "2022-09-01") { UpdatesWithPatch = true, IsLostForGood = true },
        new(Providers, "Resource provider", "2022-09-01"),

        // Without "subnets", Azure keeps every subnet (since version 2023-09-01). With it, a subnet that is not in
        // the list is deleted, and other features add subnets of their own.
        new(VirtualNetworks, "Virtual network", Network) { LeftOut = ["subnets"] },
        new(Subnets, "Subnet", Network)
        {
            LeftOut = ["ipConfigurations", "ipConfigurationProfiles", "privateEndpoints", "purpose", "resourceNavigationLinks", "serviceAssociationLinks"],
        },
        new(Peerings, "Peering", Network) { LeftOut = ["peeringState", "peeringSyncLevel", "remoteVirtualNetworkEncryption"] },
        new(SecurityGroups, "Network security group", Network) { LeftOut = ["defaultSecurityRules", "flowLogs", "networkInterfaces", "subnets"] },
        new(SecurityRules, "Security rule", Network),
        new(RouteTables, "Route table", Network) { LeftOut = ["subnets"] },
        new(Routes, "Route", Network) { LeftOut = ["hasBgpOverride"] },
        new(NatGateways, "NAT gateway", Network) { LeftOut = ["subnets"] },
        new(PublicAddresses, "Public IP address", Network) { LeftOut = ["ipConfiguration"], IsLostForGood = true },
        new(BastionHosts, "Bastion host", Network) { CreationTime = TimeSpan.FromMinutes(10) },
        new(LoadBalancers, "Load balancer", Network),
        new(InboundRules, "Port rule", Network) { LeftOut = ["backendIPConfiguration"] },
        new(NetworkInterfaces, "Network adapter", Network) { LeftOut = ["virtualMachine"] },
        new(VpnGateways, "VPN gateway", Network) { CreationTime = TimeSpan.FromMinutes(35) },
        new(PrivateZones, "Private DNS zone", PrivateDns) { IsLostForGood = true },
        new(PrivateZoneLinks, "DNS zone link", PrivateDns),
        new(PrivateZones + "/A", "DNS record", PrivateDns),
        new(PrivateZones + "/AAAA", "DNS record", PrivateDns),
        new(PrivateZones + "/CNAME", "DNS record", PrivateDns),
        new(PrivateZones + "/MX", "DNS record", PrivateDns),
        new(PrivateZones + "/PTR", "DNS record", PrivateDns),
        new(PrivateZones + "/SRV", "DNS record", PrivateDns),
        new(PrivateZones + "/TXT", "DNS record", PrivateDns),
        new(VirtualMachines, "Virtual machine", Compute) { UpdatesWithPatch = true, IsLostForGood = true },
        new(MachineExtensions, "Machine extension", Compute),
        new(ManagedDisks, "Disk", Disks) { UpdatesWithPatch = true, IsLostForGood = true },
        new(Snapshots, "Snapshot", Disks) { UpdatesWithPatch = true, IsLostForGood = true },
        new(Schedules, "Shutdown schedule", "2018-09-15"),
        new(StorageAccounts, "Storage account", "2023-05-01") { UpdatesWithPatch = true, IsLostForGood = true },
    }.ToDictionary(t => t.Type, StringComparer.OrdinalIgnoreCase);

    /// <summary>The type of a resource, or null for one the app does not work with.</summary>
    public static ArmType? Find(string resourceId) => ByType.GetValueOrDefault(new ResourceIdentifier(resourceId).ResourceType.ToString());

    public static ArmType Get(string type) => ByType[type];

    /// <summary>Whether a deleted resource cannot be made again. That is assumed of a type the app does not know.</summary>
    public static bool IsLostForGood(string resourceId) => Find(resourceId) is not { IsLostForGood: false };

    /// <summary>What to call a resource of this type. An unknown type is called what Azure calls it.</summary>
    public static string NameOf(string type) => ByType.TryGetValue(type, out var known) ? known.Name : type;

    /// <summary>The same inside a sentence: "virtual network", but "NAT gateway" and "Bastion host".</summary>
    public static string NameInText(string type) =>
        NameOf(type) is { Length: > 1 } name && !char.IsUpper(name[1]) && !type.Equals(BastionHosts, StringComparison.OrdinalIgnoreCase) ? char.ToLowerInvariant(name[0]) + name[1..] : NameOf(type);
}

/// <summary>Builds and reads resource ids.</summary>
public static class ArmId
{
    public static string Group(string subscriptionId, string group) => $"/subscriptions/{subscriptionId}/resourceGroups/{group}";

    public static string Of(string subscriptionId, string group, string type, string name) =>
        $"{Group(subscriptionId, group)}/providers/{type}/{name}";

    /// <param name="childType">The last part of the type: "subnets".</param>
    public static string Child(string parentId, string childType, string name) => $"{parentId}/{childType}/{name}";

    public static string NameOf(string resourceId) => resourceId[(resourceId.LastIndexOf('/') + 1)..];

    public static string GroupOf(string resourceId) => new ResourceIdentifier(resourceId).ResourceGroupName ?? "";

    public static string SubscriptionOf(string resourceId) => new ResourceIdentifier(resourceId).SubscriptionId ?? "";

    /// <summary>"Microsoft.Compute/disks"</summary>
    public static string TypeOf(string resourceId) => new ResourceIdentifier(resourceId).ResourceType.ToString();

    /// <summary>The resource a child belongs to: the virtual network of a subnet.</summary>
    public static string ParentOf(string resourceId) => resourceId[..resourceId[..resourceId.LastIndexOf('/')].LastIndexOf('/')];

    /// <summary>Azure ignores case in ids and does not always answer in the case it was asked.</summary>
    public static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The id of the resource's node on the map.</summary>
    public static string MapNode(string resourceId) => "azure:" + resourceId.ToLowerInvariant();
}
