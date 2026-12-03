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

    /// <summary>Hyper-V could not be queried, so deployment state cannot be judged.</summary>
    Unknown,
}

/// <summary>A lab as described by its on-disk AutomatedLab definition.</summary>
public sealed class Lab
{
    public required string Name { get; init; }
    public required string DirectoryPath { get; init; }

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
    /// Set when a file the reader consumed failed the file-trust check (or changed while
    /// being read). The file is named. Such a lab must not drive destructive cleanup.
    /// </summary>
    public string? TrustProblem { get; init; }

    public IEnumerable<string> DomainNames =>
        Machines.Select(m => m.DomainName)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>A machine belonging to a lab, as defined in Machines.xml.</summary>
public sealed class LabMachine
{
    public required string Name { get; init; }
    public string FriendlyName { get; init; } = "";
    public string DomainName { get; init; } = "";
    public bool IsDomainJoined { get; init; }

    public IReadOnlyList<MachineRole> Roles { get; init; } = [];
    public IReadOnlyList<LabNetworkAdapter> NetworkAdapters { get; init; } = [];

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

/// <summary>A lab's virtual network, which maps onto a Hyper-V virtual switch.</summary>
public sealed class VirtualNetworkDefinition
{
    public required string Name { get; init; }
    public string SwitchType { get; init; } = "";
    public string AdapterName { get; init; } = "";
    public string HostType { get; init; } = "";
    public bool UseNat { get; init; }
    public IReadOnlyList<string> Subnets { get; init; } = [];

    /// <summary>The network's address space in CIDR form (for example 192.168.90.0/24). Empty when the definition has none.</summary>
    public string AddressSpace { get; init; } = "";
}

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
