using System.Text.Json;
using LabManager.Automation.Protocol;

namespace LabManager.Automation;

public enum JobStatus
{
    Running,
    Succeeded,
    Failed,
    Cancelled,

    /// <summary>The job process is gone and the log has no terminal record.</summary>
    Interrupted,
}

/// <summary>A job summarised from its log.</summary>
public sealed record JobSnapshot
{
    public required string JobId { get; init; }
    public string Command { get; init; } = "Job";

    /// <summary>What to call the job: the plan's title for a plan job, the command for any other.</summary>
    public string Title { get; init; } = "Job";

    /// <summary>For a plan job: what the plan changes as a whole. Empty for any other.</summary>
    public string Scope { get; init; } = "";

    /// <summary>True for a job that applies a change plan.</summary>
    public bool IsPlan => Command == PlanJobRunner.CommandName;

    public JobStatus Status { get; init; }
    public DateTimeOffset? Started { get; init; }
    public DateTimeOffset? Ended { get; init; }
    public int Pid { get; init; }
    public DateTimeOffset? ProcessStart { get; init; }
    public WorkerRecord? LatestProgress { get; init; }

    /// <summary>The failure message, when the job failed.</summary>
    public string? ErrorMessage { get; init; }

    public bool IsRunning => Status == JobStatus.Running;
    public bool IsFinished => Status != JobStatus.Running;

    /// <summary>Time the job has run, or ran for.</summary>
    public TimeSpan? Elapsed(DateTimeOffset now) =>
        Started is null ? null : (Ended ?? now) - Started.Value;
}

/// <summary>
/// Works out a job's state from its log and whether its process is still alive.
/// Pure: the caller supplies the liveness check, so this is testable without processes.
/// </summary>
public static class JobStateEvaluator
{
    /// <param name="isProcessAlive">(pid, recorded process start) → is that exact process running.</param>
    public static JobSnapshot Evaluate(
        string jobId,
        IReadOnlyList<WorkerRecord> records,
        Func<int, DateTimeOffset?, bool> isProcessAlive)
    {
        var started = records.FirstOrDefault(r => r.Type == WorkerRecordType.JobStarted);
        var terminal = records.FirstOrDefault(r => r.IsTerminal);
        var progress = records.LastOrDefault(r => r.Type == WorkerRecordType.Progress);
        var command = started?.Command is { Length: > 0 } name ? name : "Job";

        var snapshot = new JobSnapshot
        {
            JobId = jobId,
            Command = command,
            Title = started?.Title is { Length: > 0 } title ? title : command,
            Scope = started?.Parameters is { ValueKind: JsonValueKind.Object } parameters
                    && parameters.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String
                ? scope.GetString()!
                : "",
            Started = started is not null && started.Timestamp != default
                ? started.Timestamp
                : records.Count > 0 && records[0].Timestamp != default ? records[0].Timestamp : null,
            Pid = started?.Pid ?? 0,
            ProcessStart = started?.ProcessStart,
            LatestProgress = progress,
        };

        // First terminal record wins: a cancel that raced a finishing job must not
        // overwrite what the job itself reported.
        if (terminal is not null)
        {
            return snapshot with
            {
                Status = terminal.Type switch
                {
                    WorkerRecordType.Result => JobStatus.Succeeded,
                    WorkerRecordType.Cancelled => JobStatus.Cancelled,
                    _ => JobStatus.Failed,
                },
                Ended = terminal.Timestamp == default ? null : terminal.Timestamp,
                ErrorMessage = terminal.Type == WorkerRecordType.Error ? terminal.Message : null,
            };
        }

        // Logs from before the job model carry no pid: they cannot be proven alive.
        var alive = started is { Pid: > 0 } && isProcessAlive(started.Pid, started.ProcessStart);

        if (alive) return snapshot with { Status = JobStatus.Running };

        var last = records.LastOrDefault();
        return snapshot with
        {
            Status = JobStatus.Interrupted,
            Ended = last is null || last.Timestamp == default ? null : last.Timestamp,
        };
    }
}
