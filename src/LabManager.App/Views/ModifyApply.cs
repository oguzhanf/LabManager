using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Automation;
using LabManager.Core.Builder;
using LabManager.Core.Inventory;
using Microsoft.UI.Xaml;

namespace LabManager.App.Views;

/// <summary>
/// Reviews a change to an existing lab and starts it. The page that modifies a lab and the action that removes one machine
/// both come here, so the user confirms the same plan in the same way.
/// </summary>
internal static class ModifyApply
{
    /// <summary>Shows what the change does. When a virtual machine is deleted, the user types the name of the lab.</summary>
    /// <param name="undeployed">Machines the lab defines and this host does not have. Adding machines creates them too.</param>
    public static async Task<bool> ConfirmAsync(XamlRoot root, string labName, LabModifyPlan plan, IReadOnlyCollection<string>? undeployed = null) =>
        await PlanFlow.ReviewAndApplyAsync(root, $"Change '{labName}'",
            _ => Task.FromResult(HostLabReview.Modify(plan, undeployed ?? [], DateTimeOffset.Now)), _ => Task.FromResult(labName)) is not null;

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

    /// <summary>Reviews and starts the change of a lab on this host.</summary>
    /// <returns>The job id, or null when the user did not start it.</returns>
    public static async Task<string?> StartAsync(XamlRoot root, LabOverview lab, LabModifyPlan plan)
    {
        var parameters = Parameters(lab.Name, plan);
        var undeployed = lab.Machines.Where(m => !m.IsDeployed).Select(m => m.Name).ToList();
        var review = HostLabReview.Modify(plan, undeployed, DateTimeOffset.Now);
        return await PlanFlow.ReviewAndApplyAsync(root, $"Change '{lab.Name}'",
            ct => plan.Add.Count > 0 ? LabCapabilities.AddBlockersAsync(review, lab.Definition.VmPath, ct) : Task.FromResult(review), _ => App.Automation.StartJobAsync("ModifyLab", parameters));
    }

    /// <summary>
    /// The same for a lab in Azure. Removing machines and changing sizes works without AutomatedLab and comes first. Adding
    /// machines is a job of AutomatedLab, which has to find the lab as it is by then.
    /// </summary>
    /// <returns>The job id, and whether machines are still to be added afterwards. Null when the user did not start it.</returns>
    public static async Task<(string JobId, bool HasMore)?> StartInAzureAsync(XamlRoot root, LabOverview lab, LabModifyPlan plan)
    {
        if (plan.Remove.Count > 0 || plan.RunnableResize.Count > 0)
        {
            var first = await PlanFlow.ReviewAndApplyAsync(root, $"Change '{lab.Name}'", async ct =>
            {
                var change = await AzureFeature.LabPlans.ChangeAsync(lab, [.. plan.Remove.Select(r => r.Name)], [.. plan.RunnableResize.Select(r => (r.Name, r.ToAzureSize))], ct);
                return plan.Add.Count == 0 ? change : change with { Summary = $"This comes first. {Format.Count(plan.Add.Count, "new machine")} can be reviewed when it is done." };
            });
            return first is null ? null : (first, plan.Add.Count > 0);
        }

        var job = await AzureLabJobs.ReviewAndStartAsync(root, $"Add machines to '{lab.Name}'", ct => AzureFeature.LabReviews.AddAsync(lab, plan, ct));
        return job is null ? null : (job, false);
    }
}
