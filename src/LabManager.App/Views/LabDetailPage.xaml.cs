using LabManager.App.ViewModels;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// One lab: its status, the same actions as the Labs page, a map of just this lab's machines,
/// networks and domain relationships, and the usual machine controls for whatever is selected.
/// Navigated to with the lab name.
/// </summary>
public sealed partial class LabDetailPage : Page
{
    private readonly LabActions _actions;

    private string _labName = "";
    private HostOverview _overview = new();
    private LabGraph? _graph;
    private CancellationTokenSource? _page;
    private MachineDetailPane? _pane;

    private bool _morphoChecked;
    private bool _refreshing;
    private bool _refreshAgain;
    private bool _firstRenderDone;
    private bool _suppressSelection;
    private string _selectedMachine = "";
    private VmState _shownState = VmState.Unknown;

    /// <summary>The lab as a list item, so the actions and their enabled states are the Labs page's own.</summary>
    public LabListItem? Item { get; private set; }

    public LabDetailPage()
    {
        InitializeComponent();

        _actions = new LabActions(() => XamlRoot, Show, () => _page?.Token ?? CancellationToken.None, () => RefreshAsync(reshow: false));
        MorphoView.NodeSelected += (_, id) => OnNodeSelectedById(id);
        GraphView.NodeSelected += (_, node) => _ = SelectMachineAsync(node.Machine?.Name);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is not string name || name.Length == 0)
        {
            App.NavigateTo("Labs");
            return;
        }

        _labName = name;
        TitleText.Text = name;
        _page = new CancellationTokenSource();

        _pane = new MachineDetailPane(() => RefreshAsync(reshow: true), () => _overview.Switches);
        PaneHost.Child = _pane;
        await _pane.ShowAsync(null);

        App.Inventory.Changed += OnInventoryChanged;

        await EnsureRendererAsync();
        await RefreshAsync(reshow: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        App.Inventory.Changed -= OnInventoryChanged;
        _page?.Cancel();
    }

    private void OnInventoryChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () => await RefreshAsync(reshow: false));

    private void OnBackClick(object sender, RoutedEventArgs e) => App.NavigateTo("Labs");

    private void OnModifyClick(object sender, RoutedEventArgs e) => App.NavigateTo("ModifyLab", _labName);

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync(reshow: true);

    /// <summary>Starts morpho's layout engine, falling back to the built-in canvas when WebView2 or WASM is missing.</summary>
    private async Task EnsureRendererAsync()
    {
        if (_morphoChecked) return;
        _morphoChecked = true;

        if (await MorphoView.InitialiseAsync()) return;

        MorphoView.Visibility = Visibility.Collapsed;
        GraphView.Visibility = Visibility.Visible;

        Show(InfoBarSeverity.Informational, "Using the built-in graph renderer",
            $"The morpho layout engine could not start ({MorphoView.UnavailableReason}). The built-in renderer draws the map instead.");
    }

    // ------------------------------------------------------------------ loading

    private async Task RefreshAsync(bool reshow)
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
                if (token.IsCancellationRequested) return;

                // The first paint shows structure and power state; addresses follow.
                if (!_firstRenderDone)
                {
                    _firstRenderDone = true;
                    if (!await ApplyAsync(result.Overview, reshow)) return;
                }

                var withAddresses = await App.Inventory.AttachGuestAddressesAsync(result.Overview, token);
                if (token.IsCancellationRequested) return;

                if (!await ApplyAsync(withAddresses, reshow)) return;
                reshow = false;

                if (result.HyperVError is not null)
                    Show(InfoBarSeverity.Warning, "Live state is unavailable",
                        result.HyperVError + " Machines are shown with unknown state, not as missing.");
            }
            while (_refreshAgain && !token.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.Log($"Lab detail refresh failed: {ex}");
            Show(InfoBarSeverity.Error, "Could not load the lab", ex.Message);
        }
        finally
        {
            _refreshing = false;
            Busy.IsActive = false;
        }
    }

    /// <summary>Draws the lab from this overview. False when the lab is no longer there, in which case the page leaves.</summary>
    private async Task<bool> ApplyAsync(HostOverview overview, bool reshow)
    {
        _overview = overview;
        var lab = overview.Labs.FirstOrDefault(l => l.Name.Equals(_labName, StringComparison.OrdinalIgnoreCase));

        if (lab is null)
        {
            // Removed, or its definition deleted: there is nothing left to show.
            App.NavigateTo("Labs");
            return false;
        }

        if (Item is null)
        {
            Item = new LabListItem(lab);
            MachineList.ItemsSource = Item.Machines;
            Bindings.Update();
        }
        else
        {
            Item.Update(lab);
        }

        ShowHeader(lab);

        _graph = LabGraphBuilder.BuildForLab(overview, lab.Name);
        if (MorphoView.IsAvailable) await MorphoView.RenderAsync(_graph);
        else await GraphView.RenderAsync(_graph);

        // Keep the pane current. An edit in progress in it is not thrown away unless the machine's
        // power state changed or the pane itself asked for the refresh.
        if (_selectedMachine.Length > 0)
        {
            var machine = lab.Machines.FirstOrDefault(m => m.Name == _selectedMachine);
            if (machine is null)
            {
                _selectedMachine = "";
                DetailSplit.IsPaneOpen = false;
            }
            else if (reshow || machine.State != _shownState)
            {
                await ShowMachineAsync(machine);
            }
        }

        return true;
    }

    private void ShowHeader(LabOverview lab)
    {
        TitleText.Text = lab.Name;
        HealthBadge.Visibility = Visibility.Visible;
        HealthBadge.Background = Item!.HealthBrush;
        HealthText.Text = Item.HealthLabel;
        CountsText.Text = Item.Counts;

        BusyText.Text = Item.IsBusy ? Item.BusyText : "";
        Busy.IsActive = Item.IsBusy;

        HealthDetailText.Text = lab.HealthDetail;
        HealthDetailText.Visibility = lab.HealthDetail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        RemoveLabButton.Visibility = Item.RemoveVisibility;
        DeleteDefinitionButton.Visibility = Item.DeleteDefinitionVisibility;
    }

    private void Show(InfoBarSeverity severity, string title, string message)
    {
        StatusBar.Severity = severity;
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }

    // ------------------------------------------------------------------ selection

    private void OnNodeSelectedById(string nodeId)
    {
        var node = _graph?.Nodes.FirstOrDefault(n => n.Id == nodeId);
        _ = SelectMachineAsync(node?.Machine?.Name);
    }

    private async void OnMachineListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (MachineList.SelectedItem is LabMachineItem item) await SelectMachineAsync(item.Name);
    }

    private async Task SelectMachineAsync(string? name)
    {
        if (name is null) return;

        var machine = Item?.Source.Machines.FirstOrDefault(m => m.Name == name);
        if (machine is null) return;

        _selectedMachine = name;

        _suppressSelection = true;
        MachineList.SelectedItem = Item!.Machines.FirstOrDefault(m => m.Name == name);
        _suppressSelection = false;

        await ShowMachineAsync(machine);
    }

    private async Task ShowMachineAsync(MachineOverview machine)
    {
        _shownState = machine.State;
        DetailSplit.IsPaneOpen = true;
        BuildSummary(machine);
        if (_pane is not null) await _pane.ShowAsync(machine);
    }

    /// <summary>The facts at a glance: state, address, roles, system, size and domain.</summary>
    private void BuildSummary(MachineOverview machine)
    {
        SummaryPanel.Children.Clear();

        SummaryPanel.Children.Add(new TextBlock
        {
            Text = machine.Name,
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
        });

        var state = machine.IsMissing ? "Defined but not on this host" : machine.State.ToString();
        Row("State", state);
        Row("Address", machine.DisplayIpAddress ?? "unknown");
        Row("Roles", machine.RoleNames.Count > 0 ? string.Join(", ", machine.RoleNames) : "none");

        if (machine.Definition is { } definition)
        {
            Row("Operating system", definition.OperatingSystem?.OperatingSystemName is { Length: > 0 } os ? os : "unknown");
            Row("Domain", definition.DomainName.Length > 0 ? definition.DomainName : "workgroup");
        }

        if (machine.Host is { } host)
            Row("Size", $"{host.ProcessorCount} vCPU, {host.MemoryStartupBytes / 1024 / 1024} MB");
        else if (machine.Definition is { } defined)
            Row("Size (defined)", $"{defined.ProcessorCount} vCPU, {defined.MemoryBytes / 1024 / 1024} MB");

        if (machine.SwitchNames.Count > 0) Row("Networks", string.Join(", ", machine.SwitchNames));

        void Row(string label, string value)
        {
            var line = new TextBlock { TextWrapping = TextWrapping.Wrap };
            line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = label + "  ",
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = value });
            SummaryPanel.Children.Add(line);
        }
    }

    // ------------------------------------------------------------------ actions

    private async void OnStartLabClick(object sender, RoutedEventArgs e) { if (Item is { } lab) await _actions.StartLabAsync(lab); }

    private async void OnStopLabClick(object sender, RoutedEventArgs e) { if (Item is { } lab) await _actions.StopLabAsync(lab); }

    private async void OnInstallLabClick(object sender, RoutedEventArgs e) { if (Item is { } lab) await _actions.InstallLabAsync(lab); }

    private async void OnCheckpointClick(object sender, RoutedEventArgs e) { if (Item is { } lab) await _actions.CheckpointAsync(lab); }

    private async void OnRestoreCheckpointClick(object sender, RoutedEventArgs e) { if (Item is { } lab) await _actions.RestoreCheckpointAsync(lab); }

    private async void OnRemoveCheckpointClick(object sender, RoutedEventArgs e) { if (Item is { } lab) await _actions.RemoveCheckpointAsync(lab); }

    private async void OnExportClick(object sender, RoutedEventArgs e) { if (Item is { } lab) await _actions.ExportAsync(lab); }

    private async void OnRemoveLabClick(object sender, RoutedEventArgs e) { if (Item is { } lab) await _actions.RemoveLabAsync(lab); }

    private async void OnDeleteDefinitionClick(object sender, RoutedEventArgs e) { if (Item is { } lab) await _actions.DeleteDefinitionAsync(lab); }

    private async void OnStartMachineClick(object sender, RoutedEventArgs e)
    {
        if (Item is { } lab && sender is Button { Tag: LabMachineItem machine }) await _actions.StartMachineAsync(lab, machine);
    }

    private async void OnStopMachineClick(object sender, RoutedEventArgs e)
    {
        if (Item is { } lab && sender is Button { Tag: LabMachineItem machine }) await _actions.StopMachineAsync(lab, machine);
    }

    private async void OnRemoveMachineClick(object sender, RoutedEventArgs e)
    {
        if (Item is { } lab && sender is Button { Tag: LabMachineItem machine }) await _actions.RemoveMachineAsync(lab, machine);
    }
}
