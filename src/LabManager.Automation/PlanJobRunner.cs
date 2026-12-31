using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Automation;

/// <summary>How to start the process that applies a plan: the app's own executable, in a mode without a window.</summary>
/// <param name="LeadingArguments">Arguments before the job's own, or null.</param>
public sealed record PlanRunnerProcess(string FileName, IReadOnlyList<string>? LeadingArguments = null)
{
    /// <summary>The name Windows shows for the process, used to check that a pid still belongs to the job.</summary>
    public string ProcessName => Path.GetFileNameWithoutExtension(FileName);
}

/// <summary>The command line of a plan job. It names files and never carries a secret.</summary>
public sealed record PlanJobArguments(string JobId, string RequestFile, string StateDirectory)
{
    public const string Switch = "--apply-plan";

    public IReadOnlyList<string> ToArguments() =>
        [Switch, JobId, "--request", RequestFile, "--state", StateDirectory];

    /// <summary>False when the command line is not for a plan job at all. Throws when it is one but is malformed.</summary>
    /// <param name="stateDirectory">
    /// The only state folder that counts. Its files say what is allowed and what the user has approved, so whoever starts
    /// the job must not choose another one.
    /// </param>
    public static bool TryParse(IReadOnlyList<string> args, string stateDirectory, [NotNullWhen(true)] out PlanJobArguments? result)
    {
        result = null;
        if (args.Count == 0 || args[0] != Switch) return false;

        if (args.Count != 6 || args[2] != "--request" || args[4] != "--state" || !JobHost.IsValidJobId(args[1]))
            throw new ArgumentException($"Usage: {Switch} <job id> --request <file> --state <folder>");

        if (!string.Equals(FullName(args[5]), FullName(stateDirectory), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"A plan is only applied with the state folder {stateDirectory}.");

        result = new PlanJobArguments(args[1], args[3], args[5]);
        return true;
    }

    private static string FullName(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
}

/// <summary>What the app hands to the job through the protected request file, which is deleted once read.</summary>
internal sealed record PlanJobRequest
{
    public required ChangePlan Plan { get; init; }
    public required PlanApproval Approval { get; init; }
    public IReadOnlyDictionary<string, string> Secrets { get; init; } = new Dictionary<string, string>();
}

/// <summary>The state of one step, carried by a progress record so a log can be turned back into a plan view.</summary>
internal sealed record PlanStepRecord
{
    public required string StepId { get; init; }
    public required StepStatus Status { get; init; }
    public string? Message { get; init; }
    public double? Fraction { get; init; }
    public string? ResourceId { get; init; }
    public TimeSpan? Duration { get; init; }
}

/// <summary>
/// The body of a plan job: runs inside the detached process, applies the plan and writes the job log.
///
/// It is the .NET counterpart of worker.ps1's job mode, with the same guarantees: the first record is written
/// before anything slow, secrets arrive only in the request file and never reach the log, and the last record
/// says how the job ended.
/// </summary>
public static class PlanJobRunner
{
    /// <summary>The command name of plan jobs in the job log.</summary>
    public const string CommandName = "ApplyPlan";

    private static readonly TimeSpan CancelPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Runs the job and returns the process exit code: 0 done, 1 failed or cancelled, 2 not started.</summary>
    public static Task<int> RunAsync(PlanJobArguments arguments, PlanExecutorRegistry executors)
    {
        var access = new AccessPolicy(new SecureAccessLevelStore(arguments.StateDirectory));
        return RunAsync(arguments, executors, access, new SecureStateFiles());
    }

    internal static string CancelFilePath(string stateDirectory, string jobId) =>
        Path.Combine(stateDirectory, "Requests", $"{jobId}.cancel");

    internal static async Task<int> RunAsync(
        PlanJobArguments arguments, PlanExecutorRegistry executors, IAccessPolicy access, IStateFiles files)
    {
        var state = Path.GetFullPath(arguments.StateDirectory);
        var cancelFile = CancelFilePath(state, arguments.JobId);

        PlanJobRequest? request = null;
        Exception? requestError = null;

        try
        {
            request = ReadRequest(arguments.RequestFile, state, files);
        }
        catch (Exception ex)
        {
            requestError = ex;
        }

        JobLogWriter log;
        try
        {
            files.AssertTrusted(state);
            var jobs = Path.Combine(state, "Jobs");
            files.PrepareDirectory(state, jobs);
            log = new JobLogWriter(files, Path.Combine(jobs, $"{arguments.JobId}.ndjson"),
                arguments.JobId, new SecretRedactor(request?.Secrets.Values));
        }
        catch (Exception ex)
        {
            // Without a trusted log the exit code is all the app gets; the text helps someone at a console.
            await Console.Error.WriteLineAsync($"The job log could not be created: {ex.Message}");
            return 2;
        }

        using (log)
        {
            log.Started(CommandName, request?.Plan.Title ?? CommandName, Environment.ProcessId, ProcessIdentity.CurrentStart(),
                request is null ? null : new JsonObject
                {
                    ["scope"] = request.Plan.Scope,
                    ["plan"] = JsonSerializer.SerializeToNode(request.Plan, PlanJson.Options),
                });

            if (request is null)
            {
                log.Error($"The job could not read its request: {requestError!.Message}", requestError.ToString());
                return 1;
            }

            using var cancel = new CancellationTokenSource();
            using var stopWatching = new CancellationTokenSource();
            var watching = WatchForCancelAsync(cancelFile, cancel, stopWatching.Token);

            try
            {
                return await ApplyAsync(request, executors, access, log, cancel.Token);
            }
            finally
            {
                await stopWatching.CancelAsync();
                await watching;
                TryDelete(cancelFile);
            }
        }
    }

    private static async Task<int> ApplyAsync(
        PlanJobRequest request, PlanExecutorRegistry executors, IAccessPolicy access, JobLogWriter log, CancellationToken cancel)
    {
        try
        {
            if (access is AccessPolicy { Problem: { } problem }) log.Log("Warning", problem);

            // Before creating an executor: one that is not allowed to run should not even be built.
            PlanGuard.EnsureCanApply(request.Plan, request.Approval, access, request.Secrets);

            PlanResult result;
            await using (var executor = executors.Create(request.Plan.Kind))
            {
                result = await new PlanRunner(access).RunAsync(
                    request.Plan, request.Approval, executor, request.Secrets, e => Record(log, e), cancel);
            }

            // The final record comes last: once it is written, the app treats the process as done with.
            var data = JsonSerializer.SerializeToNode(result, PlanJson.Options);

            switch (result.Outcome)
            {
                case PlanOutcome.Succeeded:
                    log.Result(data);
                    return 0;

                case PlanOutcome.Cancelled:
                    log.Cancelled(data);
                    return 1;

                default:
                    log.Error(result.Error ?? "The plan failed.", "", data);
                    return 1;
            }
        }
        catch (Exception ex)
        {
            log.Error(ex.Message, ex.ToString());
            return 1;
        }
    }

    private static void Record(JobLogWriter log, PlanEvent e)
    {
        switch (e)
        {
            case PlanEvent.StepStarted s:
                log.Progress(s.Step.Id, s.Step.Title, s.Number, s.Count,
                    ToNode(new PlanStepRecord { StepId = s.Step.Id, Status = StepStatus.Running }));
                break;

            case PlanEvent.StepProgress p:
                log.Progress(p.Step.Id, p.Message, p.Number, p.Count, ToNode(new PlanStepRecord
                {
                    StepId = p.Step.Id, Status = StepStatus.Running, Message = p.Message, Fraction = p.Fraction,
                }));
                break;

            case PlanEvent.StepFinished { Result: var r } f:
                log.Progress(f.Step.Id, Describe(f.Step, r), f.Number, f.Count, ToNode(new PlanStepRecord
                {
                    StepId = f.Step.Id, Status = r.Status, Message = r.Message, ResourceId = r.ResourceId, Duration = r.Duration,
                }));
                break;

            case PlanEvent.Log l:
                log.Log(l.Level.ToString(), l.Message);
                break;
        }
    }

    private static string Describe(ChangeStep step, StepResult result)
    {
        var outcome = result.Status switch
        {
            StepStatus.Applied => "done",
            StepStatus.AlreadyApplied => "already in place",
            StepStatus.NoChange => "no change needed",
            StepStatus.Failed => "failed",
            StepStatus.Cancelled => "cancelled",
            _ => "not run",
        };

        return result.Message.Length > 0 ? $"{step.Title}: {outcome}. {result.Message}" : $"{step.Title}: {outcome}.";
    }

    private static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, PlanJson.Options);

    /// <summary>Reads the request file and deletes it, whether or not reading worked.</summary>
    private static PlanJobRequest ReadRequest(string requestFile, string stateDirectory, IStateFiles files)
    {
        var folder = Path.Combine(stateDirectory, "Requests");
        var path = Path.GetFullPath(requestFile);

        if (!string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The request file is not in the request folder.");

        files.AssertTrusted(stateDirectory);
        files.AssertTrusted(folder);

        try
        {
            files.AssertTrusted(path);

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return PlanJson.FromElement<PlanJobRequest>(document.RootElement);
        }
        finally
        {
            TryDelete(path);
        }
    }

    /// <summary>
    /// The app asks for a cancel by creating a file in the protected request folder. The job then stops between
    /// or inside steps and records what was done, which a killed process could not.
    /// </summary>
    private static async Task WatchForCancelAsync(string cancelFile, CancellationTokenSource cancel, CancellationToken stop)
    {
        try
        {
            using var timer = new PeriodicTimer(CancelPollInterval);
            while (await timer.WaitForNextTickAsync(stop))
            {
                if (!File.Exists(cancelFile)) continue;
                await cancel.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // The plan ended first.
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { /* best effort */ }
    }
}
