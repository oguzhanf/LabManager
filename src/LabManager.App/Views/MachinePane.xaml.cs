using LabManager.App.Services;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.HyperV;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>One tab of the machine pane.</summary>
internal interface IMachineTab
{
    /// <summary>
    /// Shows the machine. Called again when anything about it changed, so a tab must keep what the user is typing.
    /// </summary>
    /// <param name="details">What only PowerShell can read. Null in a tab that does not ask for it.</param>
    void Show(MachineOverview machine, VmDetails? details);
}

/// <summary>
/// Everything about one machine, and everything that can be done to it: the same pane beside the machine list, in a
/// lab and on the map. The page calls <see cref="Show"/> again after every refresh, also when nothing changed.
/// </summary>
public sealed partial class MachinePane : UserControl
{
    /// <param name="NeedsDetails">True when the tab shows what takes a PowerShell call to read.</param>
    private sealed record Tab(string Title, Func<IMachineTab> Create, bool NeedsDetails);

    private static readonly IReadOnlyList<Tab> AllTabs =
    [
        new("Overview", () => new MachineOverviewTab(), NeedsDetails: false),
        new("Hardware", () => new MachineHardwareTab(), NeedsDetails: true),
        new("Network", () => new MachineNetworkTab(), NeedsDetails: false),
        new("Disks", () => new MachineDisksTab(), NeedsDetails: true),
        new("Checkpoints", () => new MachineCheckpointsTab(), NeedsDetails: true),
        new("Options", () => new MachineOptionsTab(), NeedsDetails: true),
    ];

    private readonly Dictionary<Tab, IMachineTab> _created = [];
    private MachineOverview? _machine;
    private VmDetails? _details;
    private string? _error;
    private bool _wasBusy;
    private int _reading;

    public MachinePane()
    {
        InitializeComponent();
        foreach (var tab in AllTabs) Tabs.Items.Add(new SelectorBarItem { Text = tab.Title });
        Tabs.SelectedItem = Tabs.Items[0];

        Loaded += (_, _) => MachineActions.WorkChanged += OnWorkChanged;
        Unloaded += (_, _) => MachineActions.WorkChanged -= OnWorkChanged;
    }

    public event EventHandler? CloseRequested;

    /// <summary>The machine on screen, by <see cref="MachineOverview.IdentityKey"/>.</summary>
    internal string? ShownKey => _machine?.IdentityKey;

    internal void Show(MachineOverview machine)
    {
        // Nothing was read since. New rows would take the focus, and what the user is selecting in them.
        if (ReferenceEquals(machine, _machine))
        {
            RenderState();
            return;
        }

        var isOther = machine.IdentityKey != _machine?.IdentityKey;
        var stateChanged = machine.State != _machine?.State;
        _machine = machine;

        if (isOther)
        {
            _created.Clear();
            _details = null;
            _error = null;
            _reading++;
        }

        Pane.Title = machine.Name;
        Pane.Subtitle = machine.LabName.Length > 0 ? $"Machine in {machine.LabName}" : "Machine in no lab";
        RenderState();

        // A machine that is only defined has nothing to configure.
        Tabs.Visibility = Design.Show.IfAny(machine.Host);
        RenderTab();

        if (stateChanged && !isOther && _details is not null) _ = ReadDetailsAsync();
    }

    private Tab Current => _machine?.Host is null ? AllTabs[0] : AllTabs[Math.Max(0, Tabs.Items.IndexOf(Tabs.SelectedItem))];

    private void RenderState()
    {
        StatePill.Look = MachineActions.LookOf(_machine!);
        Actions.Actions = MachineActions.For(_machine!, () => XamlRoot);
    }

    private void RenderTab()
    {
        var tab = Current;
        var isWaiting = tab.NeedsDetails && _details is null;

        ReadingPanel.Visibility = Design.Show.If(isWaiting && _error is null);
        ErrorBar.IsOpen = isWaiting && _error is not null;
        ErrorBar.Message = _error ?? "";

        if (isWaiting)
        {
            TabHost.Content = null;
            if (_error is null) _ = ReadDetailsAsync();
            return;
        }

        if (!_created.TryGetValue(tab, out var content)) _created[tab] = content = tab.Create();
        content.Show(_machine!, _details);
        TabHost.Content = content;
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_machine is not null) RenderTab();
    }

    /// <summary>Reads checkpoints, disks, firmware and services: one PowerShell call, so only when a tab shows them.</summary>
    private async Task ReadDetailsAsync()
    {
        if (_machine?.Host is not { } host) return;

        var reading = ++_reading;
        var result = await HyperVHost.Operations.GetVmDetailsAsync(host.Id);
        if (reading != _reading) return;

        if (result.Success && result.GetData<VmDetails>() is { } details) (_details, _error) = (details, null);
        else _error = result.Error ?? "Unknown error.";
        RenderTab();
    }

    private void OnTryAgainClick(object sender, RoutedEventArgs e)
    {
        _error = null;
        RenderTab();
    }

    private void OnWorkChanged()
    {
        if (_machine is null) return;
        RenderState();

        var isBusy = MachineActions.IsBusy(_machine);
        TabHost.IsEnabled = !isBusy;
        if (_wasBusy && !isBusy && _details is not null) _ = ReadDetailsAsync();
        _wasBusy = isBusy;
    }

    private void OnCloseRequested(object? sender, EventArgs e) => CloseRequested?.Invoke(this, e);
}
