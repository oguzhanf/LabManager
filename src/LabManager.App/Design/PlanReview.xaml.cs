using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>
/// A change plan before it runs: every step with its values, what cannot be undone, how long it takes, what it
/// costs, and everything the user has to supply. Pages normally use <see cref="PlanFlow"/>, which shows this in
/// a dialog and starts the job.
/// </summary>
public sealed partial class PlanReview : UserControl
{
    private readonly Dictionary<string, PasswordBox> _secrets = new(StringComparer.Ordinal);

    public PlanReview(ChangePlan plan)
    {
        InitializeComponent();
        Plan = plan;

        SummaryText.Text = plan.Summary;
        SummaryText.Visibility = Show.IfText(plan.Summary);

        CountList.ItemsSource = CountByAction(plan);
        ShowTime(plan);
        ShowCost(plan.Cost);
        ShowProblems();

        StepList.ItemsSource = plan.Steps.Select(s => new PlanStepItem(s)).ToList();

        foreach (var secret in plan.Secrets)
        {
            var box = new PasswordBox { Header = secret.Prompt, HorizontalAlignment = HorizontalAlignment.Left, Width = 320 };
            box.PasswordChanged += OnInputChanged;
            _secrets[secret.Name] = box;
            SecretPanel.Children.Add(box);
        }
        // What cannot be applied needs no answer.
        SecretPanel.Visibility = Show.If(plan.Secrets.Count > 0 && plan.Blockers.Count == 0);

        ConfirmPanel.Visibility = Show.If(plan.IsDestructive && plan.Blockers.Count == 0);
        ConfirmText.Text = $"This plan deletes or replaces something. Type '{plan.ConfirmationName}' to confirm:";
        ConfirmBox.PlaceholderText = plan.ConfirmationName ?? "";
        AutomationProperties.SetName(ConfirmBox, $"Type {plan.ConfirmationName} to confirm");
    }

    // Not public: the XAML compiler generates code that creates the type of every public property, and it cannot
    // create one with required members.
    internal ChangePlan Plan { get; }

    /// <summary>Raised when the user fills something in, so <see cref="CanApply"/> may have changed.</summary>
    public event Action? InputChanged;

    /// <summary>Raised when the user wants to change the level of an area the plan needs.</summary>
    public event Action<CapabilityArea>? LevelRequested;

    /// <summary>For a plan that no executor applies: what is true about its steps instead.</summary>
    public string StepsNote { set => StepHeader.Description = value; }

    /// <summary>The user's decision, to pass on when the plan is applied.</summary>
    public PlanApproval Approval => new(Plan.Id, Plan.IsDestructive ? ConfirmBox.Text.Trim() : null);

    /// <summary>What the user typed for the plan's secrets. Hand it to the job and do not keep it.</summary>
    public IReadOnlyDictionary<string, string> Secrets => _secrets.ToDictionary(s => s.Key, s => s.Value.Password);

    /// <summary>
    /// Whether everything is in place to apply the plan. This only decides about the button: the job checks
    /// the plan, the levels and the approval again itself.
    /// </summary>
    public bool CanApply => IsPossible && Missing().Count == 0;

    /// <summary>What the user still has to fill in, as a sentence, or null when nothing is missing.</summary>
    public string? StillNeeded => IsPossible && Missing() is { Count: > 0 } missing
        ? $"Still needed, at the end of this review: {string.Join(", ", missing)}."
        : null;

    private bool IsPossible =>
        Plan.HasChanges
        && Plan.Blockers.Count == 0
        && PlanGuard.FindDefect(Plan) is null
        && Plan.Areas.All(a => AppServices.Access.CanManage(a));

    private List<string> Missing()
    {
        var missing = Plan.Secrets.Where(s => _secrets[s.Name].Password.Length == 0).Select(s => s.Prompt).ToList();
        if (Plan.IsDestructive && ConfirmBox.Text.Trim() != Plan.ConfirmationName) missing.Add($"typing '{Plan.ConfirmationName}'");
        return missing;
    }

    private void OnInputChanged(object sender, RoutedEventArgs e) => InputChanged?.Invoke();

    private static List<StatusLook> CountByAction(ChangePlan plan) =>
        new[] { ChangeAction.Create, ChangeAction.Update, ChangeAction.Delete, ChangeAction.NoChange }
            .Select(action => (Look: Status.Of(action), Count: plan.Steps.Count(s => s.Action == action)))
            .Where(c => c.Count > 0)
            .Select(c => c.Look with { Text = $"{c.Count} {c.Look.Text.ToLowerInvariant()}" })
            .ToList();

    private void ShowTime(ChangePlan plan)
    {
        var known = plan.Steps.Where(s => s.Action != ChangeAction.NoChange).Select(s => s.ExpectedDuration).ToList();
        var total = known.Aggregate(TimeSpan.Zero, (sum, d) => sum + (d ?? TimeSpan.Zero));

        TimePanel.Visibility = Show.If(total > TimeSpan.Zero);
        TimeText.Text = (known.Contains(null) ? "At least " : "") + Format.Expected(total);
    }

    private void ShowCost(CostEstimate? cost)
    {
        CostPanel.Visibility = CostSection.Visibility = Show.IfAny(cost);
        if (cost is null) return;

        CostText.Text = $"{(cost.IsComplete ? "" : "At least ")}{Format.Money(cost.MonthlyTotal, cost.Currency)} a month";
        CostHeader.Description = $"For a full month of running all the time. {cost.Basis}";
        CostList.Facts = cost.Lines
            .Select(l => new Fact(l.Item, (l.Monthly is { } price ? Format.Money(price, cost.Currency) : "Price not found")
                + (l.Detail.Length > 0 ? $"  ({l.Detail})" : "")))
            .ToList();
        CostNotIncluded.Text = $"Not included: {string.Join(", ", cost.NotIncluded)}.";
        CostNotIncluded.Visibility = Show.If(cost.NotIncluded.Count > 0);
    }

    private void ShowProblems()
    {
        void Add(InfoBarSeverity severity, string title, string message, Button? action = null) =>
            ProblemPanel.Children.Add(new InfoBar
            {
                Severity = severity, Title = title, Message = message, ActionButton = action, IsOpen = true, IsClosable = false,
            });

        if (PlanGuard.FindDefect(Plan) is { } defect) Add(InfoBarSeverity.Error, "This plan is not valid", defect);
        else if (!Plan.HasChanges) Add(InfoBarSeverity.Success, "Nothing to do", "Everything is already as wanted.");

        foreach (var blocker in Plan.Blockers) Add(InfoBarSeverity.Error, "Cannot be applied", blocker);

        foreach (var area in Plan.Areas.Where(a => !AppServices.Access.CanManage(a)))
        {
            var info = AreaCatalog.Get(area);
            var change = new Button { Content = "Change level" };
            change.Click += (_, _) => LevelRequested?.Invoke(area);
            Add(InfoBarSeverity.Warning, $"{info.Title} is set to {AppServices.Access.GetLevel(area)}",
                "You can look at this plan. To apply it, set the level to Manage.", change);
        }

        foreach (var warning in Plan.Warnings) Add(InfoBarSeverity.Warning, "Know this first", warning);

        ProblemPanel.Visibility = Show.If(ProblemPanel.Children.Count > 0);
    }
}

/// <summary>A step in the review.</summary>
public sealed class PlanStepItem(ChangeStep step)
{
    public StatusLook Look { get; } = Status.Of(step.Action);
    public string Title { get; } = step.Title;

    public string Where { get; } = string.Join(" · ",
        new[] { step.Resource.Kind, step.Resource.Name, step.Resource.Location }.Where(p => !string.IsNullOrEmpty(p)));

    public string Time { get; } = step.ExpectedDuration is { } d ? Format.Expected(d) : "";

    public IReadOnlyList<PlanChangeItem> Changes { get; } = step.Changes.Select(c => new PlanChangeItem(c, step.Action)).ToList();
    public bool HasChanges => Changes.Count > 0;

    /// <summary>Set when the step loses something or cannot be undone.</summary>
    public StatusLook? Risk { get; } = step switch
    {
        { Action: ChangeAction.NoChange } => null,
        { IsDestructive: true, IsReversible: false } => new(StatusKind.Critical, "Loses data, cannot be undone"),
        { IsDestructive: true } => new(StatusKind.Critical, "Loses a working setup"),
        { IsReversible: false } => new(StatusKind.Caution, "Cannot be undone"),
        _ => null,
    };

    public bool HasRisk => Risk is not null;

    public string RiskNote { get; } = step.ReversalNote ?? "";
}

/// <summary>A value a step sets: "10.0.0.0/24", or "VpnGw1AZ → VpnGw2AZ".</summary>
public sealed class PlanChangeItem(PropertyChange change, ChangeAction action)
{
    private const string NotSet = "not set";

    public string Name => change.Name;

    public string Before => action switch
    {
        ChangeAction.Create when change.Before is null => "",
        ChangeAction.Delete => change.Before ?? NotSet,
        _ => (change.Before ?? NotSet) + "  →  ",
    };

    public string After => action == ChangeAction.Delete ? "" : change.After ?? NotSet;
}
