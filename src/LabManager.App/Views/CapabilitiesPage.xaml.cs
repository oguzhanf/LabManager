using LabManager.App.ViewModels;
using LabManager.Core.Roles;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// An explicit list of everything the application exposes, so no capability is
/// discoverable only by hunting through context menus, and anything not yet built
/// says so rather than being quietly absent.
/// </summary>
public sealed partial class CapabilitiesPage : Page
{
    public CapabilitiesPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        GroupList.ItemsSource = CapabilityCatalog.All;

        SummaryText.Text =
            $"{CapabilityCatalog.AvailableCount} of {CapabilityCatalog.TotalCount} capabilities available.  •  " +
            $"{RoleCatalog.Assignable.Count} assignable AutomatedLab roles " +
            $"({RoleCatalog.Composites.Count} composite masks excluded), " +
            $"from AutomatedLab {RoleCatalog.GeneratedFromAutomatedLabVersion}.";
    }
}
