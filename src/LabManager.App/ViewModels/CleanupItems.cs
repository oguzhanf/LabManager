using LabManager.Core.Cleanup;
using Microsoft.UI.Xaml;

namespace LabManager.App.ViewModels;

/// <summary>A group of findings of one kind.</summary>
public sealed class CleanupGroup(string title, string blurb, IReadOnlyList<CleanupFindingItem> items)
{
    public string Title { get; } = title;
    public string Blurb { get; } = blurb;
    public IReadOnlyList<CleanupFindingItem> Items { get; } = items;

    public static string TitleFor(FindingKind kind) => kind switch
    {
        FindingKind.StaleLabDefinition => "Stale lab definitions",
        FindingKind.BackupLabDefinition => "Backup and duplicate lab definitions",
        FindingKind.LabMachinesMissing => "Lab machines missing from Hyper-V",
        FindingKind.UnreadableLab => "Unreadable lab definitions",
        FindingKind.OrphanVm => "Orphan virtual machines",
        FindingKind.OrphanDisk => "Orphan virtual disks",
        FindingKind.UnusedSwitch => "Unused lab switches",
        FindingKind.BrokenBinding => "Broken network bindings",
        _ => "Old Lab Manager files",
    };

    public static string BlurbFor(FindingKind kind) => kind switch
    {
        FindingKind.StaleLabDefinition => "Folders in the AutomatedLab lab store that define no machines.",
        FindingKind.BackupLabDefinition => "Another lab already defines every machine. Only the definition folder goes; no VM is touched.",
        FindingKind.LabMachinesMissing => "The lab defines machines that Hyper-V does not have.",
        FindingKind.UnreadableLab => "These could not be parsed, so related cleanup is paused.",
        FindingKind.OrphanVm => "VMs that look lab-created but that no lab defines. Removal cannot be undone.",
        FindingKind.OrphanDisk => "Disk files in the lab VM folder that no VM uses. Deletion cannot be undone.",
        FindingKind.UnusedSwitch => "Switches made for labs that are being cleaned up and that nothing uses.",
        FindingKind.BrokenBinding => "Lab VMs whose network adapter is not connected to a working switch.",
        _ => "Job logs, request files and a dead worker lock.",
    };
}

public sealed class CleanupFindingItem(CleanupFinding finding)
{
    public CleanupFinding Source { get; } = finding;

    /// <summary>Two-way bound to the checkbox.</summary>
    public bool IsSelected { get; set; }

    public string Title => Source.Target;
    public string Reason => Source.Reason;
    public string EvidenceText => string.Join(Environment.NewLine, Source.Evidence);
    public string SeverityLabel => Source.Severity.ToString().ToUpperInvariant();
    public bool CanAct => Source.Actions.Count > 0;
    public Visibility ActionVisibility => CanAct ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReportOnlyVisibility => CanAct ? Visibility.Collapsed : Visibility.Visible;

    public string ActionsText => string.Join(Environment.NewLine,
        Source.Actions.Take(6).Select(a => (a.Destructive ? "Irreversible: " : "") + a.Description)
            .Concat(Source.Actions.Count > 6 ? [$"... and {Source.Actions.Count - 6} more"] : []));
}

/// <summary>One action in the review step, with its typed-confirmation box when destructive.</summary>
public sealed class CleanupReviewItem(DryRunEntry entry)
{
    public CleanupAction Action { get; } = entry.Action;
    public string Description => Action.Description;
    public string TouchesText => entry.BlockedReason ?? string.Join(Environment.NewLine, entry.Touches);
    public bool IsBlocked => entry.BlockedReason is not null;
    public bool NeedsTyping => Action.Destructive && !IsBlocked;
    public Visibility TypingVisibility => NeedsTyping ? Visibility.Visible : Visibility.Collapsed;
    public string Prompt => $"Type {Action.ConfirmationName} to confirm";
    public string Typed { get; set; } = "";
    public bool IsConfirmed => !NeedsTyping || string.Equals(Typed, Action.ConfirmationName, StringComparison.Ordinal);
}

public sealed class CleanupResultItem(ActionResult result)
{
    public string Description => result.Action.Description;
    public string Message => result.Message;
    public string Outcome => result.Success ? "Done" : "Failed";
}
