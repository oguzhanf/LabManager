using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>The parts of a link that a plan can put right.</summary>
[Flags]
public enum LinkAspects
{
    None = 0,
    WayOut = 1 << 0,
    VpnService = 1 << 1,

    /// <summary>The Azure gateway: that it exists, works and is not of a retired size.</summary>
    Gateway = 1 << 2,

    /// <summary>What Azure knows about the Hyper-V end: its public address and its networks.</summary>
    LocalGateway = 1 << 3,

    Connection = 1 << 4,
    Interface = 1 << 5,
    MachineRoutes = 1 << 6,
    Names = 1 << 7,

    /// <summary>The route and the name rules with which this host itself uses the link.</summary>
    Host = 1 << 8,

    /// <summary>A new shared key on both ends.</summary>
    Key = 1 << 9,

    /// <summary>
    /// Routes and rules in Azure that keep machines and the lab apart. They can be there on purpose, so a plan only
    /// touches them when it was asked to.
    /// </summary>
    AzureAccess = 1 << 10,

    /// <summary>What a link needs to work.</summary>
    Link = WayOut | VpnService | Gateway | LocalGateway | Connection | Interface | MachineRoutes | Names | Host,

    Everything = Link | Key | AzureAccess,
}

public sealed record LinkPlanRequest
{
    /// <summary>The link as it should be.</summary>
    public required LinkDefinition Wanted { get; init; }

    /// <summary>Both ends as they are.</summary>
    public required LinkFacts Facts { get; init; }

    /// <summary>What Lab Manager knows about this link, or null when it is new or was made by something else.</summary>
    public LinkRecord? Known { get; init; }

    public IReadOnlyList<LinkRecord> OtherLinks { get; init; } = [];

    /// <summary>What the plan may put right. The rest is left alone, whatever its state.</summary>
    public LinkAspects Aspects { get; init; } = LinkAspects.Link;

    /// <summary>
    /// True for a plan that puts back what the link had. It does not put a public range to use that Azure has now, because
    /// somebody else can have added it.
    /// </summary>
    public bool IsRepair { get; init; }

    /// <summary>Where a key comes from, when the plan needs a new one.</summary>
    public KeySource Key { get; init; }

    public required string Title { get; init; }
    public string Summary { get; init; } = "";

    /// <summary>What the caller found out and the user has to know. A blocker stops the plan.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public IReadOnlyList<string> Blockers { get; init; } = [];

    public LinkPrices Prices { get; init; } = ListPrices.WestEurope;

    public DateTimeOffset Now { get; init; } = DateTimeOffset.Now;
}

/// <summary>
/// Compares a link as it should be with both ends as they are, and writes one step for each difference. Creating,
/// changing and repairing a link are all this comparison, so there is one set of rules for them.
/// </summary>
public sealed partial class LinkPlanner
{
    /// <summary>The kind of every link plan. The executor is registered under it.</summary>
    public const string Kind = "hybrid.link";

    internal const string ThisHost = "This host";

    /// <summary>Azure's own DNS. As the last server it still answers when the tunnel is down.</summary>
    public const string AzureDns = "168.63.129.16";

    private readonly LinkPlanRequest _request;
    private readonly LinkDefinition _link;
    private readonly LinkFacts _facts;
    private readonly PlanDraft _draft = new();
    private readonly List<OwnedItem> _owned;

    /// <summary>What a step of this plan takes away. It stays in Lab Manager's list until it is gone.</summary>
    private readonly HashSet<OwnedItem> _leaving = [];

    /// <summary>The ranges of the virtual network, with one this plan adds.</summary>
    private List<Ipv4Prefix> _networkRanges = [];

    /// <summary>What the lab reaches over the link: these, and the ranges of the networks that share the gateway.</summary>
    private List<Ipv4Prefix> _azureRanges = [];

    /// <summary>The GatewaySubnet, also when this plan makes it. Null when there is none.</summary>
    private Ipv4Prefix? _gatewayRange;

    /// <summary>Public ranges that this plan does not put to use.</summary>
    private IReadOnlyList<PublicRange> _leftOut = [];

    /// <summary>Addresses of the gateway machine that this plan adds, by network.</summary>
    private readonly Dictionary<Ipv4Prefix, Ipv4Address> _newAddresses = [];

    /// <summary>The network in which this plan gives the host an address, and the adapter that gets it.</summary>
    private (Ipv4Prefix Range, InterfaceRef Adapter)? _newHostAddress;

    private bool _tunnelChanges;
    private bool _createsConnection;

    /// <summary>True when the plan sends traffic for ranges somewhere else than before.</summary>
    private bool _changesRoutes;

    private LinkPlanner(LinkPlanRequest request)
    {
        _request = request;
        _link = request.Wanted;
        _facts = request.Facts;
        _owned = [.. request.Known?.Owned ?? []];
    }

    public static ChangePlan Plan(LinkPlanRequest request) => new LinkPlanner(request).Plan();

    private bool IsNew => _request.Known is null && _facts.Connection.IsAbsent;

    private bool Allows(LinkAspects aspect) => (_request.Aspects & aspect) != 0;

    private ChangePlan Plan()
    {
        foreach (var note in _request.Notes) _draft.Warn(note);
        foreach (var blocker in _request.Blockers) _draft.Block(blocker);
        if (_request.Aspects == LinkAspects.None) return Build();

        // The networks and machines of such a lab would be missing in the plan.
        foreach (var problem in _facts.FindLabProblems(_link.Labs.Concat(_request.Known?.Link.Labs ?? []))) _draft.Block(problem);

        if (_facts.Network.Value is not { } network)
        {
            _draft.Block(_facts.Network.Problem ?? "The virtual network does not exist.");
            return Build();
        }

        _networkRanges = [.. network.AddressSpace];
        _gatewayRange = network.GatewaySubnet is { Prefixes: [var first, ..] } ? first : null;
        // Nobody can say now whether these networks use the gateway, so what the link does for them already stays as it is.
        var routed = _facts.Machine.Value?.FindInterface(_link.HyperV.InterfaceName)?.Routes ?? [];
        if (_request.IsRepair) _leftOut = RangeCheck.FindUnusedPublic(network, routed, _owned);
        _azureRanges =
        [
            .. network.LinkedRanges.Except(_leftOut.Select(p => p.Range)),
            .. network.Peerings.Where(p => p.GatewayUse == GatewayUse.Unknown).SelectMany(p => p.RemoteAddressSpace)
                .Where(r => routed.Contains(r) || _owned.Any(o => o.Kind == OwnedKind.MachineRoute && o.Id == $"{r}")),
        ];

        // Taking over a link that something else made: what belongs to it has to be known before any of it changes.
        if (_request.Known is null && !IsNew)
            foreach (var item in Ownership.Find(_link, _facts)) Own(item);

        CheckName();
        if (IsNew || Allows(LinkAspects.LocalGateway)) CheckEndpoint();

        PlanMachine();
        PlanGateway(network);
        PlanConnection(network);
        PlanTunnel();

        // A machine that ended the tunnel has routes to Azure through it, and those stand against its new route as a lab machine.
        RemoveLeftovers(o => o.Kind == OwnedKind.VpnInterface);
        PlanLabMachines();
        PlanAzureAccess(network);
        PlanNames();
        RemoveLeftovers(o => o.Kind != OwnedKind.VpnInterface);
        var done = _draft.Count;
        PlanConnecting();
        PlanHost();
        CheckRanges(network);
        SaveRecord(done);

        return Build();
    }

    private ChangePlan Build()
    {
        var needsKey = _request.Key == KeySource.Entered && (_draft.Has<ReplaceKey>() || _createsConnection);

        // Only where the address is written into Azure, and not when a step of the plan looks for it itself.
        var seen = _draft.Has<SetLocalGateway>() && !_draft.Has<OpenWayOut>() && _link.HyperV.PublicEndpoint is { Source: PublicAddressSource.Machine } endpoint
            ? endpoint.Address : null;

        return _draft.Build(_link, _request.Title, _request.Summary, _request.Prices, seen, _request.Now,
            needsKey ? [new PlanSecret(SharedKeys.SecretName, "Shared key for the VPN connection, at least 16 characters")] : null);
    }

    // --- Checks ----------------------------------------------------------------------------

    private void CheckName()
    {
        if (string.IsNullOrWhiteSpace(_link.Name) || _link.Name.Length > 80 || _link.Name != _link.Name.Trim())
            _draft.Block("Give the link a name of 1 to 80 characters.");
        else if (_request.OtherLinks.Any(o => o.Link.Id != _link.Id && o.Link.Name.Equals(_link.Name, StringComparison.OrdinalIgnoreCase)))
            _draft.Block($"Another link is called '{_link.Name}'. Choose another name.");
    }

    private void CheckEndpoint()
    {
        var endpoint = _link.HyperV.PublicEndpoint;

        if (endpoint.DnsName is { } name)
        {
            if (_facts.DnsNameAddress is { IsAbsent: true }) _draft.Block($"The name {name} leads to no address.");
            return;
        }

        if (endpoint.Address is not { } address)
        {
            _draft.Block(_facts.PublicAddress.Problem is { } problem
                ? $"The public address of the Hyper-V end is not known. {problem}"
                : "The public address of the Hyper-V end is not known. Enter it, or a DNS name.");
            return;
        }

        if (IsPrivate(address)) _draft.Block($"{address} is a private address. Azure can only reach a public one.");

        if (_facts.OtherLinks.FirstOrDefault(o => o.Address == address.ToString()) is { } other)
            _draft.Block($"The link '{other.Name}' of the same gateway already uses {address}. " +
                         "Azure needs a different address for each link, so add the lab to that link instead.");

        if (_facts.PublicAddress.Value is not { } seen) return;

        // Without a script in the machine, nobody knows where its packets leave.
        if (_link.HyperV.Gateway is not null && Machine is null) return;

        if (seen.Single is not { } single)
        {
            var text = $"The public address changes from request to request: {string.Join(", ", seen.Addresses)}. A link needs one that stays.";
            if (endpoint.Source == PublicAddressSource.Entered) _draft.Warn(text);
            else _draft.Block(text);
        }
        else if (single != address)
        {
            _draft.Warn($"You entered {address}, but {(seen.Source == PublicAddressSource.Machine ? "the gateway machine" : "this host")} is seen on the internet as {single}. " +
                        "The tunnel only works with the address it really comes from.");
        }

        if (_facts.Host.Value?.Azure is { WayOut: AzureWayOut.Default })
            _draft.Warn("This host is a virtual machine in Azure without a public IP or a NAT gateway of its own. Azure can change its public address without notice, and the link then has to be repaired.");
    }

    /// <summary>Ranges that overlap send traffic the wrong way, so a plan that puts them to use is blocked.</summary>
    private void CheckRanges(NetworkFacts network)
    {
        if (IsNew) foreach (var obstacle in network.Peerings.Select(p => p.Obstacle).OfType<string>()) _draft.Warn(obstacle);
        if (Allows(LinkAspects.Interface | LinkAspects.MachineRoutes | LinkAspects.Host))
            foreach (var range in _leftOut) _draft.Warn($"{range} The link does not use it, and a repair does not change that. Change the link if the lab should reach these addresses through the tunnel.");
        if (!IsNew && !_changesRoutes && !_draft.Has<SetLocalGateway>()) return;

        // An empty list would look as if there were no others.
        if (_facts.OtherLinksProblem is { } unread && (IsNew || _draft.Has<SetLocalGateway>()))
            _draft.Block($"The other links of the gateway could not be read, so it is not known whether they use the same ranges or the same address. {unread}");

        foreach (var problem in RangeCheck.FindOverlaps(_link, _facts, network, _networkRanges)) _draft.Block(problem.ToString());

        if (_link.HyperV.Gateway is not null)
            foreach (var range in network.PublicRanges.Where(p => _azureRanges.Contains(p.Range)))
                _draft.Warn($"{range} What the lab {(_link.HostUsesLink ? "and this host send" : "sends")} to these addresses then goes into the tunnel, and not to their owners on the internet. " +
                            $"If nobody needs that, take the range out of '{range.Network}' first, and plan again.");

        if (_facts.Host.Value?.Network is { } host)
            foreach (var (adapter, own, azure) in RangeCheck.FindHostOverlaps(host, _azureRanges))
                _draft.Warn($"The range {azure} in Azure covers {own}, a network of this host ('{adapter}'). Machines of the lab then reach Azure at these addresses, and no longer that network.");
    }

    private static bool IsPrivate(Ipv4Address address) =>
        Ipv4Space.Private.Any(p => p.Contains(address)) || SharedRange.Contains(address) || LinkLocal.Contains(address) || address.Value == 0;

    /// <summary>Providers use it between themselves and customers who have no public address of their own.</summary>
    private static readonly Ipv4Prefix SharedRange = Ipv4Prefix.Parse("100.64.0.0/10");

    private static readonly Ipv4Prefix LinkLocal = Ipv4Prefix.Parse("169.254.0.0/16");

    // --- Names -----------------------------------------------------------------------------------------------

    private void PlanNames()
    {
        if (!Allows(LinkAspects.Names)) return;

        foreach (var forwarder in _link.Names.Lab)
        {
            var server = _facts.LabMachines.FirstOrDefault(m => m.Machine.Id == forwarder.Server.Id);
            if (server is not { NotRead: null })
            {
                _draft.Warn($"'{forwarder.Server.Name}' does not get a forwarder for {forwarder.Zone}. {server?.NotRead ?? "It is no machine of the linked labs on this host."}");
                continue;
            }

            if (!server.IsDnsServer)
            {
                _draft.Block($"'{forwarder.Server.Name}' is no DNS server, so it cannot forward {forwarder.Zone}.");
                continue;
            }

            var wanted = forwarder.Servers.Select(s => s.ToString()).ToList();
            var current = server.Forwarders.FirstOrDefault(f => f.Zone.Equals(forwarder.Zone, StringComparison.OrdinalIgnoreCase));
            if (current?.Servers.SequenceEqual(wanted) == true) continue;
            var isOurs = _owned.Any(o => o.Kind == OwnedKind.LabForwarder && o.Machine?.Id == forwarder.Server.Id && ResourceIds.Same(o.Id, forwarder.Zone));

            _draft.Add($"dns:{forwarder.Server.Id:N}:{forwarder.Zone.ToLowerInvariant()}", current is null ? ChangeAction.Create : ChangeAction.Update,
                OnHost("DNS server", forwarder.Server.Name), $"Ask Azure for names in {forwarder.Zone} on '{forwarder.Server.Name}'",
                new SetLabForwarder(forwarder.Server, forwarder.Zone, forwarder.Servers),
                [new("Forward to", current is null ? null : string.Join(", ", current.Servers), string.Join(", ", wanted))],
                TimeSpan.FromSeconds(30), "Remove the link.");

            // One that was there before the link stays when the link goes.
            if (current is null || isOurs) Own(new OwnedItem(OwnedKind.LabForwarder, forwarder.Zone, forwarder.Server, Set: string.Join(",", wanted)));
        }

        foreach (var forwarder in _link.Names.Azure)
        {
            // Looking costs as much as setting: both run a script in the machine. So only the job looks, before it changes
            // anything. What is written down counts here, unless the last plan stopped before it did that.
            var wanted = string.Join(",", forwarder.Servers);
            var ours = _owned.FirstOrDefault(o => o.Kind == OwnedKind.AzureForwarder && ResourceIds.Same(o.Id, forwarder.MachineId) && o.Value == forwarder.Zone);
            if (ours?.Set == wanted && _request.Known is { IsUnfinished: false } && _request.Aspects != LinkAspects.Names) continue;

            var before = ours?.Set == wanted ? null : ours?.Set;
            _draft.Add($"dns:{ResourceIds.NameOf(forwarder.MachineId).ToLowerInvariant()}:{forwarder.Zone.ToLowerInvariant()}", before is null ? ChangeAction.Create : ChangeAction.Update,
                InAzure("DNS server", forwarder.MachineId), $"Ask the lab for names in {forwarder.Zone} on '{ResourceIds.NameOf(forwarder.MachineId)}' in Azure",
                new SetAzureForwarder(forwarder.MachineId, forwarder.Zone, forwarder.Servers, ours?.Set?.Split(',').Select(Ipv4Address.Parse).ToList()),
                [new("Forward to", before?.Replace(",", ", "), string.Join(", ", forwarder.Servers))], TimeSpan.FromMinutes(2), "Remove the link.");
            Own(new OwnedItem(OwnedKind.AzureForwarder, forwarder.MachineId, Value: forwarder.Zone, Set: wanted));
        }

        foreach (var setting in _link.Names.AzureAdapters)
        {
            var wanted = setting.Servers.Select(s => s.ToString()).Append(AzureDns).Distinct().ToList();

            if (_facts.Access.Value?.Adapters.FirstOrDefault(a => ResourceIds.Same(a.Id, setting.AdapterId)) is not { } adapter)
            {
                var name = ResourceIds.NameOf(setting.AdapterId);
                if (_facts.Access.Value is { NotRead.Count: 0 })
                    _draft.Warn($"The network adapter '{name}' is no longer in this virtual network, so its DNS servers are not changed.");
                else
                    // Its present servers are needed to go back to.
                    _draft.Block($"The network adapter '{name}' in Azure could not be read, so its DNS servers cannot be changed. {_facts.Access.Problem ?? string.Join(" ", _facts.Access.Value?.NotRead ?? [])}".Trim());
                continue;
            }

            if (adapter.DnsServers.SequenceEqual(wanted)) continue;

            var before = adapter.DnsServers;
            _draft.Add($"dns:{ResourceIds.NameOf(setting.AdapterId).ToLowerInvariant()}", ChangeAction.Update, InAzure("Network adapter", setting.AdapterId),
                $"Let '{adapter.MachineName ?? ResourceIds.NameOf(setting.AdapterId)}' in Azure ask the lab's DNS servers",
                new SetAzureDns(setting.AdapterId, wanted),
                [new("DNS servers", before.Count == 0 ? "those of the virtual network" : string.Join(", ", before), string.Join(", ", wanted))],
                TimeSpan.FromSeconds(30), "Set the DNS servers as they were.");
            _draft.Warn("Machines in Azure use new DNS servers after a restart.");
            Own(new OwnedItem(OwnedKind.AzureAdapterDns, setting.AdapterId, Value: string.Join(",", before), Set: string.Join(",", wanted)));
        }
    }

    // --- This host --------------------------------------------------------------------------------------------

    /// <summary>
    /// Comes after everything else, because the link works without it. By then a connection that this host opened in the
    /// meantime can stand against the route, and the executor leaves it for later.
    /// </summary>
    private void PlanHost()
    {
        if (!Allows(LinkAspects.Host) || !_link.HostUsesLink) return;

        if (_facts.Host.Value is not { } host)
        {
            _draft.Block($"The network of this host could not be read. {_facts.Host.Problem}");
            return;
        }

        if (RangeCheck.FindHostOverlaps(host.Network, _azureRanges).Any())
        {
            _draft.Block("This host is in a network that the Azure ranges cover, so it cannot use the link itself. Turn that option off.");
            return;
        }

        if (Machine is not { } machine) return;

        var hop = host.Network.Interfaces.SelectMany(i => i.Addresses)
            .Select(a => machine.AddressIn(a.Address.Network)).FirstOrDefault(a => a is not null);
        InterfaceRef? through = null;
        if (hop is null && _newHostAddress is { } added) (hop, through) = (machine.AddressIn(added.Range), added.Adapter);

        if (hop is not { } next)
        {
            _draft.Block($"This host has no address in a network of '{machine.Machine.Name}', so it cannot use the link itself.");
            return;
        }

        foreach (var range in _azureRanges)
        {
            var route = HostNetworkPlanner.SetRoute(host.Network, range, next, through);
            _changesRoutes |= route.Changes.Count > 0;
            _draft.Add(route);
            Own(HostParts.Route(range, next));
        }

        foreach (var zone in _link.Names.Lab.DistinctBy(f => f.Zone, StringComparer.OrdinalIgnoreCase))
        {
            _draft.Add(HostNetworkPlanner.SetNameRule(host.Network, zone.Zone, zone.Servers));
            Own(HostParts.NameRule(zone.Zone));
        }
    }

    // --- What the link no longer needs -----------------------------------------------------------------------------

    /// <summary>
    /// Takes away what was made for an earlier form of this link: the routes of a lab that left it, or the VPN interface in
    /// a machine that another one replaced. A narrow repair leaves such things alone.
    /// </summary>
    private void RemoveLeftovers(Func<OwnedItem, bool> which)
    {
        if (!RemovesLeftovers) return;

        foreach (var (item, fate) in new RemovalSteps(_draft, _request.Known!.Link, _facts, isLast: false).Remove([.. _owned.Where(o => which(o) && !IsNeeded(o))]))
        {
            if (fate == Fate.Gone) _owned.Remove(item);
            if (fate == Fate.Removed) _leaving.Add(item);
        }
    }

    /// <summary>True for a plan that makes the whole link as it should be, and not only a part of it.</summary>
    private bool IsForAll => (_request.Aspects & LinkAspects.Link) == LinkAspects.Link;

    private bool RemovesLeftovers => _request.Known is not null && IsForAll;

    private bool IsNeeded(OwnedItem item)
    {
        bool IsAzureRange(string text) => _azureRanges.Any(r => r.ToString() == text);

        return item.Kind switch
        {
            OwnedKind.VpnInterface => item.Machine?.Id == _link.HyperV.Gateway?.Id && ResourceIds.Same(item.Id, _link.HyperV.InterfaceName),
            OwnedKind.MachineAdapter => item.Machine?.Id == _link.HyperV.Gateway?.Id
                && Ipv4Address.TryParse(item.Value, out var address) && _link.HyperV.Networks.Any(n => n.Contains(address)),
            // In the gateway machine itself such a route would lead away from the tunnel. It has one from when it was a lab machine.
            OwnedKind.MachineRoute => IsAzureRange(item.Id) && IsInLinkedLab(item.Machine) && item.Machine?.Id != _link.HyperV.Gateway?.Id,
            OwnedKind.AzureRoute => item.Value is not { } lab || _link.HyperV.Networks.Any(n => n.ToString() == lab),
            OwnedKind.LabForwarder => _link.Names.Lab.Any(f => f.Server.Id == item.Machine?.Id && f.Zone.Equals(item.Id, StringComparison.OrdinalIgnoreCase)),
            OwnedKind.AzureForwarder => _link.Names.Azure.Any(f => ResourceIds.Same(f.MachineId, item.Id) && f.Zone == item.Value),
            OwnedKind.AzureAdapterDns => _link.Names.AzureAdapters.Any(a => ResourceIds.Same(a.AdapterId, item.Id)),
            OwnedKind.WayOut => WayOutParts.IsNeededBy(item, _link, Machine),
            OwnedKind.Host => _link.HostUsesLink && HostParts.IsNeeded(item, _azureRanges, _link.Names.Lab.Select(f => f.Zone)),
            _ => true,
        };
    }

    private bool IsInLinkedLab(MachineRef? machine) => machine?.Lab is not { } lab || _link.Labs.Contains(lab, StringComparer.OrdinalIgnoreCase);

    // --- Lab Manager's list -------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the link down before anything is made, as unfinished. So when the plan stops halfway, the list shows it, and
    /// it can be finished or removed. The second time, everything is done: what the plan took away then leaves the list too.
    /// Once is enough when nothing lies in between, and a plan that changes nothing about what is written down needs neither.
    /// </summary>
    /// <param name="done">The place behind the last step that the link needs. A tunnel that does not come up is not unfinished.</param>
    private void SaveRecord(int done)
    {
        var known = _request.Known;
        var resource = new PlanResource("Link", _link.Name, Location: "Lab Manager");
        LinkRecord Record(IEnumerable<OwnedItem> owned, bool isUnfinished) => new()
        {
            Link = _link with { Azure = _link.Azure with { Networks = _networkRanges } }, Owned = [.. owned],
            CreatedAt = known?.CreatedAt ?? _request.Now, ChangedAt = _request.Now, IsUnfinished = isUnfinished,
        };

        // A repair of one part does not know whether the others are complete.
        var wasUnfinished = known is { IsUnfinished: true };
        var last = Record(_owned.Where(o => !_leaving.Contains(o)), isUnfinished: wasUnfinished && !IsForAll);

        var isNew = known is null ? _draft.HasChanges : !known.HasSameContentAs(Record(_owned, wasUnfinished) with { ChangedAt = known.ChangedAt });
        var isCompleted = wasUnfinished && !last.IsUnfinished;
        var savesTwice = isNew && done > 0;

        if (savesTwice || (!isNew && (_leaving.Count > 0 || isCompleted)))
            _draft.AddAt(done, "link:done", ChangeAction.Update, resource, $"Note that '{_link.Name}' is set up as planned",
                new SaveLink(last, savesTwice ? _request.Now : known!.ChangedAt));

        if (isNew)
            _draft.AddAt(0, "link", known is null ? ChangeAction.Create : ChangeAction.Update, resource,
                known is null ? $"Add '{_link.Name}' to the links that Lab Manager knows" : $"Remember the new settings of '{_link.Name}'",
                new SaveLink(savesTwice ? Record(_owned, isUnfinished: true) : last, known?.ChangedAt), "Remove the link.");
    }

    // --- Helpers -------------------------------------------------------------------------------------------------

    private void Own(OwnedItem item) => Ownership.Add(_owned, item);

    /// <summary>True for a resource in Azure that belongs to this link, by its tag or because the link was taken over with it.</summary>
    private bool IsOurs(string? id, IReadOnlyDictionary<string, string>? tags) => Ownership.IsConfirmed(_owned, _request.Known?.Link.Name ?? _link.Name, id, tags);

    /// <summary>False for a gateway that was there before. Others can depend on its size.</summary>
    private bool OwnsGateway => IsOurs(Gateway?.Id, Gateway?.Tags);

    private static PlanResource OnHost(string kind, string name) => new(kind, name, Location: ThisHost);

    private PlanResource InAzure(string kind, string id) =>
        new(kind, ResourceIds.NameOf(id), id, ResourceIds.LocationText(id, _link.Azure.Location));
}
