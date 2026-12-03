using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.HyperV;

/// <summary>How one switch is used, for the Networks page.</summary>
public sealed record SwitchUsageInfo
{
    /// <summary>Deployed lab machines with a live adapter on the switch.</summary>
    public int LabMachineCount { get; init; }

    /// <summary>VLAN ids tagged on live adapters on the switch, ascending. Trunk adapters list their native id.</summary>
    public IReadOnlyList<int> VlanIds { get; init; } = [];

    /// <summary>True when some live adapter on the switch is a trunk.</summary>
    public bool HasTrunk { get; init; }

    /// <summary>Lab networks (as "lab / network") whose name is this switch.</summary>
    public IReadOnlyList<string> LabNetworks { get; init; } = [];

    /// <summary>Lab machines bound to the switch by plan but not deployed. Not part of the usage count.</summary>
    public int PlannedOnlyMachineCount { get; init; }
}

/// <summary>
/// Derives per-switch usage from the joined inventory.
///
/// Usage counts live bindings of deployed machines only. A machine that a lab
/// defines but that is not on the host binds nothing, so counting its planned
/// binding overstated how much a switch is used.
/// </summary>
public static class SwitchUsage
{
    public static IReadOnlyDictionary<string, SwitchUsageInfo> Compute(HostOverview overview)
    {
        var result = new Dictionary<string, SwitchUsageInfo>(StringComparer.OrdinalIgnoreCase);
        var machines = overview.DistinctMachines;

        foreach (var sw in overview.Switches)
        {
            var live = machines
                .Where(m => m.Host is not null)
                .Select(m => (Machine: m, Nics: m.Host!.NetworkAdapters
                    .Where(n => string.Equals(n.SwitchName, sw.Name, StringComparison.OrdinalIgnoreCase)).ToList()))
                .Where(x => x.Nics.Count > 0)
                .ToList();

            var nics = live.SelectMany(x => x.Nics).ToList();

            var planned = machines
                .Count(m => m.Host is null && m.Definition is not null
                    && m.Definition.NetworkAdapters.Any(a =>
                        string.Equals(a.SwitchName, sw.Name, StringComparison.OrdinalIgnoreCase)));

            var labNetworks = overview.Labs
                .SelectMany(l => l.Definition.Networks.Select(n => (Lab: l.Name, Network: n)))
                .Where(x => string.Equals(x.Network.Name, sw.Name, StringComparison.OrdinalIgnoreCase))
                .Select(x => $"{x.Lab} / {x.Network.Name}")
                .ToList();

            result[sw.Name] = new SwitchUsageInfo
            {
                LabMachineCount = live.Count(x => x.Machine.IsLabManaged),
                VlanIds = nics.Where(n => n.VlanMode != VlanMode.Untagged && n.VlanId > 0)
                    .Select(n => n.VlanId).Distinct().Order().ToList(),
                HasTrunk = nics.Any(n => n.VlanMode == VlanMode.Trunk),
                LabNetworks = labNetworks,
                PlannedOnlyMachineCount = planned,
            };
        }

        return result;
    }
}

/// <summary>Attaches per-adapter guest addresses to an overview already on screen.</summary>
public static class GuestAddressAttacher
{
    public static HostOverview Attach(
        HostOverview overview,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> byVm)
    {
        if (byVm.Count == 0) return overview;

        MachineOverview Attach(MachineOverview m) =>
            m.Host is { } host && byVm.TryGetValue(host.Id, out var byAdapter)
                ? m with { Host = host.WithGuestAddresses(byAdapter) }
                : m;

        return overview with
        {
            Labs = overview.Labs
                .Select(l => l with { Machines = l.Machines.Select(Attach).ToList() })
                .ToList(),
            UnmanagedMachines = overview.UnmanagedMachines.Select(Attach).ToList(),
        };
    }
}
