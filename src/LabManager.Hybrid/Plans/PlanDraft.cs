using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>Collects the steps of a link plan with their operations, and makes the plan out of them.</summary>
internal sealed class PlanDraft
{
    /// <summary>The kind of every link plan. The executor is registered under it.</summary>
    public const string Kind = "hybrid.link";

    private readonly List<ChangeStep> _steps = [];
    private readonly Dictionary<string, LinkOperation> _operations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NetworkChange> _network = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];
    private readonly List<string> _blockers = [];
    private readonly List<CostLine> _costs = [];

    public bool HasChanges => _steps.Any(s => s.Action != ChangeAction.NoChange);

    public void Add(
        string id, ChangeAction action, PlanResource resource, string title, LinkOperation operation,
        IEnumerable<PropertyChange>? changes = null, TimeSpan? takes = null, string? undo = null,
        bool isDestructive = false, bool isReversible = true) =>
        Insert(_steps.Count, id, action, resource, title, operation, changes, takes, undo, isDestructive, isReversible);

    /// <summary>For the step that has to come first, but is only known when all others are.</summary>
    public void AddFirst(string id, ChangeAction action, PlanResource resource, string title, LinkOperation operation, string undo) =>
        Insert(0, id, action, resource, title, operation, null, TimeSpan.FromSeconds(1), undo, false, true);

    /// <summary>For something that is already as wanted.</summary>
    public void Keep(string id, PlanResource resource, string title) => _steps.Add(ChangeStep.Unchanged(id, resource, title));

    public void Add(NetworkPlanPart part)
    {
        _steps.AddRange(part.Steps);
        foreach (var (id, change) in part.Changes) _network.Add(id, change);
        foreach (var warning in part.Warnings) Warn(warning);
        foreach (var blocker in part.Blockers) Block(blocker);
    }

    public void Warn(string text)
    {
        if (!_warnings.Contains(text)) _warnings.Add(text);
    }

    public void Block(string text)
    {
        if (!_blockers.Contains(text)) _blockers.Add(text);
    }

    public void AddCost(CostLine line) => _costs.Add(line);

    /// <summary>True when a step with an operation of this type is in the plan.</summary>
    public bool Has<T>() where T : LinkOperation => _operations.Values.Any(o => o is T);

    public ChangePlan Build(
        LinkDefinition link, string title, string summary, LinkPrices? prices, Ipv4Address? seenAddress, DateTimeOffset now,
        IReadOnlyList<PlanSecret>? secrets = null)
    {
        var plan = new ChangePlan
        {
            Id = Guid.NewGuid(),
            Kind = Kind,
            Areas = FindAreas(),
            Scope = ScopeOf(link),
            Title = title,
            Summary = summary,
            Steps = _steps,
            Warnings = _warnings,
            Blockers = _blockers,
            Cost = _costs.Count == 0 || prices is null ? null : new CostEstimate
            {
                Currency = prices.Currency,
                Lines = _costs,
                Basis = prices.Basis,
                NotIncluded = ["Data transfer out of Azure"],
            },
            Secrets = secrets ?? [],
            CreatedAt = now,
            Payload = PlanJson.ToElement(new LinkPlanPayload
            {
                Link = link, Operations = _operations, Network = _network, SeenAddress = seenAddress,
            }),
        };

        return plan.IsDestructive ? plan with { ConfirmationName = link.Name } : plan;
    }

    /// <summary>One plan at a time for a virtual network, so two plans never both create its gateway.</summary>
    public static string ScopeOf(LinkDefinition link) => $"hybrid:{link.Azure.VirtualNetworkId.ToLowerInvariant()}";

    private void Insert(
        int at, string id, ChangeAction action, PlanResource resource, string title, LinkOperation operation,
        IEnumerable<PropertyChange>? changes, TimeSpan? takes, string? undo, bool isDestructive, bool isReversible)
    {
        _steps.Insert(at, new ChangeStep
        {
            Id = id,
            Action = action,
            Resource = resource,
            Title = title,
            Changes = changes?.ToList() ?? [],
            IsDestructive = isDestructive,
            IsReversible = isReversible,
            ReversalNote = undo,
            ExpectedDuration = takes,
        });
        _operations.Add(id, operation);
    }

    /// <summary>The area that owns links comes first, then what the operations change.</summary>
    private List<CapabilityArea> FindAreas()
    {
        var areas = new List<CapabilityArea> { CapabilityArea.Hybrid };
        if (_operations.Values.Any(o => o.UsesAzure)) areas.Add(CapabilityArea.Azure);
        if (_network.Count > 0) areas.Add(CapabilityArea.Network);
        if (_operations.Values.Any(o => o.UsesHyperV)) areas.Add(CapabilityArea.Machines);
        if (_operations.Values.Any(o => o.UsesGuest)) areas.Add(CapabilityArea.Guests);
        return areas;
    }
}
