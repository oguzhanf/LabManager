using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Azure.Arm;
using LabManager.Azure.Limits;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>Every machine in the subscription, of a lab or not. The parameter is the id of a machine to select.</summary>
public sealed partial class AzureMachinesPage : AzureContentPage
{
    private readonly AzureMachineActions _actions;
    private readonly AzureNetworkActions _networks;

    /// <summary>What the sizes mean, for the regions of the machines that were opened. Azure takes seconds to list them.</summary>
    private readonly Dictionary<string, IReadOnlyList<AzureMachineSize>> _sizes = new(StringComparer.OrdinalIgnoreCase);

    public AzureMachinesPage()
    {
        _actions = new AzureMachineActions(() => XamlRoot);
        _networks = new AzureNetworkActions(() => XamlRoot);
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        AzureMachineActions.WorkChanged += Render;
        MachineActions.WorkChanged += Render;
        base.OnNavigatedTo(e);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        AzureMachineActions.WorkChanged -= Render;
        MachineActions.WorkChanged -= Render;
    }

    protected override void Render()
    {
        var azure = AzureFeature.Inventory.Current;

        RefreshButton.IsEnabled = AzureFeature.Session.Current.IsSignedIn;
        Header.IsBusy = azure is null && RefreshButton.IsEnabled && AzureFeature.Inventory.Error is null;
        Header.Summary = azure is null ? "" : $"{Format.Count(azure.Machines.Count, "machine")} in {AzureFeature.Session.Current.Subscription?.DisplayName}, "
            + $"{azure.Machines.Count(m => m.State == VmState.Running)} running, read {Format.When(azure.ReadAt)}";

        if (azure is null)
        {
            Entries.Show([new AzureTab("Machines", [], ("Nothing to show yet", "Machines appear here when somebody is signed in to Azure."))]);
            return;
        }

        if (Wanted is not null)
        {
            Entries.Select(Wanted);
            Wanted = null;
        }

        Entries.Show([AzureMachineEntries.Create(azure, _actions, _networks, _sizes)]);
        _ = ReadSizesAsync();
    }

    private void OnSelectionChanged() => _ = ReadSizesAsync();

    /// <summary>Looks up what the size of the selected machine means, once for each region.</summary>
    private async Task ReadSizesAsync()
    {
        if (!AzureFeature.Session.Current.IsSignedIn) return;
        if (AzureFeature.Inventory.Current?.Machines.FirstOrDefault(m => ArmId.Same(m.Id, Entries.SelectedId)) is not { } machine || !_sizes.TryAdd(machine.Location, [])) return;

        try
        {
            _sizes[machine.Location] = await AzureFeature.Limits.GetSizesAsync(machine.Location);
            Render();
        }
        catch (Exception ex)
        {
            // The pane then only shows the name of the size.
            App.Log($"The machine sizes of {machine.Location} could not be read: {ex.Message}");
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await AzureFeature.Inventory.RefreshAsync();
        Header.IsBusy = false;
    }
}
