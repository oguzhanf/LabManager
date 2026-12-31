using System.Globalization;

namespace LabManager.Core.Plans;

/// <summary>
/// A plan in words, for the review and for the approval card of the assistant. Both say the same about what a step changes
/// and where, what it costs and what cannot be undone.
/// </summary>
public static class PlanText
{
    private const string NotSet = "not set";

    /// <summary>"Virtual network · hub · rg-hub, westeurope"</summary>
    public static string WhereOf(PlanResource resource) =>
        string.Join(" · ", new[] { resource.Kind, resource.Name, resource.Location }.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>What a step loses, or that it cannot be undone. Null for all others. <see cref="ChangeStep.ReversalNote"/> says more.</summary>
    public static string? RiskOf(ChangeStep step) => step switch
    {
        { Action: ChangeAction.NoChange } => null,
        { IsDestructive: true, IsReversible: false } => "Loses data, cannot be undone",
        { IsDestructive: true } => "Loses a working setup",
        { IsReversible: false } => "Cannot be undone",
        _ => null,
    };

    /// <summary>A value before and after the step. What is new only has one before when it replaces something, and what is deleted none after.</summary>
    public static (string? Before, string? After) ValuesOf(PropertyChange change, ChangeAction action) =>
        (action == ChangeAction.Create ? change.Before : change.Before ?? NotSet, action == ChangeAction.Delete ? null : change.After ?? NotSet);

    /// <summary>How long the plan takes: "At least 1 h 15 min". Null when no step says it.</summary>
    public static string? TimeOf(ChangePlan plan)
    {
        var known = plan.Steps.Where(s => s.Action != ChangeAction.NoChange).Select(s => s.ExpectedDuration).ToList();
        var total = known.Aggregate(TimeSpan.Zero, (sum, d) => sum + (d ?? TimeSpan.Zero));
        return total > TimeSpan.Zero ? (known.Contains(null) ? "At least " : "") + Duration(total) : null;
    }

    /// <summary>An expected time, without false precision: "1 min", "40 min", "1 h 15 min".</summary>
    public static string Duration(TimeSpan span)
    {
        var minutes = (int)Math.Max(1, Math.Round(span.TotalMinutes));
        return minutes < 60 ? $"{minutes} min"
            : minutes % 60 == 0 ? $"{minutes / 60} h"
            : $"{minutes / 60} h {minutes % 60} min";
    }

    /// <summary>"At least 142.35 USD a month"</summary>
    public static string TotalOf(CostEstimate cost) => $"{(cost.IsComplete ? "" : "At least ")}{Money(cost.MonthlyTotal, cost.Currency)} a month";

    /// <summary>"12.41 USD  (Standard_B2s, Windows)"</summary>
    public static string PriceOf(CostLine line, string currency) =>
        (line.Monthly is { } price ? Money(price, currency) : "Price not found") + (line.Detail.Length > 0 ? $"  ({line.Detail})" : "");

    public static string BasisOf(CostEstimate cost) => $"For a full month of running all the time. {cost.Basis}";

    /// <summary>"142.35 USD"</summary>
    public static string Money(decimal amount, string currency) => $"{amount.ToString("N2", CultureInfo.CurrentCulture)} {currency}";
}
