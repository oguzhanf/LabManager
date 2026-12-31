using LabManager.App.Services;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App;

public partial class App : Application
{
    private MainWindow? _window;

    /// <summary>Selects a page in the navigation and passes it a parameter. No-op before the window exists.</summary>
    public static void NavigateTo(string pageTag, object? parameter = null) =>
        ((App)Current)._window?.NavigateTo(pageTag, parameter);

    /// <summary>Whether a page can be opened: its area is not off, and it is not the page on screen.</summary>
    public static bool CanOpen(string pageTag) => ((App)Current)._window?.CanOpen(pageTag) == true;

    /// <summary>
    /// Shows a message on top of whatever page is open. Good news goes away by itself, bad news stays until it
    /// is closed. Works from any thread.
    /// </summary>
    public static void Notify(
        InfoBarSeverity severity, string title, string message, string actionText = "", Action? action = null) =>
        ((App)Current)._window?.Notify(severity, title, message, actionText, action);

    /// <summary>Shared across pages; the app is single-window and single-operator.</summary>
    public static InventoryService Inventory { get; } = new(Backend.LabStore, Backend.HyperVInventory);

    /// <summary>The labs and machines as they were last seen, kept up to date for the pages.</summary>
    public static HostMonitor Host { get; } = new(Inventory);

    public static AutomationService Automation { get; } = new();

    /// <summary>The state of every job, kept up to date for the pages.</summary>
    public static JobMonitor Jobs { get; } = new(Automation);

    /// <summary>Says when there is a newer AutomatedLab.</summary>
    public static AutomatedLabUpdateService AutomatedLabUpdate { get; } = new();

    /// <summary>Updates Lab Manager itself from GitHub Releases.</summary>
    public static AppUpdateService AppUpdate { get; } = new(Automation);

    /// <summary>Closes the app from any thread (used once an update installer has started).</summary>
    public static void RequestExit() =>
        ((App)Current)._window?.DispatcherQueue.TryEnqueue(() => Current.Exit());

    /// <summary>Set when an untrusted state folder was moved aside at start-up.</summary>
    public static string? StateRootNotice { get; private set; }

    /// <summary>Set when entries inside the state folder were moved to a quarantine folder at start-up.</summary>
    public static string? StateRootQuarantineNotice { get; private set; }

    /// <summary>The quarantine folder for <see cref="StateRootQuarantineNotice"/>.</summary>
    public static string? StateRootQuarantineFolder { get; private set; }

    /// <summary>Set when the state folder could not be secured. Jobs and the worker stay off.</summary>
    public static string? StateRootError { get; private set; }

    public const string DiagnosticsLogName = "labmanager-diagnostics.log";

    /// <summary>Startup failures are written here, since an unpackaged WinUI crash reports nothing useful.</summary>
    public static string DiagnosticsLogPath => Path.Combine(Backend.LogDirectory, DiagnosticsLogName);

    public App()
    {
        UnhandledException += (_, e) =>
        {
            Log($"Unhandled XAML exception: {e.Message}{Environment.NewLine}{e.Exception}");

            // Without this an unhandled exception silently kills the process, which
            // is exactly the failure that is hardest to diagnose in a WinUI app.
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log($"Unhandled exception: {e.ExceptionObject}");

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log($"Unobserved task exception: {e.Exception}");
            e.SetObserved();
        };

        if (Backend.Theme is { } theme) RequestedTheme = theme;

        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Before anything is written under %ProgramData%\LabManager: that folder must
        // be owned by Administrators/SYSTEM, or a user could swap what we run.
        try
        {
            var state = Backend.PrepareState();
            if (state.QuarantinedPath is not null)
            {
                StateRootNotice =
                    $"The folder {state.Path} was owned by someone else, or others could change it, so it was not used. " +
                    $"It was moved to {state.QuarantinedPath} (inspect it, then delete it) and a new one was created. {state.SettingsMessage()}".TrimEnd();
                Log(StateRootNotice);
            }

            NoteQuarantine(state);
        }
        catch (Exception ex)
        {
            StateRootError = $"Lab Manager cannot secure its state folder, so jobs and the worker are disabled: {ex.Message}";
            Log(StateRootError);
        }

        if (StateRootError is null) FolderBackend.CreateLabStore();

        _window = new MainWindow();
        Backend.Open(_window);
        Host.Watch(_window.DispatcherQueue, visible: true);
        Jobs.Start(_window.DispatcherQueue);
        Jobs.Finished += HostReadiness.OnJobFinished;
        HostReadiness.CheckSoon();

        if (StateRootError is not null || Backend.IsSample) return;

        // Neither blocks the window: the worker import takes 7-8 seconds, and the
        // first update check waits 30 seconds so it never competes with start-up.
        if (AppServices.Access.CanView(CapabilityArea.Labs)) Automation.StartWarmWorkerInBackground();
        AutomatedLabUpdate.Start();
        AppUpdate.Start();
    }

    /// <summary>Keeps what the window says when something was moved out of the state folder.</summary>
    public static void NoteQuarantine(SecureStateRoot.EnsureResult state)
    {
        if (state.ChildQuarantineMessage() is not { } message) return;

        StateRootQuarantineNotice = message;
        StateRootQuarantineFolder = state.ChildQuarantinePath;
        Log(message);
    }

    public static void Log(string message)
    {
        try
        {
            File.AppendAllText(DiagnosticsLogPath,
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostics must never be the reason the app fails.
        }
    }
}
