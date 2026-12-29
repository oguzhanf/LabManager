using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace LabManager.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 960));

        if (Backend.IsSample) AppTitleBar.Subtitle = "Sample data";
        if (Backend.Theme is { } theme)
            AppWindow.TitleBar.PreferredTheme = theme == ApplicationTheme.Dark
                ? Microsoft.UI.Windowing.TitleBarTheme.Dark
                : Microsoft.UI.Windowing.TitleBarTheme.Light;

        BuildMenu();
        if (Backend.StartPage is { } start) NavigateTo(start.Tag, start.Parameter);
        if (_open is null) OpenFirstPage();
        AppServices.Access.Changed += OnAccessChanged;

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
            AppServices.Access.Changed -= OnAccessChanged;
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

    /// <summary>The page on screen. It has no menu item of its own when it was opened from another page.</summary>
    private FeaturePage? _open;

    private IEnumerable<NavigationViewItem> MenuItems =>
        Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>();

    /// <summary>Fills the menu with the pages of the areas that are not off. A section with several pages gets a heading.</summary>
    private void BuildMenu()
    {
        Nav.MenuItems.Clear();
        Nav.FooterMenuItems.Clear();

        foreach (var (section, pages) in AppServices.Catalog.GetMenu(AppServices.Access))
        {
            var target = section.Section == NavigationSection.Settings ? Nav.FooterMenuItems : Nav.MenuItems;
            if (pages.Count > 1) target.Add(new NavigationViewItemHeader { Content = section.Title });

            foreach (var page in pages)
            {
                var item = new NavigationViewItem
                {
                    Content = page.Title,
                    Tag = page.Tag,
                    Icon = new FontIcon { Glyph = page.Glyph.Length > 0 ? page.Glyph : section.Glyph },
                };
                if (page.Description.Length > 0) ToolTipService.SetToolTip(item, page.Description);
                target.Add(item);
            }
        }
    }

    private void OpenFirstPage() =>
        Open(AppServices.Catalog.GetMenu(AppServices.Access)[0].Pages[0], null);

    private void Open(FeaturePage page, object? parameter)
    {
        // First, so the selection handler below sees that the page is already on its way.
        _open = page;
        SelectMenuItem();
        ContentFrame.Navigate(page.PageType, parameter, new EntranceNavigationTransitionInfo());
    }

    /// <summary>Selects the item of the open page, or of the page it was opened from.</summary>
    private void SelectMenuItem()
    {
        var menuPage = AppServices.Catalog.MenuPageFor(_open!.Tag);
        Nav.SelectedItem = MenuItems.FirstOrDefault(i => Equals(i.Tag, menuPage?.Tag));
    }

    /// <summary>An area was turned off or on: the menu changes, and an open page of an area that is now off closes.</summary>
    private void OnAccessChanged(object? sender, AccessLevelChangedEventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (e.OldLevel != AccessLevel.Off && e.NewLevel != AccessLevel.Off) return;

            BuildMenu();
            if (AppServices.Access.CanView(_open!.Area)) SelectMenuItem();
            else OpenFirstPage();
        });

    private void OnNavigationSelectionChanged(
        NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem { Tag: string tag }) return;
        if (AppServices.Catalog.FindPage(tag) is not { } page) return;

        // Selected to follow a page that is already open, not by the user.
        if (_open is not null && AppServices.Catalog.MenuPageFor(_open.Tag) == page) return;

        Open(page, null);
    }

    /// <summary>
    /// Clicking the menu item that is already selected raises no selection change. From a page without an item
    /// of its own, such as a lab's detail page, that click must still go back to the list.
    /// </summary>
    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is NavigationViewItem { Tag: string tag } item
            && ReferenceEquals(sender.SelectedItem, item)
            && AppServices.Catalog.FindPage(tag) is { } page
            && _open != page)
            Open(page, null);
    }

    /// <summary>
    /// Opens a page with a parameter, and selects the menu item it belongs to. Does nothing for a page of an
    /// area that is off.
    /// </summary>
    public void NavigateTo(string tag, object? parameter)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => NavigateTo(tag, parameter));
            return;
        }

        if (AppServices.Catalog.FindPage(tag) is { } page && AppServices.Access.CanView(page.Area))
            Open(page, parameter);
    }
}
