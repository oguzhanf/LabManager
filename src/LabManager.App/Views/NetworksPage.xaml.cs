using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.HyperV;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Host virtual switches and the lab networks that map onto them. Attaching a lab
/// to a switch that already exists is a primary workflow, so the switches a new
/// lab could reuse are listed first.
/// </summary>
public sealed partial class NetworksPage : Page
{
    private HostOverview _overview = new();

    public NetworksPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        App.Inventory.Changed += OnInventoryChanged;
        await LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        App.Inventory.Changed -= OnInventoryChanged;
    }

    private bool _loading;
    private bool _loadAgain;

    private void OnInventoryChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () => await LoadAsync());

    /// <summary>Reloads in place. A change that arrives during a load schedules one more load.</summary>
    private async Task LoadAsync()
    {
        if (_loading)
        {
            _loadAgain = true;
            return;
        }

        _loading = true;
        try
        {
            do
            {
                _loadAgain = false;
                await LoadOnceAsync();
            }
            while (_loadAgain);
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task LoadOnceAsync()
    {
        try
        {
            var result = await App.Inventory.LoadAsync();
            _overview = result.Overview;

            // Live bindings of deployed machines only: a planned binding of a machine
            // that is not on the host does not use the switch.
            var usage = SwitchUsage.Compute(_overview);

            SwitchList.ItemsSource = _overview.Switches
                .Select(s => new SwitchListItem(s, usage.GetValueOrDefault(s.Name) ?? new SwitchUsageInfo()))
                .ToList();

            LabNetworkList.ItemsSource = _overview.Labs
                .SelectMany(lab => lab.Definition.Networks.Select(n => new LabNetworkListItem(lab.Name, n)))
                .ToList();

            var external = _overview.Switches.Count(s => s.SwitchType == Core.Models.SwitchType.External);
            SummaryText.Text =
                $"{_overview.Switches.Count} host switches ({external} external)  \u2022  " +
                $"{_overview.Labs.Sum(l => l.Definition.Networks.Count)} lab network definitions";

            if (result.HyperVError is not null)
            {
                StatusBar.Severity = InfoBarSeverity.Warning;
                StatusBar.Title = "Could not read host switches";
                StatusBar.Message = result.HyperVError;
                StatusBar.IsOpen = true;
            }
        }
        catch (Exception ex)
        {
            App.Log($"Networks page failed: {ex}");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Could not read networks";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
        }
    }

    private HostVirtualSwitch? FindSwitch(object sender) =>
        sender is Button { Tag: string id }
            ? _overview.Switches.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>Runs one switch operation, reports it in the InfoBar, and reloads.</summary>
    private async Task RunAsync(string success, Func<Task<HyperVOperationResult>> operation)
    {
        try
        {
            var result = await operation();
            Dialogs.ShowResult(StatusBar, result, success);
        }
        catch (Exception ex)
        {
            App.Log($"Switch operation failed: {ex}");
            Dialogs.ShowError(StatusBar, "Operation failed", ex.Message);
        }

        await LoadAsync();
    }

    private async Task<List<HostAdapterInfo>> LoadAdaptersAsync()
    {
        var result = await HyperVHost.Operations.ListHostAdaptersAsync();
        if (result.Success) return result.GetData<List<HostAdapterInfo>>() ?? [];

        Dialogs.ShowResult(StatusBar, result, "");
        return [];
    }

    private static ComboBox AdapterBox(List<HostAdapterInfo> adapters, string? selected = null)
    {
        var box = new ComboBox
        {
            Header = "Physical adapter (external switches)",
            MinWidth = 320,
            ItemsSource = adapters.Select(a =>
                a.InterfaceDescription + (a.UsedBySwitch ? "  (already used by a switch)" : "")).ToList(),
        };

        var index = adapters.FindIndex(a => a.InterfaceDescription == selected);
        if (index >= 0) box.SelectedIndex = index;

        return box;
    }

    private async void OnCreateSwitchClick(object sender, RoutedEventArgs e)
    {
        var adapters = await LoadAdaptersAsync();

        var name = new TextBox { Header = "Name", PlaceholderText = "lab-switch" };
        var type = new ComboBox
        {
            Header = "Type",
            ItemsSource = new[] { "Internal", "Private", "External" },
            SelectedIndex = 0,
            MinWidth = 200,
        };
        var adapter = AdapterBox(adapters);
        var allowOs = new CheckBox { Content = "Allow the host to use this adapter", IsChecked = true };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Create virtual switch",
            Content = new StackPanel { Spacing = 10, Children = { name, type, adapter, allowOs } },
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var switchType = (string)type.SelectedItem;
        var description = adapter.SelectedIndex >= 0 ? adapters[adapter.SelectedIndex].InterfaceDescription : null;

        if (string.IsNullOrWhiteSpace(name.Text))
        {
            Dialogs.ShowError(StatusBar, "Name needed", "Give the switch a name.");
            return;
        }

        if (switchType == "External" && description is null)
        {
            Dialogs.ShowError(StatusBar, "Adapter needed", "An external switch needs a physical adapter.");
            return;
        }

        await RunAsync("Switch created", () => HyperVHost.Operations.CreateSwitchAsync(
            name.Text.Trim(), switchType, description, allowOs.IsChecked == true));
    }

    private async void OnModifySwitchClick(object sender, RoutedEventArgs e)
    {
        if (FindSwitch(sender) is not { } sw) return;

        var external = sw.SwitchType == Core.Models.SwitchType.External;
        var adapters = external ? await LoadAdaptersAsync() : [];

        var name = new TextBox { Header = "Name", Text = sw.Name };
        var adapter = AdapterBox(adapters, sw.NetAdapterDescription);
        var initialAllowOs = sw.ManagementOsAdapterCount > 0;
        var allowOs = new CheckBox { Content = "Allow the host to use this adapter", IsChecked = initialAllowOs };
        var type = new ComboBox
        {
            Header = "Type",
            ItemsSource = new[] { "Internal", "Private" },
            SelectedItem = sw.SwitchType.ToString(),
            MinWidth = 200,
        };

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(name);
        if (external)
        {
            content.Children.Add(adapter);
            content.Children.Add(allowOs);
        }
        else if (sw.SwitchType is Core.Models.SwitchType.Internal or Core.Models.SwitchType.Private)
        {
            content.Children.Add(type);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Modify '{sw.Name}'",
            Content = content,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var newName = name.Text.Trim();
        var chosenAdapter = adapter.SelectedIndex >= 0 ? adapters[adapter.SelectedIndex].InterfaceDescription : null;

        await RunAsync("Switch updated", () => HyperVHost.Operations.ModifySwitchAsync(
            sw.Id,
            newName: newName.Length > 0 && newName != sw.Name ? newName : null,
            // Only when the user changed it: the initial value is inferred, and a wrong
            // guess must never flip the host's own connection through this adapter.
            allowManagementOs: external && (allowOs.IsChecked == true) != initialAllowOs ? allowOs.IsChecked == true : null,
            adapterDescription: external && chosenAdapter != sw.NetAdapterDescription ? chosenAdapter : null,
            switchType: !external && type.SelectedItem is string t && t != sw.SwitchType.ToString() ? t : null));
    }

    private async void OnDeleteSwitchClick(object sender, RoutedEventArgs e)
    {
        if (FindSwitch(sender) is not { } sw) return;

        var warning = sw.ConnectedAdapterCount > 0
            ? $" {sw.ConnectedAdapterCount} VM adapter(s) are connected to it and will lose their network."
            : "";

        if (!await Dialogs.ConfirmTypedAsync(XamlRoot, $"Delete switch '{sw.Name}'?",
                "The virtual switch is removed from Hyper-V." + warning + " Lab definitions that name it will no longer find it.",
                sw.Name, "Delete"))
            return;

        await RunAsync("Switch deleted", () => HyperVHost.Operations.RemoveSwitchAsync(sw.Id));
    }
}
