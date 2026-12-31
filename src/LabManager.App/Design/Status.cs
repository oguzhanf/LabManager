using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.App.Design;

/// <summary>
/// The few states everything on screen is sorted into. Each has one colour and one glyph, so the same thing
/// looks the same on every page and never depends on colour alone.
/// </summary>
public enum StatusKind
{
    /// <summary>Nothing to say: off, not used, unknown.</summary>
    Neutral,
    Success,

    /// <summary>Worth knowing, nothing to do.</summary>
    Info,

    /// <summary>Works, or could work, but look at it.</summary>
    Caution,

    /// <summary>Broken, failed or lost.</summary>
    Critical,

    /// <summary>Something is running. Shown with a moving ring.</summary>
    Progress,
}

/// <summary>A state with the word that goes with it.</summary>
/// <param name="Glyph">A glyph to use instead of the one of the kind.</param>
public sealed record StatusLook(StatusKind Kind, string Text, string? Glyph = null);

/// <summary>How the app's own states look. Pages use these instead of choosing colours.</summary>
public static class Status
{
    /// <summary>The glyph of a kind (Segoe Fluent Icons).</summary>
    public static string GlyphOf(StatusKind kind) => kind switch
    {
        StatusKind.Success => "\uE73E",
        StatusKind.Info => "\uE946",
        StatusKind.Caution => "\uE7BA",
        StatusKind.Critical => "\uE783",
        _ => "\uE738",
    };

    public static StatusLook Of(VmState state, bool isMissing = false) => isMissing
        ? new(StatusKind.Critical, "Not deployed")
        : state switch
        {
            VmState.Running => new(StatusKind.Success, "Running"),
            VmState.Off => new(StatusKind.Neutral, "Off"),
            VmState.Paused => new(StatusKind.Caution, "Paused"),
            VmState.Saved => new(StatusKind.Caution, "Saved"),
            VmState.Unknown => new(StatusKind.Neutral, "Unknown"),
            VmState.SnapshotInProgress => new(StatusKind.Progress, "Checkpoint"),
            _ => new(StatusKind.Progress, state.ToString()),
        };

    public static StatusLook Of(LabHealth health) => health switch
    {
        LabHealth.Healthy => new(StatusKind.Success, "Healthy"),
        LabHealth.PartiallyDeployed => new(StatusKind.Caution, "Partly deployed"),
        LabHealth.NotDeployed => new(StatusKind.Neutral, "Not deployed"),
        LabHealth.NoMachinesDefined => new(StatusKind.Caution, "No machines"),
        LabHealth.Unreadable => new(StatusKind.Critical, "Unreadable"),
        LabHealth.DuplicateOfAnotherLab => new(StatusKind.Neutral, "Backup copy"),
        LabHealth.NotTrusted => new(StatusKind.Caution, "Not trusted"),
        _ => new(StatusKind.Neutral, "State unknown"),
    };

    public static StatusLook Of(JobStatus status) => status switch
    {
        JobStatus.Running => new(StatusKind.Progress, "Running"),
        JobStatus.Succeeded => new(StatusKind.Success, "Succeeded"),
        JobStatus.Failed => new(StatusKind.Critical, "Failed"),
        JobStatus.Cancelled => new(StatusKind.Neutral, "Cancelled"),
        _ => new(StatusKind.Caution, "Interrupted"),
    };

    public static StatusLook Of(ReadinessState state) => state switch
    {
        ReadinessState.Ready => new(StatusKind.Success, "Ready"),
        ReadinessState.Limited => new(StatusKind.Caution, "Limited"),
        ReadinessState.NeedsSetup => new(StatusKind.Critical, "Needs setup"),
        ReadinessState.Blocked => new(StatusKind.Caution, "Blocked"),
        ReadinessState.Unsupported => new(StatusKind.Neutral, "Not supported"),
        ReadinessState.Off => new(StatusKind.Neutral, "Off"),
        _ => new(StatusKind.Neutral, "Not known"),
    };

    public static StatusLook Of(StepStatus status) => status switch
    {
        StepStatus.Running => new(StatusKind.Progress, "Running"),
        StepStatus.Applied => new(StatusKind.Success, "Done"),
        StepStatus.AlreadyApplied => new(StatusKind.Success, "Already in place"),
        StepStatus.NoChange => new(StatusKind.Neutral, "No change"),
        StepStatus.Failed => new(StatusKind.Critical, "Failed"),
        StepStatus.Cancelled => new(StatusKind.Caution, "Stopped partway"),
        StepStatus.NotRun => new(StatusKind.Neutral, "Not run"),
        _ => new(StatusKind.Neutral, "Waiting"),
    };

    /// <summary>A VPN tunnel or a peering. The map says the same words.</summary>
    public static StatusLook Of(GraphLinkState state) => state switch
    {
        GraphLinkState.Up => new(StatusKind.Success, "Connected"),
        GraphLinkState.Down => new(StatusKind.Critical, "Not connected"),
        _ => new(StatusKind.Neutral, "State not known"),
    };

    public static StatusLook Of(ChangeAction action) => action switch
    {
        ChangeAction.Create => new(StatusKind.Success, "Create", "\uE710"),
        ChangeAction.Update => new(StatusKind.Info, "Change", "\uE70F"),
        ChangeAction.Delete => new(StatusKind.Critical, "Delete", "\uE74D"),
        _ => new(StatusKind.Neutral, "No change"),
    };
}
