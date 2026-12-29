using LabManager.App.Design;
using LabManager.Core.Cleanup;

namespace LabManager.App.ViewModels;

/// <summary>Findings of one kind.</summary>
public sealed class CleanupGroup(FindingKind kind, IReadOnlyList<CleanupFindingItem> items)
{
    public IReadOnlyList<CleanupFindingItem> Items { get; } = items;

    public string Title { get; } = kind switch
    {
        FindingKind.StaleLabDefinition => "Lab definitions without machines",
        FindingKind.BackupLabDefinition => "Backup copies of labs",
        FindingKind.LabMachinesMissing => "Labs that are not on this host",
        FindingKind.UnreadableLab => "Lab definitions that cannot be read",
        FindingKind.OrphanVm => "Machines that no lab defines",
        FindingKind.OrphanDisk => "Disks that no machine uses",
        FindingKind.UnusedSwitch => "Switches that nothing uses",
        FindingKind.BrokenBinding => "Adapters without a working switch",
        _ => "Old Lab Manager files",
    };

    public string Description { get; } = kind switch
    {
        FindingKind.StaleLabDefinition => "Folders in the AutomatedLab lab store that define no machine.",
        FindingKind.BackupLabDefinition => "Another lab defines the same machines. Only the definition folder goes. No machine is touched.",
        FindingKind.LabMachinesMissing => "The lab defines machines that Hyper-V does not have.",
        FindingKind.UnreadableLab => "Cleanup that depends on them is paused until they can be read.",
        FindingKind.OrphanVm => "They look as if a lab created them. Removing one cannot be undone.",
        FindingKind.OrphanDisk => "Files in the machine folder of a lab. Deleting one cannot be undone.",
        FindingKind.UnusedSwitch => "Made for labs that are being cleaned up.",
        FindingKind.BrokenBinding => "Lab machines whose network adapter is not connected.",
        _ => "Job logs, request files and the lock of a worker that is gone.",
    };
}

public sealed class CleanupFindingItem(CleanupFinding finding) : ObservableItem
{
    private bool _isSelected;

    internal CleanupFinding Source { get; } = finding;

    public bool CanAct => Source.Actions.Count > 0;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            _isSelected = value;
            Raise(nameof(IsSelected));
        }
    }

    public string Title => Source.Target;
    public string Reason => Source.Reason;
    public string Evidence => string.Join(Environment.NewLine, Source.Evidence);

    /// <summary>Nothing of value is lost: a repair, or something that can be made again.</summary>
    public bool IsSafe => CanAct && !Source.Actions.Any(a => a.Destructive);

    public StatusLook Look => !CanAct ? new(StatusKind.Neutral, "For information")
        : !IsSafe ? new(StatusKind.Critical, "Cannot be undone")
        : Source.Kind == FindingKind.BrokenBinding ? new(StatusKind.Info, "Can be repaired")
        : new(StatusKind.Info, "Safe to remove");

    /// <summary>What would be done, one line each.</summary>
    public string Actions => string.Join(Environment.NewLine,
        Source.Actions.Take(6).Select(a => a.Description)
            .Concat(Source.Actions.Count > 6 ? [$"and {Source.Actions.Count - 6} more"] : []));

    public override string ToString() => $"{Title}, {Look.Text}";
}

/// <summary>One action in the review, with the name to type when it cannot be undone.</summary>
public sealed class CleanupReviewItem(DryRunEntry entry)
{
    internal CleanupAction Action { get; } = entry.Action;

    public string Description => Action.Description;

    /// <summary>Why it will not run, or "".</summary>
    public string Blocked => entry.BlockedReason ?? "";
    public bool IsBlocked => entry.BlockedReason is not null;

    public string Touches => string.Join(Environment.NewLine, entry.Touches);
    public string TouchesTitle => $"What it touches ({entry.Touches.Count})";

    /// <summary>A few are shown at once. More are behind a heading that says how many.</summary>
    public bool HasFewTouches => !IsBlocked && entry.Touches.Count is > 0 and <= 4;
    public bool HasManyTouches => !IsBlocked && entry.Touches.Count > 4;

    public bool NeedsTyping => Action.Destructive && !IsBlocked;
    public string Prompt => $"Type {Action.ConfirmationName} to confirm";
    public string Typed { get; set; } = "";
    public bool IsConfirmed => !NeedsTyping || string.Equals(Typed, Action.ConfirmationName, StringComparison.Ordinal);

    public StatusLook Look => IsBlocked ? new(StatusKind.Caution, "Will not run")
        : Action.Destructive ? new(StatusKind.Critical, "Cannot be undone")
        : new(StatusKind.Success, "Ready");
}

public sealed class CleanupResultItem(ActionResult result)
{
    public string Description => result.Action.Description;
    public string Message => result.Message;
    public StatusLook Look => result.Success ? new(StatusKind.Success, "Done") : new(StatusKind.Critical, "Failed");
}
