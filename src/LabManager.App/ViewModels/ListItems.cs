using LabManager.Core.Models;

namespace LabManager.App.ViewModels;

/// <summary>A lab's own network definition, which maps onto a host switch.</summary>
public sealed class LabNetworkListItem(string labName, VirtualNetworkDefinition network)
{
    public string Title => $"{labName} — {network.Name}";

    public string Description
    {
        get
        {
            var parts = new List<string> { $"switch type {network.SwitchType}" };

            if (network.AdapterName.Length > 0) parts.Add($"adapter {network.AdapterName}");
            if (network.UseNat) parts.Add("NAT enabled");
            if (network.Subnets.Count > 0) parts.Add($"subnets {string.Join(", ", network.Subnets)}");

            return string.Join("  •  ", parts);
        }
    }
}

/// <summary>A virtual switch row.</summary>
public sealed class SwitchListItem(HostVirtualSwitch hostSwitch, HyperV.SwitchUsageInfo usage)
{
    public HostVirtualSwitch Source { get; } = hostSwitch;

    public string Id => hostSwitch.Id;
    public string Name => hostSwitch.Name;
    public string TypeLabel => hostSwitch.SwitchType.ToString();
    public string Adapter => hostSwitch.NetAdapterDescription.Length > 0
        ? hostSwitch.NetAdapterDescription
        : "—";

    /// <summary>VM adapters of real VMs (checkpoint copies are not counted).</summary>
    public string ConnectedAdapters => hostSwitch.ConnectedAdapterCount.ToString();

    public string ManagementOs => hostSwitch.ManagementOsAdapterCount == 0
        ? "no host adapter"
        : $"{hostSwitch.ManagementOsAdapterCount} host adapter(s)";

    /// <summary>Counts deployed lab machines only; a plan for a machine that is not on the host binds nothing.</summary>
    public string LabUsage => usage.LabMachineCount == 0
        ? (usage.PlannedOnlyMachineCount > 0
            ? $"not used by a deployed lab machine ({usage.PlannedOnlyMachineCount} planned)"
            : "not used by a lab")
        : $"{usage.LabMachineCount} lab machines"
            + (usage.PlannedOnlyMachineCount > 0 ? $" (+{usage.PlannedOnlyMachineCount} planned, not deployed)" : "");

    public string Vlans => usage.VlanIds.Count == 0 && !usage.HasTrunk
        ? "no VLAN tags"
        : "VLAN " + string.Join(", ", usage.VlanIds) + (usage.HasTrunk ? " (trunk in use)" : "");

    public string LabNetworks => usage.LabNetworks.Count == 0
        ? "no lab network of this name"
        : "Lab networks: " + string.Join(", ", usage.LabNetworks);

    public bool IsExternal => hostSwitch.SwitchType == SwitchType.External;
}
