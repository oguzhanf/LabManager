using LabManager.Core.Models;

namespace LabManager.HyperV;

/// <summary>One Msvm_SyntheticEthernetPortSettingData or Msvm_EmulatedEthernetPortSettingData row.</summary>
internal sealed record PortRow(string InstanceId, string Name, string MacAddress, bool IsLegacy);

/// <summary>One Msvm_EthernetPortAllocationSettingData row: which switch a port is bound to.</summary>
internal sealed record AllocationRow(string InstanceId, string? Parent, string[]? HostResource);

/// <summary>One Msvm_EthernetSwitchPortVlanSettingData row.</summary>
internal sealed record VlanRow(
    string InstanceId, int OperationMode, int AccessVlanId, int NativeVlanId, string TrunkAllowedVlanIds);

/// <summary>
/// Pure assembly of WMI rows into adapters and switch connection counts, so the
/// rules can be tested against recorded rows without a Hyper-V host.
///
/// Every setting-data class returns rows for checkpoints and planned VMs as well
/// as for the running configuration. Only the owners in <c>realizedSettingIds</c>
/// (Msvm_VirtualSystemSettingData with type "...:System:Realized") are real, so
/// everything else is discarded; counting checkpoint rows overstated switch use.
/// </summary>
internal static class NetworkAdapterAssembler
{
    private const string Prefix = "Microsoft:";

    /// <summary>The GUID that owns a setting row: the VM id for a realized VM, a snapshot id for a checkpoint.</summary>
    internal static string? OwnerId(string? instanceId) => HyperVInventory.VmIdFromInstanceId(instanceId);

    /// <summary>"Microsoft:&lt;owner&gt;\&lt;port&gt;" prefix of a port, allocation or feature InstanceID.</summary>
    internal static string? PortKey(string? instanceId)
    {
        if (OwnerId(instanceId) is null) return null;

        var parts = instanceId![Prefix.Length..].Split('\\');
        return parts.Length < 2 ? null : $"{Prefix}{parts[0]}\\{parts[1]}";
    }

    internal static Dictionary<string, List<HostNetworkAdapter>> Assemble(
        IEnumerable<PortRow> ports,
        IEnumerable<AllocationRow> allocations,
        IEnumerable<VlanRow> vlans,
        IReadOnlyDictionary<string, string> switchNames,
        ISet<string> realizedSettingIds)
    {
        var allocationByPort = new Dictionary<string, AllocationRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var alloc in allocations)
        {
            var portId = HyperVInventory.ExtractInstanceIdFromReference(alloc.Parent);
            if (portId is not null) allocationByPort[portId] = alloc;
        }

        var vlanByPort = new Dictionary<string, VlanRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var vlan in vlans)
        {
            var key = PortKey(vlan.InstanceId);
            if (key is not null) vlanByPort[key] = vlan;
        }

        var result = new Dictionary<string, List<HostNetworkAdapter>>(StringComparer.OrdinalIgnoreCase);

        foreach (var port in ports)
        {
            var owner = OwnerId(port.InstanceId);
            if (owner is null || !realizedSettingIds.Contains(owner)) continue;

            var switchId = "";
            var switchName = "";
            if (allocationByPort.TryGetValue(port.InstanceId, out var alloc) && alloc.HostResource is { Length: > 0 } host)
            {
                switchId = HyperVInventory.ExtractSwitchId(host)
                    ?? (host[0].Contains("Msvm_VirtualEthernetSwitch", StringComparison.OrdinalIgnoreCase)
                        ? "unknown"
                        : "");

                if (switchId.Length > 0) switchName = switchNames.GetValueOrDefault(switchId, "");
            }

            var (mode, vlanId, allowed) = MapVlan(PortKey(port.InstanceId) is { } k ? vlanByPort.GetValueOrDefault(k) : null);

            if (!result.TryGetValue(owner, out var list))
                result[owner] = list = [];

            list.Add(new HostNetworkAdapter
            {
                Id = port.InstanceId,
                Name = port.Name,
                MacAddress = port.MacAddress,
                IsLegacy = port.IsLegacy,
                SwitchId = switchId,
                SwitchName = switchName,
                VlanMode = mode,
                VlanId = vlanId,
                TrunkAllowedVlanIds = allowed,
            });
        }

        return result;
    }

    /// <summary>OperationMode: 1 access, 2 trunk, 3 isolation. Anything else is untagged.</summary>
    internal static (VlanMode Mode, int VlanId, string Allowed) MapVlan(VlanRow? row) => row?.OperationMode switch
    {
        1 => (VlanMode.Access, row.AccessVlanId, ""),
        2 => (VlanMode.Trunk, row.NativeVlanId, row.TrunkAllowedVlanIds),
        3 => (VlanMode.Isolated, row.AccessVlanId, ""),
        _ => (VlanMode.Untagged, 0, ""),
    };

    /// <summary>Number of real-VM adapters bound to each switch id.</summary>
    internal static Dictionary<string, int> CountVmConnections(
        IEnumerable<AllocationRow> allocations, ISet<string> realizedSettingIds)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var alloc in allocations)
        {
            var owner = OwnerId(alloc.InstanceId);
            if (owner is null || !realizedSettingIds.Contains(owner)) continue;

            var switchId = HyperVInventory.ExtractSwitchId(alloc.HostResource);
            if (switchId is null) continue;

            counts[switchId] = counts.GetValueOrDefault(switchId) + 1;
        }

        return counts;
    }

    /// <summary>Compresses sorted ids into a Hyper-V style list: 10,12,13,14 becomes "10,12-14".</summary>
    internal static string FormatVlanList(IEnumerable<int> ids)
    {
        var sorted = ids.Distinct().Order().ToList();
        var parts = new List<string>();

        for (var i = 0; i < sorted.Count; i++)
        {
            var start = sorted[i];
            var end = start;
            while (i + 1 < sorted.Count && sorted[i + 1] == end + 1) end = sorted[++i];
            parts.Add(start == end ? $"{start}" : $"{start}-{end}");
        }

        return string.Join(",", parts);
    }
}
