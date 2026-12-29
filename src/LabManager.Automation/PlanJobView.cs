using System.Text.Json;
using LabManager.Automation.Protocol;
using LabManager.Core.Plans;

namespace LabManager.Automation;

/// <summary>
/// A plan job as its log tells it: the plan that was approved and where each step stands. Built from the log
/// alone, so it is the same after the app restarted.
/// </summary>
public sealed record PlanJobView
{
    public required ChangePlan Plan { get; init; }

    /// <summary>One entry per step, in plan order.</summary>
    public required IReadOnlyList<StepResult> Steps { get; init; }

    /// <summary>What the running step last said, or null.</summary>
    public string? CurrentMessage { get; init; }

    /// <summary>How far the running step is (0 to 1), or null when that is not known.</summary>
    public double? CurrentFraction { get; init; }

    /// <summary>The final result, or null while the job runs and after it was interrupted.</summary>
    public PlanResult? Result { get; init; }

    /// <summary>
    /// How much of the plan is done (0 to 1). Steps count by how long they are expected to take, so a plan is
    /// not shown as nearly finished while its one long step has yet to run.
    /// </summary>
    public double Fraction
    {
        get
        {
            double done = 0, all = 0;

            foreach (var (step, result) in Plan.Steps.Zip(Steps))
            {
                if (step.Action == ChangeAction.NoChange) continue;

                var weight = Math.Max(1, step.ExpectedDuration?.TotalSeconds ?? 60);
                all += weight;
                done += weight * result.Status switch
                {
                    StepStatus.Applied or StepStatus.AlreadyApplied => 1,
                    StepStatus.Running => Math.Clamp(CurrentFraction ?? 0, 0, 1),
                    _ => 0,
                };
            }

            return all == 0 ? 1 : done / all;
        }
    }

    /// <summary>
    /// Builds the view, or returns null when these are not the records of a plan job.
    /// </summary>
    /// <param name="isRunning">
    /// Whether the job's process is alive. Once it is gone, a step that never finished may be partly done.
    /// </param>
    public static PlanJobView? FromRecords(IReadOnlyList<WorkerRecord> records, bool isRunning)
    {
        var started = records.FirstOrDefault(r => r.Type == WorkerRecordType.JobStarted);

        if (started?.Command != PlanJobRunner.CommandName
            || started.Parameters is not { ValueKind: JsonValueKind.Object } parameters
            || !parameters.TryGetProperty("plan", out var planJson)
            || TryRead<ChangePlan>(planJson) is not { } plan)
            return null;

        var terminal = records.FirstOrDefault(r => r.IsTerminal);
        if (terminal?.Data is { } data && TryRead<PlanResult>(data) is { } result)
            return new PlanJobView { Plan = plan, Steps = InPlanOrder(plan, result.Steps), Result = result };

        var latest = new Dictionary<string, PlanStepRecord>(StringComparer.Ordinal);
        PlanStepRecord? last = null;

        foreach (var record in records)
        {
            if (record.Type != WorkerRecordType.Progress || record.Data is not { } stepJson) continue;
            if (TryRead<PlanStepRecord>(stepJson) is not { } step) continue;

            latest[step.StepId] = step;
            last = step;
        }

        var active = isRunning && terminal is null;
        var running = active && last is { Status: StepStatus.Running } ? last : null;

        return new PlanJobView
        {
            Plan = plan,
            CurrentMessage = running?.Message,
            CurrentFraction = running?.Fraction,
            Steps = plan.Steps.Select(step => ToResult(step, latest.GetValueOrDefault(step.Id), active)).ToList(),
        };
    }

    private static StepResult ToResult(ChangeStep step, PlanStepRecord? record, bool active) => record switch
    {
        null => new StepResult { StepId = step.Id, Status = active ? StepStatus.Pending : StepStatus.NotRun },

        { Status: StepStatus.Running } when !active => new StepResult
        {
            StepId = step.Id,
            Status = StepStatus.Cancelled,
            Message = "The job stopped while this step was running. It may be partly done.",
        },

        _ => new StepResult
        {
            StepId = step.Id,
            Status = record.Status,
            Message = record.Message ?? "",
            ResourceId = record.ResourceId,
            Duration = record.Duration ?? TimeSpan.Zero,
        },
    };

    private static List<StepResult> InPlanOrder(ChangePlan plan, IReadOnlyList<StepResult> results) =>
        plan.Steps
            .Select(s => results.FirstOrDefault(r => r.StepId == s.Id) ?? new StepResult { StepId = s.Id, Status = StepStatus.NotRun })
            .ToList();

    /// <summary>Null instead of an exception: a log from another version must not break the Jobs page.</summary>
    private static T? TryRead<T>(JsonElement json) where T : class
    {
        try
        {
            return PlanJson.FromElement<T>(json);
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException)
        {
            return null;
        }
    }
}
