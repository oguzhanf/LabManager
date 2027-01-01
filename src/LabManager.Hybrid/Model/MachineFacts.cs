using LabManager.Core.Networking;
using LabManager.Hybrid.Diagnosis;

namespace LabManager.Hybrid.Model;

/// <summary>A network adapter inside a machine, joined with the switch Hyper-V connects it to.</summary>
public sealed record MachineAdapterFacts
{
    /// <summary>Its name in Windows: "Ethernet 2".</summary>
    public required string Name { get; init; }

    public required int Index { get; init; }

    /// <summary>12 digits without separators.</summary>
    public string MacAddress { get; init; } = "";

    public IReadOnlyList<Ipv4HostAddress> Addresses { get; init; } = [];
    public IReadOnlyList<string> DnsServers { get; init; } = [];

    /// <summary>The id of the switch it is connected to, or null when it is not known.</summary>
    public string? SwitchId { get; init; }

    /// <summary>True when the NAT of Routing and Remote Access gives what leaves through it the address of this adapter.</summary>
    public bool HasNat { get; init; }
}

/// <param name="NextHop">Null for a network the machine is in itself.</param>
/// <param name="Metric">Among routes to the same range, Windows uses the one with the lowest.</param>
public sealed record MachineRouteFacts(Ipv4Prefix Destination, Ipv4Address? NextHop, bool SurvivesRestart = true, int Metric = 0);

/// <summary>Routing and Remote Access in the gateway machine.</summary>
public sealed record VpnServiceFacts
{
    /// <summary>The Windows features that are needed and not installed.</summary>
    public IReadOnlyList<string> MissingFeatures { get; init; } = [];

    /// <summary>True when Windows waits for a restart to finish installing.</summary>
    public bool NeedsRestart { get; init; }

    /// <summary>True when site-to-site VPN is turned on.</summary>
    public bool IsSiteToSiteOn { get; init; }

    /// <summary>
    /// True when the service was only started and never set up, as AutomatedLab's role Routing leaves it. Windows says that
    /// site-to-site VPN is on, but all ports are for clients that dial in.
    /// </summary>
    public bool LacksTunnelPorts { get; init; }

    /// <summary>"Running", "Stopped", or null when there is no such service.</summary>
    public string? ServiceState { get; init; }

    /// <summary>"Automatic", "Manual", "Disabled".</summary>
    public string? StartType { get; init; }

    public bool IsRunning => string.Equals(ServiceState, "Running", StringComparison.OrdinalIgnoreCase);

    public bool StartsByItself => StartType?.StartsWith("Automatic", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>A site-to-site VPN interface of the gateway machine.</summary>
public sealed record VpnInterfaceFacts
{
    public required string Name { get; init; }

    /// <summary>The addresses it connects to. Normally one: the Azure gateway.</summary>
    public required IReadOnlyList<string> Destinations { get; init; }

    public bool IsEnabled { get; init; } = true;

    /// <summary>"Connected", "Disconnected", "Connecting", "Unreachable".</summary>
    public required string State { get; init; }

    /// <summary>True while Windows tries to connect and no earlier attempt has left a reason.</summary>
    public bool IsTrying => State.Equals("Connecting", StringComparison.OrdinalIgnoreCase) && VpnErrors.KindOf(LastError) == VpnErrorKind.None;

    /// <summary>The error of the last attempt, or 0.</summary>
    public long LastError { get; init; }

    /// <summary>The ranges it routes into the tunnel.</summary>
    public IReadOnlyList<Ipv4Prefix> Routes { get; init; } = [];

    /// <summary>"IKEv2", "Automatic", ...</summary>
    public string Protocol { get; init; } = "IKEv2";

    public bool UsesSharedKey { get; init; } = true;

    /// <summary>True when it stays connected without traffic and dials again when the link was lost.</summary>
    public bool StaysConnected { get; init; } = true;

    /// <summary>The settings of its own, or null when Windows' proposals apply.</summary>
    public EncryptionSettings? Encryption { get; init; }

    /// <summary>True when it has settings of its own that could not be read.</summary>
    public bool IsEncryptionUnclear { get; init; }

    /// <summary>From Azure to the lab.</summary>
    public long BytesIn { get; init; }

    /// <summary>From the lab to Azure.</summary>
    public long BytesOut { get; init; }

    public bool IsConnected => State.Equals("Connected", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A VPN interface as the phone book of Routing and Remote Access has it.</summary>
/// <param name="Destination">The address or name it connects to.</param>
public sealed record SavedInterfaceFacts(string Name, string Destination);

/// <summary>How far the last connection attempt got, from the log of Windows' own IPsec engine.</summary>
public enum AttemptProgress
{
    /// <summary>Windows recorded nothing usable.</summary>
    Unknown,

    /// <summary>The first packet, on UDP 500, was never answered.</summary>
    NoAnswerOn500,

    /// <summary>Azure answered on UDP 500, but not on UDP 4500, where the rest of the exchange runs.</summary>
    NoAnswerOn4500,

    /// <summary>Azure answered on both ports.</summary>
    Answered,
}

/// <summary>An error that Windows logged about the tunnel.</summary>
public sealed record VpnEventFacts(int Id, DateTimeOffset Time, string Message);

/// <summary>What the public address lookup found.</summary>
public sealed record PublicAddressFacts
{
    /// <summary>Every different address that was seen. More than one means that it changes from request to request.</summary>
    public required IReadOnlyList<Ipv4Address> Addresses { get; init; }

    /// <summary>Whether the gateway machine or this host asked.</summary>
    public required PublicAddressSource Source { get; init; }

    /// <summary>What Windows said in the gateway machine when it got no answer, so this host asked. Null otherwise.</summary>
    public string? MachineProblem { get; init; }

    public Ipv4Address? Single => Addresses is [var only] ? only : null;
}

/// <summary>
/// A scheduled task in the gateway machine that sends pings into a tunnel. Five minutes after the last packet from the other
/// side, Windows closes the encrypted channel, and says all the same that the tunnel is connected. Machines in Azure then do
/// not reach the lab until something there sends first. Nobody may answer the pings, but the next one opens the channel again.
/// </summary>
public sealed record TunnelPing(string Task, Ipv4Address Address)
{
    /// <summary>Between two pings without an answer. About as long, the channel can be closed.</summary>
    public const int Seconds = 5;

    /// <summary>Between two starts of the task.</summary>
    public const int Minutes = 2;

    /// <summary>What ping.exe gets. Without answers, it still runs when the task starts again, so there is no pause.</summary>
    public static string ArgumentsFor(Ipv4Address address) => $"-n {Minutes * 60 / Seconds} -w {Seconds * 1000} {address}";

    /// <summary>The name of the task for a VPN interface. It cannot have every character that an interface can have.</summary>
    public static string TaskOf(string interfaceName) =>
        $"Lab Manager keeps {string.Concat(interfaceName.Select(c => "\\/:*?\"<>|".Contains(c) ? '_' : c))} open";
}

/// <summary>The machine that ends the tunnel, as it is now.</summary>
public sealed record GatewayMachineFacts
{
    public required MachineRef Machine { get; init; }

    /// <summary>"Microsoft Windows Server 2022 Datacenter".</summary>
    public required string OperatingSystem { get; init; }

    public required bool IsWindowsServer { get; init; }

    /// <summary>17763 for Windows Server 2019.</summary>
    public int Build { get; init; }

    public IReadOnlyList<MachineAdapterFacts> Adapters { get; init; } = [];

    /// <summary>The next hop of its default route, or null when it has none.</summary>
    public Ipv4Address? DefaultGateway { get; init; }

    public required VpnServiceFacts Service { get; init; }

    /// <summary>Empty while the service does not run, because Windows then does not show them.</summary>
    public IReadOnlyList<VpnInterfaceFacts> Interfaces { get; init; } = [];

    /// <summary>The same interfaces from the phone book, which can be read at any time.</summary>
    public IReadOnlyList<SavedInterfaceFacts> SavedInterfaces { get; init; } = [];

    /// <summary>What keeps its tunnels open.</summary>
    public IReadOnlyList<TunnelPing> Pings { get; init; } = [];

    public AttemptProgress LastAttempt { get; init; }

    /// <summary>The newest first.</summary>
    public IReadOnlyList<VpnEventFacts> Events { get; init; } = [];

    public VpnInterfaceFacts? FindInterface(string name) =>
        Interfaces.FirstOrDefault(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when there is an interface with this name, also one that Windows does not show now.</summary>
    public bool HasInterface(string name) =>
        FindInterface(name) is not null || SavedInterfaces.Any(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The name of the interface that connects to this address, or null when there is none.</summary>
    public string? FindInterfaceTo(string? address) => address is null ? null
        : Interfaces.FirstOrDefault(i => i.Destinations.Contains(address))?.Name ?? SavedInterfaces.FirstOrDefault(i => i.Destination == address)?.Name;

    /// <summary>The address in Azure that it pings to keep this interface open, or null when it does not.</summary>
    public Ipv4Address? PingOf(string interfaceName) =>
        Pings.FirstOrDefault(p => p.Task.Equals(TunnelPing.TaskOf(interfaceName), StringComparison.OrdinalIgnoreCase))?.Address;

    public IEnumerable<Ipv4HostAddress> Addresses => Adapters.SelectMany(a => a.Addresses);

    /// <summary>The address other machines in this network can use as next hop, or null when it has none there.</summary>
    public Ipv4Address? AddressIn(Ipv4Prefix network) =>
        Addresses.Where(a => network.Contains(a.Address)).Select(a => (Ipv4Address?)a.Address).FirstOrDefault();

    /// <summary>
    /// The adapters in these networks that have NAT. AutomatedLab turns it on at the adapter on an external switch, and a router
    /// in a lab on such a switch may have no other. Of what comes out of the tunnel, only packets in pieces then reach the lab.
    /// </summary>
    public IEnumerable<MachineAdapterFacts> NatAdaptersIn(IReadOnlyList<Ipv4Prefix> networks) =>
        Adapters.Where(a => a.HasNat && a.Addresses.Any(own => networks.Any(n => n.Contains(own.Address))));

    /// <summary>True when other networks of the machine reach the internet through the NAT of this adapter.</summary>
    public bool NeedsNatOn(MachineAdapterFacts adapter) =>
        DefaultGateway is { } router && adapter.Addresses.Any(a => a.Network.Contains(router)) && Adapters.Any(a => !a.HasNat && a.Addresses.Count > 0);
}

/// <summary>A conditional forwarder on a DNS server.</summary>
public sealed record ForwarderFacts(string Zone, IReadOnlyList<string> Servers)
{
    /// <summary>Those that gave no answer when this DNS server asked them for the zone. It only asks for zones of a link.</summary>
    public IReadOnlyList<string> Silent { get; init; } = [];
}

/// <summary>A machine of a linked lab. The gateway machine is only one of them when it is also a DNS server of the link.</summary>
public sealed record LabMachineFacts
{
    public required MachineRef Machine { get; init; }

    /// <summary>Why it was not looked at: it is off, runs Linux, or has no stored credential. Null when it was.</summary>
    public string? NotRead { get; init; }

    public IReadOnlyList<Ipv4HostAddress> Addresses { get; init; } = [];

    public Ipv4Address? DefaultGateway { get; init; }

    /// <summary>All its routes to other networks, without the default route.</summary>
    public IReadOnlyList<MachineRouteFacts> Routes { get; init; } = [];

    /// <summary>True when it runs the DNS Server role.</summary>
    public bool IsDnsServer { get; init; }

    /// <summary>True when its DNS server does not even answer the machine itself. Only known when it was asked for a zone.</summary>
    public bool IsDnsSilent { get; init; }

    public IReadOnlyList<ForwarderFacts> Forwarders { get; init; } = [];
}

/// <summary>A lab network that is or can be linked.</summary>
public sealed record LabNetworkFacts
{
    public required string Lab { get; init; }

    /// <summary>The network's name, which is also the name of its switch.</summary>
    public required string Name { get; init; }

    public required Ipv4Prefix Range { get; init; }

    /// <summary>The address of this host in it, when the definition names one.</summary>
    public Ipv4Address? HostAddress { get; init; }

    /// <summary>The addresses that the lab's definition gives to its machines and routers, also to those that are off.</summary>
    public IReadOnlyList<Ipv4Address> UsedAddresses { get; init; } = [];
}

/// <summary>This host, as far as a link depends on it.</summary>
public sealed record HostFacts
{
    /// <summary>Adapters, switches, routes, NAT and machines, as the network pages show them.</summary>
    public required HostNetwork Network { get; init; }

    /// <summary>True when this host is a virtual machine in Azure.</summary>
    public bool IsInAzure { get; init; }

    /// <summary>What is known about this host's own network in Azure. Null when it is not in Azure.</summary>
    public AzureHostFacts? Azure { get; init; }

    /// <summary>
    /// The UDP ports of the Azure gateway that this host's NAT has sent packets to lately. Null when that is not known.
    /// Packets show here when they left the gateway machine and passed the host.
    /// </summary>
    public IReadOnlyList<int>? NatPorts { get; init; }
}

public enum AzureWayOut
{
    /// <summary>Not known, or something this version does not evaluate, such as a load balancer.</summary>
    Unknown,

    /// <summary>A public IP on the adapter. It stays.</summary>
    OwnPublicIp,

    /// <summary>A NAT gateway. It stays, but there can be several.</summary>
    NatGateway,

    /// <summary>An address Azure lends to machines that have none. It can change without notice.</summary>
    Default,
}

/// <summary>This host as a virtual machine in Azure.</summary>
public sealed record AzureHostFacts
{
    public required string MachineId { get; init; }
    public AzureWayOut WayOut { get; init; }

    /// <summary>The addresses of the public IP or the NAT gateway, when they are known.</summary>
    public IReadOnlyList<Ipv4Address> PublicAddresses { get; init; } = [];

    /// <summary>What stops UDP 500 or 4500 on the way out: "Rule 'DenyUdp' of 'nsg-host'".</summary>
    public IReadOnlyList<string> Blocks { get; init; } = [];

    /// <summary>Why the host's own network could not be read, or null.</summary>
    public string? NotRead { get; init; }
}
