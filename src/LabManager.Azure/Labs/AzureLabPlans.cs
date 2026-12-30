using LabManager.Azure.Arm;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Azure.Prices;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Azure.Labs;

/// <summary>What a plan changes in the definition of a lab, after the same change was made in Azure.</summary>
/// <param name="NewSize">The new size of the machine. Null when the machine goes.</param>
public sealed record DefinitionEdit(string StepId, string Machine, string? NewSize);

public sealed record AzureLabPlanPayload : ArmPlanPayload
{
    public required string LabName { get; init; }
    public required IReadOnlyList<DefinitionEdit> Edits { get; init; }
}

/// <summary>
/// Plans that delete or resize machines of a lab. AutomatedLab is not needed for either, but it has to know: it
/// describes the whole lab when a machine is added, and would create a machine again that is still in the definition.
/// </summary>
/// <param name="labs">Lab definitions, read in a way that notices files other people could have changed.</param>
public sealed class AzureLabPlans(IAzureSession session, AzureLimits limits, AzurePrices prices, AzureMachinePlans machines, ILabStore labs)
{
    /// <summary>The scope of every job that changes a lab in Azure, to find the one that runs. Null for a lab on this host.</summary>
    public static string? ScopeOf(Lab lab) => lab.Azure is { } azure ? LabReview.ScopeOf(azure.SubscriptionId, azure.ResourceGroup) : null;

    /// <param name="lab">As it was read last. A machine that is not in Azure only leaves the definition.</param>
    /// <param name="resize">The new size of each machine.</param>
    /// <exception cref="InvalidOperationException">
    /// The definition cannot be trusted. An <see cref="ArmException"/> when Azure did not answer or a machine does not exist any more.
    /// </exception>
    public async Task<ChangePlan> ChangeAsync(
        LabOverview lab, IReadOnlyCollection<string> remove, IReadOnlyCollection<(string Machine, string Size)> resize, CancellationToken cancellationToken = default)
    {
        var settings = lab.Definition.Azure ?? throw new ArgumentException("The lab is not in Azure.", nameof(lab));
        var trusted = (await TrustedDefinition.ReadAsync(labs, lab.Name, cancellationToken)).Azure;
        if (!ArmId.Same(trusted?.SubscriptionId, settings.SubscriptionId) || !ArmId.Same(trusted?.ResourceGroup, settings.ResourceGroup))
            throw new InvalidOperationException($"The definition of '{lab.Name}' names another place in Azure by now. Refresh first.");

        var arm = new ArmPlanBuilder(session.Current, TitleOf(lab.Name, remove, resize), LabReview.ScopeOf(settings.SubscriptionId, settings.ResourceGroup));
        if (lab.Machines.Any(m => m.HostStateUnknown)) arm.Blockers.Add("It is not known which machines of the lab exist. Read Azure again first.");

        var (steps, edits, costs) = (new List<ChangeStep>(), new List<DefinitionEdit>(), new List<CostLine>());
        foreach (var name in remove)
        {
            if (Find(lab, name).Azure is { } live)
            {
                RequireMark(arm, lab, live.Tags, name);
                await machines.AddDeleteAsync(arm, live, cancellationToken);
            }

            Edit(name, null, ChangeAction.Delete, $"Take '{name}' out of the definition of '{lab.Name}'", []);
        }

        foreach (var (name, size) in resize)
        {
            var machine = Find(lab, name);
            if (machine.Azure is { } live)
            {
                RequireMark(arm, lab, live.Tags, name);
                costs.Add(await machines.AddResizeAsync(arm, live, size, cancellationToken));
            }

            var before = machine.Definition!.AzureProperties.GetValueOrDefault("RoleSize");
            if (!ArmId.Same(before, size)) Edit(name, size, ChangeAction.Update, $"Write the new size of '{name}' into the definition of '{lab.Name}'", [new("Size", before, size)]);
        }

        if (costs.Count > 0) arm.Cost = prices.Estimate(costs);
        await PlanCheck.AddAsync(arm, limits, cancellationToken);

        var plan = arm.Build();
        var payload = PlanJson.FromElement<ArmPlanPayload>(plan.Payload!.Value);
        return plan with
        {
            Kind = AzureLabPlanExecutor.Kind,
            Areas = [CapabilityArea.Azure, CapabilityArea.Labs],
            Steps = [.. plan.Steps, .. steps],
            ConfirmationName = remove.Count == 0 ? plan.ConfirmationName : remove.Count == 1 ? remove.First() : lab.Name,
            Payload = PlanJson.ToElement(new AzureLabPlanPayload
            {
                TenantId = payload.TenantId, TenantName = payload.TenantName, Changes = payload.Changes, LabName = lab.Name, Edits = edits,
            }),
        };

        void Edit(string machine, string? size, ChangeAction action, string title, IReadOnlyList<PropertyChange> shown)
        {
            var id = $"definition:{machine.ToLowerInvariant()}";
            edits.Add(new DefinitionEdit(id, machine, size));
            steps.Add(new ChangeStep
            {
                Id = id, Action = action, Resource = new PlanResource("Lab definition", machine, null, "This computer"), Title = title, Changes = shown,
                IsDestructive = action == ChangeAction.Delete, IsReversible = action != ChangeAction.Delete,
                ReversalNote = action == ChangeAction.Delete ? "Add the machine again to get a new one." : "The old size can be set again.",
            });
        }
    }

    private static MachineOverview Find(LabOverview lab, string name) =>
        lab.Machines.FirstOrDefault(m => m.Definition is not null && m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"'{name}' is not a machine of '{lab.Name}'.", nameof(name));

    /// <summary>The name and the group fit, but a machine that somebody made there by hand would fit as well.</summary>
    private static void RequireMark(ArmPlanBuilder plan, LabOverview lab, IReadOnlyDictionary<string, string> tags, string name)
    {
        if (!ArmId.Same(tags.GetValueOrDefault(AzureTags.AutomatedLab), lab.Name))
            plan.Blockers.Add($"The virtual machine '{name}' in Azure has no tag that says it is a part of '{lab.Name}'. Change it on the Azure machines page if it is yours.");
    }

    private static string TitleOf(string lab, IReadOnlyCollection<string> remove, IReadOnlyCollection<(string Machine, string Size)> resize)
    {
        static string Count(IReadOnlyCollection<string> names) => names.Count == 1 ? $"'{names.First()}'" : $"{names.Count} machines";
        var parts = new List<string>();
        if (remove.Count > 0) parts.Add($"delete {Count(remove)}");
        if (resize.Count > 0) parts.Add($"change the size of {Count([.. resize.Select(r => r.Machine)])}");
        var text = $"{string.Join(" and ", parts)} in '{lab}'";
        return char.ToUpperInvariant(text[0]) + text[1..];
    }
}

/// <summary>Applies the plans of <see cref="AzureLabPlans"/>: first Azure, then the definition.</summary>
public sealed class AzureLabPlanExecutor : IPlanExecutor
{
    public const string Kind = "azure.lab";

    private readonly ArmPlanExecutor _azure;
    private readonly LabDefinitionEditor _editor;
    private Dictionary<string, DefinitionEdit> _edits = [];
    private string _lab = "";

    public AzureLabPlanExecutor(IAzureSession session, LabDefinitionEditor editor) : this(new ArmPlanExecutor(session), editor) { }

    internal AzureLabPlanExecutor(ArmPlanExecutor azure, LabDefinitionEditor editor) => (_azure, _editor) = (azure, editor);

    public Task PrepareAsync(PlanContext context, CancellationToken cancellationToken)
    {
        var payload = context.GetPayload<AzureLabPlanPayload>();
        (_lab, _edits) = (payload.LabName, payload.Edits.ToDictionary(e => e.StepId, StringComparer.Ordinal));
        return _azure.PrepareAsync(context, cancellationToken);
    }

    public Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken)
    {
        if (!_edits.TryGetValue(step.Id, out var edit)) return _azure.CheckAsync(step, context, cancellationToken);

        var done = edit.NewSize is null ? !_editor.HasMachine(_lab, edit.Machine) : ArmId.Same(_editor.AzureSizeOf(_lab, edit.Machine), edit.NewSize);
        return Task.FromResult(done ? StepCheck.Applied() : StepCheck.NotApplied());
    }

    public Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken cancellationToken)
    {
        if (!_edits.TryGetValue(step.Id, out var edit)) return _azure.ApplyAsync(step, check, context, cancellationToken);

        if (edit.NewSize is null) _editor.RemoveMachine(_lab, edit.Machine);
        else _editor.SetAzureSize(_lab, edit.Machine, edit.NewSize);
        return Task.CompletedTask;
    }
}
