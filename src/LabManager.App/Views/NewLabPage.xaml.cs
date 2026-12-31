using LabManager.Core.Builder;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Builds a new lab. The parameter is a <see cref="LabDraft"/> to begin with, or a text: "azure" for a lab in Azure, the key of
/// one of the <see cref="LabStarters"/>, or both as "azure:domain".
/// </summary>
public sealed partial class NewLabPage : Page
{
    public const string InAzure = "azure";

    public NewLabPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var words = (e.Parameter as string)?.Split(':') ?? [];
        await Builder.OpenAsync(e.Parameter as LabDraft, words.Contains(InAzure), words.Select(LabStarters.Find).FirstOrDefault(s => s is not null));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Builder.Close();
    }
}