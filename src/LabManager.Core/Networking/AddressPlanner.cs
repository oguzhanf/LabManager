using System.Text.RegularExpressions;
using LabManager.Core.Capabilities;

namespace LabManager.Core.Networking;

/// <summary>
/// Adds the networks of a feature to the address plan. The feature's module implements IAddressPlanFeature to
/// return it.
/// </summary>
public interface IAddressPlanContributor
{
    /// <summary>The contributor is not asked while this area is off. The plan then says what is missing.</summary>
    CapabilityArea Area { get; }

    /// <summary>
    /// Raise it, from any thread, when there is something new, for example after a sign-in. The plan then asks again. It
    /// also asks with every reading of this host.
    /// </summary>
    event Action? Changed { add { } remove { } }

    /// <summary>
    /// The networks as the feature knows them. A page waits only a moment for the answer and shows the last one until
    /// it comes. Throw when nothing is known: an empty answer means that there are none, and then their addresses count
    /// as free.
    /// </summary>
    Task<AddressContribution> ContributeAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Builds the address plan from the networks of this host and those of other features. A contributor that fails or
/// is slow costs only its own part, and the plan names it.
/// </summary>
public sealed class AddressPlanner
{
    private readonly IAccessPolicy _access;
    private readonly TimeSpan _timeout;
    private readonly List<Source> _sources;

    public AddressPlanner(IReadOnlyList<IAddressPlanContributor> contributors, IAccessPolicy access, TimeSpan? contributorTimeout = null)
    {
        _access = access;
        _timeout = contributorTimeout ?? TimeSpan.FromSeconds(15);
        _sources = contributors.Select(c => new Source(c)).ToList();

        // One that is busy with a question is about to say the new thing anyway.
        foreach (var source in _sources)
            source.Contributor.Changed += () =>
            {
                if (_access.CanView(source.Contributor.Area) && !source.IsBusy) _ = AnnounceAsync(source.AskAsync());
            };
    }

    /// <summary>Raised on any thread when a feature has answered after a plan was built. <see cref="Build"/> has the answer.</summary>
    public event Action? Answered;

    /// <summary>Asks the other features and builds the plan.</summary>
    /// <param name="patience">
    /// How long to wait for them, or null for as long as it takes within reason. The plan has what a feature said last
    /// when it is still busy. Its answer is announced by <see cref="Answered"/>.
    /// </param>
    public async Task<AddressPlan> BuildAsync(NetworkOverview overview, TimeSpan? patience = null, CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(_sources.Where(s => _access.CanView(s.Contributor.Area)).Select(async source =>
        {
            var asking = source.AskAsync();
            try { await asking.WaitAsync(patience ?? _timeout, cancellationToken); }
            catch (TimeoutException) { _ = AnnounceAsync(asking); }
        }));

        return Build(overview);
    }

    /// <summary>Builds the plan with what the other features said last, without a new question.</summary>
    public AddressPlan Build(NetworkOverview overview)
    {
        const HostNetworkParts needed =
            HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.Routes | HostNetworkParts.Nat | HostNetworkParts.SystemNetworks;

        var answers = _sources.Select(s => _access.CanView(s.Contributor.Area) ? s.Last : Answer.Missing("the area is off.")).ToList();

        var problems = overview.Network.Problems.Where(p => (p.Part & needed) != 0).Select(p => $"A part of this host is missing: {p.Message}")
            .Concat(overview.LabProblem is { } labs ? [labs] : Array.Empty<string>())
            .Concat(overview.Host.Labs.Where(l => l.Definition.ParseError is not null).Select(l => $"The networks of lab '{l.Name}' are missing: {l.Definition.ParseError}"))
            .Concat(_sources.Zip(answers).Where(x => x.Second.Problem is not null)
                .Select(x => $"{GapIn(x.First.Contributor.Area)}: {x.Second.Problem}"));

        return new AddressPlan([HostAddresses.From(overview), .. answers.Select(a => a.Networks)], problems.ToList())
        {
            IsWaiting = _sources.Any(s => s.IsBusy && _access.CanView(s.Contributor.Area)),
        };
    }

    /// <summary>How a problem of the plan begins when the networks of an area are not in it.</summary>
    public static string GapIn(CapabilityArea area) => $"The networks of {AreaCatalog.Get(area).Title} are missing";

    private async Task AnnounceAsync(Task asking)
    {
        await asking;
        Answered?.Invoke();
    }

    /// <summary>The networks of a feature, or why they are missing.</summary>
    private sealed record Answer(AddressContribution Networks, string? Problem)
    {
        public static Answer Missing(string why) => new(new AddressContribution(), why);
    }

    /// <summary>A feature and what it said last.</summary>
    private sealed class Source(IAddressPlanContributor contributor)
    {
        private readonly Lock _gate = new();
        private Answer _last = Answer.Missing("there is no answer yet.");
        private long _asked;
        private long _answered;

        public IAddressPlanContributor Contributor => contributor;

        public Answer Last { get { lock (_gate) return _last; } }

        /// <summary>True until the last question is answered.</summary>
        public bool IsBusy { get { lock (_gate) return _answered < _asked; } }

        /// <summary>Never fails: a feature that does has answered too.</summary>
        public async Task AskAsync()
        {
            long question;
            lock (_gate) question = ++_asked;

            Answer answer;
            try { answer = new Answer(await Task.Run(() => contributor.ContributeAsync(CancellationToken.None)), null); }
            catch (Exception ex) { answer = Answer.Missing(ex.Message); }

            // The answer to an earlier question can come after the one to a later question.
            lock (_gate)
                if (question > _answered) (_answered, _last) = (question, answer);
        }
    }
}

/// <summary>The addresses that this host, its labs and the features of Windows use.</summary>
public static partial class HostAddresses
{
    public const string PageTag = "Networks";

    [GeneratedRegex(@"^vEthernet \((.+)\)$")]
    private static partial Regex NameOnSwitch();

    /// <summary>Names the network of a virtual switch in <see cref="AddressClaim.Network"/>.</summary>
    public static string SwitchKey(string switchName) => $"switch:{switchName}";

    public static AddressContribution From(NetworkOverview overview)
    {
        var network = overview.Network;
        var claims = new List<AddressClaim>();
        var system = network.SystemNetworks.SelectMany(n => n.Ranges).ToHashSet();

        foreach (var adapter in network.Interfaces)
        {
            if (network.FindOwner(adapter) is not null) continue;

            // Without the rights to see the switches, the name of the adapter still tells which one it is on.
            var switchName = network.FindSwitch(adapter.SwitchId)?.Name
                ?? (NameOnSwitch().Match(adapter.Name) is { Success: true } match ? match.Groups[1].Value : null);

            // In a VPN, this host is one computer in the network behind it.
            var behind = network.Routes.Where(r => r.InterfaceId == adapter.Id && LeadsToNetwork(network, r)).Select(r => r.Destination).ToList();

            claims.AddRange(adapter.Addresses.Where(a => a.Origin != AddressOrigin.LinkLocal && !system.Contains(a.Address.Network)
                && !behind.Any(b => b.Contains(a.Address.Network))).Select(a => new AddressClaim
            {
                Network = switchName is null ? $"adapter:{adapter.Id}" : SwitchKey(switchName),
                Range = a.Address.Network,
                Owner = switchName is null || !network.IsInternal(adapter) ? $"the network of '{adapter.Name}'" : $"switch '{switchName}'",
                Description = $"This host is {a.Address.Address}",
                PageTag = PageTag,
            }));
        }

        claims.AddRange(network.SystemNetworks.SelectMany(n => n.Ranges, (n, range) => new AddressClaim
        {
            Network = $"system:{n.Id}",
            Range = range,
            Owner = n.Title,
            Description = "Windows chooses these addresses",
            PageTag = PageTag,
        }));

        foreach (var lab in overview.LabNetworks)
        {
            if (lab.Range is not { } range) continue;

            var hostSwitch = network.Switches.FirstOrDefault(s => string.Equals(s.Name, lab.SwitchName, StringComparison.OrdinalIgnoreCase));
            if (hostSwitch is not null && network.FindOwner(hostSwitch) is not null) continue;

            claims.Add(new AddressClaim
            {
                Network = SwitchKey(lab.SwitchName),
                Range = range,
                Owner = $"lab '{lab.Lab.Name}'",
                Description = $"Virtual switch '{lab.SwitchName}'",
                Exists = hostSwitch is not null || lab.IsDeployed,
                PageTag = PageTag,
            });
        }

        // Whatever is on an internal switch may be in the range of a NAT network.
        var inside = claims.Where(c => network.Switches.All(s => SwitchKey(s.Name) != c.Network || s.Type == Models.SwitchType.Internal)
            && c.Network.StartsWith("switch:", StringComparison.Ordinal)).Select(c => c.Network).Distinct().ToList();

        claims.AddRange(network.NatNetworks.Where(n => n.Range is not null).Select(n => new AddressClaim
        {
            Network = $"nat:{n.Name}",
            Range = n.Range!.Value,
            Owner = $"NAT network '{n.Name}'",
            Description = "Machines in this range reach other networks through this host",
            Use = AddressUse.Container,
            Holds = network.FindOwner(n) is { } owner ? [$"system:{owner.Id}", .. inside] : inside,
            IsShared = network.FindLock(n) is null,
            PageTag = PageTag,
        }));

        claims.AddRange(network.Routes.Where(r => LeadsToNetwork(network, r)).Select(r =>
        {
            var adapter = network.FindInterface(r.InterfaceId)?.Name ?? "an adapter that is gone";

            return new AddressClaim
            {
                Network = $"route:{r.Destination}",
                Range = r.Destination,
                Owner = r.NextHop is null ? $"the network behind '{adapter}'" : "the network behind a route",
                Description = r.NextHop is not { } hop ? $"Through '{adapter}'"
                    : $"Through {(overview.FindMachine(hop) is { } machine ? $"'{machine.Name}' ({hop})" : hop.ToString())} on '{adapter}'",
                Use = AddressUse.Remote,
                PageTag = PageTag,
            };
        }));

        // A DNS server in another building: a lab with its address would take it away from this host.
        var own = network.Interfaces.Where(i => !network.IsInternal(i)).SelectMany(i => i.Addresses).Select(a => a.Address.Network).ToList();
        bool IsElsewhere(Ipv4Address address) => Ipv4Space.Private.Any(p => p.Contains(address)) && !own.Any(n => n.Contains(address));

        claims.AddRange(network.Interfaces.Where(i => !network.IsInternal(i)).SelectMany(i => i.DnsServers).Distinct().Where(IsElsewhere).Select(s => new AddressClaim
        {
            Network = $"dns:{s}",
            Range = Ipv4Prefix.Containing(s, 32),
            Owner = "a DNS server of this host",
            Use = AddressUse.Remote,
            PageTag = PageTag,
        }));

        return new AddressContribution
        {
            // The page then selects the network. A DNS server belongs to no item there.
            Claims = claims.Select(c => c.Network.StartsWith("dns:", StringComparison.Ordinal) ? c : c with { PageParameter = c.Network }).ToList(),
            Avoid = network.Peers.Select(p => p.Address).Where(IsElsewhere).Select(a => Ipv4Prefix.Containing(a, 32)).Distinct().ToList(),
        };
    }

    /// <summary>
    /// Leaves out the default route, also when a VPN connection has split it into 0.0.0.0/1 and 128.0.0.0/1, and the
    /// way to a single computer on the Internet, such as the server of that VPN. Neither says who uses an address.
    /// </summary>
    private static bool LeadsToNetwork(HostNetwork network, HostRoute route) =>
        !network.IsOwnNetwork(route) && route.Destination.Length >= 8
        && (route.Destination.Length < 32 || Ipv4Space.Private.Any(p => p.Contains(route.Destination)));
}
