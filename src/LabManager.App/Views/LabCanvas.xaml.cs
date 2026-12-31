using LabManager.App.Design;
using LabManager.App.ViewModels;
using LabManager.Core.Builder;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace LabManager.App.Views;

/// <summary>
/// The lab as a picture: a box for each network with its machines in it. Parts of the palette and machines are dropped here,
/// and a click selects.
/// </summary>
public sealed partial class LabCanvas : UserControl
{
    private static readonly int[] CopyCounts = [1, 2, 3, 5, 10];

    // How somebody likes the picture stays while the app runs.
    private static bool _isCompact;
    private static bool _isInRows;

    /// <summary>What is shown: the box of each network, and the cards in all of them.</summary>
    private readonly List<(Border Box, NetworkDraft Network)> _boxes = [];
    private readonly List<LabMachineCard> _cards = [];

    private NewLabViewModel? _model;
    private PointerDragController? _drag;
    private Action<Action> _run = action => action();

    /// <summary>What was selected when the picture was last drawn.</summary>
    private HashSet<object> _selected = [];

    /// <summary>Whether the user is selecting something here, where it is in view already.</summary>
    private bool _isSelecting;

    public LabCanvas()
    {
        InitializeComponent();
        Starters.ItemsSource = LabStarters.All;
        (CompactItem.IsChecked, RowItem.IsChecked) = (_isCompact, _isInRows);

        foreach (var count in CopyCounts)
        {
            var item = new MenuFlyoutItem { Text = Format.Count(count, "copy", "copies") };
            item.Click += (_, _) => _run(() => _model?.Edit(() => _model.Copy(count)));
            CopyMenu.Items.Add(item);
        }
    }

    /// <summary>Raised when the user wants to see the palette, or the pane again.</summary>
    public event Action<bool>? PaletteRequested;

    /// <summary>Whether the palette needs a button here, because it has no place of its own.</summary>
    public bool HasPaletteButton { set => PaletteToggle.Visibility = Show.If(value); }

    public bool IsPaletteShown { set => PaletteToggle.IsChecked = value; }

    internal void Attach(NewLabViewModel model, PointerDragController drag, Action<Action> run)
    {
        (_model, _drag, _run) = (model, drag, run);
        Surface.Tag = SiteFor(null);
    }

    public void Render()
    {
        if (_model is not { } model) return;

        // The cards are made anew, so the one with the focus has to give it to its successor.
        var focused = XamlRoot is null ? null : (FocusManager.GetFocusedElement(XamlRoot) as LabMachineCard)?.Machine.Id;

        var draft = model.Draft;
        EmptyPanel.Visibility = Show.If(draft.Machines.Count == 0 && draft.Networks.Count == 0 && !model.IsModify);
        Scroll.Visibility = Show.If(EmptyPanel.Visibility == Visibility.Collapsed);
        Scroll.HorizontalScrollMode = _isInRows ? ScrollMode.Auto : ScrollMode.Disabled;
        Scroll.HorizontalScrollBarVisibility = _isInRows ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;

        Boxes.Children.Clear();
        _boxes.Clear();
        _cards.Clear();
        var shown = new HashSet<MachineDraft>();
        foreach (var network in draft.Networks)
        {
            // A machine on several networks is drawn in the first one, and the others name it.
            var members = draft.Machines.Where(m => m.Nics.Any(n => n.Network.Equals(network.Name, StringComparison.OrdinalIgnoreCase))).ToList();
            var here = members.Where(shown.Add).ToList();
            Boxes.Children.Add(BoxFor(network, here, [.. members.Except(here)]));
        }

        var loose = draft.Machines.Where(m => !shown.Contains(m)).ToList();
        if (loose.Count > 0) Boxes.Children.Add(BoxFor(null, loose, []));

        ShowSelection();
        if (focused is not null) _cards.FirstOrDefault(c => c.Machine.Id == focused)?.Focus(FocusState.Programmatic);
    }

    /// <summary>Marks what is selected and leaves the rest as it is. A drag also selects, and it ends when its card is replaced.</summary>
    public void ShowSelection()
    {
        if (_model is not { } model) return;

        foreach (var card in _cards) card.IsSelected = model.IsSelected(card.Machine);
        foreach (var (box, network) in _boxes)
            box.Style = (Style)Resources[IsSelected(network) ? "SelectedBoxStyle" : "BoxStyle"];

        var machines = model.SelectedMachines;
        CopyButton.IsEnabled = machines.Any(m => !model.IsLocked(m));
        RemoveButton.IsEnabled = machines.Count > 0 || (model.SelectedNetwork is not null && !model.IsModify);
        ResetButton.Visibility = Show.If(model.IsModify);
        ResetButton.IsEnabled = model.Plan?.HasChanges == true;

        HashSet<object> selected = [.. machines, .. _boxes.Where(b => IsSelected(b.Network)).Select(b => b.Network)];
        if (selected.Count > 0 && FindSelected() is null) return; // Just added. Its card comes when the whole picture is drawn.
        if (selected.Count > 0 && !_isSelecting && !selected.SetEquals(_selected)) Reveal();
        _selected = selected;
    }

    private bool IsSelected(NetworkDraft network) => network.Name.Equals(_model!.SelectedNetwork, StringComparison.OrdinalIgnoreCase);

    private FrameworkElement? FindSelected() =>
        (FrameworkElement?)_cards.FirstOrDefault(c => _model!.IsSelected(c.Machine)) ?? _boxes.FirstOrDefault(b => IsSelected(b.Network)).Box;

    /// <summary>Scrolls to what is selected as soon as the picture is laid out. It can be drawn once more until then.</summary>
    private void Reveal() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _run(() =>
    {
        if (FindSelected() is { IsLoaded: true } part) part.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    }));

    /// <summary>Selects a machine that is under the pointer or has the focus.</summary>
    private void SelectHere(MachineDraft machine, bool toggles = false)
    {
        _isSelecting = true;
        if (toggles) _model!.Toggle(machine);
        else _model!.Select(machine);
        _isSelecting = false;
    }

    // ---- Networks ----

    /// <param name="network">Null for the machines without one.</param>
    /// <param name="alsoHere">Machines that are drawn in another network.</param>
    private Border BoxFor(NetworkDraft? network, IReadOnlyList<MachineDraft> machines, IReadOnlyList<MachineDraft> alsoHere)
    {
        var model = _model!;
        var content = new StackPanel { Spacing = 10, Children = { HeadingFor(network, model) } };

        if (machines.Count > 0) content.Children.Add(GridFor(machines));
        else content.Children.Add(Caption(alsoHere.Count > 0 ? "" : "Drop machines, systems or roles here."));
        if (alsoHere.Count > 0) content.Children.Add(Caption($"Also in this network: {string.Join(", ", alsoHere.Select(m => m.Name))}"));

        var box = new Border { Child = content, Style = (Style)Resources["LooseBoxStyle"], Tag = SiteFor(network) };
        if (network is not null)
        {
            _boxes.Add((box, network));
            AutomationProperties.SetName(box, $"Network {network.Name}, {Format.Count(machines.Count, "machine")}");
            box.Tapped += (_, e) =>
            {
                e.Handled = true;
                _isSelecting = true;
                _run(() => model.SelectNetwork(network.Name));
                _isSelecting = false;
            };
        }

        return box;
    }

    private StackPanel HeadingFor(NetworkDraft? network, NewLabViewModel model)
    {
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(new FontIcon { Glyph = network is null ? "\uE7BA" : "\uE968", Style = (Style)Resources["BoxIconStyle"] });
        heading.Children.Add(new TextBlock { Text = network?.Name ?? "Not in a network", Style = StyleOf("LmStrongStyle") });
        if (network is null) return heading;

        var kind = model.IsAzure ? "" : network.IsExisting && !model.IsModify ? $"{network.SwitchType} switch of this host" : $"{network.SwitchType}";
        var facts = Caption(string.Join("  ·  ", new[] { kind, network.AddressSpace, model.Draft.FindSwitch(network.Name)?.Gateway is null ? "" : "NAT" }.Where(t => t.Length > 0)));
        facts.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Add(facts);

        if (model.Issues.Where(i => i.Subject == network.Name).Select(i => (IssueSeverity?)i.Severity).Max() is { } worst)
            heading.Children.Add(new StatusPill { IsQuiet = true, Look = new StatusLook(worst == IssueSeverity.Error ? StatusKind.Critical : StatusKind.Caution, "") });
        return heading;
    }

    // ---- Machines ----

    private Panel GridFor(IReadOnlyList<MachineDraft> machines)
    {
        Panel grid = _isInRows ? new StackPanel { Orientation = Orientation.Horizontal } : new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 212, ItemHeight = _isCompact ? 68 : 114 };
        foreach (var machine in machines) grid.Children.Add(CardFor(machine));
        return grid;
    }

    private LabMachineCard CardFor(MachineDraft machine)
    {
        var model = _model!;
        var card = new LabMachineCard(model, machine, _isCompact);
        _cards.Add(card);
        card.Tapped += (_, e) =>
        {
            e.Handled = true;
            _run(() => Choose(machine));
        };
        card.Chosen += () => _run(() => Choose(machine));
        card.RemoveRequested += () => _run(() => model.Edit(() =>
        {
            if (!model.IsSelected(machine)) SelectHere(machine);
            model.RemoveSelected();
        }));
        card.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            if (!model.IsSelected(machine)) SelectHere(machine);
            var menu = new ResourceActions(null,
            [
                .. model.IsLocked(machine) ? [] : new[] { ResourceAction.Open("Copy", "\uE8C8", () => _run(() => model.Edit(() => model.Copy(1)))) },
                ResourceAction.Open("Remove", "\uE74D", () => _run(() => model.Edit(model.RemoveSelected))),
            ]).ToMenu();
            if (e.TryGetPosition(card, out var position)) menu.ShowAt(card, position);
            else menu.ShowAt(card);
        };

        // A machine the lab already has stays where it is, with the roles it has.
        if (model.IsLocked(machine)) return card;

        card.Site = new DropSite(p => p is PalettePart { Kind: PartKind.Role }, p => ((PalettePart)p).Give(machine));
        _drag?.Attach(card, () =>
        {
            if (!model.IsSelected(machine)) SelectHere(machine);
            var moved = model.SelectedMachines.Where(m => !model.IsLocked(m)).ToList();
            return (moved, moved is [var one] ? one.Name : Format.Count(moved.Count, "machine"));
        });
        return card;
    }

    private void Choose(MachineDraft machine) =>
        SelectHere(machine, toggles: InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down));

    // ---- Dropping ----

    /// <summary>What a network takes, or the lab around the networks.</summary>
    private DropSite SiteFor(NetworkDraft? network) => new(
        payload => payload is PalettePart part ? part.Kind != PartKind.Network || network is null : payload is IReadOnlyList<MachineDraft>,
        payload =>
        {
            if (payload is PalettePart part)
            {
                // Beside all machines, a role is for a new one and not for those that happen to be selected.
                if (network is null && part.Kind == PartKind.Role) _model!.ClearSelection();
                part.Add(network?.Name);
                return;
            }

            _model!.Edit(() =>
            {
                foreach (var machine in (IReadOnlyList<MachineDraft>)payload)
                    if (network is null) machine.Nics.Clear();
                    else _model.Draft.AttachToNetwork(machine, network.Name);
            });
        });

    // ---- Clicks ----

    private void OnSurfaceTapped(object sender, TappedRoutedEventArgs e) => _run(() => _model?.ClearSelection());

    private void OnPaletteClick(object sender, RoutedEventArgs e) => PaletteRequested?.Invoke(PaletteToggle.IsChecked == true);

    private void OnRemoveClick(object sender, RoutedEventArgs e) => _run(() => _model?.Edit(_model.RemoveSelected));

    private void OnResetClick(object sender, RoutedEventArgs e) => _run(() => _model?.Edit(_model.ResetModification));

    private void OnViewClick(object sender, RoutedEventArgs e)
    {
        (_isCompact, _isInRows) = (CompactItem.IsChecked, RowItem.IsChecked);
        Render();
    }

    private void OnStarterClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is LabStarter starter) _run(() => _model?.Edit(() => _model.Begin(starter)));
    }

    private static TextBlock Caption(string text) => new() { Text = text, Style = StyleOf("LmCaptionStyle"), Visibility = Show.IfText(text) };

    private static Style StyleOf(string key) => (Style)Application.Current.Resources[key];
}
