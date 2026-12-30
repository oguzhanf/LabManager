using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Every machine on this host, whether a lab created it or not, the machines of labs in Azure, and those that a lab only
/// defines. The parameter is the name of a machine to select.
/// </summary>
public sealed partial class MachinesPage : Page
{
    private sealed record Scope(string Title, Func<MachineOverview, bool> Includes, string Empty);

    private static readonly IReadOnlyList<Scope> Scopes =
    [
        new("All", _ => true, "No machine yet"),
        new("Running", m => m.State == VmState.Running, "No machine is running"),
        new("In a lab", m => m.IsLabManaged, "No machine belongs to a lab"),
        new("In no lab", m => m.IsUnmanaged, "Every machine belongs to a lab"),
        new("Not deployed", m => m.IsMissing, "Every machine that a lab defines is deployed"),
    ];

    private readonly ObservableCollection<MachineItem> _machines = [];

    /// <summary>The selected machine. It stays selected while a filter hides it.</summary>
    private string? _selectedKey;

    private string? _wanted;
    private bool _isSyncing;

    public MachinesPage()
    {
        InitializeComponent();
        MachineList.ItemsSource = _machines;
        foreach (var scope in Scopes) ScopeBar.Items.Add(new SelectorBarItem { Text = scope.Title });
        ScopeBar.SelectedItem = ScopeBar.Items[0];
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _wanted = e.Parameter as string;
        App.Host.Updated += Render;
        MachineActions.WorkChanged += RefreshRows;
        AppServices.Access.Changed += OnLevelChanged;
        Render();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        App.Host.Updated -= Render;
        MachineActions.WorkChanged -= RefreshRows;
        AppServices.Access.Changed -= OnLevelChanged;
    }

    private Scope Selected => Scopes[Math.Max(0, ScopeBar.Items.IndexOf(ScopeBar.SelectedItem))];

    private void Render()
    {
        if (App.Host.Current is not { } host) return;

        var all = host.DistinctMachines
            .OrderBy(m => m.LabName.Length == 0).ThenBy(m => m.LabName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = 0; i < Scopes.Count; i++) ScopeBar.Items[i].Text = $"{Scopes[i].Title} ({all.Count(Scopes[i].Includes)})";

        Header.IsBusy = false;
        Header.Summary = $"{Format.Count(all.Count, "machine")}, {all.Count(m => m.State == VmState.Running)} running";
        AzureNotice.IsNeeded = all.Any(m => m.Platform == LabPlatform.Azure);

        if (_wanted is not null)
        {
            _selectedKey = all.FirstOrDefault(m => m.Name.Equals(_wanted, StringComparison.OrdinalIgnoreCase))?.IdentityKey;
            _wanted = null;
        }

        var text = FilterBox.Text.Trim();
        var shown = all.Where(m => Selected.Includes(m) && Matches(m, text)).ToList();

        // Filling the list must not look like the user selecting another machine.
        _isSyncing = true;
        _machines.Sync(shown, MachineItem.IsSame,
            m => new MachineItem(m, machine => MachineActions.For(machine, () => XamlRoot), isInsideLab: false), (item, m) => item.Update(m));
        var selected = _machines.FirstOrDefault(m => m.Source.IdentityKey == _selectedKey);
        if (!ReferenceEquals(MachineList.SelectedItem, selected))
        {
            MachineList.SelectedItem = selected;
            if (selected is not null) MachineList.ScrollIntoView(selected);
        }
        _isSyncing = false;

        Nothing.Visibility = Show.If(shown.Count == 0);
        Nothing.Title = text.Length > 0 && all.Any(Selected.Includes) ? $"Nothing matches '{text}'" : Selected.Empty;

        // A machine that was deleted closes its pane.
        var current = all.FirstOrDefault(m => m.IdentityKey == _selectedKey);
        Side.IsOpen = current is not null;
        if (current is not null) MachineView.Show(current);
        else _selectedKey = null;
    }

    private void RefreshRows()
    {
        foreach (var machine in _machines) machine.Update(machine.Source);
    }

    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(RefreshRows);

    private static bool Matches(MachineOverview machine, string text) =>
        text.Length == 0
        || machine.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
        || machine.LabName.Contains(text, StringComparison.OrdinalIgnoreCase)
        || machine.RoleNames.Any(r => r.Contains(text, StringComparison.OrdinalIgnoreCase))
        || machine.DisplayIpAddress?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;

    private void OnMachineSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing) return;

        _selectedKey = (MachineList.SelectedItem as MachineItem)?.Source.IdentityKey;
        Render();
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        _selectedKey = null;
        Render();
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => Render();

    private void OnScopeChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => Render();

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await App.Host.RefreshAllAsync();
        Header.IsBusy = false;
    }
}
