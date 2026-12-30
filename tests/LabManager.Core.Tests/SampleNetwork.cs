using LabManager.Core.Inventory;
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

    /// <summary>An external switch on the adapter that connects the host. Hyper-V moves the address to the host's adapter on the switch.</summary>
    /// <param name="device">Empty for a switch whose adapter is gone.</param>
    public static HostNetwork WithExternalSwitch(this HostNetwork network, string name = "office", string device = "Contoso Ethernet")
    {
        var ethernet = network.Interfaces.Single(i => i.Name == "Ethernet");
        var hostSwitch = new HostSwitch { Id = IdOf("switch " + name), Name = name, Type = SwitchType.External, Uplinks = [new SwitchUplink(ethernet.Id, device)] };
        var onSwitch = Adapter($"vEthernet ({name})", null, HostInterfaceKind.Switch, index: 30) with
        {
            SwitchId = hostSwitch.Id, PortName = name, Addresses = ethernet.Addresses, UsesDhcp = ethernet.UsesDhcp, DnsServers = ethernet.DnsServers,
        };

        return network with
        {
            Switches = [.. network.Switches, hostSwitch],
            Interfaces = [.. network.Interfaces.Select(i => i.Id == ethernet.Id ? i with { HasIpv4 = false, UsesDhcp = false, Addresses = [], DnsServers = [] } : i), onSwitch],
            Routes = network.Routes.Select(r => r.InterfaceId == ethernet.Id ? r with { InterfaceId = onSwitch.Id } : r).ToList(),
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

    /// <summary>A lab whose network and switch have its name. The gateway of its machines is the first address.</summary>
    public static Lab Lab(string name, string range, params (string Name, string Address)[] machines) => new()
    {
        Name = name,
        DirectoryPath = $@"C:\Labs\{name}",
        Networks = [new VirtualNetworkDefinition { Name = name, SwitchType = "Internal", AddressSpace = range, UseNat = true }],
        Machines = machines.Select(m => new LabMachine
        {
            Name = m.Name,
            NetworkAdapters =
            [
                new LabNetworkAdapter
                {
                    SwitchName = name, SwitchType = "Internal", Ipv4Address = m.Address, Ipv4PrefixLength = P(range).Length, Ipv4Gateway = P(range).FirstUsable.ToString(),
                },
            ],
        }).ToList(),
    };

    /// <summary>The same networks and machines in the files of another lab.</summary>
    public static Lab Copy(Lab lab, string name, string? trustProblem = null) => new()
    {
        Name = name, DirectoryPath = $@"C:\Labs\{name}", Networks = lab.Networks, Machines = lab.Machines, TrustProblem = trustProblem,
    };

    /// <summary>The same lab in files that other people can change.</summary>
    public static Lab Untrusted(Lab lab, string? name = null) => Copy(lab, name ?? lab.Name, "Lab.xml can be written by Users.");

    /// <summary>
    /// A lab in Azure. Its network can have the name of a switch here, and the same addresses while nothing links the two.
    /// All its machines are domain controllers.
    /// </summary>
    public static Lab AzureLab(string network, string range, params (string Name, string Address)[] machines) => new()
    {
        Name = "azlab",
        DirectoryPath = @"C:\Labs\azlab",
        DefaultVirtualizationEngine = "Azure",
        Azure = new AzureLabSettings { SubscriptionId = "sub1", ResourceGroup = "azlab" },
        Networks = [new VirtualNetworkDefinition { Name = network, Platform = LabPlatform.Azure, SwitchType = "Internal", AddressSpace = range, UseNat = true }],
        Machines = machines.Select(m => new LabMachine
        {
            Name = m.Name,
            Platform = LabPlatform.Azure,
            DomainName = "azure.contoso.com",
            Roles = [new MachineRole { Name = "RootDC" }],
            NetworkAdapters =
            [
                new LabNetworkAdapter
                {
                    SwitchName = network, SwitchType = "Internal", Ipv4Address = m.Address, Ipv4PrefixLength = P(range).Length, Ipv4Gateway = P(range).FirstUsable.ToString(),
                },
            ],
        }).ToList(),
    };

    /// <summary>The labs with all their machines running, connected as defined: on this host, or in Azure.</summary>
    public static HostOverview Deployed(params Lab[] labs)
    {
        var here = labs.SelectMany(l => l.Machines).Where(m => m.Platform == LabPlatform.HyperV).Select(m => new HostVirtualMachine
        {
            Id = IdOf(m.Name), Name = m.Name, State = VmState.Running,
            NetworkAdapters = m.NetworkAdapters.Select(a => new HostNetworkAdapter { Id = $"{m.Name}-nic", Name = "nic", SwitchId = IdOf("switch " + a.SwitchName), SwitchName = a.SwitchName }).ToList(),
        }).ToList();

        var inAzure = labs.SelectMany(l => l.Machines.Where(m => m.Platform == LabPlatform.Azure), (l, m) => new AzureMachine
        {
            Id = $"{l.ScopeOf(m)}/providers/Microsoft.Compute/virtualMachines/{m.Name}", Name = m.Name, SubscriptionId = "sub1", ResourceGroup = "azlab",
            Location = "westeurope", State = VmState.Running, PrivateAddress = m.NetworkAdapters[0].Ipv4Address,
        }).ToList();

        return LabInventoryBuilder.Build(labs, here, azure: new AzureMachineView { SubscriptionId = "sub1", Machines = inAzure, ResourceGroups = ["azlab"] });
    }
}
