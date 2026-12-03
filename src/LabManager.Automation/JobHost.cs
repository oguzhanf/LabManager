using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LabManager.Automation.Protocol;

namespace LabManager.Automation;

/// <summary>
/// Runs long commands, each in its own detached powershell.exe.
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
    };

    public const string UpdateCommand = "UpdateAutomatedLab";

    private readonly WorkerHost _host;
    private readonly Func<int, DateTimeOffset?, bool> _isAlive;

    // Finished jobs never change, so their snapshots are cached by path and size.
    private readonly Dictionary<string, (long Length, JobSnapshot Snapshot)> _finished = [];

    public JobHost(WorkerHost host, Func<int, DateTimeOffset?, bool>? isProcessAlive = null)
    {
        _host = host;
        _isAlive = isProcessAlive ?? ((pid, start) => ProcessIdentity.IsSame(pid, start, "powershell"));
    }

    /// <summary>
    /// Holds the request files, which carry secrets. Administrators and SYSTEM only,
    /// and re-applied on every start: %ProgramData% lets ordinary users create
    /// folders, so a directory that already exists proves nothing about who owns it.
    /// </summary>
    public string RequestDirectory => Path.Combine(_host.StateDirectory, "Requests");

    public static bool IsValidJobId(string? jobId) => jobId is { Length: > 0 } && Guid.TryParse(jobId, out _);

    // ---- start ----

    public async Task<string> StartJobAsync(
        string command,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken = default,
        TimeSpan? startTimeout = null)
    {
        if (!LongCommands.Contains(command))
            throw new ArgumentException($"'{command}' is not a job command.", nameof(command));

        SecureStateRoot.RequireVetted(_host.StateDirectory);

        if (command == UpdateCommand && ListSnapshots().Any(s => s.IsRunning))
            throw new InvalidOperationException(
                "AutomatedLab cannot be updated while a job is running. Wait for it to finish or cancel it.");

        if (ListSnapshots().Any(s => s.IsRunning && s.Command == UpdateCommand))
            throw new InvalidOperationException(
                "AutomatedLab is being updated. Try again when the update has finished.");

        var jobId = Guid.NewGuid().ToString("D");
        var requestPath = WriteRequestFile(jobId, command, parameters);

        Process? process = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = WorkerHost.WindowsPowerShellPath,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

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

            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start the job process.");

            // The job writes jobStarted before importing AutomatedLab, so this is quick.
            var deadline = DateTime.UtcNow + (startTimeout ?? TimeSpan.FromSeconds(60));
            var logPath = _host.GetJobLogPath(jobId);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (new JobLogReader(logPath).ReadAll().Any(r => r.Type == WorkerRecordType.JobStarted))
                    return jobId;

                if (process.HasExited)
                {
                    // It may have written the record just before exiting.
                    if (new JobLogReader(logPath).ReadAll().Any(r => r.Type == WorkerRecordType.JobStarted))
                        return jobId;

                    throw new InvalidOperationException(
                        $"The job process for '{command}' exited during start-up with code {process.ExitCode}.");
                }

                if (DateTime.UtcNow > deadline)
                {
                    TryKill(process);
                    throw new TimeoutException($"The job process for '{command}' did not start in time.");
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

    private string WriteRequestFile(string jobId, string command, IReadOnlyDictionary<string, object?> parameters)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Lab Manager jobs need Windows.");
        EnsureSecureRequestDirectory();

        var path = Path.Combine(RequestDirectory, $"{jobId}.json");
        var json = JsonSerializer.Serialize(new { command, parameters });

        // CreateNew: never follow or overwrite something already there.
        using (var stream = SecureStateRoot.CreateNewFile(path))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            writer.Write(json);

        return path;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void EnsureSecureRequestDirectory()
    {
        // The whole state root first: every folder below inherits from it.
        SecureStateRoot.Ensure(_host.StateDirectory, vetChildren: false); // the full walk ran at start-up (RequireVetted)

        var info = SecureStateRoot.CreateDirectory(RequestDirectory);

        // Before SetAccessControl: never adopt a link or a folder someone else owns.
        SecureStateRoot.AssertTrusted(RequestDirectory);

        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        var security = new DirectorySecurity();
        security.SetOwner(administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        foreach (var sid in new[] { administrators, system })
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));

        info.SetAccessControl(security);
    }

    // ---- state ----

    public JobSnapshot GetSnapshot(string jobId)
    {
        var path = _host.GetJobLogPath(jobId);

        try
        {
            var length = new FileInfo(path).Length;
            if (_finished.TryGetValue(path, out var cached) && cached.Length == length) return cached.Snapshot;

            var snapshot = JobStateEvaluator.Evaluate(jobId, new JobLogReader(path).ReadAll(), _isAlive);
            if (snapshot.IsFinished && snapshot.Status != JobStatus.Interrupted)
                _finished[path] = (length, snapshot);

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
    /// Stops a running job's process tree and records the job as cancelled. Does
    /// nothing if the job already reached a terminal record.
    /// </summary>
    public async Task CancelAsync(string jobId)
    {
        if (!IsValidJobId(jobId)) throw new ArgumentException("Not a job id.", nameof(jobId));

        var snapshot = GetSnapshot(jobId);
        if (!snapshot.IsRunning) return;

        // Re-checked by identity so a recycled pid can never get another process killed.
        if (ProcessIdentity.IsSame(snapshot.Pid, snapshot.ProcessStart, "powershell"))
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

        // The job may have finished just before it was killed: its own record wins.
        var path = _host.GetJobLogPath(jobId);
        if (new JobLogReader(path).ReadAll().Any(r => r.IsTerminal)) return;

        AppendCancelled(path, jobId);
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
