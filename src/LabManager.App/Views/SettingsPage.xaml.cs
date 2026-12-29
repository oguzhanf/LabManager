using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>Where AutomatedLab keeps things, whether it is current, and the worker.</summary>
public sealed partial class SettingsPage : Page
{
    /// <summary>What the worker reports about the installed module.</summary>
    private sealed record ModuleInfo
    {
        public string? InstalledVersion { get; init; }
        public string? GalleryVersion { get; init; }
        public bool UpdateAvailable { get; init; }
        public string? CheckError { get; init; }
        public string? LabSourcesPath { get; init; }
    }

    private string? _installed;

    public SettingsPage()
    {
        InitializeComponent();

        foreach (var section in AppServices.Catalog.GetSettings(AppServices.Access))
        {
            Blocks.Children.Add(new TextBlock
            {
                Text = section.Title,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            });
            Blocks.Children.Add((UIElement)Activator.CreateInstance(section.ViewType)!);
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        App.AutoUpdate.Changed += OnAutoUpdateChanged;
        App.AppUpdate.Changed += OnAppUpdateChanged;

        _loadingToggle = true;
        AutoInstallToggle.IsOn = App.AppUpdate.AutoInstall;
        _loadingToggle = false;
        ShowAppUpdateState();

        ShowPaths(labSourcesPath: null);
        UpdateWorkerState();
        ShowUpdateState();

        try
        {
            // Served from the worker's cache of the last gallery check: no network.
            var info = await App.Automation.SendAsync<ModuleInfo>("GetModuleInfo");
            if (info is null) return;

            _installed = info.InstalledVersion;
            ShowPaths(info.LabSourcesPath);
            UpdateWorkerState();
            ShowUpdateState();
        }
        catch (Exception ex)
        {
            App.Log($"Settings page failed: {ex}");
            InstalledText.Text = "Installed: could not reach the AutomatedLab worker.";

            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Worker unavailable";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
        }
        finally
        {
            Busy.IsActive = false;
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        App.AutoUpdate.Changed -= OnAutoUpdateChanged;
        App.AppUpdate.Changed -= OnAppUpdateChanged;
    }

    private bool _loadingToggle;

    private void OnAppUpdateChanged() => DispatcherQueue.TryEnqueue(ShowAppUpdateState);

    private void ShowAppUpdateState()
    {
        var update = App.AppUpdate;

        AppCurrentText.Text = $"Current version: {AppUpdateService.CurrentVersion}";
        AppLatestText.Text = $"Latest version: {update.LatestVersion ?? "unknown"}";
        AppCheckedText.Text = update.LastChecked is { } at
            ? $"Last checked: {at.LocalDateTime:g}"
            : "Last checked: not yet";
        AppStatusText.Text = update.Status;

        AppBusy.IsActive = update.IsBusy;
        AppCheckButton.IsEnabled = !update.IsBusy;
    }

    private void OnAutoInstallToggled(object sender, RoutedEventArgs e)
    {
        if (!_loadingToggle) App.AppUpdate.AutoInstall = AutoInstallToggle.IsOn;
    }

    private async void OnAppCheckClick(object sender, RoutedEventArgs e)
    {
        // Honours the toggle: installs a newer release only when automatic install is on.
        await App.AppUpdate.CheckAsync(installIfAllowed: true);
        ShowAppUpdateState();
    }

    private void OnAutoUpdateChanged() => DispatcherQueue.TryEnqueue(ShowUpdateState);

    private void ShowUpdateState()
    {
        var update = App.AutoUpdate;
        var installed = update.InstalledVersion ?? _installed;

        AboutNameText.Text = $"Lab Manager {AppUpdateService.CurrentVersion}";
        InstalledText.Text = $"Installed: {installed ?? "not installed"}";
        AboutAutomatedLabText.Text = AutomatedLabLine(installed);
        LatestText.Text = $"Latest on PSGallery: {update.GalleryVersion ?? "unknown"}";
        CheckedText.Text = update.LastChecked is { } at
            ? $"Last checked: {at.LocalDateTime:g}"
            : "Last checked: not yet";
        AutoStatusText.Text = $"Automatic updates: {update.Status}";

        Busy.IsActive = update.IsUpdating;
        CheckButton.IsEnabled = !update.IsUpdating;
        UpdateButton.IsEnabled = !update.IsUpdating && UpdatePolicy.IsNewer(installed, update.GalleryVersion);
    }

    /// <summary>"Built on AutomatedLab 5.61" from the installed module version, or a generic line before it is known.</summary>
    private static string AutomatedLabLine(string? installed) =>
        Version.TryParse(installed, out var v)
            ? $"Built on AutomatedLab {v.Major}.{v.Minor}, a desktop UI over AutomatedLab and Hyper-V."
            : "A desktop UI over AutomatedLab and Hyper-V.";

    private void ShowPaths(string? labSourcesPath) =>
        PathList.ItemsSource = new List<NameValueItem>
        {
            new("LabSources", labSourcesPath ?? "checking…"),
            new("Lab store", App.Inventory.LabStorePath),
            new("Worker state", App.Automation.Host.StateDirectory),
            new("Job logs", App.Automation.Host.JobDirectory),
            new("ISO catalogue cache", new IsoCatalog().CachePath),
            new("Diagnostics log", App.DiagnosticsLogPath),
        };

    private void UpdateWorkerState()
    {
        var running = App.Automation.IsWorkerRunning;
        var workerLock = App.Automation.Host.ReadLock();

        WorkerStateText.Text = running && workerLock is not null
            ? $"Running as process {workerLock.Pid}, started {workerLock.StartedAt.LocalDateTime:g}"
            : "Not running";

        StopWorkerButton.IsEnabled = running;
    }

    private async void OnCheckClick(object sender, RoutedEventArgs e)
    {
        CheckButton.IsEnabled = false;
        Busy.IsActive = true;
        StatusBar.IsOpen = false;

        try
        {
            // Checks and, as it would on schedule, updates if that is now allowed.
            await App.AutoUpdate.RunCycleAsync(allowUpdate: true);
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "Update check failed", ex.Message);
        }
        finally
        {
            ShowUpdateState();
        }
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        var running = App.Automation.CountRunningJobs();

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Update AutomatedLab now?",
            Content = running > 0
                ? $"{running} job(s) are running. AutomatedLab cannot be updated while a job runs; wait for them to finish."
                : "AutomatedLab is installed from PSGallery and the worker restarts on the new version.",
            PrimaryButtonText = "Update",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = running == 0,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            await App.AutoUpdate.UpdateNowAsync();
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "Update failed", ex.Message);
        }
        finally
        {
            ShowUpdateState();
        }
    }

    private async void OnStopWorkerClick(object sender, RoutedEventArgs e)
    {
        var running = App.Automation.CountRunningJobs();

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Stop the worker?",
            Content = "Quick lookups (ISO scan, module info, switches) stop until the worker starts again." +
                      (running > 0
                          ? $" {running} running job(s) are separate processes and keep running."
                          : " No jobs are running."),
            PrimaryButtonText = "Stop worker",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            await App.Automation.StopWorkerAsync();
            UpdateWorkerState();
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "Could not stop the worker", ex.Message);
        }
    }

    private async void OnRestartWorkerClick(object sender, RoutedEventArgs e)
    {
        RestartWorkerButton.IsEnabled = false;
        StopWorkerButton.IsEnabled = false;
        Busy.IsActive = true;
        WorkerStateText.Text = "Restarting… (importing AutomatedLab takes about 8 seconds)";

        try
        {
            await App.Automation.RestartWorkerAsync();
        }
        catch (Exception ex)
        {
            App.Log($"Worker restart failed: {ex}");
            Show(InfoBarSeverity.Error, "Could not restart the worker", ex.Message);
        }
        finally
        {
            Busy.IsActive = false;
            RestartWorkerButton.IsEnabled = true;
            UpdateWorkerState();
        }
    }

    private void Show(InfoBarSeverity severity, string title, string message)
    {
        StatusBar.Severity = severity;
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }
}
