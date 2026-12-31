namespace LabManager.Core.Models;

/// <summary>How a lab's on-disk definition compares to what actually exists on the host.</summary>
public enum LabHealth
{
    /// <summary>Definition and host agree.</summary>
    Healthy,

    /// <summary>Lab directory has a network definition but no machines.</summary>
    NoMachinesDefined,

    /// <summary>Machines are defined but none of them exist on the host.</summary>
    NotDeployed,

    /// <summary>Some defined machines are missing from the host.</summary>
    PartiallyDeployed,

    /// <summary>The lab directory could not be parsed.</summary>
    Unreadable,

    /// <summary>
    /// Every machine is also defined by another lab: a backup copy or an extension
    /// that owns nothing of its own. Removing it would delete the other lab's VMs.
    /// </summary>
    DuplicateOfAnotherLab,

    /// <summary>
    /// Deployment state cannot be judged: Hyper-V could not be queried, or the lab has machines in Azure and
    /// Azure has not been read.
    /// </summary>
    Unknown,

    /// <summary>Not only administrators can change the definition. The lab is shown as its files describe it, and nothing uses them.</summary>
    NotTrusted,
}

/// <summary>Where a lab, a machine or a network lives.</summary>
public enum LabPlatform
{
    /// <summary>Hyper-V on this host. The default, because a definition can leave the platform out.</summary>
    HyperV,

    Azure,

    /// <summary>A platform Lab Manager does not manage. Never treated as Hyper-V.</summary>
    Other,
}

/// <summary>Reads AutomatedLab's platform names.</summary>
public static class LabPlatforms
{
    /// <param name="fallback">Used when the definition names no platform: a machine takes its lab's.</param>
    public static LabPlatform Parse(string? hostType, LabPlatform fallback = LabPlatform.HyperV)
    {
        var name = hostType?.Trim() ?? "";
        if (name.Length == 0) return fallback;
        if (name.Equals("HyperV", StringComparison.OrdinalIgnoreCase)) return LabPlatform.HyperV;
        return name.Equals("Azure", StringComparison.OrdinalIgnoreCase) ? LabPlatform.Azure : LabPlatform.Other;
    }
}

/// <summary>Names of the notes Lab Manager adds to a lab definition. AutomatedLab keeps them and does not use them.</summary>
public static class LabNotes
{
    /// <summary>See <see cref="Lab.LabManagerId"/>.</summary>
    public const string LabId = "LabManagerLabId";
}

/// <summary>A lab as described by its on-disk AutomatedLab definition.</summary>
public sealed class Lab
{
    public required string Name { get; init; }
    public required string DirectoryPath { get; init; }

    /// <summary>The lab's own platform. Single machines and networks can differ: see <see cref="IsHyperVOnly"/>.</summary>
    public LabPlatform Platform => LabPlatforms.Parse(DefaultVirtualizationEngine);

    /// <summary>The Azure subscription, region and resource groups. Null for a lab without Azure settings.</summary>
    public AzureLabSettings? Azure { get; init; }

    /// <summary>
    /// True when nothing in the definition points away from this host. Only such a lab may be judged, cleaned up
    /// or deleted by what Hyper-V has. Any other lab can have machines this host does not see.
    /// </summary>
    public bool IsHyperVOnly =>
        Platform == LabPlatform.HyperV && Azure is null
        && Machines.All(m => m.Platform == LabPlatform.HyperV)
        && Networks.All(n => n.Platform == LabPlatform.HyperV);

    /// <summary>True when every part of the lab is in one resource group in Azure.</summary>
    public bool IsAzureOnly =>
        Platform == LabPlatform.Azure && Azure is { SubscriptionId.Length: > 0, ResourceGroup.Length: > 0 }
        && Machines.All(m => m.Platform == LabPlatform.Azure)
        && Networks.All(n => n.Platform == LabPlatform.Azure);

    /// <summary>
    /// The ID Lab Manager gave the lab when it created it in Azure. The lab's resource groups carry it as a tag.
    /// Empty for a Hyper-V lab and for one made outside Lab Manager.
    /// </summary>
    public string LabManagerId { get; init; } = "";

    /// <summary>
    /// What makes a machine's name unique: nothing for Hyper-V, where all labs share this host; the subscription
    /// and resource group for Azure. Definitions mean the same machine only when this and the
    /// <see cref="LabMachine.ResourceName"/> both match.
    /// </summary>
    public string ScopeOf(LabMachine machine) => machine.Platform switch
    {
        LabPlatform.HyperV => "",
        // AutomatedLab takes a ResourceGroupName for a machine and ignores it: everything goes into the lab's group.
        LabPlatform.Azure => $"/subscriptions/{Azure?.SubscriptionId}/resourceGroups/{Azure?.ResourceGroup}".ToLowerInvariant(),
        _ => $"other:{Name}".ToLowerInvariant(),
    };

    public IReadOnlyList<LabMachine> Machines { get; init; } = [];
    public IReadOnlyList<VirtualNetworkDefinition> Networks { get; init; } = [];

    /// <summary>Virtual switches AutomatedLab recorded creating for this lab.</summary>
    public IReadOnlyList<CreatedSwitchRecord> CreatedSwitches { get; init; } = [];

    /// <summary>
    /// True when the lab has no machines but AutomatedLab did create a switch for
    /// it — an abandoned lab creation.
    /// </summary>
    public bool IsAbandonedCreation => Machines.Count == 0 && CreatedSwitches.Count > 0;

    /// <summary>Where AutomatedLab writes this lab's VM files. Empty when unset.</summary>
    public string VmPath { get; init; } = "";

    public string DefaultVirtualizationEngine { get; init; } = "";
    public string Notes { get; init; } = "";

    /// <summary>Set when the lab directory exists but could not be fully parsed.</summary>
    public string? ParseError { get; init; }

    /// <summary>
    /// The folder has files in it but no definition of a lab, so it can be anything. An empty one is what is left of a lab.
    /// </summary>
    public bool IsOtherFolder { get; init; }

    /// <summary>
    /// Set when a file the reader consumed failed the file-trust check (or changed while
    /// being read). The file is named. Nothing may act on such a lab: ask
    /// <see cref="LabStore.TrustedDefinition"/> before a value of a lab is used.
    /// </summary>
    public string? TrustProblem { get; init; }

    public IEnumerable<string> DomainNames =>
        Machines.Select(m => m.DomainName)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// The Azure part of a lab definition. AutomatedLab also keeps storage account keys there; they are never read.
/// </summary>
public sealed record AzureLabSettings
{
    public string SubscriptionId { get; init; } = "";
    public string SubscriptionName { get; init; } = "";
    public string TenantId { get; init; } = "";

    /// <summary>The region's short name, for example "westeurope".</summary>
    public string Location { get; init; } = "";

    /// <summary>The resource group for everything the definition does not place elsewhere.</summary>
    public string ResourceGroup { get; init; } = "";

    /// <summary>
    /// The subscription's resource groups when the definition was written. AutomatedLab's Remove-Lab picks what it
    /// deletes from this list.
    /// </summary>
    public IReadOnlyList<AzureLabResourceGroup> ResourceGroups { get; init; } = [];
}

/// <param name="LabTag">The value of the group's AutomatedLab tag: the name of the lab that owns it. Empty without the tag.</param>
public sealed record AzureLabResourceGroup(string Name, string Location, string LabTag);

/// <summary>A machine belonging to a lab, as defined in Machines.xml.</summary>
public sealed class LabMachine
{
    public required string Name { get; init; }
    public string FriendlyName { get; init; } = "";

    public LabPlatform Platform { get; init; } = LabPlatform.HyperV;

    /// <summary>What AutomatedLab calls the virtual machine it creates.</summary>
    public string ResourceName => string.IsNullOrWhiteSpace(FriendlyName) ? Name : FriendlyName;

    /// <summary>AutomatedLab's Azure options for this machine, such as RoleSize and SubnetName.</summary>
    public IReadOnlyDictionary<string, string> AzureProperties { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public string DomainName { get; init; } = "";
    public bool IsDomainJoined { get; init; }

    public IReadOnlyList<MachineRole> Roles { get; init; } = [];
    public IReadOnlyList<LabNetworkAdapter> NetworkAdapters { get; init; } = [];

    /// <summary>Its data disks. The system disk is not in the definition.</summary>
    public IReadOnlyList<LabDisk> Disks { get; init; } = [];

    /// <summary>Startup memory in bytes.</summary>
    public long MemoryBytes { get; init; }

    public long MinMemoryBytes { get; init; }
    public long MaxMemoryBytes { get; init; }
    public int ProcessorCount { get; init; }
    public int VmGeneration { get; init; }

    public OperatingSystemInfo? OperatingSystem { get; init; }

    /// <summary>Present in the lab XML in plaintext. Never displayed unless the user asks.</summary>
    public string InstallationUserName { get; init; } = "";

    /// <summary>Present in the lab XML in plaintext. Never displayed unless the user asks.</summary>
    public string InstallationPassword { get; init; } = "";

    /// <summary>Present in the lab XML in plaintext. Never displayed unless the user asks.</summary>
    public string ProductKey { get; init; } = "";

    public string TimeZone { get; init; } = "";
    public string UserLocale { get; init; } = "";
    public bool SkipDeployment { get; init; }

    /// <summary>The address AutomatedLab intends this machine to have. May differ from the live address.</summary>
    public string? PlannedIpv4Address =>
        NetworkAdapters.Select(a => a.Ipv4Address).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));

    public IEnumerable<string> RoleNames => Roles.Select(r => r.Name);
}

public sealed record LabDisk(string Name, int SizeGb);

/// <summary>A role assigned to a machine, with the properties AutomatedLab recorded for it.</summary>
public sealed class MachineRole
{
    public required string Name { get; init; }
    public IReadOnlyDictionary<string, string> Properties { get; init; } =
        new Dictionary<string, string>();
}

/// <summary>A machine's network adapter and the switch it binds to.</summary>
public sealed class LabNetworkAdapter
{
    public string SwitchName { get; init; } = "";
    public string SwitchType { get; init; } = "";
    public string MacAddress { get; init; } = "";
    public string Ipv4Address { get; init; } = "";
    public int Ipv4PrefixLength { get; init; }
    public string Ipv4Gateway { get; init; } = "";
    public IReadOnlyList<string> Ipv4DnsServers { get; init; } = [];
    public bool UseDhcp { get; init; }
    public int AccessVlanId { get; init; }

    public string Ipv4AddressWithPrefix =>
        string.IsNullOrWhiteSpace(Ipv4Address) ? "" : $"{Ipv4Address}/{Ipv4PrefixLength}";
}

/// <summary>A lab's virtual network: a Hyper-V virtual switch, or an Azure virtual network of that name.</summary>
public sealed class VirtualNetworkDefinition
{
    public required string Name { get; init; }
    public string SwitchType { get; init; } = "";
    public string AdapterName { get; init; } = "";
    public string HostType { get; init; } = "";
    public LabPlatform Platform { get; init; } = LabPlatform.HyperV;
    public bool UseNat { get; init; }
    public IReadOnlyList<string> Subnets { get; init; } = [];

    /// <summary>An Azure network's subnets with their names. Empty for Hyper-V.</summary>
    public IReadOnlyList<AzureSubnetDefinition> AzureSubnets { get; init; } = [];

    /// <summary>The DNS servers an Azure network hands to its machines. Empty means Azure's own.</summary>
    public IReadOnlyList<string> DnsServers { get; init; } = [];

    /// <summary>The network's address space in CIDR form (for example 192.168.90.0/24). Empty when the definition has none.</summary>
    public string AddressSpace { get; init; } = "";
}

/// <param name="AddressSpace">In CIDR form, for example "10.20.1.0/24".</param>
public sealed record AzureSubnetDefinition(string Name, string AddressSpace);

/// <summary>
/// A record that AutomatedLab created a virtual switch for a lab, taken from the
/// Network_&lt;switch&gt;.xml marker file it writes.
/// </summary>
public sealed class CreatedSwitchRecord
{
    public required string SwitchName { get; init; }

    /// <summary>Which AutomatedLab component and version created it, e.g. "AutomatedLabWorker (5.60.0)".</summary>
    public string CreatedBy { get; init; } = "";

    /// <summary>Creation timestamp as AutomatedLab recorded it.</summary>
    public string CreationTime { get; init; } = "";
}

/// <summary>The operating system a lab machine was built from.</summary>
public sealed class OperatingSystemInfo
{
    public string OperatingSystemName { get; init; } = "";
    public string Version { get; init; } = "";
    public string Architecture { get; init; } = "";
    public string Edition { get; init; } = "";

    /// <summary>Path to the ISO this OS was installed from.</summary>
    public string IsoPath { get; init; } = "";

    /// <summary>Path to the sysprepped base VHDX AutomatedLab created.</summary>
    public string BaseDiskPath { get; init; } = "";

    public int ImageIndex { get; init; }
}
