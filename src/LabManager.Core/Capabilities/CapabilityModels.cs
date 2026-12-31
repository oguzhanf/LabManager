using LabManager.Core.Plans;

namespace LabManager.Core.Capabilities;

/// <summary>What is known about one capability on this machine right now.</summary>
public enum ReadinessState
{
    /// <summary>Not checked yet, or the check failed. Never presented as working.</summary>
    Unknown,

    /// <summary>Checked and working.</summary>
    Ready,

    /// <summary>Works, with a limit that the evidence explains.</summary>
    Limited,

    /// <summary>Does not work until something is installed, turned on or signed in to.</summary>
    NeedsSetup,

    /// <summary>Not checked, because something it depends on is not working.</summary>
    Blocked,

    /// <summary>Cannot work on this machine, whatever is set up.</summary>
    Unsupported,

    /// <summary>Not checked, because its area is set to Off.</summary>
    Off,
}

public enum EvidenceOutcome
{
    Info,
    Pass,
    Warning,
    Fail,
}

/// <summary>One observed fact behind a readiness state.</summary>
/// <param name="Label">What was looked at: "Hyper-V Virtual Machine Management service".</param>
/// <param name="Value">What was found: "Running". Never a secret.</param>
/// <param name="Source">Where it came from, so the user can check it: "Win32_Service vmms".</param>
public sealed record CapabilityEvidence(
    string Label, string Value, EvidenceOutcome Outcome = EvidenceOutcome.Info, string? Source = null);

/// <summary>
/// A repair the app can do. It only builds a plan: the user reviews that plan and applies it through
/// the same flow, and with the same access check, as every other change.
/// </summary>
public sealed record CapabilityFix
{
    public required string Id { get; init; }

    /// <summary>The button text: "Turn on Hyper-V".</summary>
    public required string Title { get; init; }

    public string Description { get; init; } = "";

    public required Func<CancellationToken, Task<ChangePlan>> BuildPlanAsync { get; init; }
}

/// <summary>A page of the app where the user can decide or do something about a capability.</summary>
/// <param name="Title">What the user finds there: "Choose where modules come from".</param>
public sealed record CapabilityLink(string Title, string PageTag, object? PageParameter = null);

/// <summary>What a check found.</summary>
public sealed record CapabilityReport
{
    public required ReadinessState State { get; init; }

    /// <summary>One sentence.</summary>
    public required string Summary { get; init; }

    public IReadOnlyList<CapabilityEvidence> Evidence { get; init; } = [];

    public IReadOnlyList<CapabilityFix> Fixes { get; init; } = [];

    /// <summary>What the user has to do by hand when no fix can: "Turn on virtualization in the firmware."</summary>
    public string? ManualAction { get; init; }

    public CapabilityLink? Link { get; init; }

    public static CapabilityReport Ready(string summary, params CapabilityEvidence[] evidence) =>
        new() { State = ReadinessState.Ready, Summary = summary, Evidence = evidence };

    public static CapabilityReport Limited(string summary, params CapabilityEvidence[] evidence) =>
        new() { State = ReadinessState.Limited, Summary = summary, Evidence = evidence };

    public static CapabilityReport NeedsSetup(string summary, params CapabilityEvidence[] evidence) =>
        new() { State = ReadinessState.NeedsSetup, Summary = summary, Evidence = evidence };

    public static CapabilityReport Unsupported(string summary, params CapabilityEvidence[] evidence) =>
        new() { State = ReadinessState.Unsupported, Summary = summary, Evidence = evidence };

    public static CapabilityReport Unknown(string summary, params CapabilityEvidence[] evidence) =>
        new() { State = ReadinessState.Unknown, Summary = summary, Evidence = evidence };
}

/// <summary>A capability as the catalogue lists it, before anything is checked.</summary>
public sealed record CapabilityDefinition
{
    /// <summary>Stable and unique, in the form "area.name": "azure.signin".</summary>
    public required string Id { get; init; }

    public required string Title { get; init; }
    public required CapabilityArea Area { get; init; }
    public string Description { get; init; } = "";

    /// <summary>Ids of the capabilities that must work before this one can.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>Position inside its area.</summary>
    public int Order { get; init; }

    /// <summary>True for something many users do without. It is then not reported as needing attention.</summary>
    public bool IsOptional { get; init; }
}

/// <summary>
/// Reports one capability. A check only reads: it must never change the machine, sign in, or prompt.
/// </summary>
public interface ICapabilityProvider
{
    CapabilityDefinition Definition { get; }

    Task<CapabilityReport> CheckAsync(CancellationToken cancellationToken);
}

/// <summary>A provider made from a definition and a check, for capabilities that need no class of their own.</summary>
public sealed class CapabilityProvider(
    CapabilityDefinition definition, Func<CancellationToken, Task<CapabilityReport>> check) : ICapabilityProvider
{
    public CapabilityDefinition Definition { get; } = definition;

    public Task<CapabilityReport> CheckAsync(CancellationToken cancellationToken) => check(cancellationToken);
}

/// <summary>A capability with the result of its latest check.</summary>
public sealed record CapabilityStatus
{
    public required CapabilityDefinition Definition { get; init; }
    public required CapabilityReport Report { get; init; }

    /// <summary>When it was last looked at, or null before the first check.</summary>
    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>Ids of the capabilities that stop this one, when it is <see cref="ReadinessState.Blocked"/>.</summary>
    public IReadOnlyList<string> BlockedBy { get; init; } = [];

    public ReadinessState State => Report.State;
}
