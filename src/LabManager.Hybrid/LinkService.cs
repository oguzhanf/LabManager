using System.Collections.Concurrent;
using LabManager.Azure;
using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid.Cloud;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid;

/// <summary>One link, looked at from both ends.</summary>
/// <param name="Link">The link with what only the gateway machine could tell, such as the name of its interface.</param>
public sealed record LinkReport(LinkEntry Entry, LinkDefinition Link, LinkFacts Facts, LinkDiagnosis Diagnosis);

/// <summary>
/// What pages, capability checks and assistant tools do with links. It reads and plans. Only a plan job changes something,
/// and <see cref="PlanGuard"/> decides whether it may.
/// </summary>
public sealed class LinkService(LinkSources sources, ILinkStore store, ILinkPrices? prices = null)
{
    private readonly LinkReader _reader = new(sources);
    private readonly LinkMachines _machines = new(sources.Guests);

    /// <summary>The list as it was read last, for the overview map and the search box, which must not wait.</summary>
    public LinkList Latest { get; private set; } = LinkList.Empty;

    /// <summary>Raised when <see cref="Latest"/> changed, on any thread.</summary>
    public event EventHandler? Updated;

    /// <summary>
    /// How long the word of a gateway machine is kept when only Azure is read again. It bridges the time until the machine
    /// has answered again, and is short enough never to hide what Azure has learned since.
    /// </summary>
    private static readonly TimeSpan TunnelLasts = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan PricesTake = TimeSpan.FromSeconds(10);

    /// <summary>How old <see cref="Latest"/> may be on Home and on the map. Azure itself learns of a change after minutes.</summary>
    private static readonly TimeSpan ListLasts = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private int _isRefreshing;

    /// <summary>Who was signed in when the list was read. Another account or subscription sees other links.</summary>
    private volatile AzureSessionInfo? _listedFor;

    /// <summary>
    /// Reads the list again when it is some minutes old or somebody else is signed in, without making the caller wait. A
    /// failure is not reported here: the next one who asks for the list hears of it.
    /// </summary>
    public void RefreshInBackground()
    {
        var isFresh = DateTimeOffset.Now - Latest.ReadAt < ListLasts && _listedFor == sources.Azure.Current;
        if (isFresh || Interlocked.Exchange(ref _isRefreshing, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try { await ListAsync(CancellationToken.None); }
            catch (Exception) { /* Nobody waits for this. */ }
            finally { Interlocked.Exchange(ref _isRefreshing, 0); }
        });
    }

    // --- Listing -----------------------------------------------------------------------------

    /// <summary>Every link that Lab Manager knows, and every site-to-site connection in Azure that it can see.</summary>
    public async Task<LinkList> ListAsync(CancellationToken ct)
    {
        sources.Access.RequireView(CapabilityArea.Hybrid, "Listing links");

        var stored = store.Load();
        var problems = stored.Problems.ToList();
        var (reader, azureProblem) = await OpenAzureAsync(ct);
        _listedFor = sources.Azure.Current;
        var connections = new List<ConnectionFacts>();
        var unread = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (reader is null)
        {
            problems.Add($"Links in Azure could not be read. {azureProblem}");
        }
        else
        {
            var subscriptions = stored.Records.Select(r => ResourceIds.SubscriptionOf(r.Link.Azure.ConnectionId))
                .Append(sources.Azure.Current.Subscription?.SubscriptionId ?? "").Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var subscription in subscriptions)
            {
                var read = await Reading.TryAsync(async () => (Found?)new(await reader.ListConnectionsAsync(subscription, ct)));
                connections.AddRange(read.Value?.Connections ?? []);
                if (read.Problem is not { } problem) continue;
                unread[subscription] = problem;
                problems.Add($"Links in the subscription {subscription} could not be read. {problem}");
            }
        }

        // Links of one gateway share it, so each is read once.
        var gateways = new Dictionary<string, Task<Reading<GatewayFacts>>>(StringComparer.OrdinalIgnoreCase);
        if (reader is not null)
            foreach (var id in connections.Select(c => c.GatewayId).Concat(stored.Records.Select(r => r.Link.Azure.GatewayId)))
                gateways.TryAdd(id, Reading.TryAsync(() => reader.GetGatewayAsync(id, ct)));

        var entries = new List<LinkEntry>();
        foreach (var record in stored.Records)
        {
            var connection = connections.FirstOrDefault(c => ResourceIds.Same(c.Id, record.Link.Azure.ConnectionId));
            entries.Add(new LinkEntry
            {
                Link = record.Link, Record = record, Origin = LinkOrigin.LabManager, Connection = connection,
                Gateway = gateways.TryGetValue(connection?.GatewayId ?? record.Link.Azure.GatewayId, out var gateway) ? (await gateway).Value : null,
                Problem = azureProblem ?? unread.GetValueOrDefault(ResourceIds.SubscriptionOf(record.Link.Azure.ConnectionId)),
            });
        }

        var strangers = connections.Where(c => !stored.Records.Any(r => ResourceIds.Same(r.Link.Azure.ConnectionId, c.Id))).ToList();
        if (strangers.Count > 0)
        {
            var labs = ReadLabs(problems);
            var machines = await Task.Run(() => ReadMachines(problems), ct);
            entries.AddRange(await Task.WhenAll(strangers.Select(async c => await DescribeAsync(reader!, c, await gateways[c.GatewayId], labs, machines, ct))));
        }

        var now = DateTimeOffset.Now;
        return Publish(before => new LinkList
        {
            ReadAt = now, Problems = problems,
            Links = [.. entries.OrderBy(e => !e.IsOurs).ThenBy(e => e.Link.Name, StringComparer.CurrentCultureIgnoreCase).Select(e =>
                e.Tunnel is null && before.Find(e.Link.Id) is { Tunnel: { } tunnel, TunnelReadAt: var at } && now - at < TunnelLasts ? e.WithTunnel(tunnel, at) : e)],
        });
    }

    /// <summary>Asks the gateway machines for their end of the links in <see cref="Latest"/>, and adds the answers to it.</summary>
    /// <param name="only">One link, or null for all.</param>
    public async Task<LinkList> ReadTunnelsAsync(Guid? only, CancellationToken ct)
    {
        var answers = new ConcurrentDictionary<Guid, Reading<VpnInterfaceFacts>>();
        await Parallel.ForEachAsync(
            Latest.Links.Where(l => l.IsOurs && l.Link.HyperV.Gateway is not null && (only is null || l.Link.Id == only)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (entry, token) => answers[entry.Link.Id] = await ReadTunnelAsync(entry, token));

        var now = DateTimeOffset.Now;
        return Publish(list => list with
        {
            Links = [.. list.Links.Select(l => answers.TryGetValue(l.Link.Id, out var tunnel) ? l.WithTunnel(tunnel, now) : l)],
        });
    }

    private LinkList Publish(Func<LinkList, LinkList> change)
    {
        LinkList list;
        lock (_gate) Latest = list = change(Latest);
        Updated?.Invoke(this, EventArgs.Empty);
        return list;
    }

    private sealed record Found(IReadOnlyList<ConnectionFacts> Connections);

    private async Task<LinkEntry> DescribeAsync(
        AzureReader reader, ConnectionFacts connection, Reading<GatewayFacts> gateway, IReadOnlyList<Lab> labs, IReadOnlyList<HostVirtualMachine> machines, CancellationToken ct)
    {
        var localGateway = await Reading.TryAsync(() => reader.GetLocalGatewayAsync(connection.LocalGatewayId, ct));
        var entry = new LinkEntry
        {
            Link = ForeignLinks.Define(connection, gateway.Value, localGateway.Value, labs, machines),
            Origin = ForeignLinks.OriginOf(connection), Connection = connection, Gateway = gateway.Value, Problem = gateway.Problem ?? localGateway.Problem,
        };
        if (entry.Link.HyperV.Gateway is null) return entry;

        // Whether it ends here, only the machine can tell. That takes seconds, so an answer is good for a while.
        if (Latest.Find(entry.Link.Id) is { Record: null, Tunnel: { IsKnown: true } known, TunnelReadAt: var at } && DateTimeOffset.Now - at < TunnelLasts) return entry.WithTunnel(known, at);
        return entry.WithTunnel(await ReadTunnelAsync(entry, ct), DateTimeOffset.Now);
    }

    /// <summary>A link of a lab that is missing here looks as if it ended somewhere else, so the reason is a problem of the list.</summary>
    private IReadOnlyList<Lab> ReadLabs(List<string> problems)
    {
        try
        {
            var labs = LabDefinitions.Read(sources.Labs);
            problems.AddRange(labs.Problems.Values);
            return labs.Usable;
        }
        catch (InvalidOperationException ex)
        {
            problems.Add(ex.Message);
            return [];
        }
    }

    private IReadOnlyList<HostVirtualMachine> ReadMachines(List<string> problems)
    {
        try
        {
            return sources.Machines.GetVirtualMachines();
        }
        catch (Exception ex)
        {
            problems.Add($"The machines of this host could not be read. {ex.Message}");
            return [];
        }
    }

    private async Task<(AzureReader? Reader, string? Problem)> OpenAzureAsync(CancellationToken ct)
    {
        try
        {
            return (await RequireAzureAsync(ct), null);
        }
        catch (Exception ex) when (ex is AccessDeniedException or AzureNotSignedInException)
        {
            return (null, ex.Message);
        }
    }

    private Task<AzureReader> RequireAzureAsync(CancellationToken ct)
    {
        sources.Access.RequireView(CapabilityArea.Azure, "Reading Azure");
        return AzureReader.OpenAsync(sources.Azure, ct);
    }

    // --- Looking at one link --------------------------------------------------------------------

    /// <summary>
    /// The tunnel as the gateway machine sees it. Absent when no machine on this host ends it, or it has no such interface.
    /// </summary>
    private Task<Reading<VpnInterfaceFacts>> ReadTunnelAsync(LinkEntry entry, CancellationToken ct) => Reading.TryAsync(async () =>
    {
        sources.Access.RequireView(CapabilityArea.Hybrid, "Reading a link");
        if (entry.Link.HyperV.Gateway is not { } gateway) return null;

        if (entry.Record is null && entry.Gateway?.PublicAddress is null) throw new InvalidOperationException("The address of its gateway in Azure is not known.");

        var machine = await _machines.ReadGatewayAsync(gateway, null, ct);
        return entry.Record is null ? ForeignLinks.FindInterface(machine, entry.Gateway!.PublicAddress) : machine.FindInterface(entry.Link.HyperV.InterfaceName);
    });

    public async Task<LinkReport> DiagnoseAsync(LinkEntry entry, Action<string>? report, CancellationToken ct)
    {
        var facts = await _reader.ReadAsync(entry.Link, LinkParts.Everything | LinkParts.Attempt, report, ct, entry.Record);
        var link = entry.Record is null ? ForeignLinks.WithInterface(entry.Link, facts) ?? entry.Link : entry.Link;

        // The list learns from it too.
        if (link.HyperV.Gateway is not null)
        {
            var tunnel = facts.Machine.Value is not { } machine ? Reading.Unknown<VpnInterfaceFacts>(facts.Machine.Problem ?? $"'{link.HyperV.Gateway.Name}' does not exist.")
                : Reading.Of(entry.Record is null ? ForeignLinks.FindInterface(machine, facts.Gateway.Value?.PublicAddress) : machine.FindInterface(link.HyperV.InterfaceName));
            Publish(list => list with { Links = [.. list.Links.Select(l => l.Link.Id == link.Id ? l.WithTunnel(tunnel, facts.ReadAt) : l)] });
        }

        return new LinkReport(entry, link, facts, LinkDiagnoser.Diagnose(link, facts, entry.Record));
    }

    /// <summary>
    /// The shared key, for a router that the user sets up. Never show it unasked, and never log it.
    /// </summary>
    public async Task<string> GetSharedKeyAsync(LinkDefinition link, CancellationToken ct)
    {
        sources.Access.RequireManage(CapabilityArea.Hybrid, "Copying the shared key of a link");
        return await (await RequireAzureAsync(ct)).GetSharedKeyAsync(link.Azure.ConnectionId, ct) ?? throw new InvalidOperationException("The connection has no shared key.");
    }

    /// <summary>The settings for the user's own router, as Markdown.</summary>
    public async Task<string> ExportAsync(LinkEntry entry, CancellationToken ct) =>
        LinkExport.Write(entry.Link, await _reader.ReadAsync(entry.Link, LinkParts.Basics, null, ct, entry.Record), DateTimeOffset.Now);

    // --- Choices for a new link --------------------------------------------------------------------

    /// <summary>The labs on this host with what they offer: networks, machines that can end a tunnel, DNS servers.</summary>
    public async Task<IReadOnlyList<LabChoice>> ReadLabsAsync(CancellationToken ct)
    {
        sources.Access.RequireView(CapabilityArea.Hybrid, "Reading labs for a link");
        var machines = await Task.Run(sources.Machines.GetVirtualMachines, ct);

        var labs = LabDefinitions.Read(sources.Labs);
        var usable = labs.Usable.Select(lab =>
        {
            var known = LabDefinitions.MachinesOf(lab)
                .Select(m => (Definition: m, Host: machines.FirstOrDefault(h => h.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.Host is not null && Guid.TryParse(x.Host.Id, out _))
                .Select(x => (x.Definition, x.Host, Ref: new MachineRef(Guid.Parse(x.Host!.Id), x.Host.Name, lab.Name))).ToList();

            return new LabChoice
            {
                Name = lab.Name,
                Networks = LabDefinitions.NetworksOf([lab]),
                Machines = [.. known.Select(x => ToChoice(x.Definition, x.Host!, x.Ref))
                    // A domain controller can do it, but it should not have to.
                    .OrderBy(m => m.Problem is not null).ThenBy(m => !m.IsRouter).ThenBy(m => known.Any(k => k.Ref == m.Machine && LabDefinitions.IsDnsServer(k.Definition))).ThenBy(m => m.Machine.Name)],
                DnsServers = [.. known.Where(x => LabDefinitions.IsDnsServer(x.Definition) && Ipv4Address.TryParse(x.Definition.PlannedIpv4Address, out _))
                    .Select(x => new DnsServerChoice(x.Ref.Name, x.Definition.DomainName, Ipv4Address.Parse(x.Definition.PlannedIpv4Address), Machine: x.Ref))],
            };
        }).Where(l => l.Networks.Count > 0);

        return [.. usable.Concat(labs.Problems.Select(p => new LabChoice { Name = p.Key, Problem = p.Value, Networks = [] })).OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static MachineChoice ToChoice(LabMachine definition, HostVirtualMachine host, MachineRef machine)
    {
        var os = host.GuestOperatingSystem.Length > 0 ? host.GuestOperatingSystem : definition.OperatingSystem?.OperatingSystemName ?? "";
        var problem = os.Length > 0 && !os.Contains("Windows Server", StringComparison.OrdinalIgnoreCase) ? "It does not run Windows Server."
            : !host.IsRunning ? "It is not running." : null;
        return new MachineChoice(machine, os, host.IsRunning, LabDefinitions.IsRouter(definition), problem);
    }

    /// <summary>The virtual networks of the selected subscription.</summary>
    public async Task<IReadOnlyList<NetworkFacts>> ListNetworksAsync(CancellationToken ct)
    {
        var reader = await RequireAzureAsync(ct);
        return [.. (await reader.ListNetworksAsync(sources.Azure.Current.Subscription!.SubscriptionId, ct)).OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>A virtual network with its gateway, machines and DNS servers.</summary>
    public async Task<NetworkChoice> ReadNetworkAsync(string networkId, CancellationToken ct)
    {
        var reader = await RequireAzureAsync(ct);
        var network = await reader.GetNetworkAsync(networkId, ct) ?? throw new InvalidOperationException($"The virtual network '{ResourceIds.NameOf(networkId)}' does not exist any more.");
        var gateway = reader.FindGatewayAsync(network, ct);
        var access = reader.GetAccessAsync(network, ct);
        var adapters = (await access).Adapters.Where(a => a.MachineId is not null).ToList();

        // AutomatedLab names the virtual network after the network of the lab, and its machines after those of the lab.
        var lab = LabDefinitions.Read(sources.Labs).Usable.FirstOrDefault(l =>
            l.Networks.Any(n => n.Platform == LabPlatform.Azure && n.Name.Equals(network.Name, StringComparison.OrdinalIgnoreCase)));
        var servers = (lab?.Machines ?? []).Where(m => m.Platform == LabPlatform.Azure && LabDefinitions.IsDnsServer(m))
            .SelectMany(m => adapters.Where(a => m.Name.Equals(a.MachineName, StringComparison.OrdinalIgnoreCase) && a.Addresses.Count > 0),
                (m, a) => new DnsServerChoice(m.Name, m.DomainName, a.Addresses[0], AzureId: a.MachineId));

        return new NetworkChoice { Network = network, Gateway = await gateway, Adapters = adapters, DnsServers = [.. servers.Where(s => s.Domain.Length > 0)] };
    }

    /// <summary>
    /// The address Azure will see. The gateway machine asks if it can, and this host otherwise. Null when neither gets out.
    /// </summary>
    public async Task<PublicAddressFacts?> FindPublicAddressAsync(MachineRef? gateway, CancellationToken ct)
    {
        sources.Access.RequireView(CapabilityArea.Hybrid, "Finding out the public address");

        if (gateway is not null)
        {
            try
            {
                if ((await _machines.FindPublicAddressAsync(gateway, sources.PublicAddress, ct)).Seen is { } seen) return seen;
            }
            catch (Exception ex) when (ex is GuestException or AccessDeniedException)
            {
                // The plan looks from the machine again, and says why that failed.
            }
        }

        return await sources.PublicAddress.AskFromHostAsync(ct);
    }

    public Task<LinkPrices> GetPricesAsync(string region, CancellationToken ct) => ReadPricesAsync(region, ct);

    // --- Plans ----------------------------------------------------------------------------------------

    /// <summary>Completes the choices with free names and plans the link.</summary>
    public async Task<ChangePlan> PlanCreateAsync(LinkChoices choices, KeySource key, Action<string>? report, CancellationToken ct)
    {
        var existing = await (await RequireAzureAsync(ct)).ListLinkResourcesAsync(ResourceIds.SubscriptionOf(choices.Network.Network.Id), ct);
        var records = store.Load().Records;
        var wanted = LinkDrafter.Draft(choices, existing, [.. records.Select(r => r.Link.Name)]);

        var facts = await _reader.ReadAsync(wanted, LinkParts.Everything, report, ct);
        wanted = LinkDrafter.WithFreeInterface(wanted, facts, records);
        return LinkPlanner.Plan(await RequestAsync(wanted, facts, null, records, ct) with
        {
            Key = key, Title = $"Create the link '{wanted.Name}'", Summary = $"Connects {Quote(wanted.Labs)} with the virtual network '{ResourceIds.NameOf(wanted.Azure.VirtualNetworkId)}' over a site-to-site VPN.",
        });
    }

    /// <summary>Plans what makes a link as the user now wants it.</summary>
    /// <param name="change">
    /// Turns the link as it is into the wanted one. It gets the live state, so what someone changed in Azure stays.
    /// </param>
    public async Task<ChangePlan> PlanChangeAsync(LinkEntry entry, Func<LinkDefinition, LinkDefinition> change, Action<string>? report, CancellationToken ct)
    {
        EnsureStays(entry);
        var records = store.Load().Records;
        var now = await _reader.ReadAsync(entry.Link, entry.Record is null ? LinkParts.Machine : LinkParts.Basics, report, ct, entry.Record);
        var wanted = change(CurrentLink.Of(Confirm(entry, now), now));

        var facts = await _reader.ReadAsync(wanted, LinkParts.Everything, report, ct, entry.Record);
        if (wanted.HyperV.Gateway?.Id != entry.Link.HyperV.Gateway?.Id) wanted = LinkDrafter.WithFreeInterface(wanted, facts, records.Where(r => r.Link.Id != wanted.Id));
        return LinkPlanner.Plan(await RequestAsync(wanted, facts, entry.Record, records, ct) with { Title = $"Change the link '{entry.Link.Name}'" });
    }

    /// <summary>Looks at the link again and plans the repair of what is wrong.</summary>
    /// <param name="aspects">
    /// What to repair, or null for every problem that is found. For a link that is not finished, that is everything: looking
    /// does not find all that can be missing.
    /// </param>
    public async Task<ChangePlan> PlanRepairAsync(LinkEntry entry, LinkAspects? aspects, KeySource key, Action<string>? report, CancellationToken ct)
    {
        if (aspects is null && entry.IsUnfinished) return await PlanFinishAsync(entry, report, ct);

        EnsureStays(entry);
        var now = await DiagnoseAsync(entry, report, ct);
        Confirm(entry, now.Facts);
        var repair = aspects ?? now.Diagnosis.Repair;

        // Azure refuses every other change while the gateway has a retired size.
        if (now.Facts.Gateway.Value is { IsRetired: true } && (repair & (LinkAspects.LocalGateway | LinkAspects.Connection | LinkAspects.Key)) != 0)
            repair |= LinkAspects.Gateway;

        // That the tunnel is down only counts when nothing explains it.
        var solved = now.Diagnosis.Checks
            .Where(c => c.Result is CheckResult.Problem or CheckResult.Warning && (c.Repair & repair) != 0 && (c.Id != LinkDiagnosis.TunnelId || c == now.Diagnosis.Cause))
            .Select(c => c.Text);

        // What only the user can do has to be said, or an empty plan would look as if all was well.
        var left = now.Diagnosis.Problems.Where(c => c.Repair == LinkAspects.None).Select(c => $"{c.Text} {c.Advice}".Trim()).ToList();

        return LinkPlanner.Plan(await RequestAsync(now.Diagnosis.Wanted, now.Facts, entry.Record, store.Load().Records, ct) with
        {
            Aspects = repair, IsRepair = true, Key = key, Title = $"Repair the link '{entry.Link.Name}'",
            Summary = repair == LinkAspects.None && left.Count == 0 ? now.Diagnosis.Summary : string.Join(" ", solved.Distinct().Take(3)),
            Blockers = aspects is null && repair == LinkAspects.None ? left : [], Notes = aspects is null && repair != LinkAspects.None ? left : [],
        });
    }

    /// <summary>
    /// Plans what is missing from a link whose plan did not finish. Like a repair it starts from what is there: the public
    /// address can have changed since then, and so can the gateway.
    /// </summary>
    public async Task<ChangePlan> PlanFinishAsync(LinkEntry entry, Action<string>? report, CancellationToken ct)
    {
        EnsureStays(entry);
        var now = await DiagnoseAsync(entry, report, ct);
        Confirm(entry, now.Facts);
        return LinkPlanner.Plan(await RequestAsync(now.Diagnosis.Wanted, now.Facts, entry.Record, store.Load().Records, ct) with { IsRepair = true, Title = $"Finish the link '{entry.Link.Name}'" });
    }

    public async Task<ChangePlan> PlanRemovalAsync(LinkEntry entry, Action<string>? report, CancellationToken ct)
    {
        EnsureOurs(entry);
        var facts = await _reader.ReadAsync(entry.Link, LinkParts.Machine | LinkParts.LabMachines | LinkParts.AzureAccess, report, ct, entry.Record);
        var link = Confirm(entry, facts);

        return RemovalPlanner.Plan(new RemovalRequest
        {
            Known = entry.Record ?? new LinkRecord { Link = link, Owned = Ownership.Find(link, facts), CreatedAt = DateTimeOffset.Now, ChangedAt = DateTimeOffset.Now },
            IsSaved = entry.Record is not null, Facts = facts, OtherLinks = [.. store.Load().Records.Where(r => r.Link.Id != link.Id)],
            Prices = await ReadPricesAsync(link.Azure.Location, ct),
        });
    }

    private async Task<LinkPlanRequest> RequestAsync(LinkDefinition wanted, LinkFacts facts, LinkRecord? known, IReadOnlyList<LinkRecord> records, CancellationToken ct) => new()
    {
        Wanted = wanted, Facts = facts, Known = known, OtherLinks = [.. records.Where(r => r.Link.Id != wanted.Id)], Title = "",
        Prices = await ReadPricesAsync(wanted.Azure.Location, ct),
    };

    /// <summary>
    /// A plan is still useful with the prices of another day, and its text says which they are. So nobody waits long for
    /// the price list, which some networks block.
    /// </summary>
    private async Task<LinkPrices> ReadPricesAsync(string region, CancellationToken ct)
    {
        if (prices is null) return ListPrices.WestEurope;

        try
        {
            return await prices.GetAsync(region, ct).WaitAsync(PricesTake, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return ListPrices.WestEurope;
        }
    }

    private static void EnsureOurs(LinkEntry entry)
    {
        if (!entry.IsOurs) throw new InvalidOperationException(entry.Doubt is { } doubt ? $"'{entry.Link.Name}' is not changed here. {doubt}" : $"'{entry.Link.Name}' does not end at this host, so it is not changed here.");
    }

    /// <summary>A link of which a part is already gone has one way left, or two plans would undo each other's work.</summary>
    private static void EnsureStays(LinkEntry entry)
    {
        EnsureOurs(entry);
        if (entry.IsLeaving) throw new InvalidOperationException($"'{entry.Link.Name}' is partly removed. Finish its removal, and create it again if you still need it.");
    }

    /// <summary>
    /// The list can be some minutes old. Before a plan touches a link that Lab Manager did not write down, the machine has to
    /// prove again that it ends there.
    /// </summary>
    private static LinkDefinition Confirm(LinkEntry entry, LinkFacts facts) => entry.Record is not null ? entry.Link
        : ForeignLinks.WithInterface(entry.Link, facts) ?? throw new InvalidOperationException(
            $"'{entry.Link.Name}' is not changed, because it is no longer certain that it ends at this host. {facts.Machine.Problem ?? facts.Gateway.Problem ?? $"'{entry.Link.HyperV.Gateway?.Name}' has no VPN interface to its gateway."}");

    private static string Quote(IEnumerable<string> names) => string.Join(", ", names.Select(n => $"'{n}'"));
}
