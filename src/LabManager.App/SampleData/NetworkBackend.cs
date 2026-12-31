using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.HyperV.Networking;

namespace LabManager.App.Services;

/// <summary>
/// The made-up network of the host in a build with -p:SampleData=true. Compiled instead of
/// Services/NetworkBackend.cs. It fits the labs and switches in <see cref="SampleWorld"/>, and it has some problems
/// on purpose, so the pages have something to show.
/// </summary>
internal static class NetworkBackend
{
    public static IHostNetworkReader Reader { get; } = new SampleNetworkReader();

    /// <summary>The runner refuses every change.</summary>
    public static NetworkStepServices StepServices { get; } =
        new() { Reader = Reader, Runner = Backend.HyperVRunner, HyperV = HyperVHost.Operations };
}

internal sealed class SampleNetworkReader : IHostNetworkReader
{
    public Task<HostNetwork> ReadAsync(HostNetworkParts parts, CancellationToken cancellationToken = default) =>
        Task.FromResult(World with { ReadAt = DateTimeOffset.Now, Parts = parts });

    private static Ipv4Address A(string text) => Ipv4Address.Parse(text);

    private static string SwitchId(string name) => SampleWorld.GuidFor("switch-" + name);

    private static string AdapterId(string name) => SampleWorld.GuidFor("adapter-" + name);

    private static HostInterface OnSwitch(string name, int index, string? address, AddressOrigin origin = AddressOrigin.Manual) => new()
    {
        Id = AdapterId(name),
        Index = index,
        Name = $"vEthernet ({name})",
        Description = "Hyper-V Virtual Ethernet Adapter",
        Kind = HostInterfaceKind.Switch,
        MacAddress = "00155D0A0C" + AdapterId(name)[..2],
        BitsPerSecond = 10_000_000_000,
        Metric = 15,
        UsesDhcp = address is null || origin == AddressOrigin.Dhcp,
        Addresses = [new InterfaceAddress(Ipv4HostAddress.Parse(address ?? "169.254.83.107/16"), address is null ? AddressOrigin.LinkLocal : origin)],
        SwitchId = SwitchId(name),
        PortName = name,
    };

    private static HostNetwork World { get; } = new()
    {
        Interfaces =
        [
            new HostInterface
            {
                Id = AdapterId("Ethernet"), Index = 4, Name = "Ethernet", Description = "Contoso 10 Gigabit Ethernet Adapter",
                MacAddress = "00155D0A0C01", BitsPerSecond = 10_000_000_000, HasIpv4 = false,
            },
            new HostInterface
            {
                Id = AdapterId("Ethernet 2"), Index = 7, Name = "Ethernet 2", Description = "Contoso Gigabit Ethernet Adapter",
                MacAddress = "00155D0A0C02", BitsPerSecond = 1_000_000_000, Metric = 25, UsesDhcp = true,
                Addresses = [new InterfaceAddress(Ipv4HostAddress.Parse("10.80.5.17/24"), AddressOrigin.Dhcp)],
                DnsServers = [A("10.80.5.1")], DnsSuffix = "storage.contoso.com",
            },
            OnSwitch("External", 12, "192.168.1.10/24", AddressOrigin.Dhcp) with
            {
                DnsServers = [A("192.168.1.1")], DnsSuffix = "office.contoso.com",
            },
            OnSwitch("Default Switch", 19, "172.28.80.1/20"),
            OnSwitch("lab1", 21, "192.168.100.1/24"),
            // This one lost its address, for example because the switch was made again.
            OnSwitch("lab2", 23, address: null),
            new HostInterface
            {
                Id = AdapterId("Woodgrove VPN"), Index = 31, Name = "Woodgrove VPN", Description = "Woodgrove VPN Adapter", Kind = HostInterfaceKind.Other,
                Metric = 5, Addresses = [new InterfaceAddress(Ipv4HostAddress.Parse("10.90.4.18/32"), AddressOrigin.Manual)],
                DnsServers = [A("10.90.0.53")], DnsSuffix = "corp.woodgrove.example",
            },
        ],
        Switches =
        [
            new HostSwitch { Id = SwitchId("Default Switch"), Name = "Default Switch", Type = SwitchType.Internal },
            new HostSwitch
            {
                Id = SwitchId("External"), Name = "External", Type = SwitchType.External,
                Uplinks = [new SwitchUplink(AdapterId("Ethernet"), "Contoso 10 Gigabit Ethernet Adapter")],
            },
            new HostSwitch { Id = SwitchId("isolated"), Name = "isolated", Type = SwitchType.Private },
            new HostSwitch { Id = SwitchId("lab1"), Name = "lab1", Type = SwitchType.Internal },
            new HostSwitch { Id = SwitchId("lab2"), Name = "lab2", Type = SwitchType.Internal },
            new HostSwitch { Id = SwitchId("lab4"), Name = "lab4", Type = SwitchType.Private },
        ],
        Routes =
        [
            new HostRoute { Destination = Ipv4Prefix.Parse("0.0.0.0/0"), NextHop = A("192.168.1.1"), InterfaceId = AdapterId("External") },
            new HostRoute { Destination = Ipv4Prefix.Parse("10.80.5.0/24"), InterfaceId = AdapterId("Ethernet 2"), Metric = 256 },
            new HostRoute { Destination = Ipv4Prefix.Parse("10.10.0.0/16"), NextHop = A("192.168.100.4"), InterfaceId = AdapterId("lab1"), Metric = 256, IsSaved = true },
            new HostRoute { Destination = Ipv4Prefix.Parse("10.90.0.0/16"), InterfaceId = AdapterId("Woodgrove VPN"), Metric = 1 },
            new HostRoute { Destination = Ipv4Prefix.Parse("172.28.80.0/20"), InterfaceId = AdapterId("Default Switch"), Metric = 256 },
            new HostRoute { Destination = Ipv4Prefix.Parse("192.168.1.0/24"), InterfaceId = AdapterId("External"), Metric = 256 },
            new HostRoute { Destination = Ipv4Prefix.Parse("192.168.100.0/24"), InterfaceId = AdapterId("lab1"), Metric = 256 },
            // The VPN also brings the network that lab3 is planned for.
            new HostRoute { Destination = Ipv4Prefix.Parse("192.168.120.0/24"), InterfaceId = AdapterId("Woodgrove VPN"), Metric = 1 },
        ],
        NatNetworks = [new NatNetwork { Name = NatChange.SharedName, Range = Ipv4Prefix.Parse("192.168.100.0/24") }],
        PortMappings =
        [
            new PortMapping { NatName = NatChange.SharedName, ExternalPort = 8080, InternalAddress = A("192.168.100.87"), InternalPort = 80 },
            // No machine has this address.
            new PortMapping { NatName = NatChange.SharedName, ExternalPort = 8443, InternalAddress = A("192.168.100.45"), InternalPort = 443 },
        ],
        PortsInUse = [new HostPortInUse(PortProtocol.Tcp, default, 135), new HostPortInUse(PortProtocol.Tcp, default, 445), new HostPortInUse(PortProtocol.Tcp, default, 3389)],
        NameRules =
        [
            new NameRule
            {
                Id = "{" + SampleWorld.GuidFor("rule-contoso") + "}", Namespaces = NameRuleChange.NamespacesOf("contoso.com"),
                Servers = ["192.168.100.10"], DisplayName = "Lab Manager: contoso.com", Comment = NameRule.OwnComment,
            },
            new NameRule
            {
                Id = "{" + SampleWorld.GuidFor("rule-vpn") + "}", Namespaces = [".corp.woodgrove.example"],
                Servers = ["10.90.0.53"], DisplayName = "Woodgrove VPN",
            },
        ],
        SystemNetworks =
        [
            new SystemNetwork { Id = SwitchId("Default Switch"), Name = "Default Switch", Type = "ICS", Ranges = [Ipv4Prefix.Parse("172.28.80.0/20")] },
        ],
        Services =
        [
            new HostService(HostService.WinNat, HostServiceState.Running),
            new HostService(HostService.HostNetworkService, HostServiceState.Running),
            new HostService(HostService.ConnectionSharing, HostServiceState.Running),
            new HostService(HostService.DhcpServer, HostServiceState.NotInstalled),
        ],
        Connection = new ConnectionTest(Gateway: true, Dns: true),
        Peers =
        [
            // A server in another building: a route for all of 10.0.0.0/8 would take it away.
            new HostPeer { Address = A("10.60.4.12"), ServicePort = 443 },
            new HostPeer { Address = A("192.168.1.20"), ServicePort = 445 },
        ],
    };
}
