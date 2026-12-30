using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.ViewModels;
using LabManager.Azure.Arm;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// The list of an Azure page, with tabs when there is more than one kind of thing, and the pane beside it. The page hands
/// over what there is, as often as it likes; the selection and the scroll position stay.
/// </summary>
public sealed partial class AzureList : UserControl
{
    private readonly ObservableCollection<AzureGroup> _groups = [];
    private IReadOnlyList<AzureTab> _tabs = [];

    /// <summary>The selected item of the tab that is open.</summary>
    private string? _selectedId;

    private string? _wanted;
    private bool _isSyncing;

    public AzureList()
    {
        InitializeComponent();
        Groups.Source = _groups;
    }

    /// <summary>What a screen reader calls the list.</summary>
    public string Title { set => AutomationProperties.SetName(ItemList, value); }

    /// <summary>The sign on an empty list.</summary>
    public string Glyph { set => Nothing.Glyph = value; }

    /// <summary>The selected resource, or null.</summary>
    public string? SelectedId => _selectedId;

    /// <summary>The user selected something else. The page can load more about it and show the tabs again.</summary>
    public event Action? SelectionChanged;

    /// <summary>Selects a resource, or the one it is a part of, as soon as it is in the list.</summary>
    public void Select(string? id) => _wanted = id;

    internal void Show(IReadOnlyList<AzureTab> tabs)
    {
        _tabs = tabs;

        _isSyncing = true;
        while (TabBar.Items.Count < tabs.Count) TabBar.Items.Add(new SelectorBarItem());
        for (var i = 0; i < tabs.Count; i++) TabBar.Items[i].Text = $"{tabs[i].Title} ({tabs[i].Entries.Count})";
        TabBar.SelectedItem ??= TabBar.Items[0];
        TabBar.Visibility = Design.Show.If(tabs.Count > 1);

        if (_wanted is not null && tabs.Select((t, i) => (Tab: i, Entry: t.Entries.FirstOrDefault(e => e.Holds(_wanted)))).FirstOrDefault(f => f.Entry is not null) is { Entry: { } found } match)
        {
            TabBar.SelectedItem = TabBar.Items[match.Tab];
            _selectedId = found.Id;
            _wanted = null;
        }
        _isSyncing = false;

        Render();
    }

    private void Render()
    {
        if (_tabs.Count == 0) return;
        var tab = _tabs[Math.Max(0, TabBar.Items.IndexOf(TabBar.SelectedItem))];

        // Filling the list must not look like the user selecting something.
        _isSyncing = true;
        _groups.Sync(tab.Entries.GroupBy(e => e.Group).ToList(), (group, data) => group.Title == data.Key, data => new AzureGroup(data.Key, data), (group, data) => group.Update(data));
        var item = _groups.SelectMany(g => g).FirstOrDefault(i => ArmId.Same(i.Entry.Id, _selectedId));
        if (!ReferenceEquals(ItemList.SelectedItem, item))
        {
            ItemList.SelectedItem = item;
            if (item is not null) ItemList.ScrollIntoView(item);
        }
        _isSyncing = false;

        Nothing.Visibility = Design.Show.If(tab.Entries.Count == 0);
        (Nothing.Title, Nothing.Message) = tab.Empty;
        NothingActions.Actions = tab.Create is { } create ? new ResourceActions(create, []) : null;

        // Something that was deleted closes its pane.
        Side.IsOpen = item is not null;
        if (item is not null) Detail.Show(item.Entry);
        else _selectedId = null;
    }

    private void Choose(AzureItem? item)
    {
        _selectedId = item?.Entry.Id;
        Render();
        SelectionChanged?.Invoke();
    }

    private void OnItemSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_isSyncing) Choose(ItemList.SelectedItem as AzureItem);
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_isSyncing) Choose(null);
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Choose(null);
}
