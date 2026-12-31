using LabManager.App.Design;
using LabManager.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>What a lab can be built from: machines, systems, networks and roles.</summary>
public sealed partial class LabPalette : UserControl
{
    /// <summary>Which groups the user has opened or closed, while no filter opens them all.</summary>
    private readonly Dictionary<string, bool> _open = [];

    private NewLabViewModel? _model;
    private PointerDragController? _drag;
    private Action<Action> _run = action => action();
    private IReadOnlyList<PaletteGroup> _shown = [];
    private bool _isFiltered;

    public LabPalette() => InitializeComponent();

    /// <param name="run">Runs a click and shows what went wrong.</param>
    internal void Attach(NewLabViewModel model, PointerDragController drag, Action<Action> run) => (_model, _drag, _run) = (model, drag, run);

    /// <summary>Shows what there is now. The parts do not depend on the draft, so an edit needs no call.</summary>
    public void Render()
    {
        if (_model is null) return;

        var filter = FilterBox.Text.Trim();
        var groups = PaletteGroup.Create(_model, filter);

        // New elements for the same parts would slide every group open again, and end a drag that began at one of them.
        if (_isFiltered == filter.Length > 0 && groups.Count == _shown.Count && groups.Zip(_shown).All(g => g.First.IsLike(g.Second))) return;

        if (!_isFiltered)
            foreach (var group in _shown) _open[group.Title] = group.IsOpen;

        _isFiltered = filter.Length > 0;
        _shown = groups;
        if (!_isFiltered)
            foreach (var group in _shown) group.IsOpen = _open.GetValueOrDefault(group.Title, group.IsOpen);

        Groups.ItemsSource = _shown;
        NothingText.Visibility = Show.If(_shown.Count == 0);
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => Render();

    private void OnPartLoaded(object sender, RoutedEventArgs e)
    {
        // An element that is shown again is loaded again.
        if (sender is not Grid { Tag: PalettePart part, ManipulationMode: not Microsoft.UI.Xaml.Input.ManipulationModes.None } row) return;
        _drag?.Attach(row, () => (part, part.Title));
    }

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is PalettePart part) _run(() => part.Add(null));
    }
}
