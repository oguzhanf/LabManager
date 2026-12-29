using LabManager.Core.Builder;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// The confirmation and the job parameters for applying a <see cref="LabModifyPlan"/>. Shared by the
/// Modify page and the per-machine "Remove..." action, so both go through the same plan and the same
/// typed confirmation.
/// </summary>
internal static class ModifyApply
{
    /// <summary>
    /// Shows the plan. When a virtual machine would be deleted, the lab name must be typed to confirm.
    /// </summary>
    public static async Task<bool> ConfirmAsync(
        XamlRoot root, string labName, LabModifyPlan plan, IReadOnlyCollection<string>? undeployed = null)
    {
        var list = new StackPanel { Spacing = 4 };

        foreach (var line in LabModifyPlanner.Describe(plan))
        {
            var removal = line.StartsWith("Remove ", StringComparison.Ordinal);
            list.Children.Add(new TextBlock
            {
                Text = (removal ? "- " : "+ ") + line,
                TextWrapping = TextWrapping.Wrap,
                FontWeight = removal ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            });
        }

        foreach (var warning in plan.Warnings)
            list.Children.Add(new TextBlock
            {
                Text = "Warning: " + warning.Message,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });

        // AutomatedLab's VMs phase creates every machine the lab defines but has not deployed, not only the new ones.
        var stillToCreate = plan.Add.Count > 0
            ? (undeployed ?? []).Where(n => plan.Remove.All(r => !r.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList()
            : [];
        if (stillToCreate.Count > 0)
            list.Children.Add(new TextBlock
            {
                Text = $"Note: {string.Join(", ", stillToCreate)} {(stillToCreate.Count == 1 ? "is" : "are")} defined but not deployed. " +
                       "Adding machines also creates them.",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"],
            });

        var content = new ScrollViewer { MaxHeight = 280, Content = list };
        var title = $"Apply changes to '{labName}'?";

        if (plan.NeedsTypedConfirmation)
        {
            return await Dialogs.ConfirmTypedAsync(root, title,
                "This permanently deletes the virtual machines below and their disks. It cannot be undone. " +
                "A copy of the lab definition is saved first.",
                labName, "Apply changes", content);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = content,
            PrimaryButtonText = "Apply changes",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>The parameters of the ModifyLab job for this plan. The add script defines machines and nothing else.</summary>
    public static Dictionary<string, object?> Parameters(string labName, LabModifyPlan plan) => new()
    {
        ["labName"] = labName,
        ["addScript"] = plan.Add.Count > 0 ? LabScriptGenerator.GenerateAdd(plan.Add, plan.Lab, plan.Media) : "",
        ["removeMachines"] = plan.Remove.Select(r => r.Name).ToArray(),
        ["resize"] = plan.RunnableResize.Select(r => new Dictionary<string, object>
        {
            ["name"] = r.Name,
            ["processors"] = r.ToProcessors,
            ["memoryMb"] = r.ToMemoryMb,
        }).ToArray(),
    };
}
