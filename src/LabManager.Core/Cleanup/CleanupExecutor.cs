using System.Globalization;
using System.Text;
using LabManager.Core.Capabilities;
using LabManager.Core.LabStore;

namespace LabManager.Core.Cleanup;

/// <summary>
/// The Hyper-V side of cleanup. Integration binds this to HyperVOperations; the
/// executor itself never talks to Hyper-V directly.
/// </summary>
public interface ICleanupHyperV
{
    /// <returns>The disks that should have been deleted and are still there, each with the reason.</returns>
    Task<IReadOnlyList<string>> RemoveVmAsync(string name, bool deleteDisks, CancellationToken cancellationToken = default);
    Task RemoveSwitchAsync(string name, CancellationToken cancellationToken = default);
    Task ConnectNicAsync(string vm, string adapter, string switchName, CancellationToken cancellationToken = default);
}

/// <summary>Used until Hyper-V operations are wired in. Fails loudly instead of doing nothing.</summary>
public sealed class UnavailableCleanupHyperV : ICleanupHyperV
{
    private static NotSupportedException Unsupported(string what) => new(
        $"Cannot {what}: Hyper-V operations are not connected to Cleanup in this build. " +
        "Nothing was changed.");

    public Task<IReadOnlyList<string>> RemoveVmAsync(string name, bool deleteDisks, CancellationToken cancellationToken = default) =>
        throw Unsupported($"remove VM '{name}'");

    public Task RemoveSwitchAsync(string name, CancellationToken cancellationToken = default) =>
        throw Unsupported($"remove switch '{name}'");

    public Task ConnectNicAsync(string vm, string adapter, string switchName, CancellationToken cancellationToken = default) =>
        throw Unsupported($"connect '{adapter}' of '{vm}'");
}

/// <param name="Touches">Every file, folder, VM or switch the action would affect.</param>
/// <param name="BlockedReason">Set when the action would be refused at execution time.</param>
public sealed record DryRunEntry(CleanupAction Action, IReadOnlyList<string> Touches, string? BlockedReason);

public sealed record ActionResult(CleanupAction Action, bool Success, string Message);

public sealed record ExecutionReport(IReadOnlyList<ActionResult> Results, string? LogPath);

/// <summary>
/// Carries out what the user selected. Each action needs Cleanup at Manage, and also the area of what it removes:
/// a machine that Cleanup finds is still a machine.
/// </summary>
public sealed class CleanupExecutor(
    CleanupRoots roots, ICleanupHyperV hyperV, Func<string, string?> logWriter, IAccessPolicy access, Func<DateTime>? clock = null)
{
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.Now);

    /// <summary>Lists what each action would touch, without changing anything.</summary>
    public IReadOnlyList<DryRunEntry> DryRun(IEnumerable<CleanupAction> actions) =>
        Order(actions).Select(a =>
        {
            var blocked = Check(a);
            return new DryRunEntry(a, blocked is null ? Touches(a) : [], blocked);
        }).ToList();

    public async Task<ExecutionReport> ExecuteAsync(
        IEnumerable<CleanupAction> actions,
        IReadOnlyDictionary<string, string> typedConfirmations,
        CancellationToken cancellationToken = default)
    {
        var results = new List<ActionResult>();
        var log = new StringBuilder();

        foreach (var action in Order(actions))
        {
            ActionResult result;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                result = await RunAsync(action, typedConfirmations, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                result = new ActionResult(action, false, "Cancelled");
            }
            catch (Exception ex)
            {
                result = new ActionResult(action, false, ex.Message);
            }

            results.Add(result);
            log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{_clock():yyyy-MM-dd HH:mm:ss} {(result.Success ? "OK  " : "FAIL")} {action.Kind} {action.Target}" +
                $"{(action.AdapterName is null ? "" : $" [{action.AdapterName} -> {action.SwitchName}]")} : {result.Message}"));
        }

        return new ExecutionReport(results, WriteLog(log.ToString()));
    }

    private async Task<ActionResult> RunAsync(
        CleanupAction action, IReadOnlyDictionary<string, string> confirmations, CancellationToken ct)
    {
        if (Check(action) is { } blocked) return new ActionResult(action, false, blocked);

        if (action.Destructive
            && !(confirmations.TryGetValue(action.Id, out var typed)
                 && string.Equals(typed, action.ConfirmationName, StringComparison.Ordinal)))
            return new ActionResult(action, false, $"Not run: type '{action.ConfirmationName}' to confirm.");

        switch (action.Kind)
        {
            case CleanupActionKind.DeleteLabFolder:
                return new ActionResult(action, true, SafeDelete.DeleteTree(action.Target, roots.LabStore)
                    ? "Folder deleted." : "Already gone.");

            case CleanupActionKind.DeleteDiskFile:
            case CleanupActionKind.DeleteStateFile:
                var root = RootFor(action.Kind, CleanupRoots.Normalize(action.Target)!)!;
                return new ActionResult(action, true, SafeDelete.DeleteFile(action.Target, root)
                    ? "File deleted." : "Already gone.");

            case CleanupActionKind.RemoveVm:
                var kept = await hyperV.RemoveVmAsync(action.Target, action.DeleteDisks, ct);
                return new ActionResult(action, true, kept.Count == 0 ? "VM removed." : $"VM removed. Kept: {string.Join("; ", kept)}");

            case CleanupActionKind.RemoveSwitch:
                await hyperV.RemoveSwitchAsync(action.Target, ct);
                return new ActionResult(action, true, "Switch removed.");

            case CleanupActionKind.ConnectNic:
                await hyperV.ConnectNicAsync(action.Target, action.AdapterName!, action.SwitchName!, ct);
                return new ActionResult(action, true, "Adapter connected.");

            default:
                return new ActionResult(action, false, "Unknown action.");
        }
    }

    /// <summary>The safety checks, shared by the dry run and the real run.</summary>
    private string? Check(CleanupAction a)
    {
        foreach (var area in AreasOf(a.Kind))
            if (access.WhyNot(area, AccessLevel.Manage, "This action") is { } refusal) return refusal;

        switch (a.Kind)
        {
            case CleanupActionKind.RemoveVm or CleanupActionKind.RemoveSwitch:
                return string.IsNullOrWhiteSpace(a.Target) ? "No target name." : null;
            case CleanupActionKind.ConnectNic:
                return string.IsNullOrWhiteSpace(a.Target) || string.IsNullOrWhiteSpace(a.AdapterName)
                    || string.IsNullOrWhiteSpace(a.SwitchName) ? "Incomplete adapter action." : null;
        }

        if (!roots.IsAllowed(a.Kind, a.Target))
            return "Refused: the path is outside the folders cleanup is allowed to change.";

        var full = CleanupRoots.Normalize(a.Target)!;
        var root = RootFor(a.Kind, full);
        if (root is null) return "Refused: the path is outside the folders cleanup is allowed to change.";

        // Never follow a link out of the allowed folders.
        for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length > root.Length; dir = Path.GetDirectoryName(dir))
            if (IsReparsePoint(dir)) return $"Refused: {dir} is a link.";

        if (IsReparsePoint(full)) return "Refused: the target is a link.";

        if (a.Kind == CleanupActionKind.DeleteLabFolder && Directory.Exists(full))
        {
            var link = Directory.EnumerateFileSystemEntries(full, "*", SearchOption.AllDirectories)
                .FirstOrDefault(IsReparsePoint);
            if (link is not null) return $"Refused: {link} inside the folder is a link.";

            // The plan never offers an Azure lab. The definition can have changed since.
            if (AzureDefinitionCheck.Find(full) is { } azure) return $"Refused: {azure}";
        }

        return null;
    }

    private static CapabilityArea[] AreasOf(CleanupActionKind kind) => kind switch
    {
        CleanupActionKind.DeleteLabFolder => [CapabilityArea.Cleanup, CapabilityArea.Labs],
        CleanupActionKind.RemoveSwitch => [CapabilityArea.Cleanup, CapabilityArea.Network],
        CleanupActionKind.DeleteStateFile => [CapabilityArea.Cleanup],
        _ => [CapabilityArea.Cleanup, CapabilityArea.Machines],
    };

    private string? RootFor(CleanupActionKind kind, string full) => kind switch
    {
        CleanupActionKind.DeleteLabFolder => roots.LabStore,
        CleanupActionKind.DeleteStateFile => roots.StateDirectory,
        CleanupActionKind.DeleteDiskFile => roots.VmFolders.FirstOrDefault(r =>
            full.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)),
        _ => null,
    };

    private static bool IsReparsePoint(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static IReadOnlyList<string> Touches(CleanupAction a)
    {
        switch (a.Kind)
        {
            case CleanupActionKind.DeleteLabFolder:
                if (!Directory.Exists(a.Target)) return [$"{a.Target} (already gone)"];
                return [$"{a.Target}\\ (folder)",
                    .. Directory.EnumerateFileSystemEntries(a.Target, "*", SearchOption.AllDirectories)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)];
            case CleanupActionKind.RemoveVm:
                return a.DeleteDisks
                    ? [$"Virtual machine '{a.Target}'", $"All disk files attached to '{a.Target}'"]
                    : [$"Virtual machine '{a.Target}'"];
            case CleanupActionKind.RemoveSwitch:
                return [$"Virtual switch '{a.Target}'"];
            case CleanupActionKind.ConnectNic:
                return [$"Network adapter '{a.AdapterName}' of '{a.Target}' -> switch '{a.SwitchName}'"];
            default:
                return [a.Target];
        }
    }

    /// <summary>Safest order: reconnect, remove VMs, then switches, then files, lab folders last.</summary>
    private static IEnumerable<CleanupAction> Order(IEnumerable<CleanupAction> actions) =>
        actions.GroupBy(a => a.Id).Select(g => g.First())
            .OrderBy(a => a.Kind switch
            {
                CleanupActionKind.ConnectNic => 0,
                CleanupActionKind.RemoveVm => 1,
                CleanupActionKind.RemoveSwitch => 2,
                CleanupActionKind.DeleteDiskFile => 3,
                CleanupActionKind.DeleteStateFile => 4,
                _ => 5,
            })
            .ThenBy(a => a.Target, StringComparer.OrdinalIgnoreCase);

    private string? WriteLog(string text)
    {
        try
        {
            // Required, with no fallback: the App supplies a writer that goes through the secured state root.
            return logWriter(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }
}
