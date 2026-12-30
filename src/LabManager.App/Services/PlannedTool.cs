using System.Runtime.CompilerServices;
using LabManager.Agent.Tools;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.App.Services;

/// <summary>
/// An assistant tool that changes something through a change plan. The plan is built before the user is asked, the
/// approval card shows every step and warning of it, and exactly that plan is applied. Any feature can use it.
/// </summary>
internal static class PlannedTool
{
    /// <param name="build">
    /// Builds the plan. It only reads. An <see cref="ArgumentException"/>, <see cref="FormatException"/> or
    /// <see cref="InvalidOperationException"/> goes back to the model as the reason.
    /// </param>
    /// <param name="start">Starts the work and returns its job id, for plans that no executor applies. Null for all others.</param>
    public static AgentTool Create(
        string name, string description, ToolRisk risk, CapabilityArea area, IReadOnlyList<ToolParam> parameters,
        Func<ToolArgs, CancellationToken, Task<ChangePlan>> build, Func<ChangePlan, PlanApproval, CancellationToken, Task<string>>? start = null)
    {
        // The agent loop passes one arguments object through the check, the approval and the run of a call.
        var plans = new ConditionalWeakTable<ToolArgs, ChangePlan>();

        ChangePlan PlanOf(ToolArgs args) =>
            plans.TryGetValue(args, out var plan) ? plan : throw new InvalidOperationException("There is no reviewed plan for this call.");

        async Task<string?> Check(ToolArgs args, CancellationToken cancellationToken)
        {
            ChangePlan plan;
            try
            {
                plan = await build(args, cancellationToken);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
            {
                return ex.Message;
            }

            if (plan.Blockers.Count > 0) return $"This cannot be done. {string.Join(" ", plan.Blockers)}";
            if (!plan.HasChanges) return "There is nothing to change. It is already as asked for.";
            if (plan.Secrets.Count > 0) return "This needs a secret, which the user has to enter in the app.";
            if (plan.IsDestructive && risk != ToolRisk.Destructive)
                return $"This deletes '{plan.ConfirmationName}'. Use the tool that deletes, so the user confirms the name.";

            plans.AddOrUpdate(args, plan);
            return null;
        }

        return new AgentTool(name, description, risk, parameters, async (args, _, cancellationToken) =>
        {
            var plan = PlanOf(args);
            var approval = new PlanApproval(plan.Id, plan.ConfirmationName);
            var jobId = start is null ? await App.Automation.StartPlanJobAsync(plan, approval, cancellationToken: cancellationToken) : await start(plan, approval, cancellationToken);
            return ToolResult.JobStarted(jobId, plan.Title);
        })
        {
            Area = area,
            PreCheck = Check,
            Describe = args => Describe(PlanOf(args)),
            ConfirmTarget = risk == ToolRisk.Destructive ? args => PlanOf(args).ConfirmationName ?? PlanOf(args).Title : null,
        };
    }

    private static ApprovalContent Describe(ChangePlan plan) => new(Fields:
    [
        new ApprovalField("Plan", plan.Title),
        .. plan.Steps.Where(s => s.Action != ChangeAction.NoChange).SelectMany((s, i) => (IEnumerable<ApprovalField>)
        [
            new($"Step {i + 1}", s.Title),
            .. s.Changes.Select(c => new ApprovalField($"  {c.Name}", c.Before is null ? c.After ?? "" : $"{c.Before} → {c.After ?? "removed"}")),
        ]),
        .. plan.Warnings.Select(w => new ApprovalField("Note", w)),
    ]);
}
