using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// The networking of this host: what there is, who uses it, and every change to it.
///
/// The parameter selects an item by its key ("nat:LabManager-NAT") or a switch by its name. "new:network" and the
/// other words of <see cref="NetworkActions.FindNew"/> open the form for something new.
/// </summary>
public sealed partial class NetworksPage : Page
{
    private const string New = "new:";

    private readonly NetworkActions _actions;
    private readonly ObservableCollection<NetworkGroup> _groups = [];

    /// <summary>The selected item of the tab that is open.</summary>
    private string? _selectedId;

    private string? _wanted;
    private bool _isSyncing;

    public NetworksPage()
    {
        _actions = new NetworkActions(() => XamlRoot);
        InitializeComponent();

        Groups.Source = _groups;
        foreach (var tab in NetworkEntries.Tabs) TabBar.Items.Add(new SelectorBarItem { Text = tab.Title });
        TabBar.SelectedItem = TabBar.Items[0];
        Loaded += (_, _) => StartNew();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _wanted = e.Parameter as string;
        NetworkMonitor.Shared.Updated += Render;
        AppServices.Access.Changed += OnLevelChanged;
        NetworkMonitor.Shared.Open();
        Render();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        NetworkMonitor.Shared.Updated -= Render;
        AppServices.Access.Changed -= OnLevelChanged;
    }

    private void Render()
    {
        if (NetworkMonitor.Shared.Current is not { } state)
        {
            Header.IsBusy = NetworkMonitor.Shared.Error is null;
            return;
        }

        var now = state.Overview.Network;
        var entries = NetworkEntries.Tabs.Select(t => t.List(state, _actions).ToList()).ToList();

        Header.IsBusy = false;
        Header.Summary = Summarize(state);
        ShowHealth(state.Findings);
        NewActions.Actions = _actions.New(now);
        for (var i = 0; i < entries.Count; i++)
        {
            var tab = NetworkEntries.Tabs[i];
            TabBar.Items[i].Text = $"{tab.Title} ({(entries[i].Count == 0 && !now.Knows(tab.Parts) ? "?" : entries[i].Count)})";
        }

        if (_wanted is not null && !_wanted.StartsWith(New, StringComparison.Ordinal)) SelectWanted(entries);
        StartNew();

        var at = Math.Max(0, TabBar.Items.IndexOf(TabBar.SelectedItem));
        ShowTab(NetworkEntries.Tabs[at], entries[at], now);

        // Something that was deleted closes its pane.
        var selected = entries[at].FirstOrDefault(e => e.Id == _selectedId);
        Side.IsOpen = selected is not null;
        if (selected is not null) NetworkView.Show(selected, _actions);
        else _selectedId = null;
    }

    private static string Summarize(NetworkState state)
    {
        var now = state.Overview.Network;
        var nat = now.NatNetworks.Count == 0 ? (now.Knows(HostNetworkParts.Nat) ? "no NAT" : "") : "NAT for " + string.Join(", ", now.NatNetworks.Select(n => n.Range?.ToString() ?? n.Name));
        var free = state.Addresses.FindFreeOnHost() is { } next ? $"next free network {next}" : "no free network left";

        return string.Join(", ", new[] { Format.Count(now.Switches.Count, "virtual switch", "virtual switches"), nat, free }.Where(t => t.Length > 0));
    }

    private void ShowHealth(IReadOnlyList<NetworkFinding> findings)
    {
        var problems = findings.Count(f => f.Severity == FindingSeverity.Problem);
        var warnings = findings.Count(f => f.Severity == FindingSeverity.Warning);

        HealthLink.Visibility = Show.If(problems + warnings > 0);
        HealthPill.Look = problems > 0
            ? new StatusLook(StatusKind.Critical, Format.Count(problems, "problem"))
            : new StatusLook(StatusKind.Caution, Format.Count(warnings, "warning"));
    }

    private void SelectWanted(IReadOnlyList<List<NetworkEntry>> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].FirstOrDefault(e => e.IsNamed(_wanted!)) is not { } found) continue;

            _isSyncing = true;
            TabBar.SelectedItem = TabBar.Items[i];
            _isSyncing = false;
            _selectedId = found.Id;
            break;
        }

        _wanted = null;
    }

    /// <summary>Opens the form the search box asked for, once there is a page to show it on and a host to plan for.</summary>
    private void StartNew()
    {
        if (!IsLoaded || _wanted?.StartsWith(New, StringComparison.Ordinal) != true || NetworkMonitor.Shared.Current is not { } state) return;

        var action = _actions.FindNew(_wanted[New.Length..], state.Overview.Network);
        _wanted = null;

        if (action is { CanRun: true }) action.Start();
        else if (action is not null) App.Notify(InfoBarSeverity.Warning, $"{action.Text.TrimEnd('…')}: not possible now", action.Hint);
    }

    private void ShowTab(NetworkTab tab, IReadOnlyList<NetworkEntry> entries, HostNetwork now)
    {
        var groups = entries.GroupBy(e => e.Group ?? (e.Lock is null ? "" : tab.Others)).OrderBy(g => g.Key.Length > 0).ToList();
        var problem = now.FindProblem(tab.Parts);

        // Filling the list must not look like the user selecting something.
        _isSyncing = true;
        _groups.Sync(groups, (group, data) => group.Title == data.Key, data => new NetworkGroup(data.Key, data), (group, data) => group.Update(data));
        var selected = _groups.SelectMany(g => g).FirstOrDefault(i => i.Entry.Id == _selectedId);
        if (!ReferenceEquals(ItemList.SelectedItem, selected))
        {
            ItemList.SelectedItem = selected;
            if (selected is not null) ItemList.ScrollIntoView(selected);
        }
        _isSyncing = false;

        MissingBar.Message = problem ?? "";
        MissingBar.IsOpen = problem is not null && entries.Count > 0;

        Nothing.Visibility = Show.If(entries.Count == 0);
        if (entries.Count > 0) return;

        var obstacle = tab.FindObstacle?.Invoke(now);
        Nothing.Title = problem is null ? tab.Empty.Title : "This could not be read";
        Nothing.Message = problem ?? obstacle ?? tab.Empty.Message;
        NothingActions.Actions = problem is null && obstacle is null && tab.Create?.Invoke(_actions, now) is { } create ? new ResourceActions(create, []) : null;
    }

    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(Render);

    private void OnHealthClick(object sender, RoutedEventArgs e) => App.NavigateTo("NetworkHealth");

    private void OnItemSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing) return;

        _selectedId = (ItemList.SelectedItem as NetworkItem)?.Entry.Id;
        Render();
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isSyncing) return;

        _selectedId = null;
        Render();
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        _selectedId = null;
        Render();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await NetworkMonitor.Shared.RefreshAsync();
        Header.IsBusy = false;
    }
}