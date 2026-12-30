using LabManager.Azure.Arm;
using LabManager.Core.Plans;

namespace LabManager.Azure.Limits;

/// <summary>
/// Finds locks and missing permissions that would stop a plan, so that it does not start instead of ending halfway.
/// Every plan for Azure goes through it when its steps are complete.
/// </summary>
internal static class PlanCheck
{
    public static async Task AddAsync(ArmPlanBuilder plan, AzureLimits limits, CancellationToken cancellationToken)
    {
        await AddLocksAsync(plan, limits, cancellationToken);
        await AddPermissionsAsync(plan, limits, cancellationToken);
    }

    /// <summary>
    /// Asks at the resource group, because many accounts may change one group and nothing else. A group that the plan
    /// creates has no permissions of its own yet, so there the subscription's count.
    /// </summary>
    private static async Task AddPermissionsAsync(ArmPlanBuilder plan, AzureLimits limits, CancellationToken cancellationToken)
    {
        var created = plan.Changes.Where(c => c.Operation == ArmOperation.Create && ArmId.TypeOf(c.ResourceId) == ArmTypes.ResourceGroups)
            .Select(c => ArmId.NameOf(c.ResourceId)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var place in plan.Changes.GroupBy(c => ArmId.GroupOf(c.ResourceId), StringComparer.OrdinalIgnoreCase))
        {
            var group = place.Key.Length == 0 || created.Contains(place.Key) ? null : place.Key;
            AzurePermissions may;
            try { may = await limits.GetPermissionsAsync(group, cancellationToken); }
            catch (ArmException) { continue; } // Azure still refuses what the account may not do.

            foreach (var action in place.Select(ActionOf).Distinct(StringComparer.OrdinalIgnoreCase).Where(a => !may.Allows(a)))
                plan.Blockers.Add($"Your account has no permission for this in {(group is null ? "the subscription" : $"the resource group '{group}'")}: {action}.");
        }
    }

    /// <summary>What Azure calls the permission for a change: "Microsoft.Network/virtualNetworks/write".</summary>
    private static string ActionOf(ArmChange change)
    {
        var type = ArmId.TypeOf(change.ResourceId) is var known && known.Equals(ArmTypes.ResourceGroups, StringComparison.OrdinalIgnoreCase)
            ? "Microsoft.Resources/subscriptions/resourceGroups" : known;
        return change.Operation switch
        {
            ArmOperation.Delete => $"{type}/delete",
            ArmOperation.Power => $"{type}/{(change.Start ? "start" : "deallocate")}/action",
            ArmOperation.Register => $"{ArmId.NameOf(change.ResourceId)}/register/action",
            _ => $"{type}/write",
        };
    }

    /// <summary>Adds a blocker for each lock that is in the way of a step the plan has so far.</summary>
    private static async Task AddLocksAsync(ArmPlanBuilder plan, AzureLimits limits, CancellationToken cancellationToken)
    {
        var steps = plan.Steps.Where(s => s.Resource.Id is not null && s.Action != ChangeAction.NoChange).ToList();
        foreach (var group in steps.Select(s => ArmId.GroupOf(s.Resource.Id!)).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<AzureLock> locks;
            try { locks = await limits.GetLocksAsync(group, cancellationToken); }
            catch (ArmException) { continue; } // A new group, or no permission to see locks. Azure still refuses what a lock forbids.

            foreach (var found in locks)
            {
                var scope = found.Id[..Math.Max(0, found.Id.IndexOf("/providers/Microsoft.Authorization/locks/", StringComparison.OrdinalIgnoreCase))];
                bool IsIn(string id, string parent) => ArmId.Same(id, parent) || id.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase);

                // A lock covers everything below it, and whatever is deleted goes with everything in it.
                var stopped = steps.FirstOrDefault(s => (found.IsReadOnly || s.Action == ChangeAction.Delete)
                    && (IsIn(s.Resource.Id!, scope) || (s.Action == ChangeAction.Delete && IsIn(scope, s.Resource.Id!))));
                if (stopped is not null)
                    plan.Blockers.Add($"The lock '{found.Name}' on '{ArmId.NameOf(scope)}' does not let anyone {(found.IsReadOnly ? "change" : "delete")} '{stopped.Resource.Name}'. " +
                        "Remove it in the Azure portal first, if that is what you want.");
            }
        }
    }
}
