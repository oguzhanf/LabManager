using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// What can be done to a lab, and to a machine as a part of its lab. The same on every page, so the confirmations
/// exist once. Long work runs as a job through AutomatedLab: the lab shows it while it runs, and the window says
/// how it ended.
/// </summary>
internal static class LabActions
{
    /// <summary>Labs whose job is being started and is not in the job list yet.</summary>
    private static readonly HashSet<string> Starting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether something is being done to the lab right now.</summary>
    internal static bool IsBusy(LabOverview lab) => Starting.Contains(lab.Name) || App.Jobs.RunningOnLab(lab) is not null;

    /// <param name="isOpen">True on the page of the lab, which needs no action that opens it.</param>
    public static ResourceActions For(LabOverview lab, Func<XamlRoot?> root, bool isOpen = false)
    {
        // The page of the lab shows Modify as a button of its own.
        var showOnMap = ResourceAction.OpenPage("Show on map", "\uE707", "Map", LabGraphBuilder.LabIdPrefix + lab.Name);
        List<ResourceAction> more = isOpen ? [showOnMap]
            : [ResourceAction.OpenPage("Open", "\uE8A7", "LabDetail", lab.Name), .. ModifyOf(lab) is { } change ? [change] : Array.Empty<ResourceAction>(), showOnMap];

        // Everything else works with the definition.
        if (lab.Health == LabHealth.NotTrusted)
            return new ResourceActions(OpenJobOf(lab) ?? ResourceAction.OpenPage("Open Capabilities", "\uE9D9", "Capabilities", LabCapabilities.Definitions), more);

        // LabFacts.ProblemOf says why the others have no more than this.
        return lab.Definition.IsHyperVOnly ? ForHyperV(lab, root, more)
            : lab.Definition.IsAzureOnly ? AzureLabActions.For(lab, root, more)
            : new ResourceActions(null, more);
    }

    private static ResourceActions ForHyperV(LabOverview lab, Func<XamlRoot?> root, List<ResourceAction> more)
    {
        var idle = !IsBusy(lab);
        var isCopy = lab.IsDuplicateOfAnotherLab;
        var hasMachines = idle && lab.DeployedCount > 0;
        var canInstall = idle && !isCopy && lab.Health is LabHealth.NotDeployed or LabHealth.PartiallyDeployed;

        ResourceAction Change(string text, string glyph, bool isEnabled, Func<Task> run, string hint = "") =>
            new(text, glyph, run, CapabilityArea.Labs) { IsEnabled = isEnabled, Hint = hint };

        var start = Change("Start", "\uE768", hasMachines && lab.RunningCount < lab.DeployedCount, () => RunAsync(lab, "StartLab"), "Starts its machines in the right order");
        var stop = Change("Stop", "\uE71A", hasMachines && lab.RunningCount > 0, () => RunAsync(lab, "StopLab"), "Shuts its machines down");
        var install = Change(lab.DeployedCount > 0 ? "Install remaining" : "Install", "\uE896", canInstall, () => RunAsync(lab, "InstallLab"),
            "Creates the machines that are not on this host");

        more.AddRange(
        [
            start with { StartsGroup = true },
            stop,
            install,
            Change("Create checkpoint…", "\uE722", hasMachines, () => CheckpointAsync(lab, root)) with { StartsGroup = true },
            Change("Restore checkpoint…", "\uE7A7", hasMachines, () => RestoreCheckpointAsync(lab, root)),
            Change("Remove checkpoint…", "\uE738", hasMachines, () => RemoveCheckpointAsync(lab, root)),
            Change("Export…", "\uEDE1", hasMachines, () => ExportAsync(lab, root)) with { StartsGroup = true },
        ]);

        // For a backup copy, Remove would delete the machines of the original. The job refuses that as well.
        if (!isCopy)
            more.Add(Change("Remove lab…", "\uE74D", idle, () => RemoveAsync(lab, root), "Deletes the machines and disks of this lab") with { StartsGroup = true });

        // Safe when the lab has no machines of its own on this host.
        if (isCopy || lab.Health is LabHealth.NotDeployed or LabHealth.NoMachinesDefined or LabHealth.Unreadable)
            more.Add(Change("Delete definition only…", "\uE74D", idle, () => DeleteDefinitionAsync(lab, root),
                "Deletes only the folder of this lab. No machine is touched.") with { StartsGroup = isCopy });

        var main = OpenJobOf(lab) is { } job ? job
            : canInstall ? install
            : isCopy || lab.Health == LabHealth.Unreadable ? null
            : lab.Machines.Count == 0 ? ModifyOf(lab)
            : lab.DeployedCount == 0 ? null
            : lab.RunningCount < lab.DeployedCount ? start
            : stop;
        return new ResourceActions(main, more);
    }

    /// <summary>Opens the job that is working on the lab. Null while there is none.</summary>
    internal static ResourceAction? OpenJobOf(LabOverview lab) =>
        App.Jobs.RunningOnLab(lab) is { } job ? ResourceAction.OpenPage("Open job", "\uE9D5", "Jobs", job.JobId) : null;

    /// <summary>Null for a lab that Lab Manager does not change, see <see cref="Places.WhyNotManaged"/> and <see cref="LabHealth.NotTrusted"/>.</summary>
    public static ResourceAction? ModifyOf(LabOverview lab) => lab.Health == LabHealth.NotTrusted || Places.WhyNotManaged(lab.Definition) is not null ? null
        : ResourceAction.OpenPage("Modify…", "\uE70F", "ModifyLab", lab.Name) with
        {
            Area = CapabilityArea.Labs,
            AlsoNeeds = lab.Definition.IsAzureOnly ? CapabilityArea.Azure : null,
            IsEnabled = !IsBusy(lab) && lab.Health != LabHealth.Unreadable,
            Hint = "Add or remove machines, or change their size",
        };

    /// <summary>What can be done to a machine through its lab. For the rest, open the machine.</summary>
    public static ResourceActions ForMachine(LabOverview lab, MachineOverview machine, Func<XamlRoot?> root)
    {
        // What works on the machine itself needs no definition.
        if (lab.Health == LabHealth.NotTrusted) return MachineActions.For(machine, root, isInsideLab: true);

        // The jobs of AutomatedLab only work on labs that are completely on this host.
        if (lab.Definition.IsAzureOnly) return AzureLabActions.ForMachine(lab, machine, root);
        if (!lab.Definition.IsHyperVOnly) return MachineActions.For(machine, root, isInsideLab: true);

        var idle = !IsBusy(lab) && !MachineActions.IsBusy(machine);
        var canStart = machine.State is VmState.Off or VmState.Saved or VmState.Paused;
        var canStop = machine.State == VmState.Running;

        ResourceAction Change(string text, string glyph, bool isEnabled, Func<Task> run, string hint = "") =>
            new(text, glyph, run, CapabilityArea.Labs) { IsEnabled = idle && isEnabled, Hint = hint };

        Dictionary<string, object?> OnMachine() => new() { ["labName"] = lab.Name, ["machineName"] = machine.Name };

        var start = Change("Start", "\uE768", canStart, () => RunAsync(lab, "StartLabVM", OnMachine()), "Starts it and waits until it answers");
        var stop = Change("Stop", "\uE71A", canStop, () => RunAsync(lab, "StopLabVM", OnMachine()), "Shuts it down and waits until it is off");

        return new ResourceActions(canStop ? stop : canStart ? start : null,
        [
            start,
            stop,
            .. machine.Host is { } host
                ? [
                    ResourceAction.OpenPage("Open machine", "\uE977", "Machines", machine.Name) with { StartsGroup = true },
                    ResourceAction.OpenPage("Guest access", "\uE756", "Guest", host.Name),
                ]
                : Array.Empty<ResourceAction>(),
            Change("Remove from lab…", "\uE74D", true, () => RemoveMachineAsync(lab, machine, root), "Shows what changes before anything happens")
                with { StartsGroup = true },
        ]);
    }

    // ---- Removing ----

    private static async Task RemoveAsync(LabOverview lab, Func<XamlRoot?> root)
    {
        var shared = lab.Machines.Where(m => m.IsSharedAcrossLabs).ToList();
        if (shared.Count > 0)
        {
            var others = string.Join(", ", shared.SelectMany(m => m.SharedWithLabs).Distinct());
            App.Notify(InfoBarSeverity.Warning, $"{lab.Name} shares machines with other labs",
                $"{shared.Count} of its machines are also defined by {others}. Removing {lab.Name} would delete machines " +
                "those labs use. Delete the definitions of the other labs first (use \"Delete definition only\" for backup copies), " +
                "then remove this lab.");
            return;
        }

        if (await Dialogs.ConfirmTypedAsync(root()!, $"Remove '{lab.Name}'?",
                $"This deletes the virtual machines and disks of '{lab.Name}'. It cannot be undone.", lab.Name, "Remove"))
            await RunAsync(lab, "RemoveLab");
    }

    private static async Task DeleteDefinitionAsync(LabOverview lab, Func<XamlRoot?> root)
    {
        var directory = lab.Definition.DirectoryPath;
        var store = App.Inventory.LabStorePath;

        if (!LabDefinitionDeleter.IsInsideStore(directory, store))
        {
            App.Notify(InfoBarSeverity.Error, "Not deleted",
                $"'{directory}' is not inside the AutomatedLab lab store '{store}', so Lab Manager will not delete it.");
            return;
        }

        var consequence = lab.IsDuplicateOfAnotherLab
            ? "The virtual machines are not touched, and the original lab keeps working."
            : "No virtual machines, disks or switches are touched.";
        if (!await Dialogs.ConfirmTypedAsync(root()!, $"Delete the definition of '{lab.Name}'?",
                $"This deletes only the folder\n{directory}\n{consequence} It cannot be undone.", lab.Name, "Delete definition"))
            return;

        Backend.RequireRealMachine();
        await Task.Run(() => LabDefinitionDeleter.Delete(directory, store, AppServices.Access));
        App.Notify(InfoBarSeverity.Success, $"The definition of {lab.Name} was deleted", directory);
        await App.Host.RefreshAsync();
    }

    /// <summary>
    /// Removes one machine from a lab. This is a one-machine change plan: it is planned, validated and confirmed
    /// exactly as on the Modify page (the lab name is typed when a VM is deleted), then runs as a ModifyLab job.
    /// </summary>
    private static async Task RemoveMachineAsync(LabOverview lab, MachineOverview machine, Func<XamlRoot?> root)
    {
        var baseline = LabDraftFromDefinition.Create(lab);
        var draft = LabDraftFromDefinition.Create(lab);
        draft.RemoveMachines(draft.Machines.Where(m => m.ExistingName.Equals(machine.Name, StringComparison.OrdinalIgnoreCase)).ToList());

        // A removal needs no host capacity; the names keep the validator's clash checks meaningful.
        var host = new HostCapacity
        {
            ExistingVmNames = lab.Machines.Select(m => m.Name).ToList(),
            ExistingLabNames = [lab.Name],
        };

        var plan = LabModifyPlanner.Plan(baseline, draft, host, ModifyContext.From(lab));
        if (!plan.CanApply)
        {
            var reasons = plan.Errors.Select(e => e.Message).ToList();
            App.Notify(InfoBarSeverity.Warning, $"{machine.Name} cannot be removed",
                reasons.Count > 0 ? string.Join(" ", reasons) : "The change has nothing to do.");
            return;
        }

        if (await ModifyApply.ConfirmAsync(root()!, lab.Name, plan))
            await RunAsync(lab, "ModifyLab", ModifyApply.Parameters(lab.Name, plan));
    }

    // ---- Checkpoints and export ----

    private static async Task CheckpointAsync(LabOverview lab, Func<XamlRoot?> root)
    {
        var name = await Dialogs.PromptAsync(root()!, $"Checkpoint '{lab.Name}'", "Checkpoint name",
            $"{lab.Name}-{DateTime.Now:yyyyMMdd-HHmm}", "Create", "Takes a checkpoint of every machine in the lab.");
        if (name is not null) await RunAsync(lab, "CheckpointLab", OnCheckpoint(lab, name));
    }

    private static async Task RestoreCheckpointAsync(LabOverview lab, Func<XamlRoot?> root)
    {
        var name = await Dialogs.PromptAsync(root()!, $"Restore a checkpoint of '{lab.Name}'", "Checkpoint name", confirmText: "Restore",
            message: "Every machine in the lab returns to this checkpoint. Changes made since are lost.");
        if (name is not null) await RunAsync(lab, "RestoreLabCheckpoint", OnCheckpoint(lab, name));
    }

    private static async Task RemoveCheckpointAsync(LabOverview lab, Func<XamlRoot?> root)
    {
        var name = await Dialogs.PromptAsync(root()!, $"Remove a checkpoint of '{lab.Name}'", "Checkpoint name", confirmText: "Remove",
            message: "Deletes the checkpoint with this name from every machine in the lab.");
        if (name is not null) await RunAsync(lab, "RemoveLabCheckpoint", OnCheckpoint(lab, name));
    }

    private static Dictionary<string, object?> OnCheckpoint(LabOverview lab, string name) =>
        new() { ["labName"] = lab.Name, ["checkpointName"] = name };

    private static async Task ExportAsync(LabOverview lab, Func<XamlRoot?> root)
    {
        var folder = await Dialogs.PromptAsync(root()!, $"Export '{lab.Name}'", "Destination folder",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LabExports", lab.Name), "Export",
            "Exports the virtual machines of the lab to this folder. This can take a long time and a lot of disk space.");
        if (folder is null) return;

        await RunAsync(lab, "ExportLab", new() { ["labName"] = lab.Name, ["destinationPath"] = folder });
    }

    // ---- Jobs ----

    /// <summary>Starts a job on a lab. It is a process of its own, so it goes on without this page and without the app.</summary>
    private static async Task RunAsync(LabOverview lab, string command, Dictionary<string, object?>? parameters = null)
    {
        if (!Starting.Add(lab.Name)) return;
        try
        {
            await AnnounceAsync(await App.Automation.StartJobAsync(command, parameters ?? new() { ["labName"] = lab.Name }), command);
        }
        finally
        {
            Starting.Remove(lab.Name);
        }
    }

    /// <summary>Says that a job was started, with the way to it.</summary>
    /// <param name="title">What to call it when its log cannot be read yet.</param>
    internal static async Task AnnounceAsync(string jobId, string title)
    {
        await App.Jobs.RefreshAsync();
        App.Notify(InfoBarSeverity.Informational, $"Started: {App.Jobs.Find(jobId)?.Title ?? title}", "It goes on even if you close Lab Manager.",
            "Open job", () => App.NavigateTo("Jobs", jobId));
    }
}
