using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Automation.Protocol;
using LabManager.Core.Builder;
using LabManager.Core.LabStore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// What can be done to a lab: start, stop, install, remove, checkpoint, export, delete its definition,
/// remove one machine. Shared by the Labs page and the lab detail page, so the confirmations and the
/// job handling exist once. It owns no UI: the page supplies where to show a message and how to refresh.
/// </summary>
internal sealed class LabActions(
    Func<XamlRoot?> root,
    Action<InfoBarSeverity, string, string> show,
    Func<CancellationToken> token,
    Func<Task> refresh)
{
    // ---- Lab buttons ----

    public Task StartLabAsync(LabListItem lab) => RunLabJobAsync(lab, "StartLab", "Starting");

    public Task StopLabAsync(LabListItem lab) => RunLabJobAsync(lab, "StopLab", "Stopping");

    public Task InstallLabAsync(LabListItem lab) => RunLabJobAsync(lab, "InstallLab", "Installing");

    public Task StartMachineAsync(LabListItem lab, LabMachineItem machine) =>
        RunMachineJobAsync(lab, machine, "StartLabVM", "Starting");

    public Task StopMachineAsync(LabListItem lab, LabMachineItem machine) =>
        RunMachineJobAsync(lab, machine, "StopLabVM", "Stopping");

    private Task RunMachineJobAsync(LabListItem lab, LabMachineItem machine, string command, string verb) =>
        RunLabJobAsync(lab, command, $"{verb} {machine.Name} in", new Dictionary<string, object?>
        {
            ["labName"] = lab.Name,
            ["machineName"] = machine.Name,
        });

    public async Task RemoveLabAsync(LabListItem lab)
    {
        // Defence in depth: the button is hidden for these labs, and the job refuses
        // too, but the reason is worth stating where the user is looking.
        if (lab.IsDuplicate)
        {
            show(InfoBarSeverity.Warning, $"'{lab.Name}' cannot be removed",
                $"Every machine in '{lab.Name}' is also defined by another lab, so removing it would delete " +
                "that lab's virtual machines. Use \"Delete definition only\" to remove just this lab's folder.");
            return;
        }

        var shared = lab.Source.Machines.Where(m => m.IsSharedAcrossLabs).ToList();
        if (shared.Count > 0)
        {
            var others = string.Join(", ", shared.SelectMany(m => m.SharedWithLabs).Distinct());

            show(InfoBarSeverity.Warning, $"'{lab.Name}' shares machines with other labs",
                $"{shared.Count} of its machines are also defined by {others}. Removing '{lab.Name}' would delete " +
                "virtual machines those labs use. Delete the other labs' definitions first (use \"Delete definition only\" " +
                "on backup copies), then remove this lab.");
            return;
        }

        // Removing a lab destroys its virtual machines and disks. Requiring the
        // name to be typed makes that deliberate rather than a misclick.
        if (!await ConfirmByTypingAsync(lab.Name, $"Remove '{lab.Name}'?", "Remove",
                $"This deletes the virtual machines and disks belonging to '{lab.Name}'. It cannot be undone."))
            return;

        await RunLabJobAsync(lab, "RemoveLab", "Removing");
    }

    public async Task DeleteDefinitionAsync(LabListItem lab)
    {
        var directory = lab.Source.Definition.DirectoryPath;
        var storeRoot = App.Inventory.LabStorePath;

        if (!LabDefinitionDeleter.IsInsideStore(directory, storeRoot))
        {
            show(InfoBarSeverity.Error, "Not deleted",
                $"'{directory}' is not inside the AutomatedLab lab store '{storeRoot}', so Lab Manager will not delete it.");
            return;
        }

        var consequence = lab.IsDuplicate
            ? "The virtual machines are not touched, and the original lab keeps working."
            : "No virtual machines, disks or switches are touched.";

        if (!await ConfirmByTypingAsync(lab.Name, $"Delete the definition of '{lab.Name}'?", "Delete definition",
                $"This deletes only the folder\n{directory}\n{consequence} It cannot be undone."))
            return;

        lab.SetBusy(true, "Deleting definition…");

        try
        {
            Backend.RequireRealMachine();
            await Task.Run(() => LabDefinitionDeleter.Delete(directory, storeRoot, AppServices.Access));
            show(InfoBarSeverity.Success, $"Deleted the definition of '{lab.Name}'", directory);
        }
        catch (Exception ex)
        {
            App.Log($"Deleting the definition of '{lab.Name}' failed: {ex}");
            show(InfoBarSeverity.Error, $"Could not delete the definition of '{lab.Name}'", ex.Message);
        }
        finally
        {
            lab.SetBusy(false);
        }

        await refresh();
    }

    public async Task CheckpointAsync(LabListItem lab)
    {
        var name = await PromptAsync($"Checkpoint '{lab.Name}'",
            "Takes a checkpoint of every machine in the lab.", "Checkpoint name", "Create",
            $"{lab.Name}-{DateTime.Now:yyyyMMdd-HHmm}");

        if (name is not null) await RunCheckpointAsync(lab, "CheckpointLab", "Creating checkpoint for", name);
    }

    public async Task RestoreCheckpointAsync(LabListItem lab)
    {
        var name = await PromptAsync($"Restore a checkpoint of '{lab.Name}'",
            "Every machine in the lab returns to this checkpoint. Changes made since are lost.",
            "Checkpoint name", "Restore");

        if (name is not null) await RunCheckpointAsync(lab, "RestoreLabCheckpoint", "Restoring checkpoint of", name);
    }

    public async Task RemoveCheckpointAsync(LabListItem lab)
    {
        var name = await PromptAsync($"Remove a checkpoint of '{lab.Name}'",
            "Deletes the named checkpoint from every machine in the lab.", "Checkpoint name", "Remove");

        if (name is not null) await RunCheckpointAsync(lab, "RemoveLabCheckpoint", "Removing checkpoint of", name);
    }

    private Task RunCheckpointAsync(LabListItem lab, string command, string verb, string checkpointName) =>
        RunLabJobAsync(lab, command, verb, new Dictionary<string, object?>
        {
            ["labName"] = lab.Name,
            ["checkpointName"] = checkpointName,
        });

    public async Task ExportAsync(LabListItem lab)
    {
        var defaultPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LabExports", lab.Name);

        var destination = await PromptAsync($"Export '{lab.Name}'",
            "Exports the lab's virtual machines to this folder. This can take a long time and a lot of disk space.",
            "Destination folder", "Export", defaultPath);

        if (destination is null) return;

        await RunLabJobAsync(lab, "ExportLab", "Exporting", new Dictionary<string, object?>
        {
            ["labName"] = lab.Name,
            ["destinationPath"] = destination,
        });
    }

    /// <summary>
    /// Removes one machine from a lab. This is a one-machine change plan: it is planned, validated and
    /// confirmed exactly as in the Modify page (the lab name is typed when a VM is deleted), then run as a
    /// ModifyLab job.
    /// </summary>
    public async Task RemoveMachineAsync(LabListItem lab, LabMachineItem machine)
    {
        var baseline = LabDraftFromDefinition.Create(lab.Source);
        var draft = LabDraftFromDefinition.Create(lab.Source);
        draft.RemoveMachines(draft.Machines.Where(m => m.ExistingName.Equals(machine.Name, StringComparison.OrdinalIgnoreCase)).ToList());

        // A removal needs no host capacity; the names keep the validator's clash checks meaningful.
        var host = new HostCapacity
        {
            ExistingVmNames = lab.Source.Machines.Select(m => m.Name).ToList(),
            ExistingLabNames = [lab.Name],
        };

        var plan = LabModifyPlanner.Plan(baseline, draft, host, ModifyContext.From(lab.Source));

        if (!plan.CanApply)
        {
            var reasons = plan.Errors.Select(e => e.Message).ToList();
            show(InfoBarSeverity.Warning, $"'{machine.Name}' cannot be removed",
                reasons.Count > 0
                    ? string.Join(" ", reasons)
                    : "The change has nothing to do.");
            return;
        }

        var xamlRoot = root();
        if (xamlRoot is null) return;

        if (!await ModifyApply.ConfirmAsync(xamlRoot, lab.Name, plan)) return;

        await RunLabJobAsync(lab, "ModifyLab", $"Removing {machine.Name} from", ModifyApply.Parameters(lab.Name, plan));
    }

    // ---- Jobs ----

    private Task RunLabJobAsync(LabListItem lab, string command, string verb) =>
        RunLabJobAsync(lab, command, verb, new Dictionary<string, object?> { ["labName"] = lab.Name });

    /// <summary>
    /// Starts a long command as a detached job, follows it to completion with a
    /// visible running state, reports failure in an error bar, and refreshes. The job
    /// outlives the page and the app; leaving the page only stops following it.
    /// </summary>
    private async Task RunLabJobAsync(
        LabListItem lab, string command, string verb, IReadOnlyDictionary<string, object?> parameters)
    {
        if (lab.IsBusy) return;

        var cancel = token();
        string? failure = null;

        lab.SetBusy(true, $"{verb} '{lab.Name}'…");
        show(InfoBarSeverity.Informational, $"{verb} '{lab.Name}'",
            "Progress is also on the Jobs page. This continues even if you close Lab Manager.");

        try
        {
            var jobId = await App.Automation.StartJobAsync(command, parameters, cancel);

            await foreach (var record in App.Automation.FollowJobAsync(jobId, cancel))
            {
                if (record.Type == WorkerRecordType.Progress && record.StageCount > 0)
                    lab.SetBusy(true, $"{record.Message} ({record.StageIndex}/{record.StageCount})");
                else if (record.Type == WorkerRecordType.Error)
                    failure = record.Message.Length > 0 ? record.Message : record.Details;
            }
        }
        catch (OperationCanceledException)
        {
            // Left the page. The job carries on; nothing more to report here.
            lab.SetBusy(false);
            return;
        }
        catch (Exception ex)
        {
            App.Log($"{command} failed for '{lab.Name}': {ex}");
            failure = ex.Message;
        }

        lab.SetBusy(false);

        if (failure is null)
            show(InfoBarSeverity.Success, $"{command} finished for '{lab.Name}'", "");
        else
            show(InfoBarSeverity.Error, $"{command} failed for '{lab.Name}'", failure);

        await refresh();
    }

    // ---- Dialogs ----

    /// <summary>Asks the user to type the lab's name before something destructive happens.</summary>
    private async Task<bool> ConfirmByTypingAsync(string name, string title, string action, string body)
    {
        var xamlRoot = root();
        if (xamlRoot is null) return false;

        var input = new TextBox { PlaceholderText = name };

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = $"Type '{name}' to confirm:" },
                    input,
                },
            },
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;

        if (string.Equals(input.Text.Trim(), name, StringComparison.Ordinal)) return true;

        show(InfoBarSeverity.Warning, "Nothing was changed", "The name did not match.");
        return false;
    }

    /// <summary>Asks for a single value. Null when cancelled or left empty.</summary>
    private async Task<string?> PromptAsync(
        string title, string body, string placeholder, string action, string initial = "")
    {
        var xamlRoot = root();
        if (xamlRoot is null) return null;

        var input = new TextBox { PlaceholderText = placeholder, Text = initial };

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = new StackPanel
            {
                Spacing = 12,
                Children = { new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap }, input },
            },
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        var value = input.Text.Trim();
        return value.Length == 0 ? null : value;
    }
}
