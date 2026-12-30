namespace LabManager.Core.Networking;

/// <summary>What a range of addresses is used for.</summary>
public enum AddressUse
{
    /// <summary>Computers have addresses in it.</summary>
    Network,

    /// <summary>It is meant to hold other networks, like the range of a NAT network. What they leave is free.</summary>
    Container,

    /// <summary>It is somewhere else, and this host reaches it through a router or a VPN connection.</summary>
    Remote,
}

/// <summary>A range of addresses and the network that uses it.</summary>
public sealed record AddressClaim
{
    /// <summary>The zone of everything this host reaches without a link: its own networks and those of its labs.</summary>
    public const string HostZone = "host";

    /// <summary>
    /// Names the network: "switch:lab1", or "azure:" and the id of a virtual network. Several claims can be about one
    /// network, such as the definition of a lab and the address of this host in it. They never conflict.
    /// </summary>
    public required string Network { get; init; }

    public required Ipv4Prefix Range { get; init; }

    /// <summary>Who uses it, as part of a sentence: "lab 'lab1'", "virtual network 'vnet-hub'".</summary>
    public required string Owner { get; init; }

    /// <summary>More about it, for a list: "Virtual switch 'lab1'", "Resource group rg-hub, West Europe".</summary>
    public string Description { get; init; } = "";

    /// <summary>
    /// Networks in one zone reach each other, so their addresses must differ. Every Azure virtual network is a zone
    /// of its own, until an <see cref="AddressLink"/> joins it to another one.
    /// </summary>
    public string Zone { get; init; } = HostZone;

    public AddressUse Use { get; init; }

    /// <summary>For a <see cref="AddressUse.Container"/>: the <see cref="Network"/> of everything that belongs in it.</summary>
    public IReadOnlyList<string> Holds { get; init; } = [];

    /// <summary>
    /// For the NAT network of this host that all labs share: a network with <see cref="SharesNat"/> belongs in it, and its
    /// range grows for that. False for one of containers, which stays as it is.
    /// </summary>
    public bool IsShared { get; init; }

    /// <summary>
    /// For a network that is about to be made on this host: true when it may be in the range of the shared NAT network.
    /// That is so for one that gets NAT, and for the network of a lab: those of planned labs count as belonging there too.
    /// </summary>
    public bool SharesNat { get; init; }

    /// <summary>False for a network that is only planned, such as that of a lab that is not deployed.</summary>
    public bool Exists { get; init; } = true;

    /// <summary>The page that shows the network, and what to pass to it.</summary>
    public string? PageTag { get; init; }
    public object? PageParameter { get; init; }
}

/// <summary>Joins two zones, for example a VPN connection or a peering. Their networks then reach each other.</summary>
public sealed record AddressLink(string ZoneA, string ZoneB);

/// <summary>What one feature adds to the address plan.</summary>
public sealed record AddressContribution
{
    public IReadOnlyList<AddressClaim> Claims { get; init; } = [];
    public IReadOnlyList<AddressLink> Links { get; init; } = [];

    /// <summary>Addresses that a new network should stay away from, although they are no network of their own.</summary>
    public IReadOnlyList<Ipv4Prefix> Avoid { get; init; } = [];
}

/// <summary>Two networks that use the same addresses.</summary>
/// <param name="IsConflict">
/// True when something does not work because of it. Otherwise both work, as long as they stay apart.
/// </param>
/// <param name="Text">What it means, ready to show.</param>
public sealed record AddressOverlap(AddressClaim First, AddressClaim Second, bool IsConflict, string Text)
{
    /// <summary>The addresses both use. Of two ranges that overlap, one always holds the other.</summary>
    public Ipv4Prefix Range => First.Range.Length >= Second.Range.Length ? First.Range : Second.Range;
}

/// <summary>Which addresses are in use, by what, where that collides, and what is free.</summary>
public sealed class AddressPlan
{
    /// <summary>
    /// Where new networks go, the best place first. Routers at home and in offices use the low ranges of
    /// 192.168.0.0/16 and 10.0.0.0/8, so those come later. Labs that start in one block stay close together, and then
    /// one NAT network can cover them without covering anything else. The Default Switch and WSL pick new ranges in
    /// 172.16.0.0/12 after a restart, so that comes last.
    /// </summary>
    private static readonly Ipv4Prefix[] Preferred =
    [
        .. new[] { "192.168.64.0/18", "192.168.128.0/17", "192.168.0.0/16", "10.64.0.0/10", "10.128.0.0/9", "10.0.0.0/8", "172.16.0.0/12" }
            .Select(Ipv4Prefix.Parse),
    ];

    private readonly Dictionary<string, string> _groups = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<Ipv4Prefix> _avoid;

    /// <param name="problems">What is missing from the contributions, ready to show.</param>
    public AddressPlan(IReadOnlyCollection<AddressContribution> contributions, IReadOnlyList<string>? problems = null)
    {
        Claims = contributions.SelectMany(c => c.Claims).OrderBy(c => c.Range).ThenBy(c => c.Owner, StringComparer.CurrentCultureIgnoreCase).ToList();
        Problems = problems ?? [];
        _avoid = contributions.SelectMany(c => c.Avoid).Distinct().ToList();

        foreach (var link in contributions.SelectMany(c => c.Links)) Join(link);

        Overlaps = Summarize(Claims.SelectMany((first, i) => Claims.Skip(i + 1).Select(second => Compare(first, second))));
    }

    /// <summary>One entry for two networks, also when both sides have several claims with these addresses.</summary>
    private static List<AddressOverlap> Summarize(IEnumerable<AddressOverlap?> overlaps) =>
        overlaps.OfType<AddressOverlap>()
            .DistinctBy(o => (string.Join('\n', new[] { o.First.Network, o.Second.Network }.Order(StringComparer.OrdinalIgnoreCase)), o.Range, o.IsConflict))
            .OrderByDescending(o => o.IsConflict).ToList();

    /// <summary>Every range in use, in the order of the addresses.</summary>
    public IReadOnlyList<AddressClaim> Claims { get; }

    /// <summary>Conflicts first.</summary>
    public IReadOnlyList<AddressOverlap> Overlaps { get; }

    /// <summary>What the plan does not know. Then a range it calls free can still be in use there.</summary>
    public IReadOnlyList<string> Problems { get; }

    /// <summary>True when a feature was still busy. The plan then has what that one said before, or names it as missing.</summary>
    public bool IsWaiting { get; init; }

    /// <summary>What a network would collide with that is not in the plan yet.</summary>
    public IReadOnlyList<AddressOverlap> Check(AddressClaim planned) => Summarize(Claims.Select(c => Compare(planned, c)));

    /// <summary>
    /// The next free network, or null when there is no room. It overlaps nothing in any zone, so it can also be
    /// linked to Azure later. For a network on this host, use <see cref="FindFreeOnHost"/>.
    /// </summary>
    /// <param name="also">More ranges to stay away from, such as other networks of the same draft.</param>
    public Ipv4Prefix? FindFree(int length = 24, IEnumerable<Ipv4Prefix>? also = null) => FindFree(length, Preferred, also);

    /// <summary>
    /// The same for a new network on this host. With NAT, it is one that the NAT network can take in: all labs share that,
    /// so its range also covers everything between them. Without NAT, it is outside of that range.
    /// </summary>
    /// <param name="withNat">Whether the new network gets NAT.</param>
    /// <param name="also">More ranges to stay away from.</param>
    public Ipv4Prefix? FindFreeOnHost(int length = 24, bool withNat = true, IEnumerable<Ipv4Prefix>? also = null)
    {
        var closed = Claims.Where(c => c is { Use: AddressUse.Container, Zone: AddressClaim.HostZone } && !(withNat && c.IsShared)).Select(c => c.Range);

        // Inside a wide NAT range, the best places come first too. The last ones are all private addresses, so nothing of
        // the range is left out.
        var inNat = AroundNat().SelectMany(nat => Preferred.Where(nat.Overlaps).Select(p => nat.Contains(p) ? p : nat));
        return FindFree(length, withNat ? inNat.Concat(Preferred) : Preferred, closed.Concat(also ?? []));
    }

    private Ipv4Prefix? FindFree(int length, IEnumerable<Ipv4Prefix> within, IEnumerable<Ipv4Prefix>? also) =>
        Ipv4Space.FindFree(length, within, Claims.Where(c => c.Use != AddressUse.Container).Select(c => c.Range).Concat(_avoid).Concat(also ?? []));

    /// <summary>
    /// The range of the NAT network, and what it becomes as it grows. The best place for a new network is where it grows
    /// the least. It cannot grow over something that does not belong in it, such as the network of this host.
    /// </summary>
    private IEnumerable<Ipv4Prefix> AroundNat()
    {
        var shared = Claims.Where(c => c.IsShared).ToList();
        if (shared.Count == 0) yield break;

        for (var nat = shared[0] with { Range = Ipv4Prefix.Covering(shared.Select(c => c.Range)) };
             Ipv4Space.Private.Any(p => p.Contains(nat.Range)) && !Check(nat).Any(o => o.IsConflict);
             nat = nat with { Range = Ipv4Prefix.Containing(nat.Range.Network, nat.Range.Length - 1) })
            yield return nat.Range;
    }

    private AddressOverlap? Compare(AddressClaim a, AddressClaim b)
    {
        if (!a.Range.Overlaps(b.Range) || string.Equals(a.Network, b.Network, StringComparison.OrdinalIgnoreCase)) return null;

        // So that only one order has to be looked at below: a container, a remote network, then the rest.
        if (Rank(b) < Rank(a)) (a, b) = (b, a);

        return (a.Use, b.Use) switch
        {
            (AddressUse.Container, AddressUse.Network) when IsSameZone(a, b) && !(a.IsShared && b.SharesNat) && !a.Holds.Contains(b.Network, StringComparer.OrdinalIgnoreCase) =>
                Say(a, b, true, $"The range of {a.Owner} ({a.Range}) also covers {Name(b)}, which does not belong in it."),

            // The smaller range wins. A network of the host itself is no use when something takes a part of it away.
            (AddressUse.Remote, AddressUse.Network) when IsSameZone(a, b) && b.Range.Contains(a.Range) =>
                Say(a, b, true, $"{Name(b)} covers {Name(a)}. Only one of them can have these addresses."),

            (AddressUse.Remote, AddressUse.Network) when IsSameZone(a, b) =>
                Say(a, b, false, $"{Name(b)} uses addresses of {Name(a)}. This host does not reach computers there that have the same addresses."),

            (AddressUse.Network, AddressUse.Network) when IsSameZone(a, b) =>
                Say(a, b, true, $"{Name(a)} and {Name(b)} use the same addresses. This host reaches only one of them."),

            (AddressUse.Network, AddressUse.Network) when IsLinked(a, b) =>
                Say(a, b, true, $"{Name(a)} and {Name(b)} are linked and use the same addresses, so they cannot reach each other."),

            (AddressUse.Network, AddressUse.Network) =>
                Say(a, b, false, $"{Name(a)} and {Name(b)} use the same addresses. Both work, but they cannot be linked until one of them gets other addresses."),

            _ => null,
        };

        static int Rank(AddressClaim claim) => claim.Use switch { AddressUse.Container => 0, AddressUse.Remote => 1, _ => 2 };
        static string Name(AddressClaim claim) => $"{claim.Owner} ({claim.Range})";
        static AddressOverlap Say(AddressClaim a, AddressClaim b, bool isConflict, string text) => new(a, b, isConflict, char.ToUpperInvariant(text[0]) + text[1..]);
    }

    private static bool IsSameZone(AddressClaim a, AddressClaim b) => string.Equals(a.Zone, b.Zone, StringComparison.OrdinalIgnoreCase);

    /// <summary>Also over several links: two networks linked to this host must differ, because it reaches both.</summary>
    private bool IsLinked(AddressClaim a, AddressClaim b) =>
        string.Equals(GroupOf(a.Zone), GroupOf(b.Zone), StringComparison.OrdinalIgnoreCase);

    private string GroupOf(string zone) => _groups.GetValueOrDefault(zone, zone);

    private void Join(AddressLink link)
    {
        var (from, to) = (GroupOf(link.ZoneA), GroupOf(link.ZoneB));

        foreach (var zone in _groups.Where(g => string.Equals(g.Value, from, StringComparison.OrdinalIgnoreCase)).Select(g => g.Key).ToList())
            _groups[zone] = to;

        _groups[link.ZoneA] = _groups[link.ZoneB] = to;
        _groups[from] = to;
    }
}
