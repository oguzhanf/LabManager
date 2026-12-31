using System.Runtime.ExceptionServices;
using System.Text.Json;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.HyperV.Networking;

/// <summary>What the network step executor works with. Tests replace the parts.</summary>
public sealed record NetworkStepServices
{
    public required IHostNetworkReader Reader { get; init; }
    public required IHyperVProcessRunner Runner { get; init; }

    /// <summary>Changes switches and the adapters of machines. It checks the access level itself.</summary>
    public required HyperVOperations HyperV { get; init; }

    public IHostNetworkLock Lock { get; init; } = new MachineWideLock();
    public IHostConnection Connection { get; init; } = new HostConnection();

    /// <summary>How long Windows can take until a change shows, for example a new adapter.</summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>How long a connection can be away before the change is undone. The review names this time.</summary>
    public TimeSpan ConnectionTime { get; init; } = NetworkChange.ConnectionReturnTime;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Applies the network steps of a plan and checks them against the live state. The executor of another feature gives
/// it the <see cref="NetworkPlanPart.Changes"/> from its own payload, calls <see cref="PrepareAsync"/> before the first
/// step, and passes on every step it <see cref="Handles"/>.
///
/// Reading, changing and checking happens under a lock for the whole computer, so plans of different features cannot
/// get in each other's way. When another plan got there first, the change is either already made or no longer fits,
/// and then the plan stops and asks for a new review.
/// </summary>
public sealed class NetworkStepExecutor(IReadOnlyDictionary<string, NetworkChange> changes, NetworkStepServices services)
{
    private static readonly TimeSpan ScriptTimeout = TimeSpan.FromMinutes(2);

    /// <summary>For a Windows feature. Windows can need several minutes for one.</summary>
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(20);

    /// <summary>True when a step of the plan is one of the changes given to this executor.</summary>
    public bool Handles(ChangeStep step) => changes.ContainsKey(step.Id);

    /// <summary>
    /// For <see cref="IPlanExecutor.PrepareAsync"/>. When the review said that a change is undone if a connection is
    /// lost, this makes sure that a loss would be noticed. Otherwise it stops the plan before anything has changed.
    /// </summary>
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        var promised = changes.Values.Where(c => c.Notice == CutOffNotice.WillBeUndone).ToList();
        if (promised.Count == 0) return;

        var now = await services.Reader.ReadAsync(
            promised.Aggregate(HostNetworkParts.None, (parts, change) => parts | change.GetParts()), cancellationToken);

        foreach (var change in promised) await FindContactsAsync(change, now, cancellationToken);
    }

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

        // What the review promised holds, also when nobody is connected at this moment.
        if (change.Notice != CutOffNotice.WillBeUndone && change.FindRisks(now).Count == 0)
        {
            await RunAsync(change, now);
            return;
        }

        if (change.Notice == CutOffNotice.None)
            throw new PlanOutOfDateException("This change can interrupt a connection of this host by now, which the review did not say.");

        var contacts = await FindContactsAsync(change, now, cancellationToken);
        if (change is RouteChange route) await RequireRouterAsync(route, now, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await RunGuardedAsync(change, now, contacts, context);
    }

    /// <summary>
    /// Windows uses a route only while its router answers. With a router that is off, a connection is lost when it
    /// starts, long after the test. So a promised undo needs one that is there now. This is not asked while preparing,
    /// because an earlier step of the plan can start the router.
    /// </summary>
    private async Task RequireRouterAsync(RouteChange change, HostNetwork now, CancellationToken cancellationToken)
    {
        // Another default route is judged at the end of the test: Windows may not even prefer it.
        if (change is not { Notice: CutOffNotice.WillBeUndone, After: { NextHop: { } router, Destination.Length: > 0 } after }) return;

        if (after.Interface.Find(now) is { } adapter && !await services.Connection.IsThereAsync(router, adapter.Index, cancellationToken))
            throw new InvalidOperationException(
                $"{router} does not answer. Windows would use this route only once it does, and by then nothing undoes the change when a connection is lost. " +
                "It was not made. Start that computer, and then try again.");
    }

    /// <summary>What answers this host before a change, and so has to answer after it.</summary>
    /// <param name="Servers">Computers that answer a test and that the change makes the host reach in another way.</param>
    /// <param name="RemoteUsers">
    /// The same for computers from where this host is used through Remote Desktop. Few of them answer a test, but
    /// their connection ends when nothing of this host gets there any more.
    /// </param>
    /// <param name="HasRemoteUser">Whether the person who uses the app is connected. Null when that is not remote.</param>
    /// <param name="Router">The router of the default route.</param>
    private sealed record Contacts(
        ConnectionTest Network, IReadOnlyList<HostPeer> Servers, IReadOnlyList<HostPeer> RemoteUsers, bool? HasRemoteUser, Ipv4Address? Router)
    {
        /// <summary>
        /// A session looks connected for a while after its connection was cut, until Windows gives up sending. So
        /// only a look at the end tells.
        /// </summary>
        public bool ShowsLate => HasRemoteUser == true || RemoteUsers.Count > 0;
    }

    /// <exception cref="InvalidOperationException">
    /// The review said that the change is undone when a connection is lost, and a loss would not be noticed.
    /// </exception>
    private async Task<Contacts> FindContactsAsync(NetworkChange change, HostNetwork now, CancellationToken cancellationToken)
    {
        var diverted = change.FindDiverted(now).Union(change.AtRisk).ToList();
        var network = services.Connection.TestAsync(now, cancellationToken);
        var answers = await Task.WhenAll(diverted.Select(p => services.Connection.AnswersAsync(p, cancellationToken)));

        var contacts = new Contacts(await network,
            diverted.Where((_, i) => answers[i]).ToList(), diverted.Where(p => p.IsRemoteDesktop).ToList(), services.Connection.HasRemoteUser(),
            now.FindDefaultRoute()?.NextHop);
        if (change.Notice != CutOffNotice.WillBeUndone) return contacts;

        // All of them are reached in the same new way, so one that answers is enough.
        var silent = diverted.Where(p => p.IsServer).Select(p => p.Address).Distinct().ToList();
        var problem = contacts.HasRemoteUser == false ? "Nobody is connected to the session in which Lab Manager runs."
            : FindMissingUser(contacts, now) is { } user ? $"The Remote Desktop user at {user} is not connected any more."
            : !contacts.Network.Works && contacts.HasRemoteUser is null ? "Neither the router nor a DNS server of this host answers a test."
            : silent.Count > 0 && contacts.Servers.Count == 0 ? $"This change affects the connection with {string.Join(", ", silent.Take(3))}, which does not answer a test."
            : null;

        return problem is null
            ? contacts
            : throw new InvalidOperationException($"{problem} So a lost connection would not be noticed, and the change could not be undone. It was not made.");
    }

    /// <summary>One whose session has ended, as far as this host still knows.</summary>
    private static Ipv4Address? FindMissingUser(Contacts contacts, HostNetwork now) =>
        contacts.RemoteUsers.FirstOrDefault(u => !now.Peers.Any(p => p.IsRemoteDesktop && p.Address == u.Address))?.Address;

    /// <summary>Makes a change that can cut off the host, and undoes it when a connection does not come back.</summary>
    private async Task RunGuardedAsync(NetworkChange change, HostNetwork now, Contacts before, PlanContext context)
    {
        ExceptionDispatchInfo? failure = null;
        try
        {
            await RunAsync(change, now);
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        context.ReportProgress(before.ShowsLate
            ? $"Watching for {services.ConnectionTime.TotalSeconds:0} seconds whether the remote session stays connected."
            : "Checking that this host still has its connections.");

        if (await WaitForContactsAsync(before) is not { } loss)
        {
            failure?.Throw();
            return;
        }

        var reason = (failure is null ? "" : failure.SourceException.Message + " ")
            + $"{loss} did not come back within {services.ConnectionTime.TotalSeconds:0} seconds";

        if (change.Reverse() is not { } undo)
            throw new InvalidOperationException($"{reason}, and this change cannot be undone by itself.");

        context.ReportProgress($"{loss} did not come back. Undoing the change.");
        try
        {
            if (!await RunAsync(undo, await services.Reader.ReadAsync(undo.GetParts())))
                throw new InvalidOperationException("Windows does not show the earlier settings.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{reason}, and undoing the change failed: {ex.Message}", ex);
        }

        throw new InvalidOperationException($"{reason}, so the change was undone.");
    }

    /// <summary>Names what is still lost when the time is over, or returns null as soon as everything is back.</summary>
    private async Task<string?> WaitForContactsAsync(Contacts before)
    {
        var end = DateTime.UtcNow + services.ConnectionTime;

        while (true)
        {
            var isLast = DateTime.UtcNow >= end;
            if (isLast || !before.ShowsLate)
            {
                var loss = await FindLossAsync(before);
                if (loss is null || isLast) return loss;
            }

            await Task.Delay(services.PollInterval);
        }
    }

    private async Task<string?> FindLossAsync(Contacts before)
    {
        var now = await services.Reader.ReadAsync(HostNetworkParts.Adapters | HostNetworkParts.Routes | HostNetworkParts.Peers);

        // While a new router is silent, Windows uses the earlier one. Then the other tests say nothing about the new one.
        if (now.FindDefaultRoute() is { NextHop: { } router } route && router != before.Router && now.FindInterface(route.InterfaceId) is { } adapter
            && !await services.Connection.IsThereAsync(router, adapter.Index))
            return $"The connection with the router {router}";

        var network = services.Connection.TestAsync(now);
        var answers = await Task.WhenAll(before.Servers.Select(p => services.Connection.AnswersAsync(p)));

        if (!(await network).IsAsGoodAs(before.Network)) return "The network connection of this host";
        if (before.HasRemoteUser == true && services.Connection.HasRemoteUser() == false) return "Your remote session";
        if (FindMissingUser(before, now) is { } user) return $"The Remote Desktop session from {user}";

        return before.Servers.Where((_, i) => !answers[i]).FirstOrDefault() is { } server ? $"The connection with {server.Address}" : null;
    }

    /// <summary>Makes the change and waits until Windows shows it. Returns whether it does.</summary>
    private async Task<bool> RunAsync(NetworkChange change, HostNetwork now)
    {
        await (change switch
        {
            NatChange nat => SetNatAsync(nat, now),
            PortMappingChange port => SetPortMappingAsync(port, now),
            LeftoverMappingsChange old => RunScriptAsync("RemoveLeftoverMappings", NetworkScripts.RemoveLeftoverMappings, new { NatNames = old.Mappings.Select(m => m.NatName).Distinct() }),
            RouteChange route => SetRouteAsync(route, now),
            NameRuleChange rule => SetNameRuleAsync(rule, now),
            SwitchChange hostSwitch => SetSwitchAsync(hostSwitch, now),
            HostAdapterChange adapter => SetHostAdapterAsync(adapter, now),
            Ipv4Change address => SetIpv4Async(address, now),
            DnsClientChange dns => SetDnsClientAsync(dns, now),
            EnableAdapterChange enable => RunScriptAsync("EnableAdapter", NetworkScripts.EnableAdapter, new { InterfaceIndex = enable.Interface.Find(now)!.Index }),
            StartServiceChange service => RunScriptAsync("StartService", NetworkScripts.StartService, new { service.Name }),
            MachineVlanChange vlan => RunHyperVAsync(services.HyperV.SetNicVlanAsync(vlan.MachineId, vlan.AdapterId, vlan.After)),
            DhcpServerChange server => RunScriptAsync("SetDhcpServer", NetworkScripts.SetDhcpServer, new { Adapters = server.After }, InstallTimeout),
            DhcpScopeChange scope => SetDhcpScopeAsync(scope),
            _ => throw new NotSupportedException($"This version of Lab Manager cannot apply '{change.GetType().Name}'."),
        });

        var end = DateTime.UtcNow + services.SettleTime;

        while (change.Check(await services.Reader.ReadAsync(change.GetParts())).State != StepCheckState.Applied)
        {
            if (DateTime.UtcNow >= end) return false;
            await Task.Delay(services.PollInterval);
        }

        return true;
    }

    // Each method works out what is left to do from the live state, so it also finishes a change that was interrupted.

    private Task SetNatAsync(NatChange change, HostNetwork now)
    {
        var after = change.After;
        var old = now.NatNetworks.Where(n => after?.Is(n) != true).Select(n => NatSettings.From(n, now)).ToList();
        var exists = after is not null && now.NatNetworks.Any(after.Is);

        return RunScriptAsync("SetNat", NetworkScripts.SetNat, new
        {
            change.Names,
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

    private Task SetSwitchAsync(SwitchChange change, HostNetwork now)
    {
        var live = change.Find(now);

        if (change.After is not { } after) return RunHyperVAsync(services.HyperV.RemoveSwitchAsync(live!.Id));

        if (live is null)
            return RunHyperVAsync(services.HyperV.CreateSwitchAsync(after.Name, after.Type.ToString(), after.Device, after.HostHasAccess));

        // Only what differs: setting the adapter of an external switch again would interrupt its network for nothing.
        var settings = SwitchSettings.From(live, now);
        var external = after.Type == SwitchType.External;

        return RunHyperVAsync(services.HyperV.ModifySwitchAsync(live.Id,
            newName: settings.Name != after.Name ? after.Name : null,
            allowManagementOs: external && settings.HostHasAccess != after.HostHasAccess ? after.HostHasAccess : null,
            adapterDescription: external && !string.Equals(settings.Device, after.Device, StringComparison.OrdinalIgnoreCase) ? after.Device : null,
            switchType: !external && settings.Type != after.Type ? after.Type.ToString() : null));
    }

    private Task SetHostAdapterAsync(HostAdapterChange change, HostNetwork now) =>
        RunScriptAsync("SetHostAdapter", NetworkScripts.SetHostAdapter, new
        {
            SwitchId = change.FindSwitch(now)!.Id,
            (change.After ?? change.Before)!.Name,
            Create = change.After is not null && change.Find(now) is null,
            Remove = change.After is null,
            change.After?.VlanId,
        });

    private Task SetIpv4Async(Ipv4Change change, HostNetwork now)
    {
        static object ToParameter(Ipv4Settings settings) => new
        {
            settings.UseDhcp,
            Addresses = settings.Addresses.Select(a => a.ToString()),
            Gateway = settings.Gateway?.ToString(),
        };

        var adapter = change.Interface.Find(now)!;

        return RunScriptAsync("SetIpv4", NetworkScripts.SetIpv4, new
        {
            InterfaceIndex = adapter.Index,
            After = ToParameter(change.After),
            // From the plan and not from the live state, which an interrupted change can have left half done.
            Before = change.Before is null ? null : ToParameter(change.Before),
        });
    }

    private Task SetDnsClientAsync(DnsClientChange change, HostNetwork now)
    {
        var adapter = change.Interface.Find(now)!;
        var live = DnsClientSettings.From(adapter);
        var after = change.After;

        return RunScriptAsync("SetDnsClient", NetworkScripts.SetDnsClient, new
        {
            InterfaceIndex = adapter.Index,
            SetServers = !live.HasSameServers(after),
            Servers = after.Servers?.Select(s => s.ToString()),
            Suffix = live.HasSameSuffix(after) ? null : after.Suffix,
            Registers = live.Registers == after.Registers ? (bool?)null : after.Registers,
        });
    }

    private Task SetDhcpScopeAsync(DhcpScopeChange change) =>
        RunScriptAsync("SetDhcpScope", NetworkScripts.SetDhcpScope, new
        {
            ScopeId = (change.After ?? change.Before)!.Network.Network.ToString(),
            After = change.After is not { } after ? null : new
            {
                after.Name,
                First = after.First.ToString(),
                Last = after.Last.ToString(),
                SubnetMask = after.Network.Mask.ToString(),
                after.IsActive,
                Router = after.Router?.ToString(),
                DnsServers = after.DnsServers.Select(s => s.ToString()),
                after.DnsSuffix,
            },
        });

    private static async Task RunHyperVAsync(Task<HyperVOperationResult> operation)
    {
        var result = await operation;
        if (!result.Success) throw new InvalidOperationException(result.Error?.Trim() ?? $"{result.Operation} failed.");
    }

    private async Task RunScriptAsync(string operation, string body, object parameters, TimeSpan? timeout = null)
    {
        var output = await services.Runner.RunAsync(
            new HyperVInvocation(operation, NetworkScripts.Compose(body), JsonSerializer.Serialize(parameters), timeout ?? ScriptTimeout),
            CancellationToken.None);

        var result = HyperVOperationResult.FromOutput(operation, output);
        if (!result.Success) throw new InvalidOperationException(result.Error?.Trim() ?? $"{operation} failed.");
    }
}
