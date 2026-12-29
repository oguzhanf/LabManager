using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.HyperV;

namespace LabManager.App.Services;

/// <summary>
/// Scans for cleanup candidates and runs the chosen actions.
///
/// VM, switch and adapter actions go through <see cref="HyperVCleanupAdapter"/> over
/// HyperVOperations. The log is written through <see cref="SecureLogFile"/> into the
/// secured state root. The Cleanup page and the assistant share <see cref="Shared"/>.
/// </summary>
public sealed class CleanupService(ICleanupHyperV hyperV)
{
    public static CleanupService Shared { get; } = new(new HyperVCleanupAdapter(
        HyperVHost.Operations,
        () => HyperVHost.Inventory.GetVirtualMachines(),
        () => HyperVHost.Inventory.GetVirtualSwitches()));

    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "LabManager", "Cleanup");

    /// <summary>The roots from the most recent scan, used to re-check every action when executing.</summary>
    private CleanupRoots? _roots;

    public async Task<(IReadOnlyList<CleanupFinding> Findings, bool HostDataAvailable)> ScanAsync(
        CancellationToken cancellationToken = default)
    {
        AppServices.Access.RequireView(CapabilityArea.Cleanup, "Looking for leftovers");

        var inventory = await Backend.LoadCleanupInventoryAsync(cancellationToken);
        _roots = inventory.Roots;
        return (CleanupPlanner.Plan(inventory), inventory.HostDataAvailable);
    }

    /// <summary>Every folder cleanup may change, with its source, for the review step.</summary>
    public IReadOnlyList<string> RootDescriptions => _roots?.Describe() ?? [];

    /// <summary>Lists what each action would touch, without changing anything.</summary>
    public IReadOnlyList<DryRunEntry> DryRun(IEnumerable<CleanupAction> actions) => CreateExecutor().DryRun(actions);

    /// <summary>Runs the actions. A destructive one needs its name typed, by action id.</summary>
    public Task<ExecutionReport> ExecuteAsync(
        IEnumerable<CleanupAction> actions, IReadOnlyDictionary<string, string> typedConfirmations,
        CancellationToken cancellationToken = default)
    {
        Backend.RequireRealMachine();
        return CreateExecutor().ExecuteAsync(actions, typedConfirmations, cancellationToken);
    }

    private CleanupExecutor CreateExecutor() => new(
        _roots ?? throw new InvalidOperationException("Scan before executing."), hyperV,
        text => SecureLogFile.WriteNew(LogDirectory, text, DateTime.Now), AppServices.Access);
}
