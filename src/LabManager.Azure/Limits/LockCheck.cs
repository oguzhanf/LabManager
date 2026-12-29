using LabManager.Azure.Arm;
using LabManager.Core.Plans;

namespace LabManager.Azure.Limits;

/// <summary>Finds locks that would stop a plan, so that it does not start instead of ending halfway.</summary>
internal static class LockCheck
{
    /// <summary>Adds a blocker for each lock that is in the way of a step the plan has so far.</summary>
    public static async Task AddAsync(ArmPlanBuilder plan, AzureLimits limits, CancellationToken cancellationToken)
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
