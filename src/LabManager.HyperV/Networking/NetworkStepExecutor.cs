using System.Runtime.ExceptionServices;
using System.Text.Json;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.HyperV.Networking;

/// <summary>What the network step executor works with. Tests replace the parts.</summary>
public sealed record NetworkStepServices
{
    public required IHostNetworkReader Reader { get; init; }
    public required IHyperVProcessRunner Runner { get; init; }
    public IHostNetworkLock Lock { get; init; } = new MachineWideLock();
    public IHostConnection Connection { get; init; } = new HostConnection();

    /// <summary>How long Windows can take until a change shows, for example a new adapter.</summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>How long the host can be without its connection before the change is undone.</summary>
    public TimeSpan ConnectionTime { get; init; } = TimeSpan.FromSeconds(90);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Applies the network steps of a plan and checks them against the live state. The executor of another feature gives
/// it the <see cref="NetworkPlanPart.Changes"/> from its own payload, and passes on every step it
/// <see cref="Handles"/>.
///
/// Reading, changing and checking happens under a lock for the whole computer, so plans of different features cannot
/// get in each other's way. When another plan got there first, the change is either already made or no longer fits,
/// and then the plan stops and asks for a new review.
/// </summary>
public sealed class NetworkStepExecutor(IReadOnlyDictionary<string, NetworkChange> changes, NetworkStepServices services)
{
    private static readonly TimeSpan ScriptTimeout = TimeSpan.FromMinutes(2);

    /// <summary>True when a step of the plan is one of the changes given to this executor.</summary>
    public bool Handles(ChangeStep step) => changes.ContainsKey(step.Id);

    /// <summary>For <see cref="IPlanExecutor.CheckAsync"/>.</summary>
    public async Task<StepCheck> CheckAsync(ChangeStep step, CancellationToken cancellationToken)
    {
        var change = changes[step.Id];
        return change.Check(await services.Reader.ReadAsync(change.GetParts(), cancellationToken));
    }

    /// <summary>
    /// For <see cref="IPlanExecutor.ApplyAsync"/>. Once a change has started it is finished, also when the plan is
    /// cancelled: half a change could leave the host or its machines without a network.
    /// </summary>
    public async Task ApplyAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken)
    {
        var change = changes[step.Id];

        using var held = await services.Lock.AcquireAsync(
            () => context.ReportProgress("Waiting for another change to the network of this host."), cancellationToken);

        // Another plan can have changed the host since the check that led here.
        var now = await services.Reader.ReadAsync(change.GetParts(), cancellationToken);
        if (change.Check(now).State == StepCheckState.Applied) return;

        cancellationToken.ThrowIfCancellationRequested();

        if (change.CanCutOffHost(now)) await RunGuardedAsync(change, now, context);
        else await RunAsync(change, now);
    }

    /// <summary>Makes a change that can cut off the host, and undoes it when the connection does not come back.</summary>
    private async Task RunGuardedAsync(NetworkChange change, HostNetwork now, PlanContext context)
    {
        var before = await services.Connection.TestAsync(now);
        if (!before.Works)
            context.Log("Neither the router nor a DNS server of this host answered before the change. " +
                        "So a lost connection would not be noticed, and the change would not be undone.", PlanLogLevel.Warning);

        ExceptionDispatchInfo? failure = null;
        try
        {
            await RunAsync(change, now);
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        if (!before.Works || await ComesBackAsync(before, context))
        {
            failure?.Throw();
            return;
        }

        var reason = (failure is null ? "" : failure.SourceException.Message + " ")
            + $"This host lost its network connection for {services.ConnectionTime.TotalSeconds:0} seconds";

        if (change.Reverse() is not { } undo)
            throw new InvalidOperationException($"{reason}, and this change cannot be undone by itself.");

        context.ReportProgress("The connection did not come back. Undoing the change.");
        try
        {
            await RunAsync(undo, await services.Reader.ReadAsync(undo.GetParts()));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{reason}, and undoing the change failed: {ex.Message}", ex);
        }

        throw new InvalidOperationException($"{reason}, so the change was undone.");
    }

    private async Task<bool> ComesBackAsync(ConnectionTest before, PlanContext context)
    {
        context.ReportProgress("Checking that this host still has its network connection.");
        var end = DateTime.UtcNow + services.ConnectionTime;

        while (true)
        {
            var now = await services.Reader.ReadAsync(HostNetworkParts.Adapters | HostNetworkParts.Routes);
            if ((await services.Connection.TestAsync(now)).IsAsGoodAs(before)) return true;
            if (DateTime.UtcNow >= end) return false;
            await Task.Delay(services.PollInterval);
        }
    }

    /// <summary>Makes the change and waits until Windows shows it.</summary>
    private async Task RunAsync(NetworkChange change, HostNetwork now)
    {
        await (change switch
        {
            NatChange nat => SetNatAsync(nat, now),
            PortMappingChange port => SetPortMappingAsync(port, now),
            RouteChange route => SetRouteAsync(route, now),
            NameRuleChange rule => SetNameRuleAsync(rule, now),
            _ => throw new NotSupportedException($"This version of Lab Manager cannot apply '{change.GetType().Name}'."),
        });

        var end = DateTime.UtcNow + services.SettleTime;
        while (change.Check(await services.Reader.ReadAsync(change.GetParts())).State != StepCheckState.Applied && DateTime.UtcNow < end)
            await Task.Delay(services.PollInterval);
    }

    // Each method works out what is left to do from the live state, so it also finishes a change that was interrupted.

    private Task SetNatAsync(NatChange change, HostNetwork now)
    {
        var after = change.After;
        var old = now.NatNetworks.Where(n => after?.Is(n) != true).Select(n => NatSettings.From(n, now)).ToList();
        var exists = after is not null && now.NatNetworks.Any(after.Is);

        return RunScriptAsync("SetNat", NetworkScripts.SetNat, new
        {
            Remove = old.Select(n => n.Name),
            Create = after is null || exists ? null : new { after.Name, Range = after.Range.ToString() },
            NatName = after?.Name,
            Mappings = (after?.Mappings ?? []).Where(m => !exists || !now.PortMappings.Contains(m)).Select(ToParameter),
            Restore = old.Where(n => n.Range is not null)
                .Select(n => new { n.Name, Range = n.Range.ToString(), Mappings = n.Mappings.Select(ToParameter) }),
        });
    }

    private Task SetPortMappingAsync(PortMappingChange change, HostNetwork now) =>
        RunScriptAsync("SetPortMapping", NetworkScripts.SetPortMapping, new
        {
            Remove = change.Before is { } before && now.PortMappings.Contains(before) ? ToParameter(before) : null,
            Add = change.After is { } after && !now.PortMappings.Contains(after) ? ToParameter(after) : null,
        });

    private static object ToParameter(PortMapping mapping) => new
    {
        mapping.NatName,
        Protocol = mapping.Protocol.ToString().ToUpperInvariant(),
        ProtocolNumber = mapping.Protocol == PortProtocol.Udp ? 17 : 6,
        ExternalAddress = mapping.ExternalAddress.ToString(),
        mapping.ExternalPort,
        InternalAddress = mapping.InternalAddress.ToString(),
        mapping.InternalPort,
        RemoteRange = mapping.RemoteRange.ToString(),
    };

    private Task SetRouteAsync(RouteChange change, HostNetwork now)
    {
        // The route as it was, and one on the wanted path that is not saved or has another metric.
        var remove = new[] { change.Before, change.After }.OfType<RouteSettings>()
            .Select(r => (Route: r, Adapter: r.Interface.Find(now)))
            .Where(x => x.Adapter is not null)
            .SelectMany(x => now.Routes.Where(live => live.Destination == x.Route.Destination && live.NextHop == x.Route.NextHop && live.InterfaceId == x.Adapter!.Id),
                (x, live) => ToParameter(live.Destination, live.NextHop, x.Adapter!, live.Metric))
            .Distinct().ToList();

        return RunScriptAsync("SetRoute", NetworkScripts.SetRoute, new
        {
            Remove = remove,
            Add = change.After is { } after
                ? ToParameter(after.Destination, after.NextHop, after.Interface.Find(now)!, after.Metric)
                : null,
        });
    }

    private sealed record RouteParameter(string Destination, string NextHop, int InterfaceIndex, int Metric);

    private static RouteParameter ToParameter(Ipv4Prefix destination, Ipv4Address? nextHop, HostInterface adapter, int metric) =>
        new(destination.ToString(), (nextHop ?? default).ToString(), adapter.Index, metric);

    private Task SetNameRuleAsync(NameRuleChange change, HostNetwork now)
    {
        var ours = now.NameRules.Where(r => r.IsOurs && NameRuleChange.IsFor(r, change.Domain)).ToList();
        var keep = change.After is null ? null : ours.FirstOrDefault(r => NameRuleChange.HasServers(r, change.After));

        return RunScriptAsync("SetNameRule", NetworkScripts.SetNameRule, new
        {
            Remove = ours.Where(r => r != keep).Select(r => r.Id),
            Add = change.After is null || keep is not null ? null : new
            {
                Namespaces = NameRuleChange.NamespacesOf(change.Domain),
                Servers = change.After.Select(s => s.ToString()),
                DisplayName = $"Lab Manager: {change.Domain}",
                Comment = NameRule.OwnComment,
            },
        });
    }

    private async Task RunScriptAsync(string operation, string body, object parameters)
    {
        var output = await services.Runner.RunAsync(
            new HyperVInvocation(operation, NetworkScripts.Compose(body), JsonSerializer.Serialize(parameters), ScriptTimeout),
            CancellationToken.None);

        var result = HyperVOperationResult.FromOutput(operation, output);
        if (!result.Success) throw new InvalidOperationException(result.Error?.Trim() ?? $"{operation} failed.");
    }
}
