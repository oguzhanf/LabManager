using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

/// <summary>The addresses that the DHCP server of this host gives out in one network, and what it tells the machines.</summary>
public sealed record DhcpScope
{
    public required Ipv4Prefix Network { get; init; }
    public string Name { get; init; } = "";
    public required Ipv4Address First { get; init; }
    public required Ipv4Address Last { get; init; }

    /// <summary>False for a scope that is set up and gives out nothing.</summary>
    public bool IsActive { get; init; } = true;

    /// <summary>The gateway of the machines, or null for none.</summary>
    public Ipv4Address? Router { get; init; }

    public IReadOnlyList<Ipv4Address> DnsServers { get; init; } = [];
    public string DnsSuffix { get; init; } = "";

    public bool Equals(DhcpScope? other) =>
        other is not null && (Network, Name, First, Last, IsActive, Router) == (other.Network, other.Name, other.First, other.Last, other.IsActive, other.Router)
        && string.Equals(DnsSuffix, other.DnsSuffix, StringComparison.OrdinalIgnoreCase) && DnsServers.SequenceEqual(other.DnsServers);

    public override int GetHashCode() => HashCode.Combine(Network, First, Last);
}

/// <summary>
/// Sets up the DHCP server of this host so that it answers on these adapters and on no other. A new DHCP server
/// answers on every adapter with an address of its own, so also in the office. It has no scope at that time, and
/// therefore nothing to give out until this change is complete.
/// </summary>
public sealed record DhcpServerChange : NetworkChange
{
    /// <summary>The adapters it answers on now, or null when the role is not installed.</summary>
    public IReadOnlyList<string>? Before { get; init; }

    /// <summary>By the name that Windows shows.</summary>
    public required IReadOnlyList<string> After { get; init; }

    public override HostNetworkParts GetParts() => HostNetworkParts.Dhcp | HostNetworkParts.Services;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(GetParts());

        if (now.FindService(HostService.DhcpServer) is null or { State: HostServiceState.NotInstalled })
            return Before is null ? StepCheck.NotApplied() : throw new PlanOutOfDateException("The DHCP Server role was removed after the plan was made.");

        var live = now.DhcpAdapters.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (live.SetEquals(After)) return StepCheck.Applied();

        return Before is null || live.All(a => Before.Concat(After).Contains(a, StringComparer.OrdinalIgnoreCase))
            ? StepCheck.NotApplied()
            : throw new PlanOutOfDateException("The adapters of the DHCP server were changed after the plan was made.");
    }

    public override ChangeStep ToStep() => new()
    {
        Id = "dhcp",
        Action = Before is null ? ChangeAction.Create : ChangeAction.Update,
        Resource = new PlanResource("DHCP server", "DHCP Server", Location: ThisHost),
        Title = Before is null ? "Install the DHCP Server role" : "Change where the DHCP server answers",
        Changes = [new("Answers on", Before is null ? null : List(Before), List(After))],
        IsDestructive = false,
        IsReversible = true,
        ReversalNote = Before is null ? "Remove the role in Server Manager." : "Set the adapters as they were.",
        ExpectedDuration = Before is null ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(10),
    };

    private static string List(IReadOnlyList<string> adapters) => adapters.Count == 0 ? "No adapter" : string.Join(", ", adapters);

    public override NetworkChange? Reverse() => Before is null ? null : new DhcpServerChange { Before = After, After = Before };
}

/// <summary>Adds, changes or deletes a scope of the DHCP server.</summary>
public sealed record DhcpScopeChange : NetworkChange
{
    public DhcpScope? Before { get; init; }
    public DhcpScope? After { get; init; }

    private DhcpScope Target => After ?? Before ?? throw new InvalidOperationException("The change names no scope.");

    public override HostNetworkParts GetParts() => HostNetworkParts.Dhcp;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Dhcp);

        var live = now.DhcpScopes.FirstOrDefault(s => s.Network.Network == Target.Network.Network);
        if (live == After) return StepCheck.Applied();
        if (live is null) return Before is null ? StepCheck.NotApplied() : throw new PlanOutOfDateException($"The DHCP scope {Before.Network} is gone.");

        // A new scope is switched on last, so one that is off is an interrupted change.
        return live == Before || (After is not null && live with { IsActive = After.IsActive } == After) || (Before is null && !live.IsActive)
            ? StepCheck.NotApplied()
            : throw new PlanOutOfDateException($"The DHCP scope {live.Network} was changed after the plan was made.");
    }

    public override ChangeStep ToStep()
    {
        var action = ActionFor(Before, After);
        var network = Target.Network;

        static string? Text<T>(DhcpScope? scope, Func<DhcpScope, T> value) => scope is null ? null : value(scope)?.ToString() is { Length: > 0 } text ? text : "None";

        return new ChangeStep
        {
            Id = $"dhcp:{network}",
            Action = action,
            Resource = new PlanResource("DHCP scope", network.ToString(), Location: ThisHost),
            Title = action switch
            {
                ChangeAction.Create => $"Give out addresses in {network}",
                ChangeAction.Delete => $"Delete the DHCP scope {network}",
                _ => $"Change the DHCP scope {network}",
            },
            Changes = new PropertyChange[]
            {
                new("Name", Text(Before, s => s.Name), Text(After, s => s.Name)),
                new("Addresses", Text(Before, s => $"{s.First} to {s.Last}"), Text(After, s => $"{s.First} to {s.Last}")),
                new("Gateway", Text(Before, s => s.Router), Text(After, s => s.Router)),
                new("DNS servers", Text(Before, s => string.Join(", ", s.DnsServers)), Text(After, s => string.Join(", ", s.DnsServers))),
                new("Domain", Text(Before, s => s.DnsSuffix), Text(After, s => s.DnsSuffix)),
                new("Gives out addresses", Text(Before, s => s.IsActive ? "Yes" : "No"), Text(After, s => s.IsActive ? "Yes" : "No")),
            }.Where(c => c.Before != c.After).ToList(),
            IsDestructive = action == ChangeAction.Delete,
            IsReversible = action != ChangeAction.Delete,
            ReversalNote = action switch
            {
                ChangeAction.Create => "Delete the scope.",
                ChangeAction.Delete => "A new scope does not know which machine had which address.",
                _ => "Set the scope as it was.",
            },
            ExpectedDuration = TimeSpan.FromSeconds(10),
        };
    }

    public override NetworkChange Reverse() => new DhcpScopeChange { Before = After, After = Before };
}

public static partial class HostNetworkPlanner
{
    // ---- DHCP ----

    /// <summary>Why this host cannot give out addresses, ready to show, or null when it can.</summary>
    public static string? FindDhcpObstacle(HostNetwork now) =>
        now.Platform.IsServer ? null
        : "The DHCP Server role exists only on Windows Server. Give the machines fixed addresses, or install the role in one of them.";

    /// <summary>Gives out addresses on a lab switch, and sets up the DHCP server for that when it is not there yet.</summary>
    public static NetworkPlanPart SetDhcpScope(NetworkOverview view, string switchId, DhcpScope wanted)
    {
        var now = view.Network;
        if (FindDhcpObstacle(now) is { } obstacle) return NetworkPlanPart.Blocked(obstacle);
        if (now.FindProblem(Ways | HostNetworkParts.Dhcp | HostNetworkParts.Services) is { } problem) return NetworkPlanPart.Blocked($"The DHCP scope cannot be planned. {problem}");
        if (now.FindSwitch(switchId) is not { } hostSwitch) return NetworkPlanPart.Blocked("The switch is gone.");
        if (now.FindLock(hostSwitch) is { } locked) return NetworkPlanPart.Blocked(locked);

        // On an external switch it would answer in the office too.
        if (hostSwitch.Type != Models.SwitchType.Internal) return NetworkPlanPart.Blocked($"'{hostSwitch.Name}' is not an internal switch. Lab Manager gives out addresses only where no other network is.");

        var network = wanted.Network;
        if (now.AdaptersOn(hostSwitch).FirstOrDefault(i => i.Addresses.Any(a => a.Address.Network == network)) is not { } adapter)
            return NetworkPlanPart.Blocked($"This host has no address in {network} on '{hostSwitch.Name}'. It needs one to give out addresses there.");

        var after = wanted with { Name = wanted.Name.Trim() is { Length: > 0 } name ? name : hostSwitch.Name, DnsSuffix = wanted.DnsSuffix.Trim().Trim('.') };
        var blockers = new List<string>();
        bool IsGivenOut(Ipv4Address address) => address.CompareTo(after.First) >= 0 && address.CompareTo(after.Last) <= 0;

        if (after.First.CompareTo(after.Last) > 0 || !network.Contains(after.First) || !network.Contains(after.Last)) blockers.Add($"The first and the last address have to be in {network}, in this order.");
        else
        {
            if (IsGivenOut(network.Network) || IsGivenOut(network.Last)) blockers.Add($"The first and the last address of {network} belong to no computer. Leave them out.");

            foreach (var own in adapter.Addresses.Select(a => a.Address.Address).Where(IsGivenOut)) blockers.Add($"{own} is the address of this host. Leave it out.");

            var fixedAddresses = view.Host.Labs.SelectMany(l => l.Machines).DistinctBy(m => m.IdentityKey)
                .Where(m => m.Definition?.NetworkAdapters.Any(a => !a.UseDhcp && Ipv4Address.TryParse(a.Ipv4Address, out var address) && IsGivenOut(address)) == true)
                .Select(m => m.Name).ToList();
            if (fixedAddresses.Count > 0) blockers.Add($"{List(fixedAddresses)} {(fixedAddresses.Count == 1 ? "has a fixed address" : "have fixed addresses")} in this range, which another machine could then get too.");
        }

        if (after.Router is { } router && !network.Contains(router)) blockers.Add($"The gateway {router} is not in {network}.");
        if (after.DnsSuffix.Length > 0 && Uri.CheckHostName(after.DnsSuffix) != UriHostNameType.Dns) blockers.Add($"'{after.DnsSuffix}' is not a domain name.");

        var warnings = new List<string>();
        if (now.Platform.DomainName.Length > 0)
            warnings.Add($"This host belongs to the domain {now.Platform.DomainName}. Its DHCP server answers only after an administrator of that domain has authorized it.");

        var before = now.DhcpScopes.FirstOrDefault(s => s.Network.Network == network.Network);
        var scope = before == after
            ? NetworkPlanPart.Unchanged($"dhcp:{network}", new PlanResource("DHCP scope", network.ToString(), Location: Host), $"Keep the DHCP scope {network}")
            : NetworkPlanPart.For(new DhcpScopeChange { Before = before, After = after }, warnings, blockers);

        // One that someone set up keeps its adapters. A new one gets only this one.
        var isInstalled = now.FindService(HostService.DhcpServer) is { State: not HostServiceState.NotInstalled };
        return isInstalled && now.DhcpAdapters.Contains(adapter.Name, StringComparer.OrdinalIgnoreCase) ? scope
            : NetworkPlanPart.For(new DhcpServerChange
            {
                Before = isInstalled ? now.DhcpAdapters : null,
                After = isInstalled ? [.. now.DhcpAdapters, adapter.Name] : [adapter.Name],
            }).Then(scope);
    }

    public static NetworkPlanPart DeleteDhcpScope(NetworkOverview view, Ipv4Prefix network)
    {
        if (view.Network.FindProblem(HostNetworkParts.Dhcp) is { } problem) return NetworkPlanPart.Blocked($"The DHCP scope cannot be deleted. {problem}");

        return view.Network.DhcpScopes.FirstOrDefault(s => s.Network == network) is { } scope
            ? NetworkPlanPart.For(new DhcpScopeChange { Before = scope }, ["Machines that got an address from it lose it when it runs out."])
            : NetworkPlanPart.Blocked($"There is no DHCP scope {network}.");
    }
}
