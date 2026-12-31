using System.Text.Json.Serialization;
using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

/// <summary>A NAT network with its port mappings, which are of no use without it.</summary>
public sealed record NatSettings
{
    public required string Name { get; init; }

    /// <summary>Null only for one that exists and whose range could not be read.</summary>
    public required Ipv4Prefix? Range { get; init; }

    public IReadOnlyList<PortMapping> Mappings { get; init; } = [];

    public static NatSettings From(NatNetwork nat, HostNetwork network) => new()
    {
        Name = nat.Name,
        Range = nat.Range,
        Mappings = network.PortMappings.Where(m => IsName(m.NatName, nat.Name)).ToList(),
    };

    /// <summary>True for the NAT network with this name and range.</summary>
    public bool Is(NatNetwork nat) => IsName(nat.Name, Name) && nat.Range == Range;

    public static bool IsName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Creates, replaces or deletes the NAT network of the host. Windows supports one, so all of them are in one change:
/// labs that need NAT share a network whose range covers them all. Windows cannot change the range of an existing
/// one, so it is made again, together with its port mappings.
/// </summary>
public sealed record NatChange : NetworkChange
{
    /// <summary>
    /// The name of the shared NAT network. It is not the name of a lab, because AutomatedLab deletes the NAT network
    /// that has the name of a switch it removes.
    /// </summary>
    public const string SharedName = "LabManager-NAT";

    /// <summary>The NAT networks that the change replaces or deletes.</summary>
    public IReadOnlyList<NatSettings> Before { get; init; } = [];

    public NatSettings? After { get; init; }

    /// <summary>Of all NAT networks it is about. No old port mapping under these names stays behind.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Names => [.. Before.Select(b => b.Name), .. After is null ? [] : new[] { After.Name }];

    public override HostNetworkParts GetParts() => HostNetworkParts.Nat;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Nat);

        var leftovers = now.NatNetworks.Where(n => After?.Is(n) != true).ToList();

        foreach (var nat in leftovers)
        {
            var expected = Before.FirstOrDefault(b => b.Is(nat))
                ?? throw new PlanOutOfDateException($"The NAT network '{nat.Name}' ({nat.Range}) appeared or changed after the plan was made.");

            if (now.PortMappings.FirstOrDefault(m => NatSettings.IsName(m.NatName, nat.Name) && !expected.Mappings.Contains(m)) is { } added)
                throw new PlanOutOfDateException($"The port mapping {PortMappingChange.Describe(added)} was added after the plan was made and would be lost.");
        }

        if (leftovers.Count > 0) return StepCheck.NotApplied($"The NAT network '{leftovers[0].Name}' is still there.");
        if (now.LeftoverMappings.FirstOrDefault(m => Names.Any(n => NatSettings.IsName(n, m.NatName))) is { } old)
            return StepCheck.NotApplied($"The port mapping {PortMappingChange.Describe(old)} of '{old.NatName}' was left behind.");
        if (After is null) return StepCheck.Applied("There is no NAT network.");
        if (now.NatNetworks.Count == 0) return StepCheck.NotApplied("There is no NAT network.");

        var missing = After.Mappings.Count(m => !now.PortMappings.Contains(m));
        return missing == 0
            ? StepCheck.Applied($"The NAT network '{After.Name}' covers {After.Range}.")
            : StepCheck.NotApplied($"{missing} port mappings are missing.");
    }

    public override ChangeStep ToStep()
    {
        var before = string.Join(", ", Before.Select(b => b.Name));
        var action = ActionFor(Before.FirstOrDefault(), After);
        var mappings = Before.Sum(b => b.Mappings.Count);

        var changes = new List<PropertyChange>();
        if (before != After?.Name) changes.Add(new("Name", before.Length > 0 ? before : null, After?.Name));
        changes.Add(new("Range", Before.Count > 0 ? string.Join(", ", Before.Select(b => b.Range)) : null, After?.Range?.ToString()));
        if (mappings > 0) changes.Add(new("Port mappings", $"{mappings}", After is null ? null : $"{After.Mappings.Count}, made again"));

        return new ChangeStep
        {
            Id = "nat",
            Action = action,
            Resource = new PlanResource("NAT network", After?.Name ?? before, Location: ThisHost),
            Title = action switch
            {
                ChangeAction.Create => $"Create the NAT network '{After!.Name}' for {After.Range}",
                ChangeAction.Delete => $"Delete the NAT network '{before}'",
                _ when before == After!.Name => $"Change the NAT network '{before}' to {After.Range}",
                _ => $"Replace the NAT network '{before}' with '{After!.Name}' for {After.Range}",
            },
            Changes = changes,
            IsDestructive = action == ChangeAction.Delete,
            IsReversible = true,
            ReversalNote = action switch
            {
                ChangeAction.Create => "Delete the NAT network.",
                ChangeAction.Delete => "Create it again with the same range and port mappings.",
                _ => "Create the earlier NAT network again.",
            },
            ExpectedDuration = TimeSpan.FromSeconds(10),
        };
    }

    public override NetworkChange? Reverse() =>
        Before.Count <= 1 ? new NatChange { Before = After is null ? [] : [After], After = Before.FirstOrDefault() } : null;
}

/// <summary>Adds, changes or deletes a port of the host that the NAT network passes on to a machine.</summary>
public sealed record PortMappingChange : NetworkChange
{
    public PortMapping? Before { get; init; }
    public PortMapping? After { get; init; }

    private PortMapping Target => After ?? Before ?? throw new InvalidOperationException("The change names no port mapping.");

    public override HostNetworkParts GetParts() => HostNetworkParts.Nat;

    /// <summary>"TCP 8080", or "TCP 192.168.1.10:8080" when it listens on one address only.</summary>
    public static string Describe(PortMapping mapping) =>
        mapping.Protocol.ToString().ToUpperInvariant() + " "
        + (mapping.ExternalAddress == default ? "" : $"{mapping.ExternalAddress}:") + mapping.ExternalPort;

    /// <summary>True when both listen on the same port, which only one can.</summary>
    public static bool Collide(PortMapping a, PortMapping b) =>
        a.Protocol == b.Protocol && a.ExternalPort == b.ExternalPort
        && (a.ExternalAddress == b.ExternalAddress || a.ExternalAddress == default || b.ExternalAddress == default);

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Nat);

        var oldIsThere = Before is not null && Before != After && now.PortMappings.Contains(Before);

        if (After is null)
            return oldIsThere ? StepCheck.NotApplied() : StepCheck.Applied($"Nothing listens on {Describe(Target)}.");

        if (!now.NatNetworks.Any(n => NatSettings.IsName(n.Name, After.NatName)))
            throw new PlanOutOfDateException($"The NAT network '{After.NatName}' is gone.");

        if (now.PortMappings.FirstOrDefault(m => m != After && m != Before && Collide(m, After)) is { } other)
            throw new PlanOutOfDateException($"{Describe(other)} now goes to {other.InternalAddress}.");

        return !oldIsThere && now.PortMappings.Contains(After)
            ? StepCheck.Applied($"{Describe(After)} goes to {After.InternalAddress}:{After.InternalPort}.")
            : StepCheck.NotApplied();
    }

    public override ChangeStep ToStep()
    {
        var action = ActionFor(Before, After);
        var name = Describe(Target);

        static string? Inside(PortMapping? m) => m is null ? null : $"{m.InternalAddress}:{m.InternalPort}";
        static string? Remote(PortMapping? m) => m is null ? null : m.RemoteRange.Length == 0 ? "Everyone" : m.RemoteRange.ToString();

        return new ChangeStep
        {
            Id = $"port:{name.ToLowerInvariant().Replace(' ', ':')}",
            Action = action,
            Resource = new PlanResource("Port mapping", name, Location: ThisHost),
            Title = action switch
            {
                ChangeAction.Create => $"Pass {name} of this host on to {Inside(After)}",
                ChangeAction.Delete => $"Delete the port mapping {name}",
                _ => $"Change the port mapping {(Before is null ? name : Describe(Before))}",
            },
            Changes = new PropertyChange[]
            {
                new("Port of this host", Before is null ? null : Describe(Before), After is null ? null : Describe(After)),
                new("Goes to", Inside(Before), Inside(After)),
                new("Who can connect", Remote(Before), Remote(After)),
            }.Where(c => c.Before != c.After).ToList(),
            IsDestructive = action == ChangeAction.Delete,
            IsReversible = true,
            ReversalNote = action == ChangeAction.Create ? "Delete the port mapping." : "Set the port mapping as it was.",
            ExpectedDuration = TimeSpan.FromSeconds(5),
        };
    }

    public override NetworkChange Reverse() => new PortMappingChange { Before = After, After = Before };
}

/// <summary>Deletes port mappings that were left behind when their NAT network was deleted. They do nothing any more.</summary>
public sealed record LeftoverMappingsChange : NetworkChange
{
    public required IReadOnlyList<PortMapping> Mappings { get; init; }

    public override HostNetworkParts GetParts() => HostNetworkParts.Nat;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Nat);
        var left = Mappings.Count(now.LeftoverMappings.Contains);
        return left == 0 ? StepCheck.Applied("They are gone.") : StepCheck.NotApplied($"{left} of them are still there.");
    }

    public override ChangeStep ToStep()
    {
        var names = string.Join(", ", Mappings.Select(PortMappingChange.Describe));

        return new ChangeStep
        {
            Id = "leftover-ports",
            Action = ChangeAction.Delete,
            Resource = new PlanResource("Port mapping", names, Location: ThisHost),
            Title = $"Delete port mappings that do nothing: {names}",
            Changes = Mappings.Select(m => new PropertyChange(PortMappingChange.Describe(m), $"{m.InternalAddress}:{m.InternalPort}, of the deleted NAT network '{m.NatName}'", null)).ToList(),
            IsDestructive = true,
            IsReversible = false,
            ReversalNote = "Add a new port mapping where one is needed.",
            ExpectedDuration = TimeSpan.FromSeconds(5),
        };
    }

    public override NetworkChange? Reverse() => null;
}
