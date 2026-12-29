using LabManager.HyperV;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// Small dialogs shared by the Hyper-V pages. The typed confirmation follows the
/// pattern of the lab removal dialog: the host carries real labs, so a destructive
/// action needs the target's name typed, not just a click.
/// </summary>
public static class Dialogs
{
    /// <summary>
    /// Asks the user to type <paramref name="targetName"/>. Returns true only when
    /// they press the confirm button and the text matches exactly.
    /// </summary>
    public static async Task<bool> ConfirmTypedAsync(
        XamlRoot root, string title, string message, string targetName, string confirmText,
        UIElement? extraContent = null)
    {
        var input = new TextBox { PlaceholderText = targetName };

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        if (extraContent is not null) panel.Children.Add(extraContent);
        panel.Children.Add(new TextBlock { Text = $"Type '{targetName}' to confirm:" });
        panel.Children.Add(input);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = panel,
            PrimaryButtonText = confirmText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };

        // The button stays disabled until the name matches, so a stray Enter cannot confirm.
        input.TextChanged += (_, _) =>
            dialog.IsPrimaryButtonEnabled = string.Equals(input.Text.Trim(), targetName, StringComparison.Ordinal);

        return await dialog.ShowAsync() == ContentDialogResult.Primary
            && string.Equals(input.Text.Trim(), targetName, StringComparison.Ordinal);
    }

    /// <summary>A plain yes/no question.</summary>
    public static async Task<bool> ConfirmAsync(
        XamlRoot root, string title, string message, string confirmText, string closeText = "Cancel")
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = confirmText,
            CloseButtonText = closeText,
            DefaultButton = ContentDialogButton.Close,
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>Asks for one line of text. Returns null when cancelled or empty.</summary>
    public static async Task<string?> PromptAsync(
        XamlRoot root, string title, string label, string initial = "", string confirmText = "OK")
    {
        var input = new TextBox { Text = initial, PlaceholderText = label };
        input.SelectAll();

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new StackPanel
            {
                Spacing = 8,
                Children = { new TextBlock { Text = label }, input },
            },
            PrimaryButtonText = confirmText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        var text = input.Text.Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>Shows a Hyper-V result in an InfoBar: success or the structured error.</summary>
    public static void ShowResult(InfoBar bar, HyperVOperationResult result, string successMessage)
    {
        if (result.Success)
        {
            bar.Severity = InfoBarSeverity.Success;
            bar.Title = successMessage;
            bar.Message = "";
        }
        else
        {
            bar.Severity = result.Cancelled || result.TimedOut ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
            bar.Title = $"{result.Operation} failed";
            bar.Message = result.Error ?? "Unknown error.";

            if (!string.IsNullOrWhiteSpace(result.ErrorDetail))
                ToolTipService.SetToolTip(bar, result.ErrorDetail);
        }

        bar.IsOpen = true;
    }

    /// <summary>Shows a Hyper-V error text that did not come from an operation result.</summary>
    public static void ShowError(InfoBar bar, string title, string message)
    {
        bar.Severity = InfoBarSeverity.Error;
        bar.Title = title;
        bar.Message = message;
        bar.IsOpen = true;
    }
}
