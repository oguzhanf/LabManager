using LabManager.Core.Models;
using LabManager.Core.Networking;

namespace LabManager.Core.Tests;

/// <summary>
/// A made-up host: 192.168.1.10 on its own network, an internal switch for each lab, and the Default Switch.
/// </summary>
internal static class SampleNetwork
{
    public const string DefaultSwitchId = "C08CB7B8-9B3C-408E-8E30-5E16A3AEB444";

    public static Ipv4Prefix P(string text) => Ipv4Prefix.Parse(text);

    public static Ipv4Address A(string text) => Ipv4Address.Parse(text);

    /// <summary>The same id for the same name in every run.</summary>
    public static string IdOf(string name) =>
        new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name))).ToString("D").ToUpperInvariant();

    public static HostInterface Adapter(string name, string? address = null, HostInterfaceKind kind = HostInterfaceKind.Physical, int index = 5) => new()
    {
        Id = IdOf(name),
        Index = index,
        Name = name,
        Description = kind == HostInterfaceKind.Physical ? $"Contoso {name}" : "Hyper-V Virtual Ethernet Adapter",
        Kind = kind,
        Metric = 10,
        Addresses = address is null ? [] : [new InterfaceAddress(Ipv4HostAddress.Parse(address), AddressOrigin.Manual)],
    };

    public static HostNetwork Host { get; } = new()
    {
        Interfaces =
        [
            Adapter("Ethernet", "192.168.1.10/24") with { DnsServers = [A("192.168.1.1")], UsesDhcp = true },
        ],
        Routes =
        [
            new HostRoute { Destination = P("0.0.0.0/0"), NextHop = A("192.168.1.1"), InterfaceId = IdOf("Ethernet") },
            new HostRoute { Destination = P("192.168.1.0/24"), InterfaceId = IdOf("Ethernet"), Metric = 256 },
        ],
        Services = [new HostService(HostService.WinNat, HostServiceState.Running), new HostService(HostService.HostNetworkService, HostServiceState.Running)],
        Connection = new ConnectionTest(Gateway: true, Dns: true),
    };

    /// <summary>Adds an internal switch with the host's adapter on it.</summary>
    public static HostNetwork WithSwitch(this HostNetwork network, string name, string? address, string? id = null)
    {
        var hostSwitch = new HostSwitch { Id = id ?? IdOf("switch " + name), Name = name, Type = SwitchType.Internal };
        var adapter = Adapter($"vEthernet ({name})", address, HostInterfaceKind.Switch, index: 20 + network.Switches.Count)
            with { SwitchId = hostSwitch.Id, PortName = name };

        return network with
        {
            Switches = [.. network.Switches, hostSwitch],
            Interfaces = [.. network.Interfaces, adapter],
            Routes = address is null ? network.Routes :
            [
                .. network.Routes,
                new HostRoute { Destination = Ipv4HostAddress.Parse(address).Network, InterfaceId = adapter.Id, Metric = 256 },
            ],
        };
    }

    public static HostNetwork WithDefaultSwitch(this HostNetwork network) =>
        network.WithSwitch("Default Switch", "172.28.80.1/20", DefaultSwitchId) with
        {
            SystemNetworks =
            [
                .. network.SystemNetworks,
                new SystemNetwork { Id = DefaultSwitchId, Name = "Default Switch", Type = "ICS", Ranges = [P("172.28.80.0/20")] },
            ],
        };

    /// <param name="port">Of the service this host uses there. Null when the other computer made the connection.</param>
    public static HostNetwork WithPeer(this HostNetwork network, string address, int? port = null, bool remoteDesktop = false) => network with
    {
        Peers = [.. network.Peers, new HostPeer { Address = A(address), ServicePort = port, IsRemoteDesktop = remoteDesktop }],
    };

    public static HostNetwork WithNat(this HostNetwork network, string name, string range, params PortMapping[] mappings) => network with
    {
        NatNetworks = [.. network.NatNetworks, new NatNetwork { Name = name, Range = P(range) }],
        PortMappings = [.. network.PortMappings, .. mappings.Select(m => m with { NatName = name })],
    };

    public static PortMapping Port(int external, string address, int inside) =>
        new() { NatName = "", ExternalPort = external, InternalAddress = A(address), InternalPort = inside };
}
