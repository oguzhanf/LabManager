using System.Text.Json.Serialization;

namespace LabManager.Core.Plans;

/// <summary>What a step's resource looks like right now, compared with what the step wants.</summary>
public enum StepCheckState
{
    /// <summary>The change still has to be made.</summary>
    NotApplied,

    /// <summary>
    /// The change was started earlier and is still running, for example a gateway that Azure is creating.
    /// Applying the step must wait for that operation, not start a second one.
    /// </summary>
    InProgress,

    /// <summary>The resource is as wanted. For a delete: it is gone.</summary>
    Applied,
}

/// <param name="Detail">What was seen, for the log: "Provisioning state is Updating".</param>
public sealed record StepCheck(StepCheckState State, string Detail = "", string? ResourceId = null)
{
    public static StepCheck NotApplied(string detail = "") => new(StepCheckState.NotApplied, detail);

    public static StepCheck InProgress(string detail = "", string? resourceId = null) =>
        new(StepCheckState.InProgress, detail, resourceId);

    public static StepCheck Applied(string detail = "", string? resourceId = null) =>
        new(StepCheckState.Applied, detail, resourceId);
}

/// <summary>
/// Thrown by an executor when the live state no longer fits the plan: something the plan would create
/// already exists with other settings, or something it would change is gone. The user reviews a new plan.
/// </summary>
public sealed class PlanOutOfDateException(string message) : InvalidOperationException(message);

/// <summary>
/// Applies one kind of plan. A new executor is created for each run and disposed after it, so it can hold
/// clients and state in fields.
///
/// <see cref="PlanRunner"/> owns the order, the progress, the results and the access check. It keeps no record
/// of what an earlier run did: it asks <see cref="CheckAsync"/> about every step before and after applying it.
/// That is what makes a second run after an interruption finish the work instead of repeating it, so
/// <see cref="CheckAsync"/> must always read the live state.
/// </summary>
public interface IPlanExecutor : IAsyncDisposable
{
    /// <summary>
    /// Runs once before the first step: connect, sign in without prompting, load what the steps need. Must
    /// not change anything. Throw to stop the plan while everything is still as it was.
    /// </summary>
    Task PrepareAsync(PlanContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Reads the live state for one step. Must not change anything.</summary>
    /// <exception cref="PlanOutOfDateException">The live state no longer fits the plan.</exception>
    Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken);

    /// <summary>
    /// Makes the change and waits until it is complete. Called only when the step is not applied yet. When
    /// <paramref name="check"/> is <see cref="StepCheckState.InProgress"/>, wait for the running operation.
    /// </summary>
    Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken cancellationToken);

    ValueTask IAsyncDisposable.DisposeAsync() => ValueTask.CompletedTask;
}

public enum PlanLogLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>What an executor can use while a plan runs.</summary>
public sealed class PlanContext(
    ChangePlan plan,
    IReadOnlyDictionary<string, string>? secrets = null,
    Action<string, double?>? onProgress = null,
    Action<PlanLogLevel, string>? onLog = null)
{
    public ChangePlan Plan { get; } = plan;

    /// <summary>The plan's payload as the type that built it.</summary>
    public T GetPayload<T>() =>
        Plan.Payload is { } payload
            ? PlanJson.FromElement<T>(payload)
            : throw new InvalidOperationException($"The plan '{Plan.Title}' has no payload.");

    /// <summary>A secret the plan asked for. Do not log it, put it in a message, or pass it on a command line.</summary>
    public string GetSecret(string name) =>
        secrets is not null && secrets.TryGetValue(name, out var value)
            ? value
            : throw new InvalidOperationException($"The secret '{name}' was not supplied for '{Plan.Title}'.");

    /// <summary>Says what the current step is doing, and how far it is (0 to 1) when that is known.</summary>
    public void ReportProgress(string message, double? fraction = null) => onProgress?.Invoke(message, fraction);

    public void Log(string message, PlanLogLevel level = PlanLogLevel.Info) => onLog?.Invoke(level, message);
}

public enum StepStatus
{
    Pending,
    Running,

    /// <summary>Changed by this run, and the live state confirms it.</summary>
    Applied,

    /// <summary>Already as wanted when this run reached it, for example after an earlier run was interrupted.</summary>
    AlreadyApplied,

    /// <summary>The plan listed it for information only.</summary>
    NoChange,

    Failed,

    /// <summary>Running when the plan was cancelled, so it may be partly done.</summary>
    Cancelled,

    /// <summary>Not reached, because an earlier step failed or the plan was cancelled.</summary>
    NotRun,
}

public sealed record StepResult
{
    public required string StepId { get; init; }
    public required StepStatus Status { get; init; }
    public string Message { get; init; } = "";
    public string? ResourceId { get; init; }
    public TimeSpan Duration { get; init; }
}

public enum PlanOutcome
{
    /// <summary>Every step is in place.</summary>
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>How a run ended, with one result per step in plan order.</summary>
public sealed record PlanResult
{
    public required Guid PlanId { get; init; }
    public required PlanOutcome Outcome { get; init; }
    public required IReadOnlyList<StepResult> Steps { get; init; }

    /// <summary>Why it failed, or null.</summary>
    public string? Error { get; init; }

    /// <summary>True when the live state no longer fits the plan, so a new one has to be built and reviewed.</summary>
    public bool NeedsNewPlan { get; init; }

    [JsonIgnore] public bool Succeeded => Outcome == PlanOutcome.Succeeded;
}

/// <summary>What happens while a plan runs, in order. Text is already free of the plan's secrets.</summary>
public abstract record PlanEvent
{
    /// <param name="Number">1 for the first step.</param>
    public sealed record StepStarted(ChangeStep Step, int Number, int Count) : PlanEvent;

    /// <param name="Fraction">0 to 1, or null when unknown.</param>
    public sealed record StepProgress(ChangeStep Step, int Number, int Count, string Message, double? Fraction) : PlanEvent;

    public sealed record StepFinished(ChangeStep Step, int Number, int Count, StepResult Result) : PlanEvent;

    public sealed record Log(PlanLogLevel Level, string Message) : PlanEvent;
}

/// <summary>Connects a plan kind to the executor that applies it.</summary>
public sealed record PlanExecutorRegistration(string Kind, Func<IPlanExecutor> Create);

/// <summary>Finds the executor for a plan, in the app and in a job's own process.</summary>
public sealed class PlanExecutorRegistry
{
    private readonly Dictionary<string, PlanExecutorRegistration> _byKind = new(StringComparer.Ordinal);

    /// <exception cref="ArgumentException">Two registrations share a kind.</exception>
    public PlanExecutorRegistry(IEnumerable<PlanExecutorRegistration> registrations)
    {
        foreach (var registration in registrations)
            if (!_byKind.TryAdd(registration.Kind, registration))
                throw new ArgumentException($"Two executors are registered for '{registration.Kind}'.", nameof(registrations));
    }

    public bool CanApply(string kind) => _byKind.ContainsKey(kind);

    public IPlanExecutor Create(string kind) =>
        _byKind.TryGetValue(kind, out var registration)
            ? registration.Create()
            : throw new InvalidOperationException($"This version of Lab Manager cannot apply a plan of kind '{kind}'.");
}
