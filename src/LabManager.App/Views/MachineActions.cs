using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Azure.Inventory;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.HyperV;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// What can be done to a machine as a whole, directly in Hyper-V or in Azure. The same from its row, its pane and the
/// map, so every confirmation exists once. Results are shown by the window, whatever page is open by then.
///
/// Everything here is used on the UI thread.
/// </summary>
internal static class MachineActions
{
    /// <summary>What is being done to which machine, by <see cref="MachineOverview.IdentityKey"/>.</summary>
    private static readonly Dictionary<string, string> Work = new(StringComparer.OrdinalIgnoreCase);

    private static HyperVOperations Ops => HyperVHost.Operations;

    /// <summary>Raised when an operation on a machine starts or ends.</summary>
    public static event Action? WorkChanged;

    public static bool IsBusy(MachineOverview machine) => Work.ContainsKey(machine.IdentityKey);

    /// <summary>The state of a machine, or what is being done to it.</summary>
    public static StatusLook LookOf(MachineOverview machine) =>
        Work.TryGetValue(machine.IdentityKey, out var doing) ? new StatusLook(StatusKind.Progress, doing)
        : machine.Azure?.IsBilledWhileOff == true ? new StatusLook(StatusKind.Caution, "Off, still billed")
        : Status.Of(machine.State, machine.IsMissing);

    /// <param name="isInsideLab">True in the list of its lab, where a machine that runs is one to stop. Only for Azure: Hyper-V machines have other actions there.</param>
    public static ResourceActions For(MachineOverview machine, Func<XamlRoot?> root, bool isInsideLab = false)
    {
        List<ResourceAction> elsewhere = [ResourceAction.OpenPage("Show on map", "\uE707", "Map", LabGraphBuilder.MachineIdOf(machine))];
        if (machine.LabName.Length > 0) elsewhere.Insert(0, ResourceAction.OpenPage("Open lab", "\uE821", "LabDetail", machine.LabName));

        if (machine.Azure is { } azure) return ForAzure(machine, azure, elsewhere, isInsideLab);

        // Defined by a lab, but not deployed: there is nothing to act on.
        if (machine.Host is not { } host) return new ResourceActions(null, elsewhere);

        var name = machine.Name;
        var state = machine.State;
        var idle = !IsBusy(machine);
        var running = state == VmState.Running;
        var paused = state == VmState.Paused;

        ResourceAction Change(string text, string glyph, bool isEnabled, Func<Task> run, string hint = "") =>
            new(text, glyph, run, CapabilityArea.Machines) { IsEnabled = idle && isEnabled, Hint = hint };

        ResourceAction Power(
            string text, string glyph, bool isEnabled, string doing, string done, Func<string, CancellationToken, Task<HyperVOperationResult>> run,
            string hint = "", string? question = null, string consequence = "") =>
            Change(text, glyph, isEnabled, async () =>
            {
                if (question is not null && !await Dialogs.ConfirmAsync(root()!, question, consequence, text.TrimEnd('…'))) return;
                await RunAsync(machine, doing, $"{name} {done}", $"{name}: {text.TrimEnd('…').ToLowerInvariant()} failed", id => run(id, default));
            }, hint);

        var connect = ResourceAction.Open("Connect", "\uE7F4", () => HyperVHost.OpenConsole(host.Name))
            with { Hint = "Shows the screen of the machine" };
        var start = Power("Start", "\uE768", state is VmState.Off or VmState.Saved, "Starting", "was started", Ops.StartVmAsync);
        var resume = Power("Resume", "\uE768", paused || state == VmState.Saved, "Resuming", "was resumed", Ops.ResumeVmAsync,
            "Continues a paused machine, or starts a saved one");

        return new ResourceActions(
            state is VmState.Off or VmState.Saved ? start : paused ? resume : connect,
            [
                connect,
                start,
                Power("Shut down", "\uE7E8", running, "Shutting down", "was asked to shut down", Ops.ShutdownVmAsync, "Asks the guest to shut down"),
                Power("Turn off…", "\uE71A", running || paused, "Turning off", "was turned off", Ops.StopVmAsync,
                    question: $"Turn off '{name}'?",
                    consequence: "This cuts the power without shutting the guest down. Unsaved data in the guest is lost."),
                Power("Reset…", "\uE72C", running, "Resetting", "was reset", Ops.RestartVmAsync,
                    question: $"Reset '{name}'?",
                    consequence: "A reset restarts the machine immediately, like pressing the reset button."),
                Power("Pause", "\uE769", running, "Pausing", "was paused", Ops.SuspendVmAsync, "Keeps it in memory") with { StartsGroup = true },
                resume,
                Power("Save", "\uE74E", running || paused, "Saving", "was saved", Ops.SaveVmAsync, "Writes its state to disk and stops it"),
                ResourceAction.OpenPage("Guest access", "\uE756", "Guest", host.Name)
                    with { StartsGroup = true, Hint = "Run scripts, turn on SSH, open a terminal" },
                .. elsewhere,
                Change("Rename…", "\uE8AC", true, () => RenameAsync(machine, root)) with { StartsGroup = true },
                Change("Delete…", "\uE74D", state == VmState.Off, () => DeleteAsync(machine, root),
                    state == VmState.Off ? "" : "Turn the machine off first"),
            ]);
    }

    /// <summary>Turns a machine in Azure on and off. Everything else about it is on its own page.</summary>
    private static ResourceActions ForAzure(MachineOverview machine, AzureMachine azure, IReadOnlyList<ResourceAction> elsewhere, bool isInsideLab)
    {
        var isOff = machine.State == VmState.Off;
        var isRunning = machine.State == VmState.Running;

        ResourceAction Power(string text, string glyph, bool isEnabled, string doing, string done, Func<Task> run, string hint = "") => new(text, glyph,
            () => RunInAzureAsync([machine], doing, $"{machine.Name} {done}", $"{machine.Name}: {text.ToLowerInvariant()} failed", run), CapabilityArea.Azure)
        {
            IsEnabled = !IsBusy(machine) && isEnabled, Hint = hint,
        };

        var start = Power("Start", "\uE768", isOff, "Starting", "was started", () => AzureFeature.Machines.StartAsync(azure));
        var stop = Power("Stop", "\uE71A", isRunning || azure.IsBilledWhileOff, "Stopping", "was stopped", () => AzureFeature.Machines.StopAsync(azure),
            "Shuts it down and gives its hardware back. Then only its disks are billed.");
        var open = ResourceAction.OpenPage("Open machine", "\uE977", AzureMap.MachinesPage, azure.Id);

        return new ResourceActions(
            azure.IsBilledWhileOff || (isInsideLab && isRunning) ? stop : isOff ? start : open,
            [
                start,
                stop,
                Power("Restart", "\uE72C", isRunning, "Restarting", "was restarted", () => AzureFeature.Machines.RestartAsync(azure)),
                open with { StartsGroup = true },
                .. elsewhere,
            ]);
    }

    /// <summary>
    /// Turns machines in Azure on or off: their rows show it until their new state was read, and the window says how it
    /// went. It takes some minutes. Azure finishes what it has begun, also without the app.
    /// </summary>
    internal static async Task RunInAzureAsync(IReadOnlyList<MachineOverview> machines, string doing, string done, string failed, Func<Task> operation)
    {
        if (machines.Any(IsBusy)) return;

        foreach (var machine in machines) Work[machine.IdentityKey] = doing;
        WorkChanged?.Invoke();

        try
        {
            await operation();
            App.Notify(InfoBarSeverity.Success, done, "");
        }
        catch (Exception ex)
        {
            App.Log($"{failed}: {ex}");
            App.Notify(InfoBarSeverity.Error, failed, ex.Message);
        }
        finally
        {
            await App.Host.RefreshAllAsync();
            foreach (var machine in machines) Work.Remove(machine.IdentityKey);
            WorkChanged?.Invoke();
        }
    }

    /// <summary>
    /// Runs one operation on a machine: its rows show it while it runs, and the window says how it went. Null when
    /// another operation on this machine is still running.
    /// </summary>
    public static async Task<HyperVOperationResult?> RunAsync(
        MachineOverview machine, string doing, string done, string failed, Func<string, Task<HyperVOperationResult>> operation,
        Func<HyperVOperationResult, string>? note = null)
    {
        var id = machine.Host!.Id;
        if (!Work.TryAdd(machine.IdentityKey, doing)) return null;
        WorkChanged?.Invoke();

        try
        {
            var result = await operation(id);

            if (result.Success)
                App.Notify(InfoBarSeverity.Success, done, note?.Invoke(result) ?? "");
            else
                Report(result, failed);

            await App.Host.RefreshAsync();
            return result;
        }
        finally
        {
            Work.Remove(machine.IdentityKey);
            WorkChanged?.Invoke();
        }
    }

    /// <summary>
    /// Saves settings of a machine that take one operation each. Stops at the first that fails. Does nothing, and
    /// says so, when nothing was changed.
    /// </summary>
    public static async Task SaveAsync(MachineOverview machine, string what, IReadOnlyList<Func<string, Task<HyperVOperationResult>>> steps)
    {
        if (steps.Count == 0)
        {
            App.Notify(InfoBarSeverity.Informational, "Nothing to save", $"{machine.Name}: the {what} is as before.");
            return;
        }

        try
        {
            await RunAsync(machine, "Saving", $"{machine.Name}: {what} saved", $"{machine.Name}: {what} was not saved", async id =>
            {
                var result = await steps[0](id);
                foreach (var step in steps.Skip(1))
                {
                    if (!result.Success) break;
                    result = await step(id);
                }

                return result;
            });
        }
        catch (ArgumentException ex)
        {
            // What was typed is not valid. Nothing was started for it.
            App.Notify(InfoBarSeverity.Error, $"{machine.Name}: {what} was not saved", ex.Message);
        }
    }

    public static void Report(HyperVOperationResult result, string failed)
    {
        App.Log($"{failed}: {result.Error}{Environment.NewLine}{result.ErrorDetail}");
        App.Notify(result.Cancelled || result.TimedOut ? InfoBarSeverity.Warning : InfoBarSeverity.Error, failed, result.Error ?? "Unknown error.");
    }

    private static async Task RenameAsync(MachineOverview machine, Func<XamlRoot?> root)
    {
        var message = machine.IsLabManaged
            ? $"AutomatedLab finds machines by name. After this, {machine.LabName} no longer finds the machine."
            : "";
        var name = await Dialogs.PromptAsync(root()!, $"Rename '{machine.Name}'", "New name", machine.Name, "Rename", message);
        if (name is null || name == machine.Name) return;

        await RunAsync(machine, "Renaming", $"{machine.Name} is now called {name}", $"{machine.Name}: rename failed", id => Ops.RenameVmAsync(id, name));
    }

    private static async Task DeleteAsync(MachineOverview machine, Func<XamlRoot?> root)
    {
        // List what would go before asking.
        var answer = await Ops.GetRemovalPlanAsync(machine.Host!.Id);
        if (!answer.Success || answer.GetData<RemovalPlan>() is not { } plan)
        {
            Report(answer, $"{machine.Name} was not deleted, because its disks could not be read");
            return;
        }

        var boxes = plan.Disks.Select(disk => (Disk: disk, Box: new CheckBox
        {
            Content = new TextBlock
            {
                Text = $"Also delete {disk.Path}" + (disk.SizeBytes is { } size ? $" ({Format.Bytes(size)})" : "")
                    + (disk.AttachedDirectly ? "" : ", the parent of a disk of this machine")
                    + (disk.SharedWithOtherVm ? ". Another machine uses it, so it is kept." : ""),
                TextWrapping = TextWrapping.Wrap,
            },
            IsEnabled = !disk.SharedWithOtherVm,
        })).ToList();

        var choices = new StackPanel { Spacing = 4 };
        choices.Children.Add(new TextBlock
        {
            Text = (plan.CheckpointCount > 0 ? $"It has {Format.Count(plan.CheckpointCount, "checkpoint")}, which are lost too. " : "")
                + (boxes.Count > 0 ? "Its disk files are kept unless you select them:" : "It has no disks."),
            TextWrapping = TextWrapping.Wrap,
        });
        foreach (var (_, box) in boxes) choices.Children.Add(box);

        if (!await Dialogs.ConfirmTypedAsync(root()!, $"Delete '{machine.Name}'?",
                $"This removes the virtual machine '{machine.Name}' from Hyper-V. It cannot be undone.",
                machine.Name, "Delete", new ScrollViewer { MaxHeight = 260, Content = choices }))
            return;

        var paths = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Disk.Path).ToList();
        await RunAsync(machine, "Deleting", $"{machine.Name} was deleted", $"{machine.Name}: delete failed", id => Ops.RemoveVmAsync(id, paths),
            result => result.GetData<RemoveVmOutcome>() is { SkippedVhds.Count: > 0 } outcome
                ? "Kept: " + string.Join("; ", outcome.SkippedVhds.Select(s => $"{s.Path} ({s.Reason})"))
                : "");
    }
}
