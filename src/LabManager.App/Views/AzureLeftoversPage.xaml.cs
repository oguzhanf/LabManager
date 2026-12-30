using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using Microsoft.UI.Xaml;

namespace LabManager.App.Views;

/// <summary>
/// What labs left behind in Azure. Only what is proven to be from a lab of this computer can be removed, everything else is
/// shown with the reason. The parameter is the id of a resource group to select.
/// </summary>
public sealed partial class AzureLeftoversPage : AzureContentPage
{
    public AzureLeftoversPage() => InitializeComponent();

    protected override void Render()
    {
        var azure = AzureFeature.Inventory.Current;
        var leftovers = AzureMonitor.Leftovers;
        var cost = leftovers.Where(l => l.CanBeRemoved).Sum(l => l.Cost?.MonthlyTotal ?? 0);

        RefreshButton.IsEnabled = AzureFeature.Session.Current.IsSignedIn;
        Header.IsBusy = azure is null && RefreshButton.IsEnabled && AzureFeature.Inventory.Error is null;
        Header.Summary = azure is null ? "" : cost > 0 ? $"Removing what can go saves about {Format.Money(cost, LabManager.Azure.Prices.AzurePrices.Currency)} a month." : "Resources that a lab made and nobody uses any more.";

        if (azure is null)
        {
            Entries.Show([new AzureTab("Leftovers", [], ("Nothing to show yet", "Somebody has to be signed in to Azure before Lab Manager can look for them."))]);
            return;
        }

        if (Wanted is not null)
        {
            Entries.Select(Wanted);
            Wanted = null;
        }

        Entries.Show([AzureLeftoverEntries.Create(leftovers, () => XamlRoot)]);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await AzureFeature.Inventory.RefreshAsync();
        Header.IsBusy = false;
    }
}
