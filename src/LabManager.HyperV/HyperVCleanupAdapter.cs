using LabManager.Core.Cleanup;
using LabManager.Core.Models;

namespace LabManager.HyperV;

/// <summary>
/// Binds cleanup's <see cref="ICleanupHyperV"/> to <see cref="HyperVOperations"/>. Cleanup
/// names VMs and switches; the operations take ids, so each call resolves the name first
/// and refuses when the name matches more than one object.
/// </summary>
public sealed class HyperVCleanupAdapter(
    HyperVOperations operations,
    Func<IReadOnlyList<HostVirtualMachine>> listVms,
    Func<IReadOnlyList<HostVirtualSwitch>> listSwitches) : ICleanupHyperV
{
    public async Task<IReadOnlyList<string>> RemoveVmAsync(string name, bool deleteDisks, CancellationToken cancellationToken = default)
    {
        var vm = await FindVmAsync(name);

        var paths = new List<string>();
        if (deleteDisks)
        {
            var planResult = await operations.GetRemovalPlanAsync(vm.Id, cancellationToken);
            Check(planResult);
            // Disks another VM uses are never offered; the operation re-checks this too.
            paths = planResult.GetData<RemovalPlan>()?.Disks
                .Where(d => !d.SharedWithOtherVm).Select(d => d.Path).ToList() ?? [];
        }

        var result = await operations.RemoveVmAsync(vm.Id, paths, cancellationToken);
        Check(result);
        return result.GetData<RemoveVmOutcome>()?.SkippedVhds.Select(s => $"{s.Path} ({s.Reason})").ToList() ?? [];
    }

    public async Task RemoveSwitchAsync(string name, CancellationToken cancellationToken = default)
    {
        var sw = await FindOneAsync(listSwitches, s => s.Name, name, "switch");
        Check(await operations.RemoveSwitchAsync(sw.Id, cancellationToken));
    }

    public async Task ConnectNicAsync(string vm, string adapter, string switchName, CancellationToken cancellationToken = default)
    {
        var machine = await FindVmAsync(vm);
        var sw = await FindOneAsync(listSwitches, s => s.Name, switchName, "switch");

        var nic = machine.NetworkAdapters.Where(n => string.Equals(n.Name, adapter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (nic.Count != 1 || nic[0].Id.Length == 0)
            throw new InvalidOperationException($"Adapter '{adapter}' of '{vm}' was not found exactly once.");

        Check(await operations.ConnectNicAsync(machine.Id, nic[0].Id, sw.Id, cancellationToken));
    }

    private Task<HostVirtualMachine> FindVmAsync(string name) => FindOneAsync(listVms, v => v.Name, name, "VM");

    private static async Task<T> FindOneAsync<T>(Func<IReadOnlyList<T>> list, Func<T, string> nameOf, string name, string what)
    {
        var all = await Task.Run(list);
        var hits = all.Where(x => string.Equals(nameOf(x), name, StringComparison.OrdinalIgnoreCase)).ToList();
        return hits.Count switch
        {
            1 => hits[0],
            0 => throw new InvalidOperationException($"No {what} named '{name}' on this host (already gone?)."),
            _ => throw new InvalidOperationException($"{hits.Count} {what}s are named '{name}'; refusing to guess which."),
        };
    }

    private static void Check(HyperVOperationResult result)
    {
        if (!result.Success)
            throw new InvalidOperationException(result.Error ?? $"{result.Operation} failed.");
    }
}
