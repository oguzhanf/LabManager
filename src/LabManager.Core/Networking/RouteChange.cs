using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

/// <summary>A route that is saved on this host, so it comes back after a restart.</summary>
public sealed record RouteSettings
{
    /// <summary>The metric Windows gives a route when none is asked for.</summary>
    public const int DefaultMetric = 256;

    public required Ipv4Prefix Destination { get; init; }

    /// <summary>The router, or null for a network that is reached directly through the adapter.</summary>
    public Ipv4Address? NextHop { get; init; }

    public required InterfaceRef Interface { get; init; }

    /// <summary>Of two routes to the same network, Windows uses the one with the lower total metric.</summary>
    public int Metric { get; init; } = DefaultMetric;
}

/// <summary>Adds, changes or deletes a route of the host.</summary>
public sealed record RouteChange : NetworkChange
{
    public RouteSettings? Before { get; init; }
    public RouteSettings? After { get; init; }

    private RouteSettings Target => After ?? Before ?? throw new InvalidOperationException("The change names no route.");

    public override HostNetworkParts GetParts() =>
        HostNetworkParts.Routes | HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.Peers;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Routes | HostNetworkParts.Adapters);

        var oldIsThere = Before is not null && now.Routes.Any(r => IsSamePath(r, Before, now));

        if (After is null)
            return oldIsThere ? StepCheck.NotApplied() : StepCheck.Applied($"There is no such route to {Target.Destination}.");

        if (After.Interface.Find(now) is null)
            throw new PlanOutOfDateException($"The adapter '{After.Interface.Name}' is gone.");

        if (now.Routes.FirstOrDefault(r => r.Destination == After.Destination && r.IsSaved
                && !IsSamePath(r, After, now) && (Before is null || !IsSamePath(r, Before, now))) is { } other)
            throw new PlanOutOfDateException($"Another route to {other.Destination} was added after the plan was made.");

        var isThere = now.Routes.Any(r => r.IsSaved && r.Metric == After.Metric && IsSamePath(r, After, now));
        var oldIsGone = !oldIsThere || (Before!.NextHop == After.NextHop && Before.Interface.Find(now)?.Id == After.Interface.Find(now)?.Id);

        return isThere && oldIsGone
            ? StepCheck.Applied($"{After.Destination} goes through {Path(After)}.")
            : StepCheck.NotApplied();
    }

    /// <summary>The same way to the same network, whatever the metric.</summary>
    private static bool IsSamePath(HostRoute route, RouteSettings settings, HostNetwork now) =>
        route.Destination == settings.Destination && route.NextHop == settings.NextHop
        && string.Equals(route.InterfaceId, settings.Interface.Find(now)?.Id, StringComparison.OrdinalIgnoreCase);

    private static string Path(RouteSettings route) =>
        route.NextHop is { } hop ? $"{hop} on '{route.Interface.Name}'" : $"'{route.Interface.Name}'";

    public override ChangeStep ToStep()
    {
        var action = ActionFor(Before, After);
        var destination = Target.Destination;
        var name = destination.Length == 0 ? "the default route" : $"the route to {destination}";

        return new ChangeStep
        {
            Id = $"route:{destination}",
            Action = action,
            Resource = new PlanResource("Route", destination.ToString(), Location: ThisHost),
            Title = action switch
            {
                ChangeAction.Create => $"Add {name} through {Path(After!)}",
                ChangeAction.Delete => $"Delete {name}",
                _ => $"Change {name}",
            },
            Changes = new PropertyChange[]
            {
                new("Router", Router(Before), Router(After)),
                new("Adapter", Before?.Interface.Name, After?.Interface.Name),
                new("Metric", Before?.Metric.ToString(), After?.Metric.ToString()),
            }.Where(c => c.Before != c.After).ToList(),
            IsDestructive = action == ChangeAction.Delete,
            IsReversible = true,
            ReversalNote = action == ChangeAction.Create ? "Delete the route." : "Set the route as it was.",
            ExpectedDuration = TimeSpan.FromSeconds(5),
        };

        static string? Router(RouteSettings? route) => route is null ? null : route.NextHop?.ToString() ?? "None, reached directly";
    }

    public override NetworkChange Reverse() => new RouteChange { Before = After, After = Before };

    /// <summary>The routes of the host after the change.</summary>
    private List<HostRoute> Predict(HostNetwork now)
    {
        var routes = now.Routes.Where(r => Before is null || !IsSamePath(r, Before, now)).ToList();

        if (After is not null)
            routes.Add(new HostRoute
            {
                Destination = After.Destination,
                NextHop = After.NextHop,
                InterfaceId = After.Interface.Find(now)?.Id ?? "",
                Metric = After.Metric,
                IsSaved = true,
            });

        return routes;
    }

    public override IReadOnlyList<HostPeer> FindDiverted(HostNetwork now) => new RouteRisks(now, Predict(now)).FindDiverted();

    public override IReadOnlyList<CutOffRisk> FindRisks(HostNetwork now)
    {
        var destination = Target.Destination;
        var risks = new RouteRisks(now, Predict(now))
            .Find(destination.Length == 0 ? "The default route" : $"The route to {destination}", [destination]);

        // The router of a new default route can answer and still lead nowhere.
        return destination.Length == 0 ? [LosesConnection, .. risks] : risks.ToList();
    }
}
