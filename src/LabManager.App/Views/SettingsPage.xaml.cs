using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>Versions and updates, what the features add, the worker, and where files are.</summary>
public sealed partial class SettingsPage : Page
{
    /// <summary>What the worker reports about the installed module.</summary>
    private sealed record ModuleInfo
    {
        public string? InstalledVersion { get; init; }
        public string? LabSourcesPath { get; init; }
    }

    private string? _installed;
    private string? _labSources;
    private bool _isLoading;
    private bool _isRestarting;
    private bool _isChecking;

    public SettingsPage()
    {
        InitializeComponent();

        foreach (var section in AppServices.Catalog.GetSettings(AppServices.Access))
        {
            FeatureBlocks.Children.Add(new StackPanel
            {
                Spacing = 10,
                Children = { new SectionHeader { Title = section.Title }, (UIElement)Activator.CreateInstance(section.ViewType)! },
            });
            FeatureBlocks.Visibility = Visibility.Visible;
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        App.AutoUpdate.Changed += OnUpdatesChanged;
        App.AppUpdate.Changed += OnUpdatesChanged;
        App.Jobs.Updated += RenderAutomatedLab;

        _isLoading = true;
        AutoInstallToggle.IsOn = App.AppUpdate.AutoInstall;
        _isLoading = false;
        Render();

        try
        {
            var info = await App.Automation.SendAsync<ModuleInfo>("GetModuleInfo");
            (_installed, _labSources) = (info?.InstalledVersion, info?.LabSourcesPath ?? "Not set");
        }
        catch (Exception ex)
        {
            App.Log($"The worker did not answer the settings page: {ex}");
            _labSources = $"Not known: {ex.Message}";
        }

        Render();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        App.AutoUpdate.Changed -= OnUpdatesChanged;
        App.AppUpdate.Changed -= OnUpdatesChanged;
        App.Jobs.Updated -= RenderAutomatedLab;
    }

    private void OnUpdatesChanged() => DispatcherQueue.TryEnqueue(Render);

    private void Render()
    {
        RenderApp();
        RenderAutomatedLab();
        RenderWorker();

        Places.Facts =
        [
            new Fact("Lab sources", _labSources ?? "Asking the worker", IsCode: _labSources is not null),
            new Fact("Lab definitions", App.Inventory.LabStorePath, IsCode: true),
            new Fact("State", App.Automation.Host.StateDirectory, IsCode: true),
            new Fact("Job logs", App.Automation.Host.JobDirectory, IsCode: true),
            new Fact("Known ISOs", new IsoCatalog().CachePath, IsCode: true),
            new Fact("Diagnostics log", App.DiagnosticsLogPath, IsCode: true),
        ];
    }

    // ---- Lab Manager ----

    private void RenderApp()
    {
        var update = App.AppUpdate;

        AppNameText.Text = $"Lab Manager {AppUpdateService.CurrentVersion}";
        AppPill.Look = update.IsBusy ? new(StatusKind.Progress, "Checking")
            : update.HasUpdate ? new(StatusKind.Info, $"{update.LatestVersion} is available")
            : update.LatestVersion is not null ? new(StatusKind.Success, "Up to date")
            : new(StatusKind.Neutral, "Not checked yet");
        ShowStatus(AppStatusText, update.Status, update.LastChecked);
        AppCheckButton.IsEnabled = AppInstallButton.IsEnabled = !update.IsBusy;
        AppInstallButton.Visibility = Show.If(update.HasUpdate);
    }

    /// <summary>Nothing before the first check: the pill says that already.</summary>
    private static void ShowStatus(TextBlock line, string status, DateTimeOffset? checkedAt)
    {
        line.Text = checkedAt is { } at ? $"{status} Checked {Format.When(at)}." : status;
        line.Visibility = Show.If(checkedAt is not null || !status.StartsWith("Not checked", StringComparison.Ordinal));
    }

    private void OnAutoInstallToggled(object sender, RoutedEventArgs e)
    {
        if (!_isLoading) App.AppUpdate.AutoInstall = AutoInstallToggle.IsOn;
    }

    /// <summary>Also installs what it finds when the user chose that.</summary>
    private async void OnAppCheckClick(object sender, RoutedEventArgs e) => await App.AppUpdate.CheckAsync(installIfAllowed: true);

    private async void OnAppInstallClick(object sender, RoutedEventArgs e)
    {
        await App.AppUpdate.InstallAsync();

        // Still here, so it did not start. The status says why.
        App.Notify(InfoBarSeverity.Warning, "The update was not installed", App.AppUpdate.Status);
    }

    // ---- AutomatedLab ----

    private void RenderAutomatedLab()
    {
        var update = App.AutoUpdate;
        var installed = update.InstalledVersion ?? _installed;
        var isNewer = UpdatePolicy.IsNewer(installed, update.NewestVersion);

        // Also an update that was started here or on another page.
        var isUpdating = update.IsUpdating || App.Jobs.Running.Any(j => j.RunsAlone);

        LabNameText.Text = installed is null ? "AutomatedLab" : $"AutomatedLab {installed}";
        LabPill.Look = isUpdating ? new(StatusKind.Progress, "Updating")
            : _isChecking ? new(StatusKind.Progress, "Checking")
            : installed is null ? new(StatusKind.Neutral, _labSources is null ? "Asking the worker" : "Not installed")
            : isNewer ? new(StatusKind.Info, $"{update.NewestVersion} is available")
            : update.NewestVersion is not null ? new(StatusKind.Success, "Up to date")
            : new(StatusKind.Neutral, "Not checked yet");
        ShowStatus(LabStatusText, update.Status, update.LastChecked);
        LabCheckButton.IsEnabled = LabUpdateButton.IsEnabled = SourceButton.IsEnabled = !isUpdating && !_isChecking;

        var (source, whyChoose) = AppServices.ModuleSources.Current;
        LabUpdateScope.Visibility = Show.If(isNewer && whyChoose is null);
        SourceText.Text = whyChoose is null ? $"{source}" : "Not chosen yet";
        SourceButton.Content = whyChoose is null ? "Change…" : "Choose…";
        SourceBar.Visibility = Show.If(whyChoose is not null);
        if (whyChoose is not null) SourceBar.Message(InfoBarSeverity.Warning, "Choose where modules come from", $"{whyChoose} Until you have chosen, Lab Manager installs no modules and only tells you about new versions.");
    }

    /// <summary>Not with NavigateUri of the button: that would leave open what rights the browser gets.</summary>
    private void OnLinkClick(object sender, RoutedEventArgs e)
    {
        try { AzureBackend.Open(new Uri((string)((FrameworkElement)sender).Tag)); }
        catch (Exception ex) { App.Notify(InfoBarSeverity.Error, "The page could not be opened", ex.Message); }
    }

    private async void OnSourceClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await ModuleSourceDialog.AskAsync(XamlRoot, AppServices.ModuleSources) is not { } source) return;

            AppServices.ModuleSources.Choose(source, AppServices.Access);
            _ = AppServices.Capabilities.CheckAsync(LabCapabilities.AutomatedLab);
        }
        catch (Exception ex)
        {
            App.Log($"The source of modules was not changed: {ex}");
            App.Notify(InfoBarSeverity.Error, "The source was not changed", ex.Message);
            return;
        }

        await CheckForAutomatedLabAsync();
    }

    private async void OnLabCheckClick(object sender, RoutedEventArgs e) => await CheckForAutomatedLabAsync();

    private async Task CheckForAutomatedLabAsync()
    {
        _isChecking = true;
        RenderAutomatedLab();

        try
        {
            // Updates as well when that is allowed now, as the scheduled check does.
            await App.AutoUpdate.RunCycleAsync();
        }
        catch (Exception ex)
        {
            App.Notify(InfoBarSeverity.Error, "The check for updates failed", ex.Message);
        }
        finally
        {
            _isChecking = false;
        }

        Render();
    }

    /// <summary>The job shows in the title bar, and the update service hears how it ends.</summary>
    private async void OnLabUpdateClick(object sender, RoutedEventArgs e)
    {
        if (App.AutoUpdate is { InstalledVersion: { } installed, NewestVersion: { } newest })
            await PlanFlow.ReviewAndApplyAsync(XamlRoot, "Update AutomatedLab", ct => HostReadiness.Setup.BuildUpdateAsync(installed, newest, ct));
    }

    // ---- Worker ----

    private void RenderWorker()
    {
        if (_isRestarting) return;

        var worker = App.Automation.IsWorkerRunning ? App.Automation.Host.ReadLock() : null;
        WorkerPill.Look = worker is null ? new(StatusKind.Neutral, "Not running") : new(StatusKind.Success, "Running");
        WorkerText.Text = worker is null ? "It starts when something needs it."
            : $"Process {worker.Pid}, since {Format.When(worker.StartedAt)}";
        StopWorkerButton.IsEnabled = worker is not null;
        RestartWorkerButton.IsEnabled = true;
    }

    private async void OnStopWorkerClick(object sender, RoutedEventArgs e)
    {
        var running = App.Automation.CountRunningJobs();
        var jobs = running > 0 ? $"{Format.Count(running, "job runs", "jobs run")} in processes of their own and go on." : "No job is running.";
        if (!await Dialogs.ConfirmAsync(XamlRoot, "Stop the worker?",
                $"Quick lookups, such as the lab sources, wait until it is started again. {jobs}", "Stop worker"))
            return;

        try
        {
            await App.Automation.StopWorkerAsync();
        }
        catch (Exception ex)
        {
            App.Notify(InfoBarSeverity.Error, "The worker was not stopped", ex.Message);
        }

        RenderWorker();
    }

    private async void OnRestartWorkerClick(object sender, RoutedEventArgs e)
    {
        _isRestarting = true;
        RestartWorkerButton.IsEnabled = StopWorkerButton.IsEnabled = false;
        WorkerPill.Look = new StatusLook(StatusKind.Progress, "Restarting");
        WorkerText.Text = "Loading AutomatedLab takes about 8 seconds.";

        try
        {
            await App.Automation.RestartWorkerAsync();
        }
        catch (Exception ex)
        {
            App.Log($"Restarting the worker failed: {ex}");
            App.Notify(InfoBarSeverity.Error, "The worker did not restart", ex.Message);
        }

        _isRestarting = false;
        RenderWorker();
    }
}
