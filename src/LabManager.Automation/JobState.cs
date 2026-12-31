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

    /// <summary>What to call the job, in the user's words: a plan's title, or "Install lab1".</summary>
    public string Title { get; init; } = "Job";

    /// <summary>The lab an AutomatedLab job works on. Empty when it works on none.</summary>
    public string LabName { get; init; } = "";

    /// <summary>For a plan job: what the plan changes as a whole. Empty for any other.</summary>
    public string Scope { get; init; } = "";

    /// <summary>True for a plan that no other job may run beside, see <see cref="Core.Plans.ChangePlan.RunsAlone"/>.</summary>
    public bool RunsAlone { get; init; }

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
            Title = started?.Title is { Length: > 0 } title ? title : DescribeCommand(command, started),
            Scope = Parameter(started, "scope"),
            RunsAlone = started?.Parameters is { ValueKind: JsonValueKind.Object } parameters
                && parameters.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object
                && plan.TryGetProperty("runsAlone", out var alone) && alone.ValueKind == JsonValueKind.True,
            LabName = Parameter(started, "labName"),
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

    /// <summary>A worker command in the user's words. A command this does not know keeps its own name.</summary>
    private static string DescribeCommand(string command, WorkerRecord? started)
    {
        var lab = Parameter(started, "labName");
        var machine = Parameter(started, "machineName");

        return command switch
        {
            "UpdateAutomatedLab" => "Update AutomatedLab",
            "RunScript" => Parameter(started, "description") is { Length: > 0 } text ? $"Script: {text}" : "Run a script",
            "StartLabVM" when machine.Length > 0 => $"Start {machine}",
            "StopLabVM" when machine.Length > 0 => $"Stop {machine}",
            _ when lab.Length == 0 => command,
            "DeployLab" or "DeployAzureLab" => $"Deploy {lab}",
            "InstallLab" or "InstallAzureLab" => $"Install {lab}",
            "ModifyLab" => $"Modify {lab}",
            "ModifyAzureLab" => $"Add machines to {lab}",
            "StartLab" => $"Start {lab}",
            "StopLab" => $"Stop {lab}",
            "RemoveLab" or "RemoveAzureLab" => $"Remove {lab}",
            "CheckpointLab" => $"Create a checkpoint of {lab}",
            "RestoreLabCheckpoint" => $"Restore a checkpoint of {lab}",
            "RemoveLabCheckpoint" => $"Remove a checkpoint of {lab}",
            "ExportLab" => $"Export {lab}",
            _ => command,
        };
    }

    private static string Parameter(WorkerRecord? started, string name) =>
        started?.Parameters is { ValueKind: JsonValueKind.Object } parameters
        && parameters.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : "";
}
