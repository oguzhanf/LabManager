using LabManager.Core.Models;
using LabManager.Core.Networking;

namespace LabManager.Hybrid.Model;

/// <summary>An address with the network it is in: 192.168.100.4 in 192.168.100.0/24.</summary>
public sealed record AddressFacts(Ipv4Address Address, Ipv4Prefix Network);

/// <summary>A network adapter inside a machine, joined with the switch Hyper-V connects it to.</summary>
public sealed record MachineAdapterFacts
{
    /// <summary>Its name in Windows: "Ethernet 2".</summary>
    public required string Name { get; init; }

    public required int Index { get; init; }

    /// <summary>12 digits without separators.</summary>
    public string MacAddress { get; init; } = "";

    public IReadOnlyList<AddressFacts> Addresses { get; init; } = [];
    public IReadOnlyList<string> DnsServers { get; init; } = [];

    /// <summary>The switch it is connected to, or null when it is not known.</summary>
    public string? SwitchName { get; init; }

    public SwitchType SwitchType { get; init; }
}

/// <param name="NextHop">Null for a network the machine is in itself.</param>
public sealed record MachineRouteFacts(Ipv4Prefix Destination, Ipv4Address? NextHop, bool SurvivesRestart = true);

/// <summary>Routing and Remote Access in the gateway machine.</summary>
public sealed record VpnServiceFacts
{
    /// <summary>The Windows features that are needed and not installed.</summary>
    public IReadOnlyList<string> MissingFeatures { get; init; } = [];

    /// <summary>True when Windows waits for a restart to finish installing.</summary>
    public bool NeedsRestart { get; init; }

    /// <summary>True when site-to-site VPN is turned on.</summary>
    public bool IsSiteToSiteOn { get; init; }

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

    /// <summary>"Connected", "Disconnected", "Connecting".</summary>
    public required string State { get; init; }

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

    public Ipv4Address? Single => Addresses is [var only] ? only : null;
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

    public IReadOnlyList<VpnInterfaceFacts> Interfaces { get; init; } = [];

    public AttemptProgress LastAttempt { get; init; }

    /// <summary>The newest first.</summary>
    public IReadOnlyList<VpnEventFacts> Events { get; init; } = [];

    public VpnInterfaceFacts? FindInterface(string name) =>
        Interfaces.FirstOrDefault(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<AddressFacts> Addresses => Adapters.SelectMany(a => a.Addresses);

    /// <summary>The address other machines in this network can use as next hop, or null when it has none there.</summary>
    public Ipv4Address? AddressIn(Ipv4Prefix network) =>
        Addresses.Where(a => network.Contains(a.Address)).Select(a => (Ipv4Address?)a.Address).FirstOrDefault();
}

/// <summary>A conditional forwarder on a DNS server.</summary>
public sealed record ForwarderFacts(string Zone, IReadOnlyList<string> Servers);

/// <summary>A machine of a linked lab, other than the gateway machine.</summary>
public sealed record LabMachineFacts
{
    public required MachineRef Machine { get; init; }

    /// <summary>Why it was not looked at: it is off, runs Linux, or has no stored credential. Null when it was.</summary>
    public string? NotRead { get; init; }

    public IReadOnlyList<AddressFacts> Addresses { get; init; } = [];

    /// <summary>The routes it has for ranges in Azure.</summary>
    public IReadOnlyList<MachineRouteFacts> Routes { get; init; } = [];

    /// <summary>Where it sends traffic for each range in Azure now, by its default route or by a route of its own.</summary>
    public IReadOnlyDictionary<Ipv4Prefix, Ipv4Address?> Paths { get; init; } = new Dictionary<Ipv4Prefix, Ipv4Address?>();

    /// <summary>True when it runs the DNS Server role.</summary>
    public bool IsDnsServer { get; init; }

    public IReadOnlyList<ForwarderFacts> Forwarders { get; init; } = [];
}

/// <summary>A lab network that is or can be linked.</summary>
public sealed record LabNetworkFacts
{
    public required string Lab { get; init; }

    /// <summary>The network's name, which is also the name of its switch.</summary>
    public required string Name { get; init; }

    public required Ipv4Prefix Range { get; init; }
}

public sealed record HostNatFacts(string Name, Ipv4Prefix Range);

/// <summary>An adapter address of this host. The host has one on each internal switch: "vEthernet (lab1)".</summary>
public sealed record HostAddressFacts(string AdapterName, Ipv4Address Address, Ipv4Prefix Network);

/// <summary>The network of this host.</summary>
public sealed record HostFacts
{
    public IReadOnlyList<HostAddressFacts> Addresses { get; init; } = [];

    /// <summary>The NAT networks. Windows supports one.</summary>
    public IReadOnlyList<HostNatFacts> Nats { get; init; } = [];

    /// <summary>The virtual switches by name.</summary>
    public IReadOnlyDictionary<string, SwitchType> Switches { get; init; } =
        new Dictionary<string, SwitchType>(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when this host is a virtual machine in Azure.</summary>
    public bool IsInAzure { get; init; }

    /// <summary>What is known about this host's own network in Azure. Null when it is not in Azure or cannot be read.</summary>
    public AzureHostFacts? Azure { get; init; }

    /// <summary>
    /// The UDP ports of the Azure gateway this host's NAT has recently sent packets to. Null when it was not
    /// looked at. Packets show here when they left the gateway machine and reached the host's NAT.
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
