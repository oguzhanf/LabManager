using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

/// <summary>How an adapter of the host gets its IPv4 address.</summary>
public sealed record Ipv4Settings
{
    /// <summary>From DHCP. The addresses and the gateway are then empty.</summary>
    public bool UseDhcp { get; init; }

    public IReadOnlyList<Ipv4HostAddress> Addresses { get; init; } = [];

    /// <summary>The router to all other networks. An adapter on a lab switch normally has none.</summary>
    public Ipv4Address? Gateway { get; init; }

    /// <summary>What was set on the adapter. Leaves out what came from DHCP or what Windows made up.</summary>
    public static Ipv4Settings From(HostInterface adapter, HostNetwork network) => new()
    {
        UseDhcp = adapter.UsesDhcp,
        Addresses = adapter.Addresses.Where(a => a.Origin == AddressOrigin.Manual).Select(a => a.Address).ToList(),
        Gateway = network.Routes.FirstOrDefault(r => r is { IsDefault: true, IsSaved: true } && r.InterfaceId == adapter.Id)?.NextHop,
    };

    public bool Equals(Ipv4Settings? other) =>
        other is not null && UseDhcp == other.UseDhcp && Gateway == other.Gateway
        && Addresses.ToHashSet().SetEquals(other.Addresses);

    public override int GetHashCode() => HashCode.Combine(UseDhcp, Gateway, Addresses.Count);

    public override string ToString() => UseDhcp ? "From DHCP" : Addresses.Count == 0 ? "None" : string.Join(", ", Addresses);
}

/// <summary>Sets how an adapter of the host gets its address: the addresses and gateway, or DHCP.</summary>
public sealed record Ipv4Change : NetworkChange
{
    public required InterfaceRef Interface { get; init; }

    /// <summary>Null when the same plan creates the adapter.</summary>
    public Ipv4Settings? Before { get; init; }

    public required Ipv4Settings After { get; init; }

    public override HostNetworkParts GetParts() =>
        HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.Routes | HostNetworkParts.Peers;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Adapters | HostNetworkParts.Routes);

        if (Interface.Find(now) is not { } adapter) throw new PlanOutOfDateException($"The adapter '{Interface.Name}' is gone.");

        var live = Ipv4Settings.From(adapter, now);
        if (live == After) return StepCheck.Applied($"'{adapter.Name}': {After}.", adapter.Id);

        // Also an interrupted change, where only a part of the addresses is set.
        var known = (Before?.Addresses ?? []).Concat(After.Addresses).ToHashSet();
        var gatewayFits = live.Gateway is null || live.Gateway == Before?.Gateway || live.Gateway == After.Gateway;

        return live.Addresses.All(known.Contains) && gatewayFits
            ? StepCheck.NotApplied($"'{adapter.Name}': {live}.")
            : throw new PlanOutOfDateException($"The addresses of '{adapter.Name}' were changed after the plan was made.");
    }

    private IReadOnlyList<Ipv4HostAddress> Added => After.Addresses.Except(Before?.Addresses ?? []).ToList();

    private IReadOnlyList<Ipv4HostAddress> Removed => (Before?.Addresses ?? []).Except(After.Addresses).ToList();

    /// <summary>Takes addresses away and puts none in their place.</summary>
    private bool OnlyRemoves => !After.UseDhcp && Added.Count == 0 && Removed.Count > 0;

    public override ChangeStep ToStep()
    {
        static string? Gateway(Ipv4Settings? s) => s is null ? null : s.UseDhcp ? "From DHCP" : s.Gateway?.ToString() ?? "None";

        return new ChangeStep
        {
            Id = $"address:{Interface.Name}",
            Action = OnlyRemoves ? ChangeAction.Delete : Before is null ? ChangeAction.Create : ChangeAction.Update,
            Resource = new PlanResource("Address of this host", OnlyRemoves ? string.Join(", ", Removed) : Interface.Name, Location: ThisHost),
            Title = OnlyRemoves ? $"Remove {string.Join(", ", Removed)} from '{Interface.Name}'"
                : After.UseDhcp ? $"Get the address of '{Interface.Name}' from DHCP"
                : Added.Count > 0 ? $"Give '{Interface.Name}' the address {string.Join(", ", Added)}"
                : $"Change the gateway of '{Interface.Name}'",
            Changes = new PropertyChange[]
            {
                new("Address", Before?.ToString(), After.ToString()),
                new("Gateway", Gateway(Before), Gateway(After)),
            }.Where(c => c.Before != c.After).ToList(),
            IsDestructive = OnlyRemoves,
            IsReversible = true,
            ReversalNote = "Set the address as it was.",
            ExpectedDuration = TimeSpan.FromSeconds(10),
        };
    }

    public override NetworkChange? Reverse() => Before is null ? null : this with { Before = After, After = Before };

    private bool IsConnection(HostNetwork now) => Interface.Find(now) is { } adapter && now.FindConnection()?.Id == adapter.Id;

    /// <summary>The adapter can get a router, and Windows can prefer it to the one this host uses now.</summary>
    private bool BringsRouter =>
        (After.UseDhcp && Before?.UseDhcp != true) || (After.Gateway is not null && After.Gateway != Before?.Gateway);

    /// <summary>The routes of the host after the change: every address brings one to its whole network.</summary>
    private List<HostRoute> Predict(HostNetwork now)
    {
        var id = Interface.Find(now)?.Id ?? "";

        return
        [
            .. now.Routes.Where(r => !(r.InterfaceId == id && r.NextHop is null && Removed.Any(a => a.Network == r.Destination))),
            .. Added.Select(a => new HostRoute { Destination = a.Network, InterfaceId = id, Metric = RouteSettings.DefaultMetric }),
        ];
    }

    public override IReadOnlyList<HostPeer> FindDiverted(HostNetwork now) => new RouteRisks(now, Predict(now)).FindDiverted();

    public override IReadOnlyList<CutOffRisk> FindRisks(HostNetwork now)
    {
        var networks = Added.Select(a => a.Network).Distinct().ToList();
        var risks = networks.Count == 0 ? [] : new RouteRisks(now, Predict(now)).Find($"The network {string.Join(", ", networks)}", networks);

        return IsConnection(now) || BringsRouter ? [LosesConnection, .. risks] : risks.ToList();
    }
}

/// <summary>How an adapter of the host finds and announces names.</summary>
public sealed record DnsClientSettings
{
    /// <summary>In the order they are asked, or null to take them from DHCP.</summary>
    public IReadOnlyList<Ipv4Address>? Servers { get; init; }

    /// <summary>Added to short names: with "contoso.com", dc1 is looked up as dc1.contoso.com.</summary>
    public string Suffix { get; init; } = "";

    /// <summary>Adds the host's name with the address of this adapter to DNS.</summary>
    public bool Registers { get; init; } = true;

    public static DnsClientSettings From(HostInterface adapter) => new()
    {
        Servers = adapter.HasOwnDnsServers ? adapter.DnsServers : null,
        Suffix = adapter.DnsSuffix,
        Registers = adapter.RegistersInDns,
    };

    public bool HasSameServers(DnsClientSettings other) =>
        Servers is null == other.Servers is null && (Servers ?? []).SequenceEqual(other.Servers ?? []);

    public bool HasSameSuffix(DnsClientSettings other) => string.Equals(Suffix, other.Suffix, StringComparison.OrdinalIgnoreCase);

    public bool Equals(DnsClientSettings? other) =>
        other is not null && Registers == other.Registers && HasSameSuffix(other) && HasSameServers(other);

    public override int GetHashCode() => HashCode.Combine(Registers, Servers?.Count);
}

/// <summary>Sets the DNS client of one adapter of the host.</summary>
public sealed record DnsClientChange : NetworkChange
{
    public required InterfaceRef Interface { get; init; }
    public required DnsClientSettings Before { get; init; }
    public required DnsClientSettings After { get; init; }

    public override HostNetworkParts GetParts() => HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.Routes;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Adapters);

        if (Interface.Find(now) is not { } adapter) throw new PlanOutOfDateException($"The adapter '{Interface.Name}' is gone.");

        var live = DnsClientSettings.From(adapter);
        if (live == After) return StepCheck.Applied();

        // The settings are made one after the other, so after an interruption each can be the old or the new one.
        DnsClientSettings[] sides = [Before, After];
        return sides.Any(live.HasSameServers) && sides.Any(s => live.HasSameSuffix(s)) && sides.Any(s => live.Registers == s.Registers)
            ? StepCheck.NotApplied()
            : throw new PlanOutOfDateException($"The DNS settings of '{adapter.Name}' were changed after the plan was made.");
    }

    public override ChangeStep ToStep()
    {
        static string Servers(DnsClientSettings s) => s.Servers is null ? "From DHCP" : s.Servers.Count == 0 ? "None" : string.Join(", ", s.Servers);

        return new ChangeStep
        {
            Id = $"dns:{Interface.Name}",
            Action = ChangeAction.Update,
            Resource = new PlanResource("DNS settings of this host", Interface.Name, Location: ThisHost),
            Title = $"Change the DNS settings of '{Interface.Name}'",
            Changes = new PropertyChange[]
            {
                new("DNS servers", Servers(Before), Servers(After)),
                new("Domain suffix", Before.Suffix.Length > 0 ? Before.Suffix : "None", After.Suffix.Length > 0 ? After.Suffix : "None"),
                new("Register in DNS", Before.Registers ? "Yes" : "No", After.Registers ? "Yes" : "No"),
            }.Where(c => c.Before != c.After).ToList(),
            IsDestructive = false,
            IsReversible = true,
            ReversalNote = "Set the DNS settings as they were.",
            ExpectedDuration = TimeSpan.FromSeconds(5),
        };
    }

    public override NetworkChange Reverse() => this with { Before = After, After = Before };

    public override IReadOnlyList<CutOffRisk> FindRisks(HostNetwork now) =>
        Interface.Find(now) is { } adapter && now.FindConnection()?.Id == adapter.Id
            ? [new CutOffRisk("This host can stop resolving names.")]
            : [];
}
