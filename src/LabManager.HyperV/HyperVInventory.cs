using System.Management;
using LabManager.Core.Models;

namespace LabManager.HyperV;

/// <summary>What this host runs right now. <see cref="HyperVInventory"/> reads it from WMI.</summary>
public interface IHyperVInventory
{
    IReadOnlyList<HostVirtualMachine> GetVirtualMachines();
    IReadOnlyList<HostVirtualSwitch> GetVirtualSwitches();
    HyperVHostInfo GetHostInfo();

    /// <summary>Addresses the guests report, by VM id. Slow: about three seconds on a large host.</summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>> GetGuestIpAddresses();

    /// <summary>The same, by VM id and then by adapter id.</summary>
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> GetGuestIpAddressesByAdapter();
}

/// <summary>
/// Reads Hyper-V inventory straight from WMI (root\virtualization\v2).
///
/// This is the live-state source: power state, uptime, assigned memory and the
/// addresses the guest reports through integration services. Going to WMI rather
/// than spawning the Hyper-V PowerShell module keeps a full-host refresh fast
/// enough to drive the graph.
/// </summary>
public sealed class HyperVInventory : IHyperVInventory
{
    private const string Namespace = @"root\virtualization\v2";

    /// <summary>
    /// Settings classes return template rows alongside real ones. The templates
    /// carry an InstanceID under "Microsoft:Definition\", which we always skip.
    /// </summary>
    private const string DefinitionPrefix = @"Microsoft:Definition\";

    private readonly string _scope;

    public HyperVInventory(string machineName = ".") =>
        _scope = $@"\\{machineName}\{Namespace}";

    /// <summary>
    /// Reads every virtual machine on the host, lab-managed or not.
    ///
    /// Each WMI class is queried once and indexed by VM id, rather than walking
    /// associators per VM, which would be far slower across dozens of machines.
    ///
    /// Guest-reported IP addresses are deliberately excluded: on a 38-machine host
    /// that single query costs about three seconds, roughly twice everything else
    /// combined. Call <see cref="GetGuestIpAddresses"/> separately and attach the
    /// result so the UI can show machines and state without waiting for it.
    /// </summary>
    public IReadOnlyList<HostVirtualMachine> GetVirtualMachines()
    {
        var processors = IndexByVmId("Msvm_ProcessorSettingData", "VirtualQuantity");
        var memory = IndexMemory();
        var (settings, realized) = IndexSystemSettings();
        var adapters = IndexNetworkAdapters(realized);
        var guestOs = IndexGuestOperatingSystems();

        var machines = new List<HostVirtualMachine>();

        foreach (var vm in Query("SELECT * FROM Msvm_ComputerSystem WHERE Caption='Virtual Machine'"))
        {
            using (vm)
            {
                var id = vm["Name"] as string ?? "";
                var mem = memory.GetValueOrDefault(id);

                machines.Add(new HostVirtualMachine
                {
                    Id = id,
                    Name = vm["ElementName"] as string ?? "",
                    State = MapState(vm["EnabledState"]),
                    Uptime = TimeSpan.FromMilliseconds(ToLong(vm["OnTimeInMilliseconds"])),
                    ProcessorCount = (int)processors.GetValueOrDefault(id),
                    MemoryStartupBytes = mem.StartupMb * 1024L * 1024L,
                    DynamicMemoryEnabled = mem.DynamicEnabled,
                    MemoryMinimumBytes = mem.MinimumMb * 1024L * 1024L,
                    MemoryMaximumBytes = mem.MaximumMb * 1024L * 1024L,
                    Generation = settings.GetValueOrDefault(id).Generation,
                    Notes = settings.GetValueOrDefault(id).Notes ?? "",
                    GuestOperatingSystem = guestOs.GetValueOrDefault(id) ?? "",
                    NetworkAdapters = adapters.GetValueOrDefault(id) ?? [],
                });
            }
        }

        return machines.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Reads the host's virtual switches, with a count of connected adapters.</summary>
    public IReadOnlyList<HostVirtualSwitch> GetVirtualSwitches()
    {
        var switchNames = IndexSwitchNames();
        var bindings = IndexSwitchBindings(switchNames);

        // Only the running configuration of real VMs counts. Checkpoints keep their
        // own copies of every NIC allocation, and management-OS vNICs are reported
        // separately, so counting every allocation row overstated switch use.
        var realized = IndexSystemSettings().Realized;
        var connectionCounts = NetworkAdapterAssembler.CountVmConnections(QueryAllocations(), realized);
        var managementOs = IndexManagementOsAdapterCounts();

        return switchNames
            .Select(entry =>
            {
                var binding = bindings.GetValueOrDefault(entry.Key);

                return new HostVirtualSwitch
                {
                    Id = entry.Key,
                    Name = entry.Value,
                    SwitchType = binding.Type,
                    NetAdapterDescription = binding.AdapterDescription ?? "",
                    ConnectedAdapterCount = connectionCounts.GetValueOrDefault(entry.Key),
                    ManagementOsAdapterCount = managementOs.GetValueOrDefault(entry.Value),
                };
            })
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private Dictionary<string, string> IndexSwitchNames()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sw in Query("SELECT Name, ElementName FROM Msvm_VirtualEthernetSwitch"))
        {
            using (sw)
            {
                if (sw["Name"] is string id)
                    result[id] = sw["ElementName"] as string ?? "";
            }
        }

        return result;
    }

    /// <summary>Reads host capacity and the default VM/VHD folders.</summary>
    public HyperVHostInfo GetHostInfo()
    {
        var name = Environment.MachineName;
        var processors = 0;
        long memory = 0;
        long availableMemory = 0;
        var vhdPath = "";
        var vmPath = "";

        using (var os = new ManagementObjectSearcher(
            new ManagementScope(@"\\.\root\cimv2"),
            new ObjectQuery("SELECT NumberOfLogicalProcessors, TotalPhysicalMemory FROM Win32_ComputerSystem")))
        {
            foreach (ManagementObject cs in os.Get())
            {
                using (cs)
                {
                    processors = (int)ToLong(cs["NumberOfLogicalProcessors"]);
                    memory = ToLong(cs["TotalPhysicalMemory"]);
                }
            }
        }

        using (var osInfo = new ManagementObjectSearcher(
            new ManagementScope(@"\\.\root\cimv2"),
            new ObjectQuery("SELECT FreePhysicalMemory FROM Win32_OperatingSystem")))
        {
            foreach (ManagementObject os in osInfo.Get())
            {
                using (os)
                    availableMemory = ToLong(os["FreePhysicalMemory"]) * 1024; // reported in KB
            }
        }

        var volumes = new List<HostVolume>();
        using (var disks = new ManagementObjectSearcher(
            new ManagementScope(@"\\.\root\cimv2"),
            new ObjectQuery("SELECT DeviceID, VolumeName, FreeSpace, Size FROM Win32_LogicalDisk WHERE DriveType=3")))
        {
            foreach (ManagementObject disk in disks.Get())
            {
                using (disk)
                {
                    volumes.Add(new HostVolume
                    {
                        Name = disk["DeviceID"] as string ?? "",
                        Label = disk["VolumeName"] as string ?? "",
                        FreeBytes = ToLong(disk["FreeSpace"]),
                        TotalBytes = ToLong(disk["Size"]),
                    });
                }
            }
        }

        foreach (var settings in Query(
            "SELECT DefaultVirtualHardDiskPath, DefaultExternalDataRoot FROM Msvm_VirtualSystemManagementServiceSettingData"))
        {
            using (settings)
            {
                vhdPath = settings["DefaultVirtualHardDiskPath"] as string ?? "";
                vmPath = settings["DefaultExternalDataRoot"] as string ?? "";
            }
        }

        return new HyperVHostInfo
        {
            ComputerName = name,
            LogicalProcessorCount = processors,
            TotalMemoryBytes = memory,
            AvailableMemoryBytes = availableMemory,
            Volumes = volumes.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            VirtualHardDiskPath = vhdPath,
            VirtualMachinePath = vmPath,
        };
    }

    // --- indexing helpers -------------------------------------------------

    private Dictionary<string, long> IndexByVmId(string className, string property)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in Query($"SELECT InstanceID, {property} FROM {className}"))
        {
            using (item)
            {
                var vmId = VmIdFromInstanceId(item["InstanceID"] as string);
                if (vmId is null) continue;
                result[vmId] = ToLong(item[property]);
            }
        }

        return result;
    }

    private Dictionary<string, (long StartupMb, bool DynamicEnabled, long MinimumMb, long MaximumMb)> IndexMemory()
    {
        var result = new Dictionary<string, (long, bool, long, long)>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in Query(
            "SELECT InstanceID, VirtualQuantity, DynamicMemoryEnabled, Reservation, Limit FROM Msvm_MemorySettingData"))
        {
            using (item)
            {
                var vmId = VmIdFromInstanceId(item["InstanceID"] as string);
                if (vmId is null) continue;

                result[vmId] = (
                    ToLong(item["VirtualQuantity"]),
                    item["DynamicMemoryEnabled"] is bool b && b,
                    ToLong(item["Reservation"]),
                    ToLong(item["Limit"]));
            }
        }

        return result;
    }

    /// <summary>
    /// Generation and notes per VM, plus the ids of the realized settings. Only
    /// "...:System:Realized" rows are a real VM's current configuration; the same
    /// class also returns checkpoint ("Snapshot:Realized") and planned rows.
    /// </summary>
    private (Dictionary<string, (int Generation, string? Notes)> Settings, HashSet<string> Realized)
        IndexSystemSettings()
    {
        var result = new Dictionary<string, (int, string?)>(StringComparer.OrdinalIgnoreCase);
        var realized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in Query(
            "SELECT InstanceID, VirtualSystemType, VirtualSystemSubType, Notes FROM Msvm_VirtualSystemSettingData"))
        {
            using (item)
            {
                var vmId = VmIdFromInstanceId(item["InstanceID"] as string);
                if (vmId is null) continue;
                if (!IsRealizedSystem(item["VirtualSystemType"] as string)) continue;

                realized.Add(vmId);

                // "Microsoft:Hyper-V:SubType:2" -> generation 2
                var subType = item["VirtualSystemSubType"] as string ?? "";
                var generation = subType.EndsWith(":2", StringComparison.Ordinal) ? 2
                    : subType.EndsWith(":1", StringComparison.Ordinal) ? 1
                    : 0;

                var notes = item["Notes"] is string[] { Length: > 0 } n
                    ? string.Join(Environment.NewLine, n)
                    : "";

                result[vmId] = (generation, notes);
            }
        }

        return (result, realized);
    }

    /// <summary>True for a VM's current configuration, false for checkpoints and planned VMs.</summary>
    internal static bool IsRealizedSystem(string? virtualSystemType) =>
        virtualSystemType is not null
        && virtualSystemType.EndsWith("System:Realized", StringComparison.OrdinalIgnoreCase);

    private List<AllocationRow> QueryAllocations()
    {
        var rows = new List<AllocationRow>();

        foreach (var alloc in Query(
            "SELECT InstanceID, Parent, HostResource FROM Msvm_EthernetPortAllocationSettingData"))
        {
            using (alloc)
            {
                if (alloc["InstanceID"] is string id)
                    rows.Add(new AllocationRow(id, alloc["Parent"] as string, alloc["HostResource"] as string[]));
            }
        }

        return rows;
    }

    /// <summary>Host (management OS) vNICs per switch name. Approximate: matched on the port's ElementName.</summary>
    private Dictionary<string, int> IndexManagementOsAdapterCounts()
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var port in Query("SELECT ElementName FROM Msvm_InternalEthernetPort"))
        {
            using (port)
            {
                if (port["ElementName"] is string name && name.Length > 0)
                    result[name] = result.GetValueOrDefault(name) + 1;
            }
        }

        return result;
    }

    /// <summary>
    /// Addresses the guests report through integration services, keyed by VM id.
    ///
    /// This is the expensive query — about three seconds on a 38-machine host — so
    /// it is separate from <see cref="GetVirtualMachines"/> and meant to be run in
    /// the background, with results attached to already-displayed machines.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetGuestIpAddresses() =>
        IndexGuestNetworkConfiguration()
            .ToDictionary(
                e => e.Key,
                e => (IReadOnlyList<string>)e.Value.SelectMany(a => a.Value).ToList(),
                StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Guest-reported addresses per VM, then per adapter id. The adapter id is the
    /// last segment of the NIC's port InstanceID, which is how the two are matched.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> GetGuestIpAddressesByAdapter() =>
        IndexGuestNetworkConfiguration().ToDictionary(
            e => e.Key,
            e => (IReadOnlyDictionary<string, IReadOnlyList<string>>)e.Value
                .ToDictionary(a => a.Key, a => (IReadOnlyList<string>)a.Value, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Guest-reported addresses. InstanceID is
    /// "Microsoft:GuestNetwork\&lt;vm id&gt;\&lt;adapter id&gt;".
    /// </summary>
    private Dictionary<string, Dictionary<string, List<string>>> IndexGuestNetworkConfiguration()
    {
        var result = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in Query(
            "SELECT InstanceID, IPAddresses FROM Msvm_GuestNetworkAdapterConfiguration"))
        {
            using (item)
            {
                var instanceId = item["InstanceID"] as string;
                if (instanceId is null) continue;

                var parts = instanceId.Split('\\');
                if (parts.Length < 2) continue;

                var vmId = parts[1];
                var adapterId = parts.Length > 2 ? parts[2] : "";
                if (item["IPAddresses"] is not string[] addresses || addresses.Length == 0) continue;

                if (!result.TryGetValue(vmId, out var byAdapter))
                    result[vmId] = byAdapter = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                if (!byAdapter.TryGetValue(adapterId, out var list))
                    byAdapter[adapterId] = list = [];

                list.AddRange(addresses.Where(a => !string.IsNullOrWhiteSpace(a)));
            }
        }

        return result;
    }

    /// <summary>
    /// The guest OS as reported by integration services. Msvm_SummaryInformation
    /// keys on the VM id directly, so no InstanceID parsing is needed.
    /// </summary>
    private Dictionary<string, string> IndexGuestOperatingSystems()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in Query(
            "SELECT Name, GuestOperatingSystem FROM Msvm_SummaryInformation"))
        {
            using (item)
            {
                if (item["Name"] is not string vmId || vmId.Length == 0) continue;

                if (item["GuestOperatingSystem"] is string os && os.Length > 0)
                    result[vmId] = os;
            }
        }

        return result;
    }

    /// <summary>
    /// VM network adapters: synthetic NICs, Generation 1 legacy (emulated) NICs,
    /// the switch each is bound to, and its VLAN. The MAC lives on the port
    /// setting data; the switch binding on the allocation whose Parent points back
    /// at it; the VLAN on a feature setting whose InstanceID starts with the port's.
    /// </summary>
    private Dictionary<string, List<HostNetworkAdapter>> IndexNetworkAdapters(ISet<string> realized)
    {
        var ports = new List<PortRow>();
        foreach (var (className, legacy) in new[]
        {
            ("Msvm_SyntheticEthernetPortSettingData", false),
            ("Msvm_EmulatedEthernetPortSettingData", true),
        })
        {
            foreach (var port in Query($"SELECT InstanceID, ElementName, Address FROM {className}"))
            {
                using (port)
                {
                    if (port["InstanceID"] is string id)
                        ports.Add(new PortRow(id, port["ElementName"] as string ?? "", port["Address"] as string ?? "", legacy));
                }
            }
        }

        var vlans = new List<VlanRow>();
        foreach (var vlan in Query(
            "SELECT InstanceID, OperationMode, AccessVlanId, NativeVlanId, TrunkVlanIdArray FROM Msvm_EthernetSwitchPortVlanSettingData"))
        {
            using (vlan)
            {
                if (vlan["InstanceID"] is not string id) continue;

                var trunk = vlan["TrunkVlanIdArray"] is ushort[] ids
                    ? NetworkAdapterAssembler.FormatVlanList(ids.Select(i => (int)i))
                    : "";

                vlans.Add(new VlanRow(
                    id, (int)ToLong(vlan["OperationMode"]), (int)ToLong(vlan["AccessVlanId"]),
                    (int)ToLong(vlan["NativeVlanId"]), trunk));
            }
        }

        return NetworkAdapterAssembler.Assemble(ports, QueryAllocations(), vlans, IndexSwitchNames(), realized);
    }

    /// <summary>
    /// Classifies each switch and, for external switches, names the physical
    /// adapter behind it.
    ///
    /// Hyper-V does not expose a switch "type" property. It is inferred:
    /// a switch bound to an Msvm_ExternalEthernetPort is external; otherwise a
    /// switch with a host-side Msvm_InternalEthernetPort is internal; anything
    /// else is private.
    /// </summary>
    private Dictionary<string, (SwitchType Type, string AdapterDescription)> IndexSwitchBindings(
        IReadOnlyDictionary<string, string> switchNames)
    {
        // Physical adapter DeviceID -> friendly description.
        var physicalAdapters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in Query("SELECT DeviceID, ElementName FROM Msvm_ExternalEthernetPort"))
        {
            using (port)
            {
                if (port["DeviceID"] is string deviceId)
                    physicalAdapters[deviceId] = port["ElementName"] as string ?? "";
            }
        }

        // Host vNICs exist for internal switches, and for external switches that
        // share the adapter with the management OS. ElementName is the switch name.
        var internalPortSwitchNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in Query("SELECT ElementName FROM Msvm_InternalEthernetPort"))
        {
            using (port)
            {
                if (port["ElementName"] is string name && name.Length > 0)
                    internalPortSwitchNames.Add(name);
            }
        }

        var result = new Dictionary<string, (SwitchType, string)>(StringComparer.OrdinalIgnoreCase);

        foreach (var alloc in Query(
            "SELECT InstanceID, HostResource FROM Msvm_EthernetPortAllocationSettingData"))
        {
            using (alloc)
            {
                if (alloc["InstanceID"] is not string instanceId) continue;
                if (!instanceId.StartsWith("Microsoft:", StringComparison.Ordinal)) continue;
                if (alloc["HostResource"] is not string[] { Length: > 0 } host) continue;
                if (!host[0].Contains("Msvm_ExternalEthernetPort", StringComparison.OrdinalIgnoreCase))
                    continue;

                var switchId = SwitchIdFromAllocationInstanceId(instanceId);
                if (switchId is null) continue;

                var deviceId = ExtractQuotedValue(host[0], "DeviceID") ?? "";
                result[switchId] = (SwitchType.External, physicalAdapters.GetValueOrDefault(deviceId, ""));
            }
        }

        foreach (var (switchId, switchName) in switchNames)
        {
            if (result.ContainsKey(switchId)) continue;

            result[switchId] = internalPortSwitchNames.Contains(switchName)
                ? (SwitchType.Internal, "")
                : (SwitchType.Private, "");
        }

        return result;
    }

    // --- parsing helpers --------------------------------------------------

    /// <summary>
    /// Extracts the VM id from an InstanceID of the form
    /// "Microsoft:&lt;vm id&gt;\..." while rejecting template rows under
    /// "Microsoft:Definition\".
    /// </summary>
    internal static string? VmIdFromInstanceId(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return null;
        if (instanceId.StartsWith(DefinitionPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        if (!instanceId.StartsWith("Microsoft:", StringComparison.OrdinalIgnoreCase)) return null;

        var rest = instanceId["Microsoft:".Length..];
        var separator = rest.IndexOf('\\');
        var candidate = separator >= 0 ? rest[..separator] : rest;

        return Guid.TryParse(candidate, out _) ? candidate : null;
    }

    /// <summary>Pulls the switch id out of a HostResource reference array.</summary>
    internal static string? ExtractSwitchId(string[]? hostResource)
    {
        if (hostResource is null || hostResource.Length == 0) return null;

        var reference = hostResource[0];
        if (!reference.Contains("Msvm_VirtualEthernetSwitch", StringComparison.OrdinalIgnoreCase))
            return null;

        return ExtractQuotedValue(reference, "Name");
    }

    /// <summary>
    /// An allocation row's own InstanceID identifies the switch side when the
    /// allocation binds a switch to a physical adapter.
    /// </summary>
    internal static string? SwitchIdFromAllocationInstanceId(string instanceId)
    {
        var rest = instanceId["Microsoft:".Length..];
        var parts = rest.Split('\\');

        return parts.FirstOrDefault(p => Guid.TryParse(p, out _));
    }

    /// <summary>Reads the InstanceID out of a WMI object reference path.</summary>
    internal static string? ExtractInstanceIdFromReference(string? reference) =>
        reference is null ? null : ExtractQuotedValue(reference, "InstanceID");

    /// <summary>
    /// Reads Key="value" out of a WMI object path.
    ///
    /// The key must start at a property boundary. A naive substring search for
    /// `Name="` also matches `CreationClassName="`, which silently returns the
    /// class name where a switch id was expected.
    /// </summary>
    internal static string? ExtractQuotedValue(string reference, string key)
    {
        var marker = key + "=\"";
        var searchFrom = 0;

        while (true)
        {
            var start = reference.IndexOf(marker, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return null;

            var precededByBoundary = start == 0 || reference[start - 1] is ',' or '.' or ':';
            if (!precededByBoundary)
            {
                searchFrom = start + 1;
                continue;
            }

            var valueStart = start + marker.Length;
            var end = reference.IndexOf('"', valueStart);
            if (end < 0) return null;

            return reference[valueStart..end].Replace("\\\\", "\\");
        }
    }

    /// <summary>
    /// Msvm_ComputerSystem.EnabledState. The transitional codes follow Microsoft's
    /// documentation: 32770 Starting, 32771 Snapshotting, 32773 Saving,
    /// 32774 Stopping, 32776 Pausing, 32777 Resuming. 32772 is unassigned.
    /// </summary>
    internal static VmState MapState(object? enabledState) => ToLong(enabledState) switch
    {
        2 => VmState.Running,
        3 => VmState.Off,
        32768 => VmState.Paused,
        32769 => VmState.Saved,
        32770 => VmState.Starting,
        32771 => VmState.SnapshotInProgress,
        32773 => VmState.Saving,
        32774 => VmState.Stopping,
        32776 => VmState.Pausing,
        32777 => VmState.Resuming,
        _ => VmState.Unknown,
    };

    private static long ToLong(object? value) => value switch
    {
        null => 0,
        long l => l,
        ulong ul => (long)ul,
        int i => i,
        uint ui => ui,
        ushort us => us,
        short s => s,
        byte b => b,
        string str => long.TryParse(str, out var parsed) ? parsed : 0,
        _ => Convert.ToInt64(value),
    };

    private IEnumerable<ManagementObject> Query(string wql)
    {
        using var searcher = new ManagementObjectSearcher(
            new ManagementScope(_scope), new ObjectQuery(wql));

        using var results = searcher.Get();

        foreach (var item in results)
            yield return (ManagementObject)item;
    }
}
