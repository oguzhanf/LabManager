using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Azure.Labs;
using LabManager.Azure.Machines;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;

namespace LabManager.App.Views;

/// <summary>
/// What <see cref="LabActions"/> offers for a lab in Azure. Machines are turned on and off at once, as in Hyper-V.
/// Everything that creates or deletes something is reviewed first, and needs Labs and Azure at Manage.
/// </summary>
internal static class AzureLabActions
{
    /// <param name="more">The actions that only open something. They come first in the menu.</param>
    public static ResourceActions For(LabOverview lab, Func<XamlRoot?> root, List<ResourceAction> more)
    {
        var machines = lab.Machines.Where(m => m.Azure is not null).ToList();
        var idle = IsIdle(lab);
        var isCopy = lab.IsDuplicateOfAnotherLab;
        var canInstall = idle && !isCopy && lab.Health is LabHealth.NotDeployed or LabHealth.PartiallyDeployed;

        ResourceAction Power(string text, string glyph, bool start, Func<MachineOverview, bool> which, string hint) =>
            new(text, glyph, () => SetPowerAsync(lab, start, machines.Where(which).ToList()), CapabilityArea.Azure) { IsEnabled = idle && machines.Any(which), Hint = hint };

        var turnOn = Power("Start", "\uE768", true, m => m.State != VmState.Running, "Starts its machines, domain controllers first");
        var turnOff = Power("Stop", "\uE71A", false, m => m.State != VmState.Off || m.Azure!.IsBilledWhileOff,
            "Shuts its machines down and gives their hardware back. Then only the disks are billed.");
        var install = Reviewed(lab.DeployedCount > 0 ? "Install remaining…" : "Install…", "\uE896", canInstall, () => ReviewAsync(root,
            $"Finish '{lab.Name}'", ct => AzureChanges.FinishAsync(lab, ct)), "Shows what is missing in Azure and what it costs, then creates it");

        more.AddRange([turnOn with { StartsGroup = true }, turnOff, install]);

        // The copy names the machines of the original. Lab Manager must not delete those with it.
        if (!isCopy)
            more.Add(Reviewed("Remove lab…", "\uE74D", idle, () => ReviewAsync(root, $"Remove '{lab.Name}'", ct => AzureFeature.LabReviews.RemoveAsync(lab.Name, ct)),
                "Shows everything in its resource group, then deletes it") with { StartsGroup = true });

        // Without an answer from Azure there is nothing to act on, and the Azure page is where to get one.
        var main = LabActions.OpenJobOf(lab)
            ?? (canInstall ? install
                : lab.Health == LabHealth.Unknown ? ResourceAction.OpenPage(AzureFeature.Session.Current.IsSignedIn ? "Open Azure" : "Sign in", "\uE753", "Azure")
                : isCopy ? null
                : lab.Machines.Count == 0 ? LabActions.ModifyOf(lab)
                : lab.DeployedCount == 0 ? null
                : lab.RunningCount < lab.DeployedCount ? turnOn : turnOff);
        return new ResourceActions(main, more);
    }

    /// <summary>The same as everywhere else for the machine, and what changes the lab.</summary>
    public static ResourceActions ForMachine(LabOverview lab, MachineOverview machine, Func<XamlRoot?> root)
    {
        var direct = MachineActions.For(machine, root, isInsideLab: true);
        var remove = Reviewed("Remove from lab…", "\uE74D", IsIdle(lab), async () =>
        {
            var title = $"Remove '{machine.Name}' from '{lab.Name}'";
            if (await PlanFlow.ReviewAndApplyAsync(root()!, title, ct => AzureFeature.LabPlans.ChangeAsync(lab, [machine.Name], [], ct)) is { } job)
                await LabActions.AnnounceAsync(job, title);
        }, "Shows what changes before anything happens");

        return direct with { More = [.. direct.More, remove with { StartsGroup = true }] };
    }

    private static bool IsIdle(LabOverview lab) => !LabActions.IsBusy(lab) && !lab.Machines.Any(MachineActions.IsBusy);

    private static ResourceAction Reviewed(string text, string glyph, bool isEnabled, Func<Task> run, string hint) =>
        new(text, glyph, run, CapabilityArea.Labs) { AlsoNeeds = CapabilityArea.Azure, IsEnabled = isEnabled, Hint = hint };

    private static async Task ReviewAsync(Func<XamlRoot?> root, string title, Func<CancellationToken, Task<AzureLabJob>> build)
    {
        if (await AzureLabJobs.ReviewAndStartAsync(root()!, title, build) is { } job) await LabActions.AnnounceAsync(job, title);
    }

    private static Task SetPowerAsync(LabOverview lab, bool start, IReadOnlyList<MachineOverview> machines) => MachineActions.RunInAzureAsync(
        machines, start ? "Starting" : "Stopping", $"{lab.Name} was {(start ? "started" : "stopped")}", $"{lab.Name}: {(start ? "start" : "stop")} failed",
        () => AzureFeature.Machines.SetPowerAsync(AzureMachineOperations.StartOrder(lab), start));
}
