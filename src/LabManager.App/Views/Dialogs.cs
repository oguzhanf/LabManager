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

        var dialog = Create(root, title, panel, confirmText, "Cancel", ContentDialogButton.Close);
        dialog.IsPrimaryButtonEnabled = false;

        // The button stays disabled until the name matches, so a stray Enter cannot confirm.
        input.TextChanged += (_, _) =>
            dialog.IsPrimaryButtonEnabled = string.Equals(input.Text.Trim(), targetName, StringComparison.Ordinal);

        return await dialog.ShowAsync() == ContentDialogResult.Primary
            && string.Equals(input.Text.Trim(), targetName, StringComparison.Ordinal);
    }

    /// <summary>A plain yes/no question. The answer that changes nothing is the default.</summary>
    public static Task<bool> ConfirmAsync(
        XamlRoot root, string title, string message, string confirmText, string closeText = "Cancel") =>
        AskAsync(root, title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, confirmText, closeText, ContentDialogButton.Close);

    /// <summary>A small form, or a question with more than text in it. Returns true when the user confirmed it.</summary>
    /// <param name="isSafe">False when Enter must not confirm it.</param>
    public static Task<bool> ConfirmAsync(XamlRoot root, string title, UIElement content, string confirmText, bool isSafe = true) =>
        AskAsync(root, title, content, confirmText, "Cancel", isSafe ? ContentDialogButton.Primary : ContentDialogButton.Close);

    /// <summary>Shows something, with a button to close it.</summary>
    public static Task ShowAsync(XamlRoot root, string title, UIElement content) =>
        AskAsync(root, title, content, "", "Close", ContentDialogButton.Close);

    private static async Task<bool> AskAsync(
        XamlRoot root, string title, UIElement content, string confirmText, string closeText, ContentDialogButton defaultButton)
    {
        return await Create(root, title, content, confirmText, closeText, defaultButton).ShowAsync() == ContentDialogResult.Primary;
    }

    private static ContentDialog Create(
        XamlRoot root, string title, UIElement content, string confirmText, string closeText, ContentDialogButton defaultButton) => new()
    {
        XamlRoot = root,
        Title = title,
        Content = content,
        PrimaryButtonText = confirmText,
        CloseButtonText = closeText,
        DefaultButton = defaultButton,
    };

    /// <summary>Asks for one line of text. Returns null when cancelled or empty.</summary>
    /// <param name="message">What the answer is for, or what will happen.</param>
    public static async Task<string?> PromptAsync(
        XamlRoot root, string title, string label, string initial = "", string confirmText = "OK", string message = "")
    {
        var input = new TextBox { Header = label, Text = initial, MinWidth = 360 };
        input.SelectAll();

        var panel = new StackPanel { Spacing = 12 };
        if (message.Length > 0) panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(input);

        if (!await AskAsync(root, title, panel, confirmText, "Cancel", ContentDialogButton.Primary)) return null;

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
