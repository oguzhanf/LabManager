using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Automation;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace LabManager.App;

/// <summary>What the window tells the user on any page: running jobs, how they ended, updates and security.</summary>
public sealed partial class MainWindow
{
    private static readonly TimeSpan GoodNewsStays = TimeSpan.FromSeconds(8);

    private bool _toastsRegistered;
    private bool _isActive = true;
    private DispatcherQueueTimer? _noticeTimer;

    private void StartNotices()
    {
        if (App.StateRootError is not null)
            SecurityBar.Message(InfoBarSeverity.Error, "State folder not secure", App.StateRootError);
        else if (App.StateRootNotice is not null)
            SecurityBar.Message(InfoBarSeverity.Warning, "An untrusted state folder was set aside", App.StateRootNotice);

        ShowQuarantine();
        SecureStateRoot.MovedWhileRunning += OnStateMoved;

        _noticeTimer = DispatcherQueue.CreateTimer();
        _noticeTimer.Interval = GoodNewsStays;
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick += (_, _) => NoticeCard.Visibility = Visibility.Collapsed;

        RegisterToasts();
        Activated += (_, e) => _isActive = e.WindowActivationState != WindowActivationState.Deactivated;
        App.Jobs.Updated += ShowRunningJobs;
        App.Jobs.Finished += OnJobFinished;
        App.AutoUpdate.Updated += OnAutomatedLabUpdated;
        App.AppUpdate.UpdateAvailable += OnAppUpdateAvailable;
    }

    private void StopNotices()
    {
        SecureStateRoot.MovedWhileRunning -= OnStateMoved;
        App.Jobs.Updated -= ShowRunningJobs;
        App.Jobs.Finished -= OnJobFinished;
        App.AutoUpdate.Updated -= OnAutomatedLabUpdated;
        App.AppUpdate.UpdateAvailable -= OnAppUpdateAvailable;
        App.AutoUpdate.Stop();
        App.AppUpdate.Stop();

        if (!_toastsRegistered) return;
        try { AppNotificationManager.Default.Unregister(); } catch (Exception) { /* the app is closing */ }
    }

    // ---- Notices ----

    /// <summary>Shows a message on top of whatever page is open. Good news goes away by itself, bad news stays.</summary>
    public void Notify(InfoBarSeverity severity, string title, string message, string actionText = "", Action? action = null)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => Notify(severity, title, message, actionText, action));
            return;
        }

        Button? button = null;
        if (action is not null)
        {
            button = new Button { Content = actionText };
            button.Click += (_, _) =>
            {
                NoticeCard.Visibility = Visibility.Collapsed;
                action();
            };
        }

        NoticeBar.ActionButton = button;
        NoticeBar.Message(severity, title, message);
        NoticeCard.Visibility = Visibility.Visible;

        _noticeTimer?.Stop();
        if (severity is InfoBarSeverity.Success or InfoBarSeverity.Informational) _noticeTimer?.Start();
    }

    private void OnNoticeClosed(InfoBar sender, InfoBarClosedEventArgs args) => NoticeCard.Visibility = Visibility.Collapsed;

    // ---- Jobs ----

    private void ShowRunningJobs()
    {
        var running = App.Jobs.Running.ToList();

        JobsButton.Visibility = Show.If(running.Count > 0);
        JobsText.Text = running.Count == 1 ? running[0].Title : $"{running.Count} jobs running";
        AutomationProperties.SetName(JobsButton, running.Count == 1 ? $"Running: {running[0].Title}" : JobsText.Text);
    }

    private void OnRunningJobsClick(object sender, RoutedEventArgs e) =>
        NavigateTo("Jobs", App.Jobs.Running.FirstOrDefault()?.JobId);

    /// <summary>
    /// The one place that says how a job ended, whichever page started it and whether that page is still open.
    /// </summary>
    private void OnJobFinished(JobSnapshot job)
    {
        var (severity, title) = job.Status switch
        {
            JobStatus.Succeeded => (InfoBarSeverity.Success, "Done"),
            JobStatus.Failed => (InfoBarSeverity.Error, "Failed"),
            JobStatus.Cancelled => (InfoBarSeverity.Informational, "Cancelled"),
            _ => (InfoBarSeverity.Warning, "Interrupted"),
        };

        var message = job.ErrorMessage is { Length: > 0 } error ? $"{job.Title}: {error}" : job.Title;
        Notify(severity, title, message, "Open job", () => NavigateTo("Jobs", job.JobId));
        if (!_isActive) ShowToast(title, message);
    }

    // ---- Updates and security ----

    private void ShowQuarantine()
    {
        if (App.StateRootQuarantineNotice is null) return;

        QuarantineBar.Message = App.StateRootQuarantineNotice;
        QuarantineBar.IsOpen = true;
    }

    /// <summary>For example when the user has looked into the state folder with Explorer.</summary>
    private void OnStateMoved(SecureStateRoot.EnsureResult state)
    {
        App.NoteQuarantine(state);
        DispatcherQueue.TryEnqueue(ShowQuarantine);
    }

    private void OnOpenQuarantineFolder(object sender, RoutedEventArgs e)
    {
        if (App.StateRootQuarantineFolder is not { } folder) return;

        try { Explorer.Open(folder); }
        catch (Exception ex) { App.Log($"Could not open {folder}: {ex.Message}"); }
    }

    /// <summary>Automatic install is off: tell the user, who installs from the bar.</summary>
    private void OnAppUpdateAvailable(string version) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            AppUpdateBar.Title = "Lab Manager update available";
            AppUpdateBar.Message = $"Version {version} is available (you have {AppUpdateService.CurrentVersion}).";
            AppUpdateBar.IsOpen = true;
        });

    private async void OnInstallAppUpdate(object sender, RoutedEventArgs e)
    {
        AppUpdateBar.IsOpen = false;
        await App.AppUpdate.InstallAsync();

        // Still running: it did not start (a job is running, or it failed). Say why.
        AppUpdateBar.Message = App.AppUpdate.Status;
        AppUpdateBar.IsOpen = true;
    }

    private void OnAutomatedLabUpdated(string from, string to)
    {
        var message = $"AutomatedLab updated {from} → {to}";

        DispatcherQueue.TryEnqueue(() =>
            UpdateBar.Message(InfoBarSeverity.Success, "AutomatedLab updated", $"{message}. The worker now runs the new version."));
        ShowToast("Lab Manager", message);
    }

    /// <summary>
    /// Toasts are best effort: an unpackaged, elevated app often cannot register for them. What they say is
    /// always shown in the window as well.
    /// </summary>
    private void RegisterToasts()
    {
        try
        {
            AppNotificationManager.Default.Register();
            _toastsRegistered = true;
        }
        catch (Exception ex)
        {
            App.Log($"Toast notifications unavailable: {ex.Message}");
        }
    }

    private void ShowToast(string title, string message)
    {
        if (!_toastsRegistered) return;

        try
        {
            AppNotificationManager.Default.Show(new AppNotificationBuilder().AddText(title).AddText(message).BuildNotification());
        }
        catch (Exception ex)
        {
            App.Log($"Could not show a toast: {ex.Message}");
        }
    }
}
