using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.HyperV;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Every VM on the host, whether or not AutomatedLab created it. Unmanaged
/// machines are shown rather than hidden, so orphans and hand-built VMs are
/// visible.
/// </summary>
public sealed partial class MachinesPage : Page
{
    private IReadOnlyList<MachineListItem> _all = [];
    private HostOverview _overview = new();
    private IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> _guests =
        new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>();

    private MachineDetailPane? _pane;
    private string? _selectedKey;
    private bool _suppressSelection;

    public MachinesPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _pane = new MachineDetailPane(RefreshAsync, () => _overview.Switches);
        DetailHost.Child = _pane;
        await _pane.ShowAsync(null);

        App.Inventory.Changed += OnInventoryChanged;
        await LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        App.Inventory.Changed -= OnInventoryChanged;
    }

    private bool _liveRefreshing;
    private bool _liveRefreshAgain;

    private void OnInventoryChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () => await LiveRefreshAsync());

    /// <summary>
    /// Refreshes the list in place. The selection is kept by identity key, and the detail pane
    /// is rebuilt only when the selected VM's state changed, so a form being edited is not lost.
    /// A change that arrives during a load schedules one more load.
    /// </summary>
    private async Task LiveRefreshAsync()
    {
        if (_liveRefreshing)
        {
            _liveRefreshAgain = true;
            return;
        }

        _liveRefreshing = true;
        try
        {
            do
            {
                _liveRefreshAgain = false;
                var before = _all.FirstOrDefault(m => m.Source.IdentityKey == _selectedKey)?.Source.State;

                await LoadAsync();

                var current = _all.FirstOrDefault(m => m.Source.IdentityKey == _selectedKey);
                if (_pane is not null && current is not null && before is not null && current.Source.State != before)
                    await _pane.ShowAsync(current.Source);
            }
            while (_liveRefreshAgain);
        }
        catch (Exception ex)
        {
            App.Log($"Machines live refresh failed: {ex}");
        }
        finally
        {
            _liveRefreshing = false;
        }
    }

    /// <summary>
    /// Loads machines and paints them at once. Guest addresses cost about three
    /// seconds, so they are fetched afterwards and merged in; the list never waits
    /// for them, and a failure is reported instead of silently leaving blanks.
    /// </summary>
    private async Task LoadAsync()
    {
        Busy.IsActive = true;

        try
        {
            var result = await App.Inventory.LoadAsync();

            // Reuse the last known guest addresses so a refresh does not blank the column.
            _overview = GuestAddressAttacher.Attach(result.Overview, _guests);
            Paint();

            if (result.HyperVError is not null)
            {
                StatusBar.Severity = InfoBarSeverity.Warning;
                StatusBar.Title = "Could not read Hyper-V";
                StatusBar.Message = result.HyperVError;
                StatusBar.IsOpen = true;
            }
            else
            {
                StatusBar.IsOpen = false;
            }

            _ = LoadGuestAddressesAsync();
        }
        catch (Exception ex)
        {
            App.Log($"Machines page failed: {ex}");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Could not read machines";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
        }
        finally
        {
            Busy.IsActive = false;
        }
    }

    private async Task LoadGuestAddressesAsync()
    {
        try
        {
            _guests = await Task.Run(() => HyperVHost.Inventory.GetGuestIpAddressesByAdapter());
            _overview = GuestAddressAttacher.Attach(_overview, _guests);
            Paint();
        }
        catch (Exception ex)
        {
            App.Log($"Guest address query failed: {ex}");
            StatusBar.Severity = InfoBarSeverity.Warning;
            StatusBar.Title = "Guest addresses are unavailable";
            StatusBar.Message = $"Machines are shown without live addresses. {ex.Message}";
            StatusBar.IsOpen = true;
        }
    }

    /// <summary>Called by the detail pane after an operation: reload, repaint, and re-show the same VM.</summary>
    private async Task RefreshAsync()
    {
        await LoadAsync();

        var current = _all.FirstOrDefault(m => m.Source.IdentityKey == _selectedKey);
        if (_pane is not null) await _pane.ShowAsync(current?.Source);
    }

    private void Paint()
    {
        _all = _overview.DistinctMachines
            .OrderBy(m => m.LabName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => new MachineListItem(m))
            .ToList();

        var unmanaged = _overview.UnmanagedMachines.Count;
        var missing = _all.Count(m => m.Source.IsMissing);

        SummaryText.Text =
            $"{_all.Count} machines  •  {_all.Count(m => m.Source.State == VmState.Running)} running" +
            $"  •  {unmanaged} unmanaged  •  {missing} defined but not deployed";

        ApplyFilter();
    }

    private async void OnMachineSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection || _pane is null) return;

        var item = MachineList.SelectedItem as MachineListItem;
        if (item is null && _selectedKey is not null && e.RemovedItems.Count == 0) return;

        _selectedKey = item?.Source.IdentityKey;

        try
        {
            await _pane.ShowAsync(item?.Source);
        }
        catch (Exception ex)
        {
            App.Log($"Machine detail failed: {ex}");
        }
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnScopeChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (_all.Count == 0) return;

        var scoped = ScopeBox.SelectedIndex switch
        {
            1 => _all.Where(m => m.Source.IsLabManaged),
            2 => _all.Where(m => m.Source.IsUnmanaged),
            3 => _all.Where(m => m.Source.State == VmState.Running),
            4 => _all.Where(m => m.Source.IsMissing),
            _ => _all,
        };

        var text = FilterBox.Text.Trim();
        if (text.Length > 0)
            scoped = scoped.Where(m => Matches(m.Source, text));

        var shown = scoped.ToList();

        // Rebinding the list must not look like the user picking another machine.
        _suppressSelection = true;
        try
        {
            MachineList.ItemsSource = shown;
            MachineList.SelectedItem = shown.FirstOrDefault(m => m.Source.IdentityKey == _selectedKey);
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private static bool Matches(MachineOverview machine, string text) =>
        machine.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
        || machine.LabName.Contains(text, StringComparison.OrdinalIgnoreCase)
        || machine.RoleNames.Any(r => r.Contains(text, StringComparison.OrdinalIgnoreCase))
        || (machine.DisplayIpAddress?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);
}
