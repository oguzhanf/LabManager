using LabManager.App.Services;
using LabManager.Core.Inventory;
using LabManager.HyperV;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>What the machine does when the host starts or stops, and its integration services.</summary>
public sealed partial class MachineOptionsTab : UserControl, IMachineTab
{
    private static readonly IReadOnlyList<Choice> StartActions =
    [
        new("Nothing", "Do nothing"),
        new("StartIfRunning", "Start it if it was running"),
        new("Start", "Always start it"),
    ];

    private static readonly IReadOnlyList<Choice> StopActions =
    [
        new("Save", "Save its state"),
        new("TurnOff", "Turn it off"),
        new("ShutDown", "Shut the guest down"),
    ];

    private MachineOverview _machine = new();
    private object? _filled;

    public MachineOptionsTab()
    {
        InitializeComponent();
        StartAction.ItemsSource = StartActions;
        StopAction.ItemsSource = StopActions;
    }

    void IMachineTab.Show(MachineOverview machine, VmDetails? details)
    {
        _machine = machine;

        // Filled again only when it changed, so a refresh does not undo what the user chose.
        var values = (details!.AutomaticStartAction, details.AutomaticStartDelaySeconds, details.AutomaticStopAction);
        if (!values.Equals(_filled))
        {
            _filled = values;
            StartAction.SelectedItem = StartActions.FirstOrDefault(a => a.Value == values.AutomaticStartAction);
            StartDelay.Value = values.AutomaticStartDelaySeconds;
            StopAction.SelectedItem = StopActions.FirstOrDefault(a => a.Value == values.AutomaticStopAction);
        }

        ServiceList.ItemsSource = details.IntegrationServices;
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (StartAction.SelectedItem is not Choice start || StopAction.SelectedItem is not Choice stop) return;

        var delay = (int)StartDelay.Value;
        await MachineActions.SaveAsync(_machine, "start and stop setting", (start.Value, delay, stop.Value).Equals(_filled) ? [] :
            [id => HyperVHost.Operations.SetAutomaticActionsAsync(id, start.Value, delay, stop.Value)]);
    }

    private async void OnServiceToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: IntegrationServiceInfo service } toggle || toggle.IsOn == service.Enabled) return;

        var enable = toggle.IsOn;
        await MachineActions.SaveAsync(_machine, service.Name, [id => HyperVHost.Operations.SetIntegrationServiceAsync(id, service.Name, enable)]);

        // Shows what is really set, also when Hyper-V refused.
        toggle.IsOn = service.Enabled;
    }
}
