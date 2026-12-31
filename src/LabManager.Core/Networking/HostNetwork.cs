using LabManager.Core.Models;

namespace LabManager.Core.Networking;

/// <summary>The parts of host networking. Each is read by itself and can fail by itself.</summary>
[Flags]
public enum HostNetworkParts
{
    None = 0,

    /// <summary>The adapters of the host with their addresses and DNS client settings.</summary>
    Adapters = 1 << 0,

    /// <summary>Virtual switches, and which adapters of the host are on them.</summary>
    Switches = 1 << 1,

    Routes = 1 << 2,

    /// <summary>NAT networks and their port mappings.</summary>
    Nat = 1 << 3,

    /// <summary>Name resolution rules (NRPT): which DNS server answers for which domain.</summary>
    NameRules = 1 << 4,

    /// <summary>Networks that belong to Windows features: the Default Switch, WSL and containers.</summary>
    SystemNetworks = 1 << 5,

    Services = 1 << 6,

    /// <summary>The DHCP server of the host, which only Windows Server can have.</summary>
    Dhcp = 1 << 7,

    /// <summary>Virtual machines and the switches of their adapters. The app has these in its host view already.</summary>
    Machines = 1 << 8,

    /// <summary>The computers this host is connected with right now.</summary>
    Peers = 1 << 9,

    /// <summary>Whether the router and the DNS servers of this host answer. This sends a ping and a DNS query.</summary>
    Connection = 1 << 10,

    /// <summary>What the picture of the host needs on top of the app's own host view.</summary>
    Picture = Adapters | Switches | Routes | Nat | NameRules | SystemNetworks | Services | Dhcp | Peers | Connection,
}

/// <summary>A part that could not be read, and why. Nothing may be concluded from what is missing in it.</summary>
public sealed record HostNetworkProblem(HostNetworkParts Part, string Message);

/// <summary>Reads the networking of this host. It never changes anything.</summary>
public interface IHostNetworkReader
{
    /// <summary>A part that cannot be read does not throw. It is listed in <see cref="HostNetwork.Problems"/>.</summary>
    Task<HostNetwork> ReadAsync(HostNetworkParts parts, CancellationToken cancellationToken = default);
}

/// <summary>The networking of this host as Windows reported it at one moment.</summary>
public sealed record HostNetwork
{
    public DateTimeOffset ReadAt { get; init; }

    /// <summary>What was asked for. The lists of all other parts are empty and mean nothing.</summary>
    public HostNetworkParts Parts { get; init; } = HostNetworkParts.Picture | HostNetworkParts.Machines;

    public HostPlatform Platform { get; init; } = new();

    public IReadOnlyList<HostInterface> Interfaces { get; init; } = [];
    public IReadOnlyList<HostSwitch> Switches { get; init; } = [];
    public IReadOnlyList<HostRoute> Routes { get; init; } = [];
    public IReadOnlyList<NatNetwork> NatNetworks { get; init; } = [];
    public IReadOnlyList<PortMapping> PortMappings { get; init; } = [];

    /// <summary>
    /// Port mappings whose NAT network was deleted. Windows keeps them, but they do nothing any more, also when a NAT
    /// network with the same name is made again. Then they can be in the way of new ones.
    /// </summary>
    public IReadOnlyList<PortMapping> LeftoverMappings { get; init; } = [];

    /// <summary>Ports that programs on this host listen on, and that a port mapping would take away from them.</summary>
    public IReadOnlyList<HostPortInUse> PortsInUse { get; init; } = [];

    public IReadOnlyList<NameRule> NameRules { get; init; } = [];

    /// <summary>
    /// True when Group Policy manages name resolution rules. Windows then ignores rules that were added on this
    /// computer.
    /// </summary>
    public bool NameRulesComeFromPolicy { get; init; }

    public IReadOnlyList<SystemNetwork> SystemNetworks { get; init; } = [];
    public IReadOnlyList<HostService> Services { get; init; } = [];

    /// <summary>What the DHCP server of the host gives out. Empty when it has none.</summary>
    public IReadOnlyList<DhcpScope> DhcpScopes { get; init; } = [];

    /// <summary>The names of the adapters on which the DHCP server answers.</summary>
    public IReadOnlyList<string> DhcpAdapters { get; init; } = [];

    public IReadOnlyList<HostVirtualMachine> Machines { get; init; } = [];

    /// <summary>Each computer once per service, without this host itself.</summary>
    public IReadOnlyList<HostPeer> Peers { get; init; } = [];

    /// <summary>What answered when the host was read, or null when nothing was tested.</summary>
    public ConnectionTest? Connection { get; init; }

    /// <summary>
    /// False when the app is used through a remote session that does not come in through the Remote Desktop port of
    /// this host. Cloud PCs and Azure Virtual Desktop work like that. Nothing on this host then tells where the user is.
    /// </summary>
    public bool KnowsRemoteUser { get; init; } = true;

    /// <summary>True when someone uses the app remotely and it is not known from which address.</summary>
    public bool HidesRemoteUser => Platform.IsRemoteSession && (!KnowsRemoteUser || !Knows(HostNetworkParts.Peers));

    /// <summary>
    /// True when a test after a change can show that this host was cut off: its router or a DNS server answers now, or
    /// the app is used through a remote session, which then ends.
    /// </summary>
    public bool NoticesLoss => Connection?.Works == true || Platform.IsRemoteSession;

    public IReadOnlyList<HostNetworkProblem> Problems { get; init; } = [];

    /// <summary>True when all of these parts were read.</summary>
    public bool Knows(HostNetworkParts parts) => FindProblem(parts) is null;

    /// <summary>Why one of these parts is not known, or null when all are.</summary>
    public string? FindProblem(HostNetworkParts parts) =>
        Problems.FirstOrDefault(p => (p.Part & parts) != 0)?.Message
        ?? ((Parts & parts) == parts ? null : $"This was not read: {parts & ~Parts}.");

    /// <exception cref="InvalidOperationException">One of these parts is not known.</exception>
    public void Require(HostNetworkParts parts)
    {
        if (FindProblem(parts) is { } problem) throw new InvalidOperationException(problem);
    }

    public HostInterface? FindInterface(string id) =>
        Interfaces.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));

    public HostSwitch? FindSwitch(string id) =>
        Switches.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    public HostService? FindService(string name) =>
        Services.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The host's own adapters on a switch.</summary>
    public IEnumerable<HostInterface> AdaptersOn(HostSwitch hostSwitch) =>
        Interfaces.Where(i => string.Equals(i.SwitchId, hostSwitch.Id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The adapter with an address in the same network, which can therefore reach this address directly.</summary>
    public HostInterface? FindInterfaceFor(Ipv4Address address) =>
        Interfaces
            .SelectMany(i => i.Addresses, (i, a) => (Interface: i, a.Address.Network))
            .Where(x => x.Network.Contains(address))
            .OrderByDescending(x => x.Network.Length)
            .FirstOrDefault().Interface;

    /// <summary>The route to everything that no other route covers, as Windows uses it now. Null without one.</summary>
    public HostRoute? FindDefaultRoute() =>
        Routes.Where(r => r is { IsDefault: true, IsActive: true }).OrderBy(TotalMetric).FirstOrDefault();

    /// <summary>The route Windows uses for an address, or null when it cannot be reached.</summary>
    public HostRoute? FindRouteTo(Ipv4Address address) => FindRouteTo(Ipv4Prefix.Containing(address, 32));

    /// <summary>
    /// The route Windows uses for a network, apart from routes to parts of it: the one with the smallest network
    /// around it, and of several the one with the lowest metric.
    /// </summary>
    public HostRoute? FindRouteTo(Ipv4Prefix network) =>
        Routes.Where(r => r.IsActive && r.Destination.Contains(network))
            .OrderByDescending(r => r.Destination.Length).ThenBy(TotalMetric).FirstOrDefault();

    private int TotalMetric(HostRoute route) => route.Metric + (FindInterface(route.InterfaceId)?.Metric ?? 0);

    /// <summary>The adapter through which this host reaches other networks, or null when it reaches none.</summary>
    public HostInterface? FindConnection() =>
        FindDefaultRoute() is { } route ? FindInterface(route.InterfaceId) : null;

    /// <summary>True for the host's adapter on a switch without a physical adapter, where only machines are.</summary>
    public bool IsInternal(HostInterface adapter) =>
        FindSwitch(adapter.SwitchId)?.Type == SwitchType.Internal;

    /// <summary>
    /// True for a route that only says which network an adapter is in. A route through a VPN connection names no router
    /// either, and leads somewhere else all the same.
    /// </summary>
    public bool IsOwnNetwork(HostRoute route) =>
        route.NextHop is null
        && (FindInterface(route.InterfaceId) is not { Kind: HostInterfaceKind.Other } adapter || adapter.Addresses.Any(a => a.Address.Network == route.Destination));
}

/// <summary>What kind of computer this is, as far as networking differs.</summary>
public sealed record HostPlatform
{
    /// <summary>Windows Server. Only it has the DHCP Server role.</summary>
    public bool IsServer { get; init; }

    /// <summary>
    /// The host is a virtual machine itself. Machines on an external switch then need the outer platform to accept
    /// their MAC addresses.
    /// </summary>
    public bool IsVirtualMachine { get; init; }

    /// <summary>The app runs in a Remote Desktop session, which a change to the host's own connection can cut off.</summary>
    public bool IsRemoteSession { get; init; }

    /// <summary>The domain this host itself belongs to, or empty.</summary>
    public string DomainName { get; init; } = "";
}

public enum HostInterfaceKind
{
    /// <summary>A network card, also when the host is a virtual machine and the card is emulated.</summary>
    Physical,

    /// <summary>The host's own adapter on a virtual switch.</summary>
    Switch,

    /// <summary>A VPN connection, a tunnel or another software adapter.</summary>
    Other,
}

/// <summary>Where an address comes from.</summary>
public enum AddressOrigin
{
    /// <summary>Set by a person or a program.</summary>
    Manual,

    Dhcp,

    /// <summary>169.254.x.x: Windows made it up, because the adapter has no address and got none from DHCP.</summary>
    LinkLocal,
}

public sealed record InterfaceAddress(Ipv4HostAddress Address, AddressOrigin Origin);

/// <summary>A network adapter of the host itself. Adapters of virtual machines are <see cref="HostNetworkAdapter"/>.</summary>
public sealed record HostInterface
{
    /// <summary>The adapter's GUID, upper case and without braces. It survives a restart, <see cref="Index"/> does not.</summary>
    public required string Id { get; init; }

    public int Index { get; init; }

    /// <summary>The name Windows shows: "Ethernet" or "vEthernet (lab1)".</summary>
    public required string Name { get; init; }

    /// <summary>The device: "Contoso Gigabit Ethernet Adapter". It is how Hyper-V names the adapter of an external switch.</summary>
    public string Description { get; init; } = "";

    public HostInterfaceKind Kind { get; init; }

    /// <summary>Twelve hexadecimal digits.</summary>
    public string MacAddress { get; init; } = "";

    public bool IsEnabled { get; init; } = true;

    /// <summary>A cable is plugged in, or Wi-Fi is connected.</summary>
    public bool IsConnected { get; init; } = true;

    public bool IsWireless { get; init; }
    public long BitsPerSecond { get; init; }

    /// <summary>False for an adapter that carries no IPv4, such as one that belongs to an external switch.</summary>
    public bool HasIpv4 { get; init; } = true;

    public bool UsesDhcp { get; init; }
    public IReadOnlyList<InterfaceAddress> Addresses { get; init; } = [];

    /// <summary>Passes on packets for other networks, like a router.</summary>
    public bool ForwardsPackets { get; init; }

    /// <summary>Added to the metric of every route through this adapter. The lowest total wins.</summary>
    public int Metric { get; init; }

    /// <summary>In the order Windows asks them. Also holds servers that came from DHCP.</summary>
    public IReadOnlyList<Ipv4Address> DnsServers { get; init; } = [];

    /// <summary>True when the DNS servers were set on the adapter and do not come from DHCP.</summary>
    public bool HasOwnDnsServers { get; init; }

    public string DnsSuffix { get; init; } = "";

    /// <summary>The host adds the addresses of this adapter to DNS.</summary>
    public bool RegistersInDns { get; init; } = true;

    /// <summary>The virtual switch this adapter is on, when <see cref="Kind"/> is <see cref="HostInterfaceKind.Switch"/>.</summary>
    public string SwitchId { get; init; } = "";

    /// <summary>The name of the adapter in Hyper-V. Windows calls it "vEthernet (name)".</summary>
    public string PortName { get; init; } = "";

    public VlanMode VlanMode { get; init; }

    /// <summary>The access VLAN, or the native VLAN of a trunk. 0 when untagged.</summary>
    public int VlanId { get; init; }
}

/// <summary>A virtual switch, with what the host's own networking has to do with it.</summary>
public sealed record HostSwitch
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public SwitchType Type { get; init; }

    /// <summary>The physical adapters behind an external switch. More than one is a team.</summary>
    public IReadOnlyList<SwitchUplink> Uplinks { get; init; } = [];
}

/// <summary>A physical adapter that an external switch is bound to.</summary>
/// <param name="Description">Empty when Windows no longer has this adapter.</param>
public sealed record SwitchUplink(string InterfaceId, string Description);

public sealed record HostRoute
{
    public required Ipv4Prefix Destination { get; init; }

    /// <summary>The router, or null when the network is reached directly.</summary>
    public Ipv4Address? NextHop { get; init; }

    public required string InterfaceId { get; init; }

    /// <summary>The metric of the route alone. Windows adds the metric of the adapter.</summary>
    public int Metric { get; init; }

    /// <summary>In use right now. A saved route is not while its adapter is disconnected.</summary>
    public bool IsActive { get; init; } = true;

    /// <summary>
    /// Saved, so it comes back after a restart: a person or a program added it. All others come from Windows, DHCP or
    /// a VPN connection.
    /// </summary>
    public bool IsSaved { get; init; }

    public bool IsDefault => Destination.Length == 0;
}

/// <summary>A NAT network (WinNAT): machines in its range reach other networks through the address of the host.</summary>
public sealed record NatNetwork
{
    public required string Name { get; init; }

    /// <summary>The addresses it translates, or null when Windows reports none that can be read.</summary>
    public Ipv4Prefix? Range { get; init; }
}

public enum PortProtocol
{
    Tcp,
    Udp,
}

/// <summary>A port of the host that a NAT network passes on to a machine.</summary>
public sealed record PortMapping
{
    public required string NatName { get; init; }
    public PortProtocol Protocol { get; init; }

    /// <summary>The address of the host it listens on. 0.0.0.0 is every address.</summary>
    public Ipv4Address ExternalAddress { get; init; }

    public int ExternalPort { get; init; }
    public required Ipv4Address InternalAddress { get; init; }
    public int InternalPort { get; init; }

    /// <summary>Who may connect. 0.0.0.0/0 is everyone.</summary>
    public Ipv4Prefix RemoteRange { get; init; }
}

/// <summary>A port that a program on this host listens on.</summary>
public sealed record HostPortInUse(PortProtocol Protocol, Ipv4Address Address, int Port);

/// <summary>A name resolution rule (NRPT): names in these domains are asked from these servers.</summary>
public sealed record NameRule
{
    /// <summary>What Lab Manager writes in the comment of its own rules. Only those can be changed or removed.</summary>
    public const string OwnComment = "Created by Lab Manager";

    public required string Id { get; init; }

    /// <summary>".contoso.com" is every name in the domain, "contoso.com" only that name.</summary>
    public IReadOnlyList<string> Namespaces { get; init; } = [];

    /// <summary>As stored. Rules of other programs can also name IPv6 servers.</summary>
    public IReadOnlyList<string> Servers { get; init; } = [];

    public string DisplayName { get; init; } = "";
    public string Comment { get; init; } = "";
    public bool ComesFromPolicy { get; init; }

    public bool IsOurs => !ComesFromPolicy && Comment.StartsWith(OwnComment, StringComparison.Ordinal);

    /// <summary>True when the rule decides who answers for names in this domain.</summary>
    public bool Covers(string domain) => Namespaces.Any(n =>
        n == "." || string.Equals(n.TrimStart('.'), domain, StringComparison.OrdinalIgnoreCase)
        || (n.StartsWith('.') && domain.EndsWith(n, StringComparison.OrdinalIgnoreCase)));
}

public enum HostServiceState
{
    NotInstalled,
    Stopped,
    Running,

    /// <summary>Starting, stopping or paused.</summary>
    Changing,
}

public sealed record HostService(string Name, HostServiceState State, bool IsDisabled = false)
{
    /// <summary>Windows NAT.</summary>
    public const string WinNat = "WinNat";

    /// <summary>Host Network Service: it runs the networks of the Default Switch, WSL and containers.</summary>
    public const string HostNetworkService = "hns";

    /// <summary>Internet Connection Sharing: it gives the Default Switch its NAT and its addresses.</summary>
    public const string ConnectionSharing = "SharedAccess";

    public const string DhcpServer = "DHCPServer";

    /// <summary>What the Services app calls it, or a name people know.</summary>
    public static string TitleOf(string name) => name switch
    {
        WinNat => "Windows NAT",
        HostNetworkService => "Host Network Service",
        ConnectionSharing => "Internet Connection Sharing",
        DhcpServer => "DHCP Server",
        _ => name,
    };
}
