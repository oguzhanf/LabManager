using LabManager.Core.PowerShell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>Asks the user where PowerShell modules come from.</summary>
internal static class ModuleSourceDialog
{
    public static string NameOf(ModuleSource source) => source == ModuleSource.Gallery ? "PowerShell Gallery" : source.Name;

    /// <returns>The source that the user chose, or null.</returns>
    public static async Task<ModuleSource?> AskAsync(XamlRoot root, ModuleSources sources)
    {
        var (current, whyChoose) = sources.Current;
        var offers = sources.Offers.ToList();

        var list = new RadioButtons();
        foreach (var source in offers)
        {
            var choice = new RadioButton
            {
                Content = new StackPanel { Children = { new TextBlock { Text = NameOf(source) }, Text(source.Address, "LmCaptionStyle") } },
            };
            AutomationProperties.SetName(choice, $"{NameOf(source)}, {source.Address}");
            list.Items.Add(choice);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "Where modules come from",
            Content = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    Text("Lab Manager installs AutomatedLab and the modules it needs with administrator rights. Choose only a source that you trust.", "BodyTextBlockStyle"),
                    list,
                    Text("Besides the PowerShell Gallery, these are the sources with an https address that are registered in your Windows PowerShell. Register-PSRepository adds one there.", "LmCaptionStyle"),
                },
            },
            PrimaryButtonText = "Use this source",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        // Nothing is suggested while the user has to decide.
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedIndex >= 0;
        dialog.IsPrimaryButtonEnabled = false;
        if (whyChoose is null) list.SelectedIndex = offers.IndexOf(current);

        return await dialog.ShowAsync() == ContentDialogResult.Primary && list.SelectedIndex >= 0 ? offers[list.SelectedIndex] : null;
    }

    private static TextBlock Text(string text, string style) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources[style] };
}
