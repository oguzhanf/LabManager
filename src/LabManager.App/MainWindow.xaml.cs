using LabManager.App.Services;
using LabManager.App.Shell;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;

namespace LabManager.App;

/// <summary>The shell: the menu, the page on screen, the way back, and the search box. Messages are in Notices.</summary>
public sealed partial class MainWindow : Window
{
    /// <summary>Sections with more pages than this start closed, so the menu fits on the screen.</summary>
    private const int MostPagesShownOpen = 4;

    private sealed record OpenPage(FeaturePage Page, object? Parameter);

    private readonly Stack<OpenPage> _history = new();

    /// <summary>The page on screen. It has no menu item of its own when it was opened from another page.</summary>
    private OpenPage? _open;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 960));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 720;
            presenter.PreferredMinimumHeight = 520;
        }

        if (Backend.IsSample) AppTitleBar.Subtitle = "Sample data";
        if (Backend.Theme is { } theme)
            AppWindow.TitleBar.PreferredTheme = theme == ApplicationTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;

        // The title bar gives its content only the room the content asks for, so the box cannot stretch by itself.
        Root.SizeChanged += (_, e) => SearchBox.Width = Math.Clamp(e.NewSize.Width - 640, 180, 460);

        BuildMenu();
        if (Backend.StartPage is { } start) NavigateTo(start.Tag, start.Parameter);
        if (_open is null) OpenFirstPage();

        StartNotices();
        AppServices.Access.Changed += OnAccessChanged;
        AppServices.Capabilities.StatusChanged += OnCapabilityChanged;
        VisibilityChanged += (_, e) => App.Host.Watch(DispatcherQueue, e.Visible);
        Closed += (_, _) =>
        {
            AppServices.Access.Changed -= OnAccessChanged;
            AppServices.Capabilities.StatusChanged -= OnCapabilityChanged;
            App.Host.Watch(DispatcherQueue, visible: false);
            StopNotices();
        };
    }

    // ---- Menu ----

    private IEnumerable<NavigationViewItem> TopItems =>
        Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>();

    /// <summary>
    /// Fills the menu with the pages of the areas that are not off. A section with several pages becomes one
    /// item that opens to show them.
    /// </summary>
    private void BuildMenu()
    {
        Nav.MenuItems.Clear();
        Nav.FooterMenuItems.Clear();

        foreach (var (section, pages) in AppServices.Catalog.GetMenu(AppServices.Access))
        {
            var target = section.IsFooter ? Nav.FooterMenuItems : Nav.MenuItems;
            var items = pages.Select(page => ItemFor(page, section)).ToList();

            if (items.Count == 1 || section.IsFlat)
            {
                foreach (var item in items) target.Add(item);
                continue;
            }

            var parent = new NavigationViewItem
            {
                Content = section.Title,
                Icon = new FontIcon { Glyph = section.Glyph },
                SelectsOnInvoked = false,
                IsExpanded = items.Count <= MostPagesShownOpen,
            };
            foreach (var item in items) parent.MenuItems.Add(item);
            target.Add(parent);
        }

        ShowCapabilityBadge();
    }

    private void OnCapabilityChanged(object? sender, CapabilityStatus status) => DispatcherQueue.TryEnqueue(ShowCapabilityBadge);

    /// <summary>The menu says how many capabilities do not work, on whatever page the user is.</summary>
    private void ShowCapabilityBadge()
    {
        if (TopItems.FirstOrDefault(i => Equals(i.Tag, "Capabilities")) is not { } item) return;

        var count = AppServices.Capabilities.NeedAttention.Count(s => s.State == ReadinessState.NeedsSetup);
        item.InfoBadge = count > 0 ? new InfoBadge { Value = count } : null;
    }

    private static NavigationViewItem ItemFor(FeaturePage page, SectionInfo section)
    {
        var item = new NavigationViewItem
        {
            Content = page.Title,
            Tag = page.Tag,
            Icon = new FontIcon { Glyph = page.Glyph.Length > 0 ? page.Glyph : section.Glyph },
        };
        if (page.Description.Length > 0) ToolTipService.SetToolTip(item, page.Description);
        return item;
    }

    /// <summary>Selects the item of the open page, or of the page it was opened from, and opens the section it is in.</summary>
    private void SelectMenuItem()
    {
        var tag = AppServices.Catalog.MenuPageFor(_open!.Page.Tag)?.Tag;

        foreach (var top in TopItems)
        {
            var children = top.MenuItems.OfType<NavigationViewItem>().ToList();
            var item = Equals(top.Tag, tag) ? top : children.FirstOrDefault(c => Equals(c.Tag, tag));
            if (item is null) continue;

            // With the pane closed, an open section would show as a menu over the page.
            if (item != top && Nav.IsPaneOpen) top.IsExpanded = true;
            Nav.SelectedItem = item;
            return;
        }

        Nav.SelectedItem = null;
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem { Tag: string tag }) return;
        if (AppServices.Catalog.FindPage(tag) is not { } page) return;

        // Selected to follow a page that is already open, not by the user.
        if (_open is not null && AppServices.Catalog.MenuPageFor(_open.Page.Tag) == page) return;

        Open(new OpenPage(page, null));
    }

    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is not NavigationViewItem item) return;

        if (item.Tag is not string tag)
        {
            // A section. It opens or closes by itself. Entering it also shows its first page.
            var pages = item.MenuItems.OfType<NavigationViewItem>().ToList();
            if (Nav.IsPaneOpen && !pages.Contains(Nav.SelectedItem)) NavigateTo((string)pages[0].Tag, null);
        }
        else if (ReferenceEquals(sender.SelectedItem, item)
                 && AppServices.Catalog.FindPage(tag) is { } page
                 && _open?.Page != page)
        {
            // Clicking the item that is already selected raises no selection change. From a page without an
            // item of its own, such as a lab's detail page, that click must still go back to the list.
            Open(new OpenPage(page, null));
        }
    }

    private void OnPaneToggleRequested(TitleBar sender, object args) => Nav.IsPaneOpen = !Nav.IsPaneOpen;

    /// <summary>An area was turned off or on: the menu changes, and an open page of an area that is now off closes.</summary>
    private void OnAccessChanged(object? sender, AccessLevelChangedEventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (e.OldLevel != AccessLevel.Off && e.NewLevel != AccessLevel.Off) return;

            BuildMenu();
            if (AppServices.Access.CanView(_open!.Page.Area)) SelectMenuItem();
            else OpenFirstPage();
        });

    // ---- Pages ----

    private void OpenFirstPage() =>
        Open(new OpenPage(AppServices.Catalog.GetMenu(AppServices.Access)[0].Pages[0], null));

    private void Open(OpenPage next, bool isBack = false)
    {
        if (!isBack && _open is not null && _open != next) _history.Push(_open);

        // First, so the selection handler sees that the page is already on its way.
        _open = next;
        SelectMenuItem();
        AppTitleBar.IsBackButtonEnabled = _history.Count > 0;
        ContentFrame.Navigate(next.Page.PageType, next.Parameter, new EntranceNavigationTransitionInfo());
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
            Open(new OpenPage(page, parameter));
    }

    public bool CanOpen(string tag) =>
        AppServices.Catalog.FindPage(tag) is { } page && page != _open?.Page && AppServices.Access.CanView(page.Area);

    private void GoBack()
    {
        while (_history.TryPop(out var previous))
        {
            // Its area may have been turned off since.
            if (!AppServices.Access.CanView(previous.Page.Area)) continue;

            Open(previous, isBack: true);
            return;
        }

        AppTitleBar.IsBackButtonEnabled = false;
    }

    private void OnBackRequested(TitleBar sender, object args) => GoBack();

    private void OnBackKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        GoBack();
        args.Handled = true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(null).Properties.PointerUpdateKind != PointerUpdateKind.XButton1Pressed) return;
        GoBack();
        e.Handled = true;
    }

    // ---- Search ----

    private void OnSearchKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        SearchBox.Focus(FocusState.Keyboard);
        args.Handled = true;
    }

    private void OnSearchFocused(object sender, RoutedEventArgs e) => ShowResults();

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) ShowResults();
    }

    private void ShowResults()
    {
        var found = Palette.Find(SearchBox.Text);
        SearchBox.ItemsSource = found.Count > 0 ? found : [new PaletteItem("Nothing found", "", "\uE721", () => { })];
        SearchBox.IsSuggestionListOpen = true;
    }

    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if ((args.ChosenSuggestion as PaletteItem ?? Palette.Find(args.QueryText).FirstOrDefault()) is not { } item) return;

        SearchBox.Text = "";
        SearchBox.IsSuggestionListOpen = false;
        ContentFrame.Focus(FocusState.Programmatic);
        item.Run();
    }
}
