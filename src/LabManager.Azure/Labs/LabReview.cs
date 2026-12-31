using LabManager.Azure.Arm;
using LabManager.Azure.Limits;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Azure.Labs;

/// <summary>A job in which AutomatedLab works on a lab in Azure, with the plan the user reviews before it starts.</summary>
/// <param name="Command">What the worker calls it: "DeployAzureLab".</param>
/// <param name="Parameters">
/// What the job gets. It names every resource the job may create or delete, and the job refuses all others. A password
/// and the way to sign in are added when the job starts.
/// </param>
/// <param name="Review">AutomatedLab does the work, so no executor applies this plan.</param>
public sealed record AzureLabJob(string Command, IReadOnlyDictionary<string, object?> Parameters, ChangePlan Review);

/// <summary>Collects what a job will do. Each resource gets the step the user sees and the entry the job checks, so the two cannot drift apart.</summary>
internal sealed class LabReview(string lab, string subscriptionId, string group, string region)
{
    public const string PlanKind = "automatedlab.azure";

    public string Lab => lab;
    public string SubscriptionId => subscriptionId;
    public string Group => group;
    public string Region => region;

    public List<ChangeStep> Steps { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Blockers { get; } = [];
    public List<Task<CostLine>> Costs { get; } = [];

    /// <summary>What the job may create in the lab's group, as "type/name" in lower case.</summary>
    public List<string> Expected { get; } = [];

    /// <summary>The machines the job creates, with their images and sizes.</summary>
    public List<object> Machines { get; } = [];

    /// <summary>The files the job copies to LabSources in Azure.</summary>
    public List<object> Media { get; } = [];

    public static string ScopeOf(string subscriptionId, string group) => $"azure-lab:{ArmId.Group(subscriptionId, group)}".ToLowerInvariant();

    public void Expect(string type, string name) => Expected.Add($"{type}/{name}".ToLowerInvariant());

    /// <summary>A resource that AutomatedLab creates in the lab's group.</summary>
    public void Create(string type, string name, params PropertyChange[] shown)
    {
        Expect(type, name);
        var id = ArmId.Of(subscriptionId, group, type, name);
        Add(ChangeAction.Create, new PlanResource(ArmTypes.NameOf(type), name, id, $"{group}, {region}"), $"Create {ArmPlanBuilder.Mention(id)}", shown, "It is deleted with the lab.");
    }

    /// <param name="note">How the change can be undone, or what is lost.</param>
    /// <param name="isReversible">For a loss: whether the same can be made again.</param>
    public void Add(ChangeAction action, PlanResource resource, string title, IReadOnlyList<PropertyChange>? shown = null, string? note = null, bool isLoss = false, bool isReversible = false) =>
        Steps.Add(new ChangeStep
        {
            Id = $"{action}:{resource.Kind}:{resource.Id ?? resource.Name}".ToLowerInvariant(),
            Action = action, Resource = resource, Title = title, Changes = shown ?? [],
            IsDestructive = isLoss, IsReversible = !isLoss || isReversible, ReversalNote = note,
        });

    public ChangePlan ToPlan(string title, string summary, CostEstimate? cost, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        Kind = PlanKind,
        Areas = [CapabilityArea.Azure, CapabilityArea.Labs],
        Scope = ScopeOf(subscriptionId, group),
        Title = title,
        Summary = summary,
        Steps = Steps,
        Warnings = Warnings,
        Blockers = Blockers,
        Cost = cost,
        ConfirmationName = Steps.Any(s => s.IsDestructive) ? lab : null,
        CreatedAt = now,
    };

    /// <summary>Adds a blocker for each lock in the lab's group that would stop the job.</summary>
    /// <param name="deletes">False when the job only creates: a lock against deleting is then no problem.</param>
    public async Task CheckLocksAsync(AzureLimits limits, string lockedGroup, bool deletes, CancellationToken cancellationToken)
    {
        IReadOnlyList<AzureLock> locks;
        try { locks = await limits.GetLocksAsync(lockedGroup, cancellationToken); }
        catch (ArmException) { return; } // No permission to see locks. Azure still refuses what a lock forbids.

        foreach (var found in locks.Where(l => deletes || l.IsReadOnly))
            Blockers.Add($"The lock '{found.Name}' in the resource group '{lockedGroup}' does not let anyone {(found.IsReadOnly ? "change" : "delete")} it. " +
                "Remove it in the Azure portal first, if that is what you want.");
    }
}
