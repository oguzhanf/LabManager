using System.Text.Json.Nodes;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Azure.Arm;

public enum ArmOperation
{
    Create,
    Update,
    Delete,

    /// <summary>Starts a machine, or stops it so that it is no longer billed.</summary>
    Power,

    /// <summary>Registers a resource provider in the subscription.</summary>
    Register,

    /// <summary>Tells a peering about the present address ranges of the other network.</summary>
    Sync,
}

/// <summary>What one step of a plan does to one resource.</summary>
public sealed record ArmChange
{
    public required string StepId { get; init; }
    public required string ResourceId { get; init; }
    public required ArmOperation Operation { get; init; }

    /// <summary>Create: the resource. Update: a JSON merge patch with only the values that change.</summary>
    public JsonObject? Body { get; init; }

    /// <summary>
    /// Update and delete: the values the user saw at the review. When Azure has others by now, nothing is changed
    /// and the user reviews a new plan.
    /// </summary>
    public JsonObject? AtReview { get; init; }

    /// <summary>
    /// Delete of a resource group: the ids of what was in it at the review. Azure deletes whatever is in it, so one
    /// more resource makes the plan out of date.
    /// </summary>
    public IReadOnlyList<string>? Contents { get; init; }

    /// <summary>Power: true to start the machine.</summary>
    public bool Start { get; init; }

    /// <summary>
    /// The id of the step this one only makes possible, such as stopping a machine before its size changes. Once
    /// that change is in place, this step is not needed any more.
    /// </summary>
    public string? Prepares { get; init; }
}

/// <summary>What <see cref="ArmPlanExecutor"/> applies. Logged with the plan, so it holds no secret.</summary>
public record ArmPlanPayload
{
    /// <summary>The directory the plan was made in. Another sign-in must not apply it.</summary>
    public required string TenantId { get; init; }
    public required string TenantName { get; init; }
    public required IReadOnlyList<ArmChange> Changes { get; init; }
}

/// <summary>
/// Builds a plan for Azure resources. Each call adds the step the user sees and the change that is made, so the
/// two cannot drift apart.
/// </summary>
/// <param name="scope">What the plan changes as a whole. See <see cref="ChangePlan.Scope"/>.</param>
public sealed class ArmPlanBuilder(AzureSessionInfo session, string title, string scope)
{
    private readonly List<ChangeStep> _steps = [];
    private readonly List<ArmChange> _changes = [];

    public string Title { get; set; } = title;
    public string Summary { get; set; } = "";

    /// <summary>The areas the plan changes, the owning one first.</summary>
    public IReadOnlyList<CapabilityArea> Areas { get; set; } = [CapabilityArea.Azure];

    public List<string> Warnings { get; } = [];
    public List<string> Blockers { get; } = [];
    public CostEstimate? Cost { get; set; }

    /// <summary>What the user types when the plan destroys something. Without it: the name of the first thing lost.</summary>
    public string? ConfirmationName { get; set; }

    public IReadOnlyList<ChangeStep> Steps => _steps;

    internal IReadOnlyList<ArmChange> Changes => _changes;

    public ArmPlanBuilder Create(string resourceId, JsonObject body, params PropertyChange[] shown) =>
        Add(new ChangeStep
        {
            Id = StepId("create", resourceId),
            Action = ChangeAction.Create,
            Resource = Describe(resourceId, body.Text("location")),
            Title = $"Create {Mention(resourceId)}",
            Changes = shown,
            IsDestructive = false,
            IsReversible = true,
            ReversalNote = "It can be deleted again.",
            ExpectedDuration = ArmTypes.Find(resourceId)?.CreationTime,
        }, new ArmChange { StepId = "", ResourceId = resourceId, Operation = ArmOperation.Create, Body = body });

    /// <summary>Adds nothing when the resource already has these values.</summary>
    /// <param name="live">The resource as it was read for the review.</param>
    /// <param name="patch">A JSON merge patch: only what changes, and null for what is removed.</param>
    /// <param name="losesSomething">Set when the change interrupts or destroys something. Says what.</param>
    public ArmPlanBuilder Update(
        string resourceId, JsonObject live, JsonObject patch, IReadOnlyList<PropertyChange> shown, string? losesSomething = null, string? title = null)
    {
        if (ArmJson.Has(live, patch)) return this;

        return Add(new ChangeStep
        {
            Id = StepId("update", resourceId),
            Action = ChangeAction.Update,
            Resource = Describe(resourceId, live.Text("location")),
            Title = title ?? $"Change {Mention(resourceId)}",
            Changes = shown,
            IsDestructive = losesSomething is not null,
            IsReversible = losesSomething is null,
            ReversalNote = losesSomething ?? "The old values can be set again.",
        }, new ArmChange
        {
            StepId = "", ResourceId = resourceId, Operation = ArmOperation.Update, Body = patch, AtReview = ArmJson.ValuesFor(patch, live),
        });
    }

    /// <param name="live">The resource as it was read for the review.</param>
    /// <param name="identity">
    /// Paths of values that tell this resource from a later one of the same name, such as "properties.vmId".
    /// </param>
    /// <param name="lost">What is lost, in one sentence.</param>
    public ArmPlanBuilder Delete(string resourceId, JsonObject live, string lost, params string[] identity) => Delete(resourceId, live, lost, null, identity);

    /// <summary>Deletes a resource group with everything in it.</summary>
    /// <param name="contents">Everything in it, as it was read for the review.</param>
    /// <param name="identity">See <see cref="Delete(string, JsonObject, string, string[])"/>. A group has no id of its own but its name, so name a tag.</param>
    public ArmPlanBuilder DeleteGroup(string groupId, JsonObject live, IReadOnlyList<string> contents, string lost, params string[] identity) =>
        Delete(groupId, live, lost, contents, identity);

    private ArmPlanBuilder Delete(string resourceId, JsonObject live, string lost, IReadOnlyList<string>? contents, string[] identity)
    {
        var atReview = new JsonObject();
        foreach (var path in identity)
        {
            var parts = path.Split('.');
            var parent = parts[..^1].Aggregate(atReview, (node, part) => node[part] as JsonObject ?? (JsonObject)(node[part] = new JsonObject()));
            parent[parts[^1]] = live.At(path)?.DeepClone();
        }

        return Add(new ChangeStep
        {
            Id = StepId("delete", resourceId),
            Action = ChangeAction.Delete,
            Resource = Describe(resourceId, live.Text("location")),
            Title = $"Delete {Mention(resourceId)}{(contents is { Count: > 0 } ? " with everything in it" : "")}",
            Changes = [.. (contents ?? []).Select(c => new PropertyChange(TypeName(c), ArmId.NameOf(c), null))],
            IsDestructive = true,
            IsReversible = !ArmTypes.IsLostForGood(resourceId),
            ReversalNote = lost,
        }, new ArmChange { StepId = "", ResourceId = resourceId, Operation = ArmOperation.Delete, AtReview = atReview, Contents = contents });
    }

    /// <param name="beforeUpdate">True when the machine is only stopped so that an update in this plan can be made.</param>
    public ArmPlanBuilder Power(string machineId, bool start, string location, bool beforeUpdate = false) =>
        Add(new ChangeStep
        {
            Id = StepId(start ? "start" : "stop", machineId),
            Action = ChangeAction.Update,
            Resource = Describe(machineId, location),
            Title = start ? $"Start {Mention(machineId)}" : $"Stop {Mention(machineId)}",
            Changes = [start ? new("Power", "Stopped", "Running") : new("Power", "On, or off and still billed", "Stopped (deallocated)")],
            IsDestructive = false,
            IsReversible = true,
            ReversalNote = start ? "It can be stopped again." : "It can be started again.",
            ExpectedDuration = TimeSpan.FromMinutes(2),
        }, new ArmChange
        {
            StepId = "", ResourceId = machineId, Operation = ArmOperation.Power, Start = start, Prepares = beforeUpdate ? StepId("update", machineId) : null,
        });

    /// <param name="purpose">What the subscription can create afterwards: "automatic shutdown".</param>
    public ArmPlanBuilder Register(string subscriptionId, string provider, string purpose)
    {
        var id = $"/subscriptions/{subscriptionId}/providers/{provider}";
        return Add(new ChangeStep
        {
            Id = StepId("register", id),
            Action = ChangeAction.Update,
            Resource = new PlanResource("Resource provider", provider, id, session.Subscription?.DisplayName),
            Title = $"Turn on {purpose} in the subscription",
            Changes = [new("Registration", "Not registered", "Registered")],
            IsDestructive = false,
            IsReversible = true,
            ReversalNote = "It costs nothing. It can be unregistered in the Azure portal while nothing uses it.",
            ExpectedDuration = TimeSpan.FromMinutes(2),
        }, new ArmChange { StepId = "", ResourceId = id, Operation = ArmOperation.Register });
    }

    /// <summary>
    /// Each side of a peering keeps a copy of the other network's address ranges. When these change, it has to read
    /// them again.
    /// </summary>
    public ArmPlanBuilder Sync(string peeringId) =>
        Add(new ChangeStep
        {
            Id = StepId("sync", peeringId),
            Action = ChangeAction.Update,
            Resource = Describe(peeringId, ""),
            Title = $"Bring {Mention(peeringId)} up to date",
            Changes = [new("Address ranges of the other network", "As they were", "As they are now")],
            IsDestructive = false,
            IsReversible = true,
            ReversalNote = "Nothing is lost.",
        }, new ArmChange { StepId = "", ResourceId = peeringId, Operation = ArmOperation.Sync });

    /// <summary>
    /// Deletes a resource that a later step of this plan creates again, for what Azure cannot repair in place. Once the
    /// new one is there, the deletion is not needed any more.
    /// </summary>
    public ArmPlanBuilder DeleteToRecreate(string resourceId, JsonObject live, string lost, params string[] identity)
    {
        Delete(resourceId, live, lost, null, identity);
        _changes[^1] = _changes[^1] with { Prepares = StepId("create", resourceId) };
        return this;
    }

    private ArmPlanBuilder Add(ChangeStep step, ArmChange change)
    {
        _steps.Add(step);
        _changes.Add(change with { StepId = step.Id });
        return this;
    }

    public ChangePlan Build() => new()
    {
        Id = Guid.NewGuid(),
        Kind = ArmPlanExecutor.Kind,
        Areas = Areas,
        Scope = scope,
        Title = Title,
        Summary = Summary,
        Steps = _steps,
        Warnings = Warnings,
        Blockers = Blockers,
        Cost = Cost,
        ConfirmationName = _steps.Any(s => s.IsDestructive)
            ? ConfirmationName ?? _steps.First(s => s.IsDestructive).Resource.Name : null,
        CreatedAt = DateTimeOffset.UtcNow,
        Payload = PlanJson.ToElement(new ArmPlanPayload
        {
            TenantId = session.Tenant?.TenantId ?? "",
            TenantName = session.Tenant?.DisplayName ?? "",
            Changes = _changes,
        }),
    };

    /// <summary>Made from the resource alone, so the same change has the same id in a new plan.</summary>
    private static string StepId(string verb, string resourceId)
    {
        const string groups = "/resourceGroups/";
        var start = resourceId.IndexOf(groups, StringComparison.OrdinalIgnoreCase);
        return $"{verb}:{(start < 0 ? resourceId : resourceId[(start + groups.Length)..]).ToLowerInvariant()}";
    }

    private static PlanResource Describe(string resourceId, string location)
    {
        // A resource group is named already.
        var group = ArmId.TypeOf(resourceId) == ArmTypes.ResourceGroups ? "" : ArmId.GroupOf(resourceId);
        var place = string.Join(", ", new[] { group, location.Length > 0 ? ArmJson.Region(location) : "" }.Where(t => t.Length > 0));
        return new PlanResource(TypeName(resourceId), ArmId.NameOf(resourceId), resourceId, place);
    }

    private static string TypeName(string resourceId) => ArmTypes.NameOf(ArmId.TypeOf(resourceId));

    /// <summary>"the subnet 'servers' in 'hub'"</summary>
    internal static string Mention(string resourceId)
    {
        var type = ArmId.TypeOf(resourceId);
        var plain = ArmTypes.NameInText(type);
        return type.Count(c => c == '/') > 1
            ? $"the {plain} '{ArmId.NameOf(resourceId)}' in '{ArmId.NameOf(ArmId.ParentOf(resourceId))}'"
            : $"the {plain} '{ArmId.NameOf(resourceId)}'";
    }
}
