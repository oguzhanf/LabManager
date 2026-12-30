using LabManager.Core.Networking;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;

namespace LabManager.Hybrid;

/// <summary>Where the public address of the Hyper-V end comes from.</summary>
public enum EndpointChoice
{
    /// <summary>The address that was seen on the internet.</summary>
    Seen,
    Address,
    DnsName,
}

/// <summary>Who asks whom for names.</summary>
public enum NameDirection
{
    /// <summary>A DNS server in the lab asks one in Azure.</summary>
    LabAsksAzure,

    /// <summary>A DNS server in Azure asks one in the lab.</summary>
    AzureAsksLab,

    /// <summary>A machine in Azure uses the DNS servers of the lab for everything.</summary>
    AzureUsesLab,
}

/// <summary>A setting for names that the user can turn on.</summary>
/// <param name="Text">"'lab1-DC1' asks 10.0.1.5 for names in azure.contoso.com".</param>
public sealed record NameOption(string Id, NameDirection Direction, string Text, bool IsOn);

/// <summary>
/// The choices for a link while the user makes them, for a new link or for a change of one. It knows what goes with what,
/// so the page only has to show it.
/// </summary>
/// <param name="labs">Every lab on this host.</param>
/// <param name="existing">The link to change, or null for a new one.</param>
public sealed class LinkForm(IReadOnlyList<LabChoice> labs, LinkEntry? existing = null)
{
    private readonly HashSet<string> _chosen = new(existing?.Link.Labs ?? [], StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DnsServerChoice> _addedServers = [];
    private readonly PublicEndpoint? _before = existing?.Link.HyperV.PublicEndpoint;
    private NetworkChoice? _network;
    private Guid? _machine = existing?.Link.HyperV.Gateway?.Id;

    public LinkEntry? Existing => existing;

    public IReadOnlyList<LabChoice> Labs => labs;

    public NetworkChoice? Network
    {
        get => _network;
        set
        {
            if (!ResourceIds.Same(_network?.Network.Id, value?.Network.Id)) _addedServers.Clear();
            _network = value;
        }
    }

    // --- Labs -----------------------------------------------------------------------------

    public IReadOnlyList<LabChoice> ChosenLabs => [.. labs.Where(l => _chosen.Contains(l.Name))];

    public bool IsChosen(LabChoice lab) => _chosen.Contains(lab.Name);

    public void Choose(LabChoice lab, bool isChosen)
    {
        if (isChosen) _chosen.Add(lab.Name);
        else _chosen.Remove(lab.Name);
    }

    /// <summary>Why this lab and the virtual network cannot be linked, or null. The plan checks more than that.</summary>
    public string? FindObstacle(LabChoice lab) => lab.Problem ??
        (from own in lab.Networks
         from azure in Network?.Network is { } network ? network.AddressSpace.Concat(network.Peerings.SelectMany(p => p.RemoteAddressSpace)) : []
         where own.Range.Overlaps(azure)
         select $"{own.Range} overlaps {azure} in Azure. One of the two needs another range.").FirstOrDefault();

    // --- The end of the tunnel ----------------------------------------------------------------

    /// <summary>True when a router of the user ends the tunnel, and no machine on this host does.</summary>
    public bool UsesOwnRouter { get; set; } = existing is not null && existing.Link.HyperV.Gateway is null;

    /// <summary>
    /// False for a link that something else made and that was not taken over yet. Nobody knows then what would stay behind in
    /// the machine that ends it now.
    /// </summary>
    public bool CanMoveTunnel => existing is null or { Record: not null };

    /// <summary>The machines of the chosen labs, the best one first.</summary>
    public IReadOnlyList<MachineChoice> Machines
    {
        get
        {
            // A sort keeps the order of equals, so each lab's own order counts within these groups.
            List<MachineChoice> machines = [.. ChosenLabs.SelectMany(l => l.Machines).OrderBy(m => m.Problem is not null).ThenBy(m => !m.IsRouter)];
            if (existing?.Link.HyperV.Gateway is { } now && machines.All(m => m.Machine.Id != now.Id))
                machines.Insert(0, new MachineChoice(now, "", IsRunning: false, IsRouter: false, "It is not in the chosen labs."));
            return machines;
        }
    }

    /// <summary>The machine that ends the tunnel: the one the user picked, or the best one. Null when none can.</summary>
    public MachineChoice? Machine => UsesOwnRouter ? null
        : Machines.FirstOrDefault(m => m.Machine.Id == _machine) ?? Machines.FirstOrDefault(m => m.Problem is null);

    public void ChooseMachine(MachineChoice machine) => _machine = machine.Machine.Id;

    // --- The public address ---------------------------------------------------------------------

    public EndpointChoice EndpointChoice { get; set; } = existing?.Link.HyperV.PublicEndpoint switch
    {
        { DnsName: not null } => EndpointChoice.DnsName,
        { Source: PublicAddressSource.Entered } => EndpointChoice.Address,
        _ => EndpointChoice.Seen,
    };

    /// <summary>What was seen on the internet. Null while nobody has looked, and when nothing was seen.</summary>
    public PublicAddressFacts? Seen { get; set; }

    public string AddressText { get; set; } = existing?.Link.HyperV.PublicEndpoint is { DnsName: null, Address: { } address } ? address.ToString() : "";

    public string DnsNameText { get; set; } = existing?.Link.HyperV.PublicEndpoint.DnsName ?? "";

    /// <summary>The chosen address, or null when it is missing or not valid.</summary>
    public PublicEndpoint? Endpoint => EndpointChoice switch
    {
        EndpointChoice.Address => Ipv4Address.TryParse(AddressText.Trim(), out var entered) ? new PublicEndpoint { Address = entered } : null,
        EndpointChoice.DnsName => DnsNameText.Trim() is var name && name.Contains('.') && Uri.CheckHostName(name) == UriHostNameType.Dns ? new PublicEndpoint { DnsName = name } : null,
        _ => Seen is { Single: { } seen } ? new PublicEndpoint { Address = seen, Source = Seen.Source }
            // Until someone has looked again, the address of the link is still the one that was seen last.
            : Seen is null && _before is { DnsName: null, Address: not null } ? _before : null,
    };

    // --- Azure ------------------------------------------------------------------------------------

    /// <summary>For a new gateway. One that is there keeps its size.</summary>
    public string GatewaySize { get; set; } = GatewaySizes.Basic;

    public KeySource Key { get; set; }

    public string Name { get; set; } = "";

    public bool HostUsesLink { get; set; } = existing?.Link.HostUsesLink ?? false;

    // --- Names --------------------------------------------------------------------------------------

    /// <summary>
    /// What can be set up for names. Forwarders are on, because without them no name is found across the link. Changing the
    /// DNS servers of a machine in Azure is up to the user.
    /// </summary>
    public IReadOnlyList<NameOption> Names
    {
        get
        {
            var all = AllNames();
            return
            [
                .. all.Lab.Select(f => Option(IdOf(f), NameDirection.LabAsksAzure, $"'{f.Server.Name}' asks {List(f.Servers)} for names in {f.Zone}", isOn: true)),
                .. all.Azure.Select(f => Option(IdOf(f), NameDirection.AzureAsksLab, $"'{ResourceIds.NameOf(f.MachineId)}' in Azure asks {List(f.Servers)} for names in {f.Zone}", isOn: true)),
                .. all.AzureAdapters.Select(a => Option(a.AdapterId, NameDirection.AzureUsesLab, $"'{MachineOf(a.AdapterId)}' in Azure asks {List(a.Servers)} for all names", isOn: false)),
            ];
        }
    }

    public void SetName(string id, bool isOn) => _names[id] = isOn;

    /// <summary>A DNS server in Azure that the app cannot know about, because AutomatedLab did not make it.</summary>
    /// <param name="machine">The machine in the virtual network that has this address, so it can also be told to ask the lab.</param>
    public void AddDnsServer(string domain, Ipv4Address address, AzureAdapterFacts? machine)
    {
        _addedServers.RemoveAll(s => s.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase) && s.Address == address);
        _addedServers.Add(new DnsServerChoice(machine?.MachineName ?? address.ToString(), domain, address, AzureId: machine?.MachineId));
    }

    private NameOption Option(string id, NameDirection direction, string text, bool isOn) =>
        new(id, direction, text, _names.TryGetValue(id, out var chosen) ? chosen : IsSetNow(id) || (existing is null && isOn));

    private bool IsSetNow(string id) => existing?.Link.Names is { } now
        && now.Lab.Select(IdOf).Concat(now.Azure.Select(IdOf)).Concat(now.AzureAdapters.Select(a => a.AdapterId)).Contains(id, StringComparer.OrdinalIgnoreCase);

    /// <summary>Everything that is possible, with what the link already has.</summary>
    private NameResolution AllNames()
    {
        var now = existing?.Link.Names ?? new NameResolution();
        if (Network is not { } network) return now;

        network = network with { DnsServers = [.. network.DnsServers, .. _addedServers] };
        var possible = LinkDrafter.SuggestNames(ChosenLabs, network);
        List<Ipv4Address> labServers = [.. ChosenLabs.SelectMany(l => l.DnsServers).Select(s => s.Address).Distinct()];

        return new NameResolution
        {
            Lab = [.. possible.Lab.UnionBy(now.Lab, IdOf)],
            Azure = [.. possible.Azure.UnionBy(now.Azure, IdOf)],
            AzureAdapters =
            [
                .. network.Adapters.Where(a => labServers.Count > 0 && !network.DnsServers.Any(s => ResourceIds.Same(s.AzureId, a.MachineId)))
                    .Select(a => new AzureAdapterDns(a.Id, labServers)).UnionBy(now.AzureAdapters, a => a.AdapterId, StringComparer.OrdinalIgnoreCase),
            ],
        };
    }

    private static string IdOf(LabForwarder forwarder) => $"{forwarder.Server.Id:N} {forwarder.Zone}".ToLowerInvariant();

    private static string IdOf(AzureForwarder forwarder) => $"{forwarder.MachineId} {forwarder.Zone}".ToLowerInvariant();

    private string MachineOf(string adapterId) => Network?.Adapters.FirstOrDefault(a => ResourceIds.Same(a.Id, adapterId))?.MachineName ?? ResourceIds.NameOf(adapterId);

    private static string List(IEnumerable<Ipv4Address> servers) => string.Join(" or ", servers);

    // --- The result -----------------------------------------------------------------------------------

    /// <summary>What the user still has to do before a plan can be made, or null.</summary>
    public string? Missing => this switch
    {
        { Network: null } => "Choose a virtual network.",
        { ChosenLabs.Count: 0 } => "Choose at least one lab.",
        _ when ChosenLabs.Select(FindObstacle).FirstOrDefault(o => o is not null) is { } obstacle => obstacle,
        { UsesOwnRouter: false, Machine: null } => "None of the chosen labs has a machine that can end the tunnel.",
        { UsesOwnRouter: false, Machine: { Problem: { } problem } machine } => $"'{machine.Machine.Name}' cannot end the tunnel. {problem}",
        { Endpoint: null, EndpointChoice: EndpointChoice.Address } => "Enter the public address of this side.",
        { Endpoint: null, EndpointChoice: EndpointChoice.DnsName } => "Enter the DNS name of this side.",
        { Endpoint: null, Seen: { Addresses.Count: > 1 } seen } => $"The public address changes from request to request: {List(seen.Addresses)}. A link needs one that stays.",
        { Endpoint: null } => "The public address of this side is not known. Look again, or enter it.",
        _ => null,
    };

    /// <exception cref="InvalidOperationException">Something is missing.</exception>
    public LinkChoices ToChoices()
    {
        if (Missing is { } missing) throw new InvalidOperationException(missing);

        var on = Names.Where(n => n.IsOn).Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = AllNames();

        return new LinkChoices
        {
            Name = Name.Trim(), Network = Network!, Labs = ChosenLabs, Gateway = Machine?.Machine, PublicEndpoint = Endpoint!, GatewaySize = GatewaySize, HostUsesLink = HostUsesLink,
            Names = new NameResolution
            {
                Lab = [.. all.Lab.Where(f => on.Contains(IdOf(f)))], Azure = [.. all.Azure.Where(f => on.Contains(IdOf(f)))],
                AzureAdapters = [.. all.AzureAdapters.Where(a => on.Contains(a.AdapterId))],
            },
        };
    }

    /// <summary>Applies the choices to the link as it is now, for <see cref="LinkService.PlanChangeAsync"/>.</summary>
    public LinkDefinition ApplyTo(LinkDefinition current)
    {
        var changed = LinkDrafter.Change(current, ToChoices(), labs);

        // An address the user did not touch stays what it is in Azure now.
        return Endpoint!.ToString() != _before?.ToString() ? changed : changed with { HyperV = changed.HyperV with { PublicEndpoint = current.HyperV.PublicEndpoint } };
    }
}
