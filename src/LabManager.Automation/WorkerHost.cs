using System.Diagnostics;
using System.Text.Json;

namespace LabManager.Automation;

/// <summary>Details of a worker recorded in the lock file.</summary>
public sealed record WorkerLock
{
    public required int Pid { get; init; }
    public required string PipeName { get; init; }
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>
    /// When the worker process itself started. Distinct from <see cref="StartedAt"/>,
    /// which is written only after AutomatedLab finished importing. Null in lock
    /// files written by older workers.
    /// </summary>
    public DateTimeOffset? ProcessStart { get; init; }
}

/// <summary>
/// Starts the AutomatedLab worker, or reattaches to one that is already running.
///
/// The worker deliberately outlives the UI: Install-Lab runs for tens of minutes
/// and losing a deployment because the app closed would be unacceptable. On
/// Windows a process started this way keeps running after its parent exits, so no
/// special detachment is needed — the app must simply never place the worker in a
/// Job Object that kills descendants.
/// </summary>
public sealed class WorkerHost
{
    /// <summary>Where the lock file and job logs live.</summary>
    public static string DefaultStateDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "LabManager");

    private readonly string _stateDirectory;
    private readonly string _workerScriptPath;

    public WorkerHost(string? stateDirectory = null, string? workerScriptPath = null)
    {
        _stateDirectory = stateDirectory ?? DefaultStateDirectory;
        _workerScriptPath = workerScriptPath ?? Path.Combine(
            AppContext.BaseDirectory, "Worker", "worker.ps1");
    }

    public string StateDirectory => _stateDirectory;
    public string WorkerScriptPath => _workerScriptPath;
    public string JobDirectory => Path.Combine(_stateDirectory, "Jobs");
    public string LockFilePath => Path.Combine(_stateDirectory, "worker.lock");

    /// <summary>
    /// Windows PowerShell 5.1. AutomatedLab is a .NET Framework module and will
    /// not load in PowerShell 7, so this path is deliberately not configurable.
    /// </summary>
    public static string WindowsPowerShellPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>Reads the lock file, returning null when absent or unreadable.</summary>
    public WorkerLock? ReadLock()
    {
        if (!File.Exists(LockFilePath)) return null;

        try
        {
            using var stream = File.Open(LockFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;

            if (!root.TryGetProperty("pid", out var pid)) return null;
            if (!root.TryGetProperty("pipeName", out var pipeName)) return null;

            return new WorkerLock
            {
                Pid = pid.GetInt32(),
                PipeName = pipeName.GetString() ?? "",
                StartedAt = root.TryGetProperty("startedAt", out var started)
                            && DateTimeOffset.TryParse(started.GetString(), out var parsed)
                    ? parsed
                    : default,
                ProcessStart = root.TryGetProperty("processStart", out var ps)
                               && DateTimeOffset.TryParse(ps.GetString(), out var psv)
                    ? psv
                    : null,
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the lock file names a worker that is still running. A stale lock can
    /// carry a pid Windows has since handed to an unrelated process, so the process
    /// must also be a powershell.exe that started when the worker did.
    /// </summary>
    public bool IsWorkerAlive(WorkerLock? workerLock)
    {
        if (workerLock is null) return false;

        if (workerLock.ProcessStart is not null)
            return ProcessIdentity.IsSame(workerLock.Pid, workerLock.ProcessStart, "powershell");

        // Lock written by an older worker: no process start recorded. The process
        // cannot have started after it wrote the lock.
        try
        {
            using var process = Process.GetProcessById(workerLock.Pid);
            return !process.HasExited
                && process.ProcessName.Equals("powershell", StringComparison.OrdinalIgnoreCase)
                && process.StartTime.ToUniversalTime() <= workerLock.StartedAt + ProcessIdentity.StartTolerance;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the running worker's details, starting one if necessary.
    /// Importing AutomatedLab costs 7-8 seconds, so a warm worker is always
    /// preferred over starting a fresh one.
    /// </summary>
    public WorkerLock EnsureWorker()
    {
        var existing = ReadLock();
        if (IsWorkerAlive(existing)) return existing!;

        return StartWorker();
    }

    /// <summary>Starts a new detached worker and waits for it to publish its lock file.</summary>
    public WorkerLock StartWorker(TimeSpan? timeout = null)
    {
        SecureStateRoot.RequireVetted(_stateDirectory);

        if (!File.Exists(_workerScriptPath))
            throw new FileNotFoundException($"Worker script not found at '{_workerScriptPath}'.", _workerScriptPath);

        // Secure the whole state root (owner, DACL) before anything is put in it.
        SecureStateRoot.Ensure(_stateDirectory, vetChildren: false);

        // A stale lock file would otherwise be mistaken for the new worker.
        DeleteLockFile();

        var pipeName = $"LabManager.Worker.{Guid.NewGuid():N}";

        var startInfo = new ProcessStartInfo
        {
            FileName = WindowsPowerShellPath,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // See JobHost: an inherited PowerShell 7 module path breaks AutomatedLab's import.
        startInfo.Environment.Remove("PSModulePath");

        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(_workerScriptPath);
        startInfo.ArgumentList.Add("-PipeName");
        startInfo.ArgumentList.Add(pipeName);
        startInfo.ArgumentList.Add("-StateDirectory");
        startInfo.ArgumentList.Add(_stateDirectory);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the AutomatedLab worker process.");

        // The worker writes its lock file only after Import-Module AutomatedLab
        // completes, which is the slow part.
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(90));

        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
                throw new InvalidOperationException(
                    $"The AutomatedLab worker exited during start-up with code {process.ExitCode}.");

            var workerLock = ReadLock();
            if (workerLock is not null && workerLock.PipeName == pipeName)
                return workerLock;

            Thread.Sleep(200);
        }

        throw new TimeoutException(
            "The AutomatedLab worker did not report ready in time. Importing AutomatedLab normally takes 7-8 seconds.");
    }

    /// <summary>Stops the running worker, if any.</summary>
    public void StopWorker()
    {
        var workerLock = ReadLock();
        if (!IsWorkerAlive(workerLock)) { DeleteLockFile(); return; }

        try
        {
            using var process = Process.GetProcessById(workerLock!.Pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(10_000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }

        DeleteLockFile();
    }

    private void DeleteLockFile()
    {
        try { File.Delete(LockFilePath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Path to a job's durable log.</summary>
    public string GetJobLogPath(string jobId) =>
        Path.Combine(JobDirectory, $"{jobId}.ndjson");

    /// <summary>Job ids that have a log on disk, newest first.</summary>
    public IReadOnlyList<string> GetKnownJobIds()
    {
        if (!Directory.Exists(JobDirectory)) return [];

        return new DirectoryInfo(JobDirectory)
            .GetFiles("*.ndjson")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => Path.GetFileNameWithoutExtension(f.Name))
            .ToList();
    }
}
