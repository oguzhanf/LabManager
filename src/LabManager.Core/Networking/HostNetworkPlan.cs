using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

/// <summary>What a plan for host networking carries: its changes by step id.</summary>
public sealed record HostNetworkPayload(IReadOnlyDictionary<string, NetworkChange> Changes);

/// <summary>Makes a plan of its own out of changes to host networking.</summary>
public static class HostNetworkPlan
{
    public const string Kind = "network.host";

    /// <summary>One for the whole host: a NAT network, a route and a switch depend on each other.</summary>
    public const string Scope = "network:host";

    /// <param name="confirm">
    /// What the user types when something is deleted. Null for the name of the first thing that is.
    /// </param>
    public static ChangePlan Create(string title, NetworkPlanPart part, string summary = "", string? confirm = null) => new()
    {
        Id = Guid.NewGuid(),
        Kind = Kind,
        Areas = part.Changes.Values.Any(c => c is MachineVlanChange) ? [CapabilityArea.Network, CapabilityArea.Machines] : [CapabilityArea.Network],
        Scope = Scope,
        Title = title,
        Summary = summary,
        Steps = part.Steps,
        Warnings = part.Warnings,
        Blockers = part.Blockers,
        ConfirmationName = part.Steps.FirstOrDefault(s => s.IsDestructive) is { } lost ? confirm ?? lost.Resource.Name : null,
        CreatedAt = DateTimeOffset.Now,
        Payload = PlanJson.ToElement(new HostNetworkPayload(part.Changes)),
    };
}
