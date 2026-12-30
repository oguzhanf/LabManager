using LabManager.App.Features;
using LabManager.Azure.Arm;
using LabManager.Azure.Labs;
using LabManager.Core.Builder;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.App.Services;

/// <summary>
/// Changes to machines and labs in Azure, the same for every page and for the assistant. A machine of a lab is also
/// changed in the definition of the lab, or AutomatedLab would bring back what was before.
/// </summary>
internal static class AzureChanges
{
    /// <summary>The lab that defines a machine in Azure, with the name the machine has there.</summary>
    public static (LabOverview Lab, string Machine)? FindLab(AzureMachine machine)
    {
        var id = ArmId.MapNode(machine.Id);
        foreach (var lab in App.Host.Current?.Labs ?? [])
            if (lab.Machines.FirstOrDefault(m => m.Platform == LabPlatform.Azure && m.IdentityKey == id) is { } found) return (lab, found.Name);
        return null;
    }

    /// <summary>The lab that has a resource group of the subscription for itself. Null for any other group.</summary>
    public static LabOverview? FindLab(string group) => (App.Host.Current?.Labs ?? []).FirstOrDefault(l => l.Definition.Azure is { } azure
        && ArmId.Same(azure.ResourceGroup, group) && ArmId.Same(azure.SubscriptionId, AzureFeature.Session.Current.Subscription?.SubscriptionId));

    public static Task<ChangePlan> ResizeAsync(AzureMachine machine, string size, CancellationToken cancellationToken) => FindLab(machine) is { } found
        ? AzureFeature.LabPlans.ChangeAsync(found.Lab, [], [(found.Machine, size)], cancellationToken)
        : AzureFeature.MachinePlans.ResizeAsync(machine, size, cancellationToken);

    public static Task<ChangePlan> DeleteAsync(AzureMachine machine, CancellationToken cancellationToken) => FindLab(machine) is { } found
        ? AzureFeature.LabPlans.ChangeAsync(found.Lab, [found.Machine], [], cancellationToken)
        : AzureFeature.MachinePlans.DeleteAsync(machine, cancellationToken);

    /// <summary>Creates what a lab still misses and runs the install stages again.</summary>
    public static async Task<AzureLabJob> FinishAsync(LabOverview lab, CancellationToken cancellationToken) =>
        await AzureFeature.LabReviews.FinishAsync(lab, phases: null, await FindMediaAsync(cancellationToken), cancellationToken);

    /// <summary>The ISO files in LabSources, for roles that are installed from one.</summary>
    public static async Task<IReadOnlyCollection<MediaFile>> FindMediaAsync(CancellationToken cancellationToken)
    {
        var sources = await App.Automation.SendAsync<LabSourcesInfo>("GetLabSources", cancellationToken: cancellationToken);
        return [.. (sources?.Isos ?? []).Select(i => new MediaFile(i.Path, i.SizeBytes))];
    }
}
