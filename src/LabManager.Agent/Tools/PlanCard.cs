using LabManager.Core.Plans;

namespace LabManager.Agent.Tools;

/// <summary>
/// A change plan on an approval card. The card says all that the review of a plan says. A name alone is not enough: another
/// resource group can have a resource of the same name.
/// </summary>
public static class PlanCard
{
    public static ApprovalContent Describe(ChangePlan plan)
    {
        List<ApprovalField> fields = [new("Plan", plan.Title)];
        if (plan.Summary.Length > 0) fields.Add(new("Summary", plan.Summary));

        var number = 0;
        foreach (var step in plan.Steps.Where(s => s.Action != ChangeAction.NoChange))
        {
            fields.Add(new($"Step {++number}", step.Title));
            fields.Add(new("  Where", PlanText.WhereOf(step.Resource)));
            fields.AddRange(step.Changes.Select(c => new ApprovalField($"  {c.Name}", ValueOf(c, step.Action))));
            if (PlanText.RiskOf(step) is { } risk) fields.Add(new("  Risk", $"{risk}. {step.ReversalNote}".TrimEnd()));
        }

        fields.AddRange(plan.Steps.Where(s => s.Action == ChangeAction.NoChange).Select(s => new ApprovalField("No change", $"{s.Title} ({PlanText.WhereOf(s.Resource)})")));

        if (PlanText.TimeOf(plan) is { } time) fields.Add(new("Takes about", time));
        if (plan.Cost is { } cost)
        {
            fields.Add(new("Costs about", PlanText.TotalOf(cost)));
            fields.AddRange(cost.Lines.Select(l => new ApprovalField($"  {l.Item}", PlanText.PriceOf(l, cost.Currency))));
            fields.Add(new("  Prices", PlanText.BasisOf(cost)));
            if (cost.NotIncluded.Count > 0) fields.Add(new("  Not included", string.Join(", ", cost.NotIncluded)));
        }

        fields.AddRange(plan.Warnings.Select(w => new ApprovalField("Note", w)));
        return new ApprovalContent(Fields: fields);
    }

    private static string ValueOf(PropertyChange change, ChangeAction action)
    {
        var (before, after) = PlanText.ValuesOf(change, action);
        return before is null ? after! : after is null ? before : $"{before} → {after}";
    }
}
