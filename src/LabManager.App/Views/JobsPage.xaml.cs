using System.Collections.ObjectModel;
using System.Text;
using LabManager.App.Design;
using LabManager.App.ViewModels;
using LabManager.Automation;
using LabManager.Automation.Protocol;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace LabManager.App.Views;

/// <summary>
/// Every job, read from its durable log, with the selected one followed live. A job that ran while the app was
/// closed can be read here afterwards, and one that is still running is picked up again. The parameter is the id
/// of the job to select.
/// </summary>
public sealed partial class JobsPage : Page
{
    private static readonly TimeSpan LogRedraw = TimeSpan.FromMilliseconds(250);

    private readonly ObservableCollection<JobItem> _jobs = [];
    private readonly StringBuilder _log = new();

    private string? _selectedId;
    private bool _isSyncing;

    /// <summary>The user went back to the list, so nothing is selected for them again.</summary>
    private bool _isClosed;

    private CancellationTokenSource? _follow;
    private string? _followedId;
    private DateTime _drawnAt;
    private bool _isStale;

    public JobsPage()
    {
        InitializeComponent();
        JobList.ItemsSource = _jobs;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _selectedId = e.Parameter as string;
        App.Jobs.Updated += Render;
        Render();
        _ = App.Jobs.RefreshAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        App.Jobs.Updated -= Render;
        _follow?.Cancel();
    }

    // ---- The list ----

    private static bool HasFailed(JobSnapshot job) => job.Status is JobStatus.Failed or JobStatus.Interrupted;

    private void Render()
    {
        var all = App.Jobs.Jobs;
        var (running, failed) = (all.Count(j => j.IsRunning), all.Count(HasFailed));

        Header.Summary = all.Count == 0 ? "" :
            $"{Format.Count(all.Count, "job")}, {running} running. The logs are in {App.Automation.Host.JobDirectory}.";
        AllItem.Text = $"All ({all.Count})";
        RunningItem.Text = $"Running ({running})";
        FailedItem.Text = $"Failed ({failed})";
        ErrorBar.Message = App.Jobs.Error ?? "";
        ErrorBar.IsOpen = App.Jobs.Error is not null;

        var filter = FilterBar.SelectedItem;
        var shown = all.Where(j => filter == RunningItem ? j.IsRunning : filter != FailedItem || HasFailed(j)).ToList();

        // The newest one, unless there is a list to come from first.
        if (_selectedId is null && !_isClosed && Side.HasRoomForBoth) _selectedId = shown.FirstOrDefault()?.JobId;

        // Filling the list must not look like the user selecting another job.
        _isSyncing = true;
        _jobs.Sync(shown, (item, job) => item.JobId == job.JobId, job => new JobItem(job), (item, job) => item.Update(job));
        JobList.SelectedItem = _jobs.FirstOrDefault(j => j.JobId == _selectedId);
        _isSyncing = false;

        Nothing.Visibility = Show.If(shown.Count == 0);
        Nothing.Title = all.Count == 0 ? "Nothing has run yet" : filter == RunningItem ? "Nothing is running" : "Nothing failed";
        Nothing.Message = all.Count == 0 ? "Building a lab, updating AutomatedLab and other long work shows here, with its log." : "";

        ShowSelected();
        DrawLog(force: false);
    }

    private void OnFilterChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => Render();

    private void OnJobSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing) return;

        _selectedId = (JobList.SelectedItem as JobItem)?.JobId;
        _isClosed = false;
        ShowSelected();
    }

    private void OnSideSizeChanged(object sender, SizeChangedEventArgs e) => ShowSelected();

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        _selectedId = null;
        _isClosed = true;
        Render();
    }

    // ---- The selected job ----

    private void ShowSelected()
    {
        var job = App.Jobs.Find(_selectedId);
        Side.IsOpen = job is not null;
        CloseButton.Visibility = Show.IfNot(Side.HasRoomForBoth);

        if (job?.JobId == _followedId) return;
        _follow?.Cancel();
        _followedId = job?.JobId;
        if (job is null) return;

        Progress.JobId = job.JobId;
        _follow = new CancellationTokenSource();
        _ = FollowAsync(job.JobId, _follow.Token);
    }

    /// <summary>Reads the log from the start, and goes on reading until the job ends or another one is selected.</summary>
    private async Task FollowAsync(string jobId, CancellationToken cancellationToken)
    {
        _log.Clear();
        LogText.Text = "";

        try
        {
            await foreach (var record in App.Automation.FollowJobAsync(jobId, cancellationToken))
            {
                Append(record);
                DrawLog(force: false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            App.Log($"Following job {jobId} failed: {ex}");
            if (cancellationToken.IsCancellationRequested) return;
            _log.AppendLine($"[This job cannot be followed any further: {ex.Message}]");
            _isStale = true;
        }

        if (cancellationToken.IsCancellationRequested) return;
        DrawLog(force: true);
        await App.Jobs.RefreshAsync();
    }

    private void Append(WorkerRecord record)
    {
        var time = record.Timestamp == default ? "        " : record.Timestamp.LocalDateTime.ToString("HH:mm:ss");

        switch (record.Type)
        {
            case WorkerRecordType.JobStarted:
                _log.AppendLine($"{time}  Started {record.Command} (process {record.Pid}).");
                break;

            case WorkerRecordType.Progress:
                _log.AppendLine($"{time}  == {record.Message}");
                break;

            case WorkerRecordType.Log:
                var level = record.Level is "Warning" or "Error" or "Verbose" ? $"[{record.Level}] " : "";
                _log.AppendLine($"{time}  {level}{record.Message}");
                break;

            case WorkerRecordType.Error:
                _log.AppendLine($"{time}  FAILED: {record.Message}");
                if (record.Details.Length > 0) _log.AppendLine(record.Details);
                break;

            case WorkerRecordType.Cancelled:
                _log.AppendLine($"{time}  Cancelled.");
                break;

            case WorkerRecordType.Result:
                _log.AppendLine($"{time}  Finished.");
                break;
        }

        _isStale = true;
    }

    /// <summary>Draws the log, at most a few times a second, and stays at its end while the user is there.</summary>
    private void DrawLog(bool force)
    {
        if (!_isStale || (!force && DateTime.UtcNow - _drawnAt < LogRedraw)) return;

        var isAtEnd = LogScroll.VerticalOffset >= LogScroll.ScrollableHeight - 40;
        LogText.Text = _log.ToString();
        _isStale = false;
        _drawnAt = DateTime.UtcNow;

        if (!isAtEnd) return;
        LogScroll.UpdateLayout();
        LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, disableAnimation: true);
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var data = new DataPackage();
        data.SetText(_log.ToString());
        Clipboard.SetContent(data);
        App.Notify(InfoBarSeverity.Success, "The log was copied", "");
    }
}
