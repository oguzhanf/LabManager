using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LabManager.Automation.Protocol;
using LabManager.Core.Capabilities;
using LabManager.Core.LabStore;
using LabManager.Core.Plans;

namespace LabManager.Automation;

/// <summary>
/// Runs long commands, each in its own detached process: AutomatedLab commands in a powershell.exe that runs
/// worker.ps1, and change plans in the app's own executable without a window (see <see cref="PlanJobRunner"/>).
///
/// A job process outlives both the app and the warm worker, writes its own durable
/// log, and is found again after a restart by reading that log. The processes are
/// started from here, never from the warm worker: restarting or stopping the worker
/// kills its process tree, which must not take running jobs with it.
/// </summary>
public sealed class JobHost
{
    /// <summary>Commands that run as jobs. The warm worker refuses these.</summary>
    public static readonly IReadOnlySet<string> LongCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "DeployLab", "InstallLab", "StartLab", "StopLab", "StartLabVM", "StopLabVM", "RemoveLab",
        "CheckpointLab", "RestoreLabCheckpoint", "RemoveLabCheckpoint", "ExportLab",
        "UpdateAutomatedLab", "RunScript", "ModifyLab",
        "DeployAzureLab", "InstallAzureLab", "ModifyAzureLab", "RemoveAzureLab",
    };

    /// <summary>
    /// Commands that create or delete resources in Azure. They only start with the plan the user reviewed, see
    /// <see cref="StartReviewedJobAsync"/>.
    /// </summary>
    public static readonly IReadOnlySet<string> AzureCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "DeployAzureLab", "InstallAzureLab", "ModifyAzureLab", "RemoveAzureLab",
    };

    public const string UpdateCommand = "UpdateAutomatedLab";

    /// <summary>
    /// The areas a command changes. A script is free text and can change anything, so it has its own. A command
    /// that works on something else than labs on this host has to be named here.
    /// </summary>
    private static IReadOnlyList<CapabilityArea> AreasOf(string command) =>
        command == "RunScript" ? [CapabilityArea.HostScripts]
        : AzureCommands.Contains(command) ? [CapabilityArea.Labs, CapabilityArea.Azure]
        : [CapabilityArea.Labs];

    private const string WorkerProcessName = "powershell";

    private readonly WorkerHost _host;
    private readonly ILabStore _labs;
    private readonly Func<int, DateTimeOffset?, bool> _isAlive;
    private readonly PlanRunnerProcess? _planRunner;
    private readonly IStateFiles _files;

    /// <summary>The processes a job can run in. A pid that now belongs to any other program is not a job.</summary>
    private readonly string[] _processNames;

    private readonly SemaphoreSlim _startingPlan = new(1, 1);

    // A log only grows, so what was read from it holds until it does. Several readers use this at once.
    private readonly ConcurrentDictionary<string, (long Length, JobSnapshot Snapshot)> _read = new();

    /// <param name="labs">Marks the labs whose definition other people can change. No job starts for one of them.</param>
    /// <param name="planRunner">Starts plan jobs. Without it, plans cannot be started from here.</param>
    public JobHost(
        WorkerHost host,
        ILabStore labs,
        Func<int, DateTimeOffset?, bool>? isProcessAlive = null,
        PlanRunnerProcess? planRunner = null)
        : this(host, labs, isProcessAlive, planRunner, new SecureStateFiles()) { }

    internal JobHost(
        WorkerHost host, ILabStore labs, Func<int, DateTimeOffset?, bool>? isProcessAlive, PlanRunnerProcess? planRunner, IStateFiles files)
    {
        _host = host;
        _labs = labs;
        _planRunner = planRunner;
        _files = files;
        _processNames = planRunner is null ? [WorkerProcessName] : [WorkerProcessName, planRunner.ProcessName];
        _isAlive = isProcessAlive ?? ((pid, start) => ProcessIdentity.IsSame(pid, start, _processNames));
    }

    /// <summary>How long a cancelled plan job has to stop by itself and record what it did, before it is killed.</summary>
    internal TimeSpan PlanCancelGrace { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Holds the request files, which carry secrets. Administrators and SYSTEM only,
    /// and re-applied on every start: %ProgramData% lets ordinary users create
    /// folders, so a directory that already exists proves nothing about who owns it.
    /// </summary>
    public string RequestDirectory => Path.Combine(_host.StateDirectory, "Requests");

    public static bool IsValidJobId(string? jobId) => jobId is { Length: > 0 } && Guid.TryParse(jobId, out _);

    // ---- start ----

    /// <exception cref="AccessDeniedException">An area the command changes is not at Manage.</exception>
    /// <exception cref="InvalidOperationException">Among others: the definition of the lab is gone, or other people can change it.</exception>
    public async Task<string> StartJobAsync(
        string command,
        IReadOnlyDictionary<string, object?> parameters,
        IAccessPolicy access,
        CancellationToken cancellationToken = default,
        TimeSpan? startTimeout = null)
    {
        EnsureMayStart(command, access);
        if (AzureCommands.Contains(command))
            throw new InvalidOperationException($"'{command}' changes resources in Azure, so it only starts after a review.");

        await EnsureDefinitionIsTrustedAsync(command, parameters, cancellationToken);
        return await StartCommandAsync(command, parameters, startTimeout, cancellationToken);
    }

    /// <summary>
    /// Starts a command whose effects the user has reviewed as a plan: what is created or deleted, and what it costs.
    /// The plan passes <see cref="PlanGuard"/>, and only one job per <see cref="ChangePlan.Scope"/> runs at a time.
    /// </summary>
    /// <param name="review">What the command will do. AutomatedLab does it, so no executor applies this plan.</param>
    /// <exception cref="AccessDeniedException">An area the command or the plan changes is not at Manage.</exception>
    /// <exception cref="InvalidOperationException">See <see cref="StartJobAsync"/>.</exception>
    public async Task<string> StartReviewedJobAsync(
        string command,
        IReadOnlyDictionary<string, object?> parameters,
        ChangePlan review,
        PlanApproval approval,
        IAccessPolicy access,
        CancellationToken cancellationToken = default,
        TimeSpan? startTimeout = null)
    {
        EnsureMayStart(command, access);
        PlanGuard.EnsureCanApply(review, approval, access);
        await EnsureDefinitionIsTrustedAsync(command, parameters, cancellationToken);

        await _startingPlan.WaitAsync(cancellationToken);
        try
        {
            EnsureNothingElseRuns(review.Scope);
            var withScope = new Dictionary<string, object?>(parameters) { ["scope"] = review.Scope };
            return await StartCommandAsync(command, withScope, startTimeout, cancellationToken);
        }
        finally
        {
            _startingPlan.Release();
        }
    }

    private static void EnsureMayStart(string command, IAccessPolicy access)
    {
        if (!LongCommands.Contains(command))
            throw new ArgumentException($"'{command}' is not a job command.", nameof(command));

        foreach (var area in AreasOf(command)) access.RequireManage(area, "This job");
    }

    /// <summary>
    /// AutomatedLab does what the definition of a lab says, so nobody else may be able to change it. A new lab has none
    /// yet: its job writes it.
    /// </summary>
    private async Task EnsureDefinitionIsTrustedAsync(
        string command, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        if (parameters.GetValueOrDefault("labName") is not { } lab) return;

        if (command is "DeployLab" or "DeployAzureLab") await TrustedDefinition.FindAsync(_labs, $"{lab}", cancellationToken);
        else await TrustedDefinition.ReadAsync(_labs, $"{lab}", cancellationToken);
    }

    /// <summary>Two runs that both find something missing would both create it.</summary>
    private void EnsureNothingElseRuns(string scope)
    {
        if (ListSnapshots().FirstOrDefault(s => s.IsRunning && string.Equals(s.Scope, scope, StringComparison.OrdinalIgnoreCase)) is { } running)
            throw new InvalidOperationException(
                $"'{running.Title}' is still running and changes the same thing. Wait for it to finish or cancel it.");
    }

    private async Task<string> StartCommandAsync(
        string command, IReadOnlyDictionary<string, object?> parameters, TimeSpan? startTimeout, CancellationToken cancellationToken)
    {
        _files.RequireVetted(_host.StateDirectory);

        if (command == UpdateCommand && ListSnapshots().Any(s => s.IsRunning))
            throw new InvalidOperationException(
                "AutomatedLab cannot be updated while a job is running. Wait for it to finish or cancel it.");

        if (ListSnapshots().Any(s => s.IsRunning && s.Command == UpdateCommand))
            throw new InvalidOperationException(
                "AutomatedLab is being updated. Try again when the update has finished.");

        var jobId = Guid.NewGuid().ToString("D");
        var requestPath = WriteRequestFile(jobId, JsonSerializer.Serialize(new { command, parameters }));

        var startInfo = new ProcessStartInfo { FileName = WorkerHost.WindowsPowerShellPath };

        // A PSModulePath inherited from PowerShell 7 (or Visual Studio) breaks module
        // loading in Windows PowerShell 5.1; let it rebuild its own default.
        startInfo.Environment.Remove("PSModulePath");

        foreach (var argument in new[]
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", _host.WorkerScriptPath,
            "-RunJob", jobId,
            "-RequestFile", requestPath,
            "-StateDirectory", _host.StateDirectory,
        })
            startInfo.ArgumentList.Add(argument);

        await LaunchAsync(jobId, command, requestPath, startInfo, startTimeout, cancellationToken);
        return jobId;
    }

    /// <summary>
    /// Applies a reviewed plan in its own process and returns the job id once that process has registered
    /// itself. The job outlives the app: a VPN gateway can take 45 minutes.
    ///
    /// The plan passes <see cref="PlanGuard"/> here and again in the job. Only one job per
    /// <see cref="ChangePlan.Scope"/> runs at a time.
    /// </summary>
    /// <param name="secrets">Values for <see cref="ChangePlan.Secrets"/>. They go only into the protected request file.</param>
    public async Task<string> StartPlanJobAsync(
        ChangePlan plan,
        PlanApproval approval,
        IAccessPolicy access,
        IReadOnlyDictionary<string, string>? secrets = null,
        CancellationToken cancellationToken = default,
        TimeSpan? startTimeout = null)
    {
        PlanGuard.EnsureCanApply(plan, approval, access, secrets);

        if (_planRunner is null) throw new InvalidOperationException("Plans cannot be started from here.");
        _files.RequireVetted(_host.StateDirectory);

        await _startingPlan.WaitAsync(cancellationToken);
        try
        {
            EnsureNothingElseRuns(plan.Scope);

            var jobId = Guid.NewGuid().ToString("D");
            var request = new PlanJobRequest
            {
                Plan = plan,
                Approval = approval,
                Secrets = secrets ?? new Dictionary<string, string>(),
            };
            var requestPath = WriteRequestFile(jobId, JsonSerializer.Serialize(request, PlanJson.Options));

            var startInfo = new ProcessStartInfo { FileName = _planRunner.FileName };
            foreach (var argument in _planRunner.LeadingArguments ?? []) startInfo.ArgumentList.Add(argument);
            foreach (var argument in new PlanJobArguments(jobId, requestPath, _host.StateDirectory).ToArguments())
                startInfo.ArgumentList.Add(argument);

            await LaunchAsync(jobId, plan.Title, requestPath, startInfo, startTimeout, cancellationToken);
            return jobId;
        }
        finally
        {
            _startingPlan.Release();
        }
    }

    /// <summary>Starts the job's process and waits until the job's log says that it started.</summary>
    private async Task LaunchAsync(
        string jobId, string name, string requestPath, ProcessStartInfo startInfo,
        TimeSpan? startTimeout, CancellationToken cancellationToken)
    {
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;

        Process? process = null;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start the job process.");

            // The job writes jobStarted before anything slow (importing AutomatedLab, signing in), so this is quick.
            var deadline = DateTime.UtcNow + (startTimeout ?? TimeSpan.FromSeconds(60));
            var logPath = _host.GetJobLogPath(jobId);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (new JobLogReader(logPath).ReadAll().Any(r => r.Type == WorkerRecordType.JobStarted))
                    return;

                if (process.HasExited)
                {
                    // It may have written the record just before exiting.
                    if (new JobLogReader(logPath).ReadAll().Any(r => r.Type == WorkerRecordType.JobStarted))
                        return;

                    throw new InvalidOperationException(
                        $"The job process for '{name}' exited during start-up with code {process.ExitCode}.");
                }

                if (DateTime.UtcNow > deadline)
                {
                    TryKill(process);
                    throw new TimeoutException($"The job process for '{name}' did not start in time.");
                }

                await Task.Delay(100, cancellationToken);
            }
        }
        catch
        {
            // Never leave a request file (it may hold secrets) behind a failed start.
            TryDelete(requestPath);
            throw;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private string WriteRequestFile(string jobId, string json)
    {
        _files.PrepareDirectory(_host.StateDirectory, RequestDirectory);

        var path = Path.Combine(RequestDirectory, $"{jobId}.json");

        // Always a new file: never follow or overwrite something already there.
        using (var stream = _files.CreateNewFile(path, FileShare.None))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            writer.Write(json);

        return path;
    }

    // ---- state ----

    public JobSnapshot GetSnapshot(string jobId)
    {
        var path = _host.GetJobLogPath(jobId);

        try
        {
            var length = new FileInfo(path).Length;
            if (_read.TryGetValue(path, out var known) && known.Length == length
                && (known.Snapshot.IsFinished || _isAlive(known.Snapshot.Pid, known.Snapshot.ProcessStart)))
                return known.Snapshot;

            var snapshot = JobStateEvaluator.Evaluate(jobId, new JobLogReader(path).ReadAll(), _isAlive);
            _read[path] = (length, snapshot);
            return snapshot;
        }
        catch (FileNotFoundException)
        {
            return new JobSnapshot { JobId = jobId, Status = JobStatus.Interrupted };
        }
    }

    /// <summary>Every job with a log, newest first.</summary>
    public IReadOnlyList<JobSnapshot> ListSnapshots() =>
        _host.GetKnownJobIds().Select(GetSnapshot).ToList();

    public int CountRunningJobs() => ListSnapshots().Count(s => s.IsRunning);

    public IAsyncEnumerable<WorkerRecord> FollowAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (!IsValidJobId(jobId)) throw new ArgumentException("Not a job id.", nameof(jobId));

        return JobLogFollower.FollowAsync(
            _host.GetJobLogPath(jobId), _isAlive, TimeSpan.FromMilliseconds(250), cancellationToken);
    }

    // ---- cancel ----

    /// <summary>
    /// Stops a running job and records it as cancelled. Does nothing if the job already reached a terminal
    /// record. A plan job is first asked to stop, so it can finish its current call and record which steps are
    /// done; when it does not, and for every other job, the process tree is killed.
    /// </summary>
    public async Task CancelAsync(string jobId)
    {
        if (!IsValidJobId(jobId)) throw new ArgumentException("Not a job id.", nameof(jobId));

        var snapshot = GetSnapshot(jobId);
        if (!snapshot.IsRunning) return;

        var path = _host.GetJobLogPath(jobId);
        var cancelFile = PlanJobRunner.CancelFilePath(_host.StateDirectory, jobId);

        if (snapshot.IsPlan)
        {
            await AskToStopAsync(jobId, cancelFile);
            if (new JobLogReader(path).IsComplete()) return;
        }

        // Re-checked by identity so a recycled pid can never get another process killed.
        if (ProcessIdentity.IsSame(snapshot.Pid, snapshot.ProcessStart, _processNames))
        {
            try
            {
                using var process = Process.GetProcessById(snapshot.Pid);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                           or System.ComponentModel.Win32Exception
                                           or OperationCanceledException)
            {
                // Already gone, or not ours any more.
            }
        }

        if (snapshot.IsPlan) TryDelete(cancelFile);

        // The job may have finished just before it was killed: its own record wins.
        if (new JobLogReader(path).IsComplete()) return;

        AppendCancelled(path, jobId);
    }

    /// <summary>Requests the stop, then waits until the job is no longer running or the grace period is over.</summary>
    private async Task AskToStopAsync(string jobId, string cancelFile)
    {
        try
        {
            _files.CreateNewFile(cancelFile, FileShare.ReadWrite).Dispose();
        }
        catch (IOException)
        {
            // Already requested: a second click only waits with the first.
        }

        var deadline = DateTime.UtcNow + PlanCancelGrace;
        while (DateTime.UtcNow < deadline && GetSnapshot(jobId).IsRunning) await Task.Delay(200);
    }

    internal static void AppendCancelled(string path, string jobId)
    {
        var line = JsonSerializer.Serialize(new
        {
            type = "cancelled",
            jobId,
            message = "Cancelled by the user.",
            timestamp = DateTimeOffset.UtcNow.ToString("o"),
        });

        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        // A killed job may have left a half-written line; start on a fresh one.
        var prefix = EndsWithNewline(path) ? "" : "\n";
        var bytes = new UTF8Encoding(false).GetBytes(prefix + line + "\n");
        stream.Write(bytes);
    }

    private static bool EndsWithNewline(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length == 0) return true;
        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte() == '\n';
    }

    private static void TryKill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch (Exception) { /* already gone */ }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { /* best effort */ }
    }
}
