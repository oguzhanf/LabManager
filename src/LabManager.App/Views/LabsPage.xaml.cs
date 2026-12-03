using LabManager.App.ViewModels;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>Every lab, with its machines and an explicit health verdict.</summary>
public sealed partial class LabsPage : Page
{
    private readonly System.Collections.ObjectModel.ObservableCollection<LabListItem> _items = [];
    private readonly LabActions _actions;

    private CancellationTokenSource? _page;
    private bool _refreshing;
    private bool _refreshAgain;

    public LabsPage()
    {
        InitializeComponent();
        LabList.ItemsSource = _items;
        _actions = new LabActions(() => XamlRoot, Show, () => _page?.Token ?? CancellationToken.None, RefreshAsync);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _page = new CancellationTokenSource();
        App.Inventory.Changed += OnInventoryChanged;

        await RefreshAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        // Stop watching, and stop following jobs. The jobs themselves keep running:
        // they are detached processes whose log the Jobs page shows.
        App.Inventory.Changed -= OnInventoryChanged;
        _page?.Cancel();
    }

    private void OnInventoryChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () => await RefreshAsync());

    /// <summary>
    /// Reloads and merges into the existing rows, so expanded labs stay expanded and a
    /// lab with a job running keeps its progress display. A change that arrives while
    /// a load is running schedules one more load rather than being lost.
    /// </summary>
    private async Task RefreshAsync()
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }

        _refreshing = true;
        var token = _page?.Token ?? CancellationToken.None;

        try
        {
            do
            {
                _refreshAgain = false;

                var result = await App.Inventory.LoadAsync(token);
                var overview = await App.Inventory.AttachGuestAddressesAsync(result.Overview, token);

                if (token.IsCancellationRequested) return;

                Reconcile(overview.Labs);

                var needsAttention = overview.Labs.Count(l => l.Health != LabHealth.Healthy);
                SummaryText.Text = needsAttention == 0
                    ? $"{overview.Labs.Count} labs, all healthy"
                    : $"{overview.Labs.Count} labs, {needsAttention} need attention";

                if (result.HyperVError is not null)
                {
                    StatusBar.Severity = InfoBarSeverity.Warning;
                    StatusBar.Title = "Live state is unavailable";
                    StatusBar.Message = result.HyperVError +
                        " Machine state is shown as unknown rather than missing.";
                    StatusBar.IsOpen = true;
                }
                else if (StatusBar.Title == "Live state is unavailable")
                {
                    StatusBar.IsOpen = false;
                }
            }
            while (_refreshAgain && !token.IsCancellationRequested);
        }
        catch (OperationCanceledException)
        {
            // Navigated away.
        }
        catch (Exception ex)
        {
            App.Log($"Labs page failed: {ex}");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Could not read labs";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
        }
        finally
        {
            _refreshing = false;
            Busy.IsActive = false;
        }
    }

    private void Reconcile(IReadOnlyList<Core.Inventory.LabOverview> labs)
    {
        foreach (var gone in _items.Where(i => labs.All(l => l.Name != i.Name)).ToList())
            _items.Remove(gone);

        for (var index = 0; index < labs.Count; index++)
        {
            var incoming = labs[index];
            var existing = _items.FirstOrDefault(i => i.Name == incoming.Name);

            if (existing is null) _items.Insert(Math.Min(index, _items.Count), new LabListItem(incoming));
            else existing.Update(incoming);
        }
    }

    // ---- Buttons ----
    // The actions live in LabActions, shared with the lab detail page.

    private void OnOpenLabClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) App.NavigateTo("LabDetail", lab.Name);
    }

    private void OnModifyLabClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) App.NavigateTo("ModifyLab", lab.Name);
    }

    private async void OnStartLabClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) await _actions.StartLabAsync(lab);
    }

    private async void OnStopLabClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) await _actions.StopLabAsync(lab);
    }

    private async void OnInstallLabClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) await _actions.InstallLabAsync(lab);
    }

    private async void OnStartMachineClick(object sender, RoutedEventArgs e)
    {
        if (MachineOf(sender) is { } pair) await _actions.StartMachineAsync(pair.Lab, pair.Machine);
    }

    private async void OnStopMachineClick(object sender, RoutedEventArgs e)
    {
        if (MachineOf(sender) is { } pair) await _actions.StopMachineAsync(pair.Lab, pair.Machine);
    }

    private async void OnRemoveMachineClick(object sender, RoutedEventArgs e)
    {
        if (MachineOf(sender) is { } pair) await _actions.RemoveMachineAsync(pair.Lab, pair.Machine);
    }

    private async void OnRemoveLabClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) await _actions.RemoveLabAsync(lab);
    }

    private async void OnDeleteDefinitionClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) await _actions.DeleteDefinitionAsync(lab);
    }

    private async void OnCheckpointClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) await _actions.CheckpointAsync(lab);
    }

    private async void OnRestoreCheckpointClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) await _actions.RestoreCheckpointAsync(lab);
    }

    private async void OnRemoveCheckpointClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) await _actions.RemoveCheckpointAsync(lab);
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } lab) await _actions.ExportAsync(lab);
    }

    private static LabListItem? ItemOf(object sender) =>
        sender is Button { Tag: LabListItem item } ? item
        : sender is HyperlinkButton { Tag: LabListItem linked } ? linked
        : null;

    private (LabListItem Lab, LabMachineItem Machine)? MachineOf(object sender)
    {
        if (sender is not Button { Tag: LabMachineItem machine }) return null;

        var lab = _items.FirstOrDefault(i => i.Machines.Contains(machine));
        return lab is null ? null : (lab, machine);
    }

    private void Show(InfoBarSeverity severity, string title, string message)
    {
        StatusBar.Severity = severity;
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }
}
