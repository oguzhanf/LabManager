using LabManager.App.Services;
using LabManager.Core.Capabilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>Something that can be done to a resource: a button, or a line in its menu.</summary>
/// <param name="Area">Disabled while this area is at View, and gone while it is off. Null for what changes nothing.</param>
public sealed record ResourceAction(string Text, string Glyph, Func<Task> Run, CapabilityArea? Area = null)
{
    /// <summary>A second area it needs in the same way: installing a lab in Azure changes Labs and Azure.</summary>
    public CapabilityArea? AlsoNeeds { get; init; }

    /// <summary>False when the state of the resource does not allow it now.</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>What it does, or why it is off. Shown as a tooltip.</summary>
    public string Hint { get; init; } = "";

    /// <summary>Puts a line above it in the menu.</summary>
    public bool StartsGroup { get; init; }

    /// <summary>The page it opens. It is not shown while that page is open, or its area is off.</summary>
    public string? PageTag { get; init; }

    public bool IsShown =>
        (PageTag is null || App.CanOpen(PageTag)) && AppServices.Access.CanView(Area) && AppServices.Access.CanView(AlsoNeeds);

    /// <summary>An action that only opens something.</summary>
    public static ResourceAction Open(string text, string glyph, Action open) => new(text, glyph, () =>
    {
        open();
        return Task.CompletedTask;
    });

    /// <summary>An action that opens a page of the app.</summary>
    public static ResourceAction OpenPage(string text, string glyph, string tag, object? parameter = null) =>
        Open(text, glyph, () => App.NavigateTo(tag, parameter)) with { PageTag = tag };

    /// <summary>Whether it can run now, with the access level taken into account.</summary>
    public bool CanRun => IsEnabled && AppServices.Access.CanManage(Area) && AppServices.Access.CanManage(AlsoNeeds);

    /// <summary>Runs it. A failure it did not report itself is shown to the user.</summary>
    public async void Start()
    {
        try
        {
            await Run();
        }
        catch (Exception ex)
        {
            App.Log($"'{Text}' failed: {ex}");
            App.Notify(InfoBarSeverity.Error, $"{Text.TrimEnd('…')}: failed", ex.Message);
        }
    }
}

/// <summary>What can be done to a resource now: the obvious next step, if there is one, and everything else.</summary>
public sealed record ResourceActions(ResourceAction? Main, IReadOnlyList<ResourceAction> More)
{
    public static ResourceActions None { get; } = new(null, []);

    /// <summary>Everything in <see cref="More"/> as a menu, also for a right click.</summary>
    public MenuFlyout ToMenu()
    {
        var menu = new MenuFlyout();
        var startsGroup = false;
        foreach (var action in More)
        {
            startsGroup |= action.StartsGroup;
            if (!action.IsShown) continue;

            if (startsGroup && menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
            startsGroup = false;

            var item = new MenuFlyoutItem
            {
                Text = action.Text,
                Icon = action.Glyph.Length > 0 ? new FontIcon { Glyph = action.Glyph } : null,
                IsEnabled = action.CanRun,
            };
            if (action.Hint.Length > 0) ToolTipService.SetToolTip(item, action.Hint);
            item.Click += (_, _) => action.Start();
            menu.Items.Add(item);
        }

        return menu;
    }
}

/// <summary>
/// The actions of one resource: a button for the next step, and a menu for the rest. What the access level does
/// not allow is off.
/// </summary>
public sealed partial class ActionButtons : UserControl
{
    public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(
        nameof(Actions), typeof(ResourceActions), typeof(ActionButtons),
        new PropertyMetadata(null, (sender, _) => ((ActionButtons)sender).Render()));

    public ActionButtons()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            AppServices.Access.Changed += OnLevelChanged;
            Render();
        };
        Unloaded += (_, _) => AppServices.Access.Changed -= OnLevelChanged;
    }

    public ResourceActions? Actions { get => (ResourceActions?)GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }

    /// <summary>True where the button is the main one of the page or the pane.</summary>
    public bool IsMainAccent { get; set; }

    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(Render);

    private void Render()
    {
        var main = Actions?.Main is { IsShown: true } shown ? shown : null;

        MainButton.Visibility = Show.IfAny(main);
        if (main is not null)
        {
            MainButton.Content = main.Text;
            MainButton.IsEnabled = main.CanRun;
            MainButton.Style = (Style)Application.Current.Resources[IsMainAccent ? "AccentButtonStyle" : "DefaultButtonStyle"];
            ToolTipService.SetToolTip(MainButton, main.Hint.Length > 0 ? main.Hint : null);
        }

        MoreButton.Visibility = Show.If(Actions?.More.Any(a => a.IsShown) == true);
    }

    private void OnMainClick(object sender, RoutedEventArgs e) => Actions?.Main?.Start();

    private void OnMoreClick(object sender, RoutedEventArgs e) => Actions?.ToMenu().ShowAt(MoreButton);
}
