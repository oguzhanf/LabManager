namespace LabManager.Core.Models;

/// <summary>Hyper-V virtual machine run state, mapped from Msvm_ComputerSystem.EnabledState.</summary>
public enum VmState
{
    Unknown,
    Running,
    Off,
    Paused,
    Saved,
    Starting,
    SnapshotInProgress,
    Saving,
    Stopping,
    Pausing,
    Resuming,
}

/// <summary>
/// A virtual machine as it exists on the Hyper-V host, independent of any lab.
///
/// A record so callers can attach guest addresses after the fact: those are read
/// on a slower second pass, and the fast pass returns machines without them.
/// </summary>
public sealed record HostVirtualMachine
{
    /// <summary>The Hyper-V VM identifier (Msvm_ComputerSystem.Name).</summary>
    public required string Id { get; init; }

    /// <summary>The VM's display name (Msvm_ComputerSystem.ElementName).</summary>
    public required string Name { get; init; }

    public VmState State { get; init; }

    /// <summary>How long the VM has been running.</summary>
    public TimeSpan Uptime { get; init; }

    public int ProcessorCount { get; init; }

    /// <summary>Configured startup memory in bytes.</summary>
    public long MemoryStartupBytes { get; init; }

    public bool DynamicMemoryEnabled { get; init; }
    public long MemoryMinimumBytes { get; init; }
    public long MemoryMaximumBytes { get; init; }

    /// <summary>VM generation (1 or 2), 0 when unknown.</summary>
    public int Generation { get; init; }

    public string Notes { get; init; } = "";

    public IReadOnlyList<HostNetworkAdapter> NetworkAdapters { get; init; } = [];

    /// <summary>
    /// Addresses reported by the guest through integration services. Empty when the
    /// VM is off or has no integration services.
    /// </summary>
    public IReadOnlyList<string> GuestIpAddresses { get; init; } = [];

    /// <summary>The guest OS name reported by integration services.</summary>
    public string GuestOperatingSystem { get; init; } = "";

    /// <summary>
    /// First usable IPv4 address reported by the guest, if any. Link-local
    /// (169.254.x.x) addresses are APIPA fallbacks, not a configured address, so
    /// they never count.
    /// </summary>
    public string? PrimaryIpv4Address =>
        GuestIpAddresses.FirstOrDefault(a => IpAddressRules.IsUsableIpv4(a));

    public bool IsRunning => State == VmState.Running;

    /// <summary>
    /// Returns a copy with guest addresses attached, both for the VM as a whole and
    /// for each NIC. <paramref name="byAdapter"/> is keyed by adapter id, the last
    /// segment of a NIC's port InstanceID.
    /// </summary>
    public HostVirtualMachine WithGuestAddresses(IReadOnlyDictionary<string, IReadOnlyList<string>> byAdapter) =>
        this with
        {
            GuestIpAddresses = byAdapter.Values.SelectMany(a => a).ToList(),
            NetworkAdapters = NetworkAdapters
                .Select(n => n.WithGuestAddresses(byAdapter.GetValueOrDefault(n.AdapterId) ?? []))
                .ToList(),
        };
}

/// <summary>Whether a NIC is attached to a switch, and whether that switch could be identified.</summary>
public enum SwitchBinding
{
    /// <summary>The NIC is not attached to any switch.</summary>
    Disconnected,

    /// <summary>The NIC is attached to a switch whose name is known.</summary>
    Connected,

    /// <summary>The NIC is attached to a switch the inventory could not resolve to a name.</summary>
    Unresolved,
}

/// <summary>VLAN mode of a VM network adapter port.</summary>
public enum VlanMode
{
    /// <summary>No VLAN tagging.</summary>
    Untagged,
    Access,
    Trunk,
    Isolated,
}

/// <summary>A virtual NIC attached to a VM.</summary>
public sealed class HostNetworkAdapter
{
    /// <summary>The port settings InstanceID, which is also the guest adapter id. Empty when unknown.</summary>
    public string Id { get; init; } = "";

    public string Name { get; init; } = "";
    public string MacAddress { get; init; } = "";

    /// <summary>True for a Generation 1 legacy (emulated) network adapter.</summary>
    public bool IsLegacy { get; init; }

    /// <summary>The Hyper-V id of the switch this adapter is bound to. Empty when disconnected.</summary>
    public string SwitchId { get; init; } = "";

    /// <summary>The virtual switch this adapter is connected to. Empty when disconnected or unresolved.</summary>
    public string SwitchName { get; init; } = "";

    public VlanMode VlanMode { get; init; }

    /// <summary>Access VLAN id, or the native VLAN id for a trunk. 0 when untagged.</summary>
    public int VlanId { get; init; }

    /// <summary>Allowed VLAN ids of a trunk port, as Hyper-V lists them (for example "10-20,30").</summary>
    public string TrunkAllowedVlanIds { get; init; } = "";

    /// <summary>Addresses the guest reports on this adapter. Filled in after the slow guest query.</summary>
    public IReadOnlyList<string> GuestIpAddresses { get; init; } = [];

    /// <summary>The adapter id the guest reports against: the last segment of <see cref="Id"/>.</summary>
    public string AdapterId => Id[(Id.LastIndexOf('\\') + 1)..];

    public HostNetworkAdapter WithGuestAddresses(IReadOnlyList<string> addresses) =>
        new()
        {
            Id = Id, Name = Name, MacAddress = MacAddress, IsLegacy = IsLegacy, SwitchId = SwitchId,
            SwitchName = SwitchName, VlanMode = VlanMode, VlanId = VlanId,
            TrunkAllowedVlanIds = TrunkAllowedVlanIds, GuestIpAddresses = addresses,
        };

    /// <summary>True when the switch is known by name.</summary>
    public bool IsConnected => SwitchName.Length > 0;

    /// <summary>
    /// Disconnected, connected, or bound to a switch that could not be resolved.
    /// An unresolvable binding is not the same as a disconnected NIC: the first is
    /// a problem to investigate, the second is a choice.
    /// </summary>
    public SwitchBinding Binding =>
        SwitchName.Length > 0 ? SwitchBinding.Connected
        : SwitchId.Length > 0 ? SwitchBinding.Unresolved
        : SwitchBinding.Disconnected;
}

/// <summary>How a Hyper-V virtual switch is attached to the host.</summary>
public enum SwitchType
{
    Unknown,
    Private,
    Internal,
    External,
}

/// <summary>A Hyper-V virtual switch on the host.</summary>
public sealed class HostVirtualSwitch
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public SwitchType SwitchType { get; init; }

    /// <summary>The physical adapter backing an external switch. Empty otherwise.</summary>
    public string NetAdapterDescription { get; init; } = "";

    /// <summary>Number of VM adapters of real VMs (not checkpoints) connected to this switch.</summary>
    public int ConnectedAdapterCount { get; init; }

    /// <summary>Number of management-OS (host) virtual NICs on this switch.</summary>
    public int ManagementOsAdapterCount { get; init; }
}

/// <summary>Capacity and configuration of the Hyper-V host itself.</summary>
public sealed class HyperVHostInfo
{
    public required string ComputerName { get; init; }
    public int LogicalProcessorCount { get; init; }
    public long TotalMemoryBytes { get; init; }

    /// <summary>Physical memory the host currently has free, in bytes.</summary>
    public long AvailableMemoryBytes { get; init; }

    /// <summary>Fixed local volumes with their free and total space.</summary>
    public IReadOnlyList<HostVolume> Volumes { get; init; } = [];

    /// <summary>Default folder for new virtual hard disks.</summary>
    public string VirtualHardDiskPath { get; init; } = "";

    /// <summary>Default folder for new virtual machine configuration.</summary>
    public string VirtualMachinePath { get; init; } = "";

    /// <summary>The fixed volume that a folder is on, whether or not the folder exists. Null when it is on another kind.</summary>
    public HostVolume? FindVolume(string? folder) =>
        folder is null ? null : Volumes.FirstOrDefault(v => v.Name.Length > 0 && folder.StartsWith(v.Name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A fixed local volume on the host.</summary>
public sealed class HostVolume
{
    /// <summary>Drive letter with colon, for example "D:".</summary>
    public required string Name { get; init; }
    public string Label { get; init; } = "";
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }
}

/// <summary>Address rules shared by drift detection and display.</summary>
public static class IpAddressRules
{
    /// <summary>An IPv4 address that is neither empty, IPv6, nor link-local (169.254.0.0/16).</summary>
    public static bool IsUsableIpv4(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Contains(':')) return false;

        return !address.StartsWith("169.254.", StringComparison.Ordinal);
    }
}
