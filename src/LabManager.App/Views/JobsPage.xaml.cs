using System.Collections.ObjectModel;
using System.Text;
using LabManager.App.ViewModels;
using LabManager.Automation;
using LabManager.Automation.Protocol;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Every job, read from its durable log, with the selected one followed live.
///
/// Because the log is written before anything else happens, a deployment that ran
/// while the app was closed is fully readable here afterwards, and one still running
/// is picked up again by following its file.
/// </summary>
public sealed partial class JobsPage : Page
{
    private readonly ObservableCollection<JobListItem> _jobs = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly StringBuilder _log = new();

    private CancellationTokenSource? _follow;
    private bool _logDirty;
    private DateTime _lastRender = DateTime.MinValue;
    private bool _refreshing;

    public JobsPage()
    {
        InitializeComponent();
        JobList.ItemsSource = _jobs;
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        await RefreshAsync();
        if (_jobs.Count > 0 && JobList.SelectedItem is null) JobList.SelectedIndex = 0;
        _timer.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        _timer.Stop();
        _follow?.Cancel();
    }

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;

        try
        {
            var snapshots = await Task.Run(() => App.Automation.GetJobSnapshots());

            // Update in place so selection and scroll position survive the refresh.
            var known = _jobs.ToDictionary(j => j.JobId);
            var position = 0;

            foreach (var snapshot in snapshots)
            {
                if (known.TryGetValue(snapshot.JobId, out var item))
                {
                    item.Update(snapshot);
                }
                else
                {
                    _jobs.Insert(position, new JobListItem(snapshot));
                }
                position++;
            }

            var running = _jobs.Count(j => j.IsRunning);
            SummaryText.Text = _jobs.Count == 0
                ? $"No jobs have run yet. Logs are kept in {App.Automation.Host.JobDirectory}."
                : $"{_jobs.Count} jobs, {running} running. Logs in {App.Automation.Host.JobDirectory}.";

            if (JobList.SelectedItem is JobListItem selected)
            {
                CancelButton.Visibility = selected.IsRunning ? Visibility.Visible : Visibility.Collapsed;
                DetailHeader.Text = $"{selected.Command} — {selected.Status}";
            }

            FlushLog(force: false);
        }
        catch (Exception ex)
        {
            App.Log($"Jobs page failed: {ex}");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Could not read job logs";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
        }
        finally
        {
            _refreshing = false;
        }
    }

    private async void OnJobSelected(object sender, SelectionChangedEventArgs e)
    {
        _follow?.Cancel();

        if (JobList.SelectedItem is not JobListItem job)
        {
            DetailHeader.Text = "Select a job";
            DetailProgress.Text = "";
            DetailLog.Text = "";
            CancelButton.Visibility = Visibility.Collapsed;
            return;
        }

        DetailHeader.Text = $"{job.Command} — {job.Status}";
        DetailProgress.Text = "";
        CancelButton.Visibility = job.IsRunning ? Visibility.Visible : Visibility.Collapsed;

        _log.Clear();
        DetailLog.Text = "";

        var cts = _follow = new CancellationTokenSource();

        try
        {
            // Replays the log from the start and keeps following until the job ends.
            await foreach (var record in App.Automation.FollowJobAsync(job.JobId, cts.Token))
            {
                Append(record);
                FlushLog(force: false);
            }
        }
        catch (OperationCanceledException)
        {
            // Another job was selected, or the page closed.
            return;
        }
        catch (Exception ex)
        {
            _log.AppendLine($"[could not follow this job: {ex.Message}]");
        }

        if (cts.IsCancellationRequested) return;

        FlushLog(force: true);
        await RefreshAsync();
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
                DetailProgress.Text = record.StageCount > 0
                    ? $"Stage {record.StageIndex} of {record.StageCount}: {record.Message}"
                    : record.Message;
                _log.AppendLine($"{time}  == {record.Message}");
                break;

            case WorkerRecordType.Log:
                var level = record.Level is "Warning" or "Error" or "Verbose" ? $"[{record.Level}] " : "";
                _log.AppendLine($"{time}  {level}{record.Message}");
                break;

            case WorkerRecordType.Error:
                _log.AppendLine($"{time}  FAILED: {record.Message}");
                if (record.Details.Length > 0) _log.AppendLine(record.Details);
                DetailProgress.Text = $"Failed: {record.Message}";
                break;

            case WorkerRecordType.Cancelled:
                _log.AppendLine($"{time}  Cancelled.");
                DetailProgress.Text = "Cancelled.";
                break;

            case WorkerRecordType.Result:
                _log.AppendLine($"{time}  Finished.");
                break;
        }

        _logDirty = true;
    }

    /// <summary>Redraws the log text, at most a few times a second.</summary>
    private void FlushLog(bool force)
    {
        if (!_logDirty) return;
        if (!force && DateTime.UtcNow - _lastRender < TimeSpan.FromMilliseconds(250)) return;

        var follow = LogScroll.VerticalOffset >= LogScroll.ScrollableHeight - 40;

        DetailLog.Text = _log.ToString();
        _logDirty = false;
        _lastRender = DateTime.UtcNow;

        if (follow) LogScroll.ChangeView(null, LogScroll.ScrollableHeight + 10_000, null, disableAnimation: true);
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (JobList.SelectedItem is not JobListItem job || !job.IsRunning) return;

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Cancel '{job.Command}'?",
            Content = "The job's process is stopped immediately. Stopping a deployment partway can leave " +
                      "the lab half built; stopping an update partway can leave AutomatedLab damaged.",
            PrimaryButtonText = "Cancel job",
            CloseButtonText = "Keep running",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            CancelButton.IsEnabled = false;
            await App.Automation.CancelJobAsync(job.JobId);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            App.Log($"Cancel failed for {job.JobId}: {ex}");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Could not cancel the job";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
        }
        finally
        {
            CancelButton.IsEnabled = true;
        }
    }
}
