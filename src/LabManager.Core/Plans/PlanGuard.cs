using LabManager.Core.Capabilities;

namespace LabManager.Core.Plans;

/// <summary>
/// The one gate every plan passes before it runs: when a job is started, and again inside the job's own
/// process. Pages can check earlier to explain, but they cannot skip this.
/// </summary>
public static class PlanGuard
{
    /// <summary>Throws, with a message for the user, unless the plan may be applied now.</summary>
    /// <exception cref="AccessDeniedException">An area the plan changes is not at Manage.</exception>
    /// <exception cref="InvalidOperationException">The plan is blocked, not approved, or incomplete.</exception>
    public static void EnsureCanApply(
        ChangePlan plan,
        PlanApproval approval,
        IAccessPolicy access,
        IReadOnlyDictionary<string, string>? secrets = null)
    {
        if (FindDefect(plan) is { } defect)
            throw new InvalidOperationException($"The plan '{plan.Title}' is not valid: {defect}");

        foreach (var area in plan.Areas) access.RequireManage(area, $"Applying '{plan.Title}'");

        if (plan.Blockers.Count > 0)
            throw new InvalidOperationException($"'{plan.Title}' cannot be applied: {string.Join(" ", plan.Blockers)}");

        if (approval.PlanId != plan.Id)
            throw new InvalidOperationException($"'{plan.Title}' changed after it was reviewed. Review it again, then apply it.");

        if (plan.IsDestructive
            && !string.Equals(approval.TypedConfirmation?.Trim(), plan.ConfirmationName, StringComparison.Ordinal))
            throw new InvalidOperationException($"Type '{plan.ConfirmationName}' to confirm '{plan.Title}'.");

        foreach (var secret in plan.Secrets)
        {
            if (secrets is null || !secrets.TryGetValue(secret.Name, out var value) || value.Length == 0)
                throw new InvalidOperationException($"'{plan.Title}' needs a value for: {secret.Prompt}.");
        }

        if (secrets is not null && ContainsSecret(plan, secrets.Values))
            throw new InvalidOperationException(
                $"A secret for '{plan.Title}' also appears in the plan itself, for example as part of a name. " +
                "Plans are logged, so it was not started. Use a different secret.");
    }

    /// <summary>What is wrong with how the plan was built, or null. A defect is a bug in the feature that built it.</summary>
    public static string? FindDefect(ChangePlan plan)
    {
        if (plan.Areas.Count == 0) return "it names no area.";
        if (string.IsNullOrWhiteSpace(plan.Scope)) return "it has no scope.";
        if (plan.Steps.Any(s => string.IsNullOrWhiteSpace(s.Id))) return "a step has no id.";

        var duplicate = plan.Steps.GroupBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) return $"two steps have the id '{duplicate.Key}'.";

        return plan.IsDestructive && string.IsNullOrWhiteSpace(plan.ConfirmationName)
            ? "it is destructive but does not say what the user must type to confirm."
            : null;
    }

    private static bool ContainsSecret(ChangePlan plan, IEnumerable<string> secrets)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(plan, PlanJson.Options);
        return new SecretRedactor(secrets).Redact(node);
    }
}
