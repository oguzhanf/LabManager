using LabManager.Automation;
using LabManager.Azure.Labs;
using LabManager.Core.Inventory;
using Microsoft.UI.Dispatching;

namespace LabManager.App.Services;

/// <summary>
/// Reads the state of every job in the background, so a job shows wherever it matters (the title bar, its lab,
/// the Jobs page) no matter which page started it, and also when it was started before the app was.
///
/// Everything here is used on the UI thread. Only the reading happens elsewhere.
/// </summary>
public sealed class JobMonitor
{
    private static readonly TimeSpan WhileAJobRuns = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WhileIdle = TimeSpan.FromSeconds(4);

    private readonly AutomationService _automation;
    private DispatcherQueue? _queue;
    private DispatcherQueueTimer? _timer;
    private bool _reading;
    private bool _readAgain;

    public JobMonitor(AutomationService automation)
    {
        _automation = automation;
        _automation.JobsChanged += () => _queue?.TryEnqueue(() => _ = RefreshAsync());
    }

    /// <summary>Every job that has a log, newest first. Empty until the first read.</summary>
    public IReadOnlyList<JobSnapshot> Jobs { get; private set; } = [];

    public IEnumerable<JobSnapshot> Running => Jobs.Where(j => j.IsRunning);

    /// <summary>Why the logs could not be read, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Raised after each read: every second while a job runs, every few seconds otherwise.</summary>
    public event Action? Updated;

    /// <summary>Raised once for each job that was seen running and no longer is.</summary>
    public event Action<JobSnapshot>? Finished;

    public JobSnapshot? Find(string? jobId) => Jobs.FirstOrDefault(j => j.JobId == jobId);

    /// <summary>The job that is working on a lab right now, or null.</summary>
    public JobSnapshot? RunningOnLab(LabOverview lab)
    {
        var scope = AzureLabPlans.ScopeOf(lab.Definition);
        return Running.FirstOrDefault(j => string.Equals(j.LabName, lab.Name, StringComparison.OrdinalIgnoreCase)
            || (scope is not null && string.Equals(j.Scope, scope, StringComparison.OrdinalIgnoreCase)));
    }

    public void Start(DispatcherQueue queue)
    {
        _queue = queue;
        _timer = queue.CreateTimer();
        _timer.Tick += (_, _) => _ = RefreshAsync();
        _timer.Interval = WhileIdle;
        _timer.Start();
        _ = RefreshAsync();
    }

    /// <summary>Reads now. Call it on the UI thread.</summary>
    public async Task RefreshAsync()
    {
        if (_reading)
        {
            // The read that is under way may have missed the change this call is about.
            _readAgain = true;
            return;
        }

        _reading = true;
        var wereRunning = Running.Select(j => j.JobId).ToHashSet();
        try
        {
            do
            {
                _readAgain = false;
                Jobs = await Task.Run(_automation.GetJobSnapshots);
                Error = null;
            }
            while (_readAgain);
        }
        catch (Exception ex)
        {
            if (Error != ex.Message) App.Log($"Could not read the job logs: {ex}");
            Error = ex.Message;
        }
        finally
        {
            _reading = false;
        }

        if (_timer is not null) _timer.Interval = Running.Any() ? WhileAJobRuns : WhileIdle;
        Updated?.Invoke();

        foreach (var job in Jobs.Where(j => j.IsFinished && wereRunning.Contains(j.JobId)).ToList())
        {
            // It probably changed a lab or a machine.
            _ = App.Host.RefreshAsync();
            Finished?.Invoke(job);
        }
    }
}
