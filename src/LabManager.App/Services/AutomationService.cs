using System.Text.Json;
using LabManager.Automation;
using LabManager.Automation.Protocol;
using LabManager.Core.Plans;

namespace LabManager.App.Services;

/// <summary>
/// The app's door to AutomatedLab.
///
/// Two kinds of command, two paths:
/// <list type="bullet">
/// <item>Quick commands (<see cref="SendAsync{T}"/>) go to the warm worker, which
/// imports AutomatedLab once because the import costs 7-8 seconds.</item>
/// <item>Long commands (<see cref="StartJobAsync"/>) each run in their own detached
/// powershell.exe and are followed through their durable log, so they never block
/// the worker and survive both an app restart and a worker restart.</item>
/// </list>
/// Change plans (<see cref="StartPlanJobAsync"/>) run the same way, in a second process of
/// this executable without a window.
/// The warm worker is started eagerly at launch (<see cref="StartWarmWorkerInBackground"/>)
/// without blocking the window.
/// </summary>
public sealed class AutomationService : IAsyncDisposable
{
    private readonly WorkerHost _host = new(Backend.StateDirectory);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly JobHost _jobs;
    private readonly WorkerConnection _connection;

    public AutomationService()
    {
        _jobs = new JobHost(_host, Backend.LabStore, planRunner: Environment.ProcessPath is { } self ? new PlanRunnerProcess(self) : null);
        _connection = new WorkerConnection(async cancellationToken =>
        {
            var workerLock = await Task.Run(() => _host.EnsureWorker(), cancellationToken);
            return await WorkerClient.ConnectAsync(workerLock.PipeName, cancellationToken: cancellationToken);
        });
    }

    public WorkerHost Host => _host;

    /// <summary>A job was started or cancelled from this app. Raised on any thread.</summary>
    public event Action? JobsChanged;

    /// <summary>True when a worker process is running, whether or not we are attached.</summary>
    public bool IsWorkerRunning => _host.IsWorkerAlive(_host.ReadLock());

    /// <summary>Records streamed from the worker. Null until connected.</summary>
    public IAsyncEnumerable<WorkerRecord>? Records => _connection.Records;

    /// <summary>
    /// Returns a connected client, starting or reattaching to the worker if needed.
    /// A client whose pipe has broken is dropped and replaced.
    /// </summary>
    public Task<WorkerClient> ConnectAsync(CancellationToken cancellationToken = default)
    {
        GuardStateRoot();
        return _connection.GetClientAsync(cancellationToken);
    }

    /// <summary>Refuses all worker and job work while the state folder is not verified secure.</summary>
    private void GuardStateRoot()
    {
        if (App.StateRootError is not null) throw new InvalidOperationException(App.StateRootError);
        Backend.RequireReady();
    }

    /// <summary>
    /// Starts (or reattaches to) the warm worker on a background thread so the first
    /// quick command does not pay for the AutomatedLab import. Never throws: a worker
    /// that cannot start is reported when something actually needs it.
    /// </summary>
    public void StartWarmWorkerInBackground() =>
        _ = Task.Run(async () =>
        {
            try { await ConnectAsync(); }
            catch (Exception ex) { App.Log($"Warm worker did not start at launch: {ex.Message}"); }
        });

    /// <summary>
    /// Sends a QUICK command to the warm worker. Long commands are refused by the
    /// worker: use <see cref="StartJobAsync"/>.
    /// </summary>
    public async Task<T?> SendAsync<T>(
        string command,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (Backend.WorkerAnswers is { } answer)
            return JsonSerializer.SerializeToElement(answer(command), WebJson).Deserialize<T>(WebJson);

        GuardStateRoot();
        return await _connection.SendAsync<T>(command, await WithFoldersAsync(parameters), cancellationToken);
    }

    /// <summary>
    /// Tells AutomatedLab which folders to use. It gets them with every command, so a choice in Settings counts at once,
    /// and it never looks for others by itself. A drive that sleeps takes seconds to answer, so not on the UI thread.
    /// </summary>
    private static Task<Dictionary<string, object?>> WithFoldersAsync(IReadOnlyDictionary<string, object?>? parameters) => Task.Run(() =>
    {
        var folders = FolderBackend.Folders.Current;
        return new Dictionary<string, object?>(parameters ?? new Dictionary<string, object?>())
        {
            ["folders"] = new { labSources = folders.Sources, machines = folders.Machines },
        };
    });

    /// <summary>
    /// Stops the warm worker and starts a new one, which loads whatever AutomatedLab
    /// version is installed now. Running jobs are separate processes and are not touched.
    /// </summary>
    public async Task RestartWorkerAsync(CancellationToken cancellationToken = default)
    {
        GuardStateRoot();
        await StopWorkerAsync();
        await ConnectAsync(cancellationToken);
    }

    /// <summary>Stops the warm worker. Running jobs keep running.</summary>
    public async Task StopWorkerAsync()
    {
        await _connection.ResetAsync();
        await Task.Run(() => _host.StopWorker());
    }

    // ---- Jobs (docs/superpowers/plans/2026-12-02-review-fixes.md, Contracts) ----

    /// <summary>
    /// Starts a long-running command in its own detached job process and returns
    /// its job id once the process has registered itself. The job outlives the app;
    /// its log is the source of truth. Refused unless the area it changes is at Manage, and
    /// for a lab whose definition others can change.
    /// </summary>
    public async Task<string> StartJobAsync(
        string command,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken = default)
    {
        GuardStateRoot();
        var jobId = await _jobs.StartJobAsync(command, await WithFoldersAsync(parameters), AppServices.Access, cancellationToken);
        JobsChanged?.Invoke();
        return jobId;
    }

    /// <summary>
    /// The same for a command whose effects the user has reviewed as a plan, although AutomatedLab makes them. Lab
    /// jobs in Azure only start this way. Refused unless the approval fits the plan.
    /// </summary>
    public async Task<string> StartReviewedJobAsync(
        string command,
        IReadOnlyDictionary<string, object?> parameters,
        ChangePlan review,
        PlanApproval approval,
        CancellationToken cancellationToken = default)
    {
        GuardStateRoot();
        var jobId = await _jobs.StartReviewedJobAsync(command, await WithFoldersAsync(parameters), review, approval, AppServices.Access, cancellationToken);
        JobsChanged?.Invoke();
        return jobId;
    }

    /// <summary>
    /// Applies a plan the user has reviewed, as a job that outlives the app, and returns the job id. Refused
    /// unless every area the plan changes is at Manage and the approval fits the plan.
    /// </summary>
    /// <param name="secrets">Values for the plan's secrets. They go only into the protected request file.</param>
    public async Task<string> StartPlanJobAsync(
        ChangePlan plan,
        PlanApproval approval,
        IReadOnlyDictionary<string, string>? secrets = null,
        CancellationToken cancellationToken = default)
    {
        GuardStateRoot();
        var jobId = await _jobs.StartPlanJobAsync(plan, approval, AppServices.Access, secrets, cancellationToken);
        JobsChanged?.Invoke();
        return jobId;
    }

    /// <summary>
    /// The plan and the state of each step of a plan job, read from its log. Null for any other job.
    /// </summary>
    public PlanJobView? GetPlanJob(string jobId) =>
        PlanJobView.FromRecords(GetJobLog(jobId).ReadAll(), GetJobSnapshot(jobId).IsRunning);

    /// <summary>
    /// Replays a job's log from the start, then follows it live until a terminal
    /// record (result, error or cancelled) arrives or the job process is gone.
    /// </summary>
    public IAsyncEnumerable<WorkerRecord> FollowJobAsync(
        string jobId,
        CancellationToken cancellationToken = default) =>
        _jobs.FollowAsync(jobId, cancellationToken);

    /// <summary>Stops a running job process and records it as cancelled.</summary>
    public async Task CancelJobAsync(string jobId)
    {
        GuardStateRoot();
        await _jobs.CancelAsync(jobId);
        JobsChanged?.Invoke();
    }

    /// <summary>Job ids with a durable log, newest first.</summary>
    public IReadOnlyList<string> GetKnownJobIds() => _host.GetKnownJobIds();

    public JobLogReader GetJobLog(string jobId) => new(_host.GetJobLogPath(jobId));

    public JobSnapshot GetJobSnapshot(string jobId) => _jobs.GetSnapshot(jobId);

    public IReadOnlyList<JobSnapshot> GetJobSnapshots() => _jobs.ListSnapshots();

    /// <summary>Jobs whose process is alive. Interrupted jobs do not count.</summary>
    public int CountRunningJobs() => _jobs.CountRunningJobs();

    /// <summary>
    /// Disconnects but deliberately leaves the worker (and any job) running, so
    /// closing the app does not abort a deployment in progress.
    /// </summary>
    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}
