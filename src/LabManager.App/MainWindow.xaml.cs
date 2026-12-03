using LabManager.App.Services;
using LabManager.App.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace LabManager.App;

public sealed partial class MainWindow : Window
{
    private static readonly Dictionary<string, Type> Pages = new(StringComparer.Ordinal)
    {
        ["Overview"] = typeof(OverviewPage),
        ["Labs"] = typeof(LabsPage),
        ["Machines"] = typeof(MachinesPage),
        ["Networks"] = typeof(NetworksPage),
        ["NewLab"] = typeof(NewLabPage),
        ["LabSources"] = typeof(LabSourcesPage),
        ["Jobs"] = typeof(JobsPage),
        ["Guest"] = typeof(GuestPage),
        ["Assistant"] = typeof(AssistantPage),
        ["Cleanup"] = typeof(CleanupPage),
        ["Capabilities"] = typeof(CapabilitiesPage),

        // Reached from a lab, not from the menu; they have no navigation item of their own.
        ["LabDetail"] = typeof(LabDetailPage),
        ["ModifyLab"] = typeof(ModifyLabPage),
    };

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 960));

        Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().First();

        if (App.StateRootError is not null)
        {
            SecurityBar.Severity = InfoBarSeverity.Error;
            SecurityBar.Title = "State folder not secure";
            SecurityBar.Message = App.StateRootError;
            SecurityBar.IsOpen = true;
        }
        else if (App.StateRootNotice is not null)
        {
            SecurityBar.Severity = InfoBarSeverity.Warning;
            SecurityBar.Title = "An untrusted state folder was set aside";
            SecurityBar.Message = App.StateRootNotice;
            SecurityBar.IsOpen = true;
        }

        if (App.StateRootQuarantineNotice is not null)
        {
            QuarantineBar.Message = App.StateRootQuarantineNotice;
            QuarantineBar.IsOpen = true;
        }

        RegisterToasts();
        App.AutoUpdate.Updated += OnAutomatedLabUpdated;
        App.AppUpdate.UpdateAvailable += OnAppUpdateAvailable;
        Closed += (_, _) =>
        {
            App.AutoUpdate.Updated -= OnAutomatedLabUpdated;
            App.AppUpdate.UpdateAvailable -= OnAppUpdateAvailable;
            App.AutoUpdate.Stop();
            App.AppUpdate.Stop();
            if (_toastsRegistered)
            {
                try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
            }
        };
    }

    private bool _toastsRegistered;

    private void OnOpenQuarantineFolder(object sender, RoutedEventArgs e)
    {
        if (App.StateRootQuarantineFolder is not { } folder) return;

        try { System.Diagnostics.Process.Start("explorer.exe", $"\"{folder}\""); }
        catch (Exception ex) { App.Log($"Could not open {folder}: {ex.Message}"); }
    }

    /// <summary>
    /// Toasts are best effort: an unpackaged, elevated app often cannot register
    /// for them. The status-bar InfoBar is the guaranteed notification.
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
        {
            UpdateBar.Title = "AutomatedLab updated";
            UpdateBar.Message = $"{message}. The worker now runs the new version.";
            UpdateBar.IsOpen = true;
        });

        if (!_toastsRegistered) return;

        try
        {
            var toast = new AppNotificationBuilder()
                .AddText("Lab Manager")
                .AddText(message)
                .BuildNotification();
            AppNotificationManager.Default.Show(toast);
        }
        catch (Exception ex)
        {
            App.Log($"Could not show the update toast: {ex.Message}");
        }
    }

    private void OnNavigationSelectionChanged(
        NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            ContentFrame.Navigate(typeof(SettingsPage), null, new EntranceNavigationTransitionInfo());
            return;
        }

        if (args.SelectedItem is not NavigationViewItem { Tag: string tag }) return;
        if (!Pages.TryGetValue(tag, out var pageType)) return;

        var parameter = _pendingParameter;
        _pendingParameter = null;
        ContentFrame.Navigate(pageType, parameter, new EntranceNavigationTransitionInfo());
    }

    /// <summary>
    /// Clicking the menu item that is already selected raises no selection change. From a lab's detail
    /// page (which has no menu item, so "Labs" stays highlighted) that click must still go back to the list.
    /// </summary>
    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is NavigationViewItem { Tag: string tag } item
            && ReferenceEquals(sender.SelectedItem, item)
            && Pages.TryGetValue(tag, out var pageType)
            && ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType, null, new EntranceNavigationTransitionInfo());
        }
    }

    private object? _pendingParameter;

    /// <summary>Selects the page's navigation item (so the highlight follows) and opens it with a parameter.</summary>
    public void NavigateTo(string tag, object? parameter)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => NavigateTo(tag, parameter));
            return;
        }

        if (!Pages.TryGetValue(tag, out var pageType)) return;

        var item = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == tag);
        if (item is not null && !ReferenceEquals(Nav.SelectedItem, item))
        {
            _pendingParameter = parameter;
            Nav.SelectedItem = item; // raises the selection handler, which navigates
        }
        else
        {
            ContentFrame.Navigate(pageType, parameter, new EntranceNavigationTransitionInfo());
        }
    }
}
