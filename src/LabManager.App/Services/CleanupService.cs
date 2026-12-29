using LabManager.Automation;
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
public sealed class CleanupService(ICleanupHyperV hyperV, CleanupInventoryLoader? loader = null)
{
    public static CleanupService Shared { get; } = new(new HyperVCleanupAdapter(
        HyperVHost.Operations,
        () => HyperVHost.Inventory.GetVirtualMachines(),
        () => HyperVHost.Inventory.GetVirtualSwitches()));

    private readonly ICleanupHyperV _hyperV = hyperV;
    private readonly CleanupInventoryLoader _loader = loader ?? new CleanupInventoryLoader();

    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "LabManager", "Cleanup");

    /// <summary>The roots from the most recent scan, used to re-check every action when executing.</summary>
    private CleanupRoots? _roots;

    public async Task<(IReadOnlyList<CleanupFinding> Findings, bool HostDataAvailable)> ScanAsync(
        CancellationToken cancellationToken = default)
    {
        var inventory = await _loader.LoadAsync(cancellationToken);
        _roots = inventory.Roots;
        return (CleanupPlanner.Plan(inventory), inventory.HostDataAvailable);
    }

    /// <summary>Every folder cleanup may change, with its source, for the review step.</summary>
    public IReadOnlyList<string> RootDescriptions => _roots?.Describe() ?? [];

    public CleanupExecutor CreateExecutor() => new(
        _roots ?? throw new InvalidOperationException("Scan before executing."), _hyperV,
        text => SecureLogFile.WriteNew(LogDirectory, text, DateTime.Now), AppServices.Access);
}
