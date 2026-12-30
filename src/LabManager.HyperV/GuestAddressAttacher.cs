using LabManager.Core.Inventory;

namespace LabManager.HyperV;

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