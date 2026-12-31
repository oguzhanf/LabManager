using System.Text.Json.Serialization;
using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

/// <summary>
/// One change to host networking, with the item as it was when the change was planned and as it should be. A plan
/// shows it as a <see cref="ChangeStep"/>, keeps it in its payload, and applies it with the network step executor.
///
/// Because both sides are known, the live state tells whether the change still has to be made, was made already, or
/// no longer fits. So a plan can run again after an interruption, and two plans can run at the same time.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$change")]
[JsonDerivedType(typeof(NatChange), "nat")]
[JsonDerivedType(typeof(PortMappingChange), "port")]
[JsonDerivedType(typeof(LeftoverMappingsChange), "leftoverPorts")]
[JsonDerivedType(typeof(RouteChange), "route")]
[JsonDerivedType(typeof(NameRuleChange), "nameRule")]
[JsonDerivedType(typeof(SwitchChange), "switch")]
[JsonDerivedType(typeof(HostAdapterChange), "hostAdapter")]
[JsonDerivedType(typeof(Ipv4Change), "ipv4")]
[JsonDerivedType(typeof(DnsClientChange), "dnsClient")]
[JsonDerivedType(typeof(EnableAdapterChange), "enableAdapter")]
[JsonDerivedType(typeof(StartServiceChange), "startService")]
[JsonDerivedType(typeof(MachineVlanChange), "machineVlan")]
[JsonDerivedType(typeof(DhcpServerChange), "dhcpServer")]
[JsonDerivedType(typeof(DhcpScopeChange), "dhcpScope")]
public abstract record NetworkChange
{
    /// <summary>Where the review says that the items live.</summary>
    protected const string ThisHost = "This host";

    /// <summary>
    /// What the review said about the connection of this host. The planner sets it, and the executor does not go
    /// further than the review.
    /// </summary>
    public CutOffNotice Notice { get; init; }

    /// <summary>
    /// The computers that were at risk when the change was reviewed. A connection can end by itself or drop for a moment
    /// before the change is made. The promise of the review still holds for it.
    /// </summary>
    public IReadOnlyList<HostPeer> AtRisk { get; init; } = [];

    /// <summary>What <see cref="Check"/> and <see cref="FindRisks"/> need to know.</summary>
    public abstract HostNetworkParts GetParts();

    /// <summary>Compares the live state with both sides of the change.</summary>
    /// <exception cref="PlanOutOfDateException">It fits neither side: something else changed the item.</exception>
    /// <exception cref="InvalidOperationException">A part it depends on could not be read.</exception>
    public abstract StepCheck Check(HostNetwork now);

    /// <summary>The change as the user reviews it. Its id is derived from the item, so it is unique in a plan.</summary>
    public abstract ChangeStep ToStep();

    /// <summary>The change that undoes this one, or null when nothing can.</summary>
    public abstract NetworkChange? Reverse();

    /// <summary>
    /// What this host, or someone who uses it remotely, can lose through the change. Empty for a change that does
    /// not touch the connection of the host.
    /// </summary>
    public virtual IReadOnlyList<CutOffRisk> FindRisks(HostNetwork now) => [];

    /// <summary>
    /// The computers that this host is connected with and will reach in another way after the change. Each of them
    /// has to answer afterwards.
    /// </summary>
    public virtual IReadOnlyList<HostPeer> FindDiverted(HostNetwork now) => [];

    /// <summary>For a change of the adapter that connects this host.</summary>
    internal static CutOffRisk LosesConnection { get; } = new("This host can lose its own network connection.");

    /// <summary>How long a connection can be away before the change is undone.</summary>
    public static readonly TimeSpan ConnectionReturnTime = TimeSpan.FromSeconds(90);

    protected static ChangeAction ActionFor(object? before, object? after) =>
        before is null ? ChangeAction.Create : after is null ? ChangeAction.Delete : ChangeAction.Update;
}

/// <summary>Names an adapter of the host in a plan.</summary>
public sealed record InterfaceRef
{
    /// <summary>The adapter's id, when it existed at the time of planning.</summary>
    public string? Id { get; init; }

    /// <summary>Otherwise the switch that the same plan creates. The host gets an adapter on it.</summary>
    public string? SwitchName { get; init; }

    /// <summary>For the review and for messages.</summary>
    public required string Name { get; init; }

    public static InterfaceRef To(HostInterface adapter) => new() { Id = adapter.Id, Name = adapter.Name };

    /// <summary>The adapter the host will have on a switch that does not exist yet.</summary>
    public static InterfaceRef ToNewSwitch(string switchName) => new() { SwitchName = switchName, Name = $"vEthernet ({switchName})" };

    public HostInterface? Find(HostNetwork now)
    {
        if (Id is not null) return now.FindInterface(Id);

        var found = now.Switches
            .Where(s => string.Equals(s.Name, SwitchName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(now.AdaptersOn).ToList();

        // Hyper-V allows two switches with one name. Then nothing says which of them is meant.
        return found is [var only] ? only : null;
    }
}

/// <summary>
/// Changes to host networking as part of a plan. A plan of another feature uses it in four places: it adds
/// <see cref="Steps"/>, <see cref="Warnings"/> and <see cref="Blockers"/> to its own, and keeps
/// <see cref="Changes"/> in its payload. Its executor then hands these steps to the network step executor.
/// </summary>
public sealed record NetworkPlanPart
{
    public static NetworkPlanPart Empty { get; } = new();

    public IReadOnlyList<ChangeStep> Steps { get; init; } = [];

    /// <summary>By step id. A step for something that is already as wanted has no entry.</summary>
    public IReadOnlyDictionary<string, NetworkChange> Changes { get; init; } = new Dictionary<string, NetworkChange>();

    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<string> Blockers { get; init; } = [];

    public static NetworkPlanPart For(NetworkChange change, IReadOnlyList<string>? warnings = null, IReadOnlyList<string>? blockers = null)
    {
        var step = change.ToStep();
        return new NetworkPlanPart
        {
            Steps = [step],
            Changes = new Dictionary<string, NetworkChange> { [step.Id] = change },
            Warnings = warnings ?? [],
            Blockers = blockers ?? [],
        };
    }

    /// <summary>For something that is already as wanted.</summary>
    public static NetworkPlanPart Unchanged(string stepId, PlanResource resource, string title) =>
        new() { Steps = [ChangeStep.Unchanged(stepId, resource, title)] };

    /// <summary>For a request that cannot become a change.</summary>
    public static NetworkPlanPart Blocked(string reason) => new() { Blockers = [reason] };

    /// <summary>This part and then another. Their step ids must differ.</summary>
    public NetworkPlanPart Then(NetworkPlanPart next) => new()
    {
        Steps = [.. Steps, .. next.Steps],
        Changes = Changes.Concat(next.Changes).ToDictionary(),
        Warnings = Warnings.Union(next.Warnings).ToList(),
        Blockers = Blockers.Union(next.Blockers).ToList(),
    };
}
