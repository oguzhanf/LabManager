using LabManager.Core.Builder;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>Hosts the lab builder in "new lab" mode. The builder itself is <see cref="LabBuilderView"/>.</summary>
public sealed partial class NewLabPage : Page
{
    public NewLabPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await Builder.LoadAsync(e.Parameter as LabDraft);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Builder.Unload();
    }
}
