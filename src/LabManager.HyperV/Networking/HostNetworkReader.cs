using System.Collections.Concurrent;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using Microsoft.Win32;

namespace LabManager.HyperV.Networking;

/// <summary>
/// Reads the networking of this host from WMI, the registry and the Host Compute Network API.
///
/// Going to WMI directly takes a fraction of a second. The PowerShell modules for the same data take several
/// seconds each to load.
/// </summary>
/// <param name="inventory">Reads the virtual machines, when they are asked for.</param>
/// <param name="connection">Tests whether the host's own network answers, when that is asked for.</param>
/// <param name="runner">Asks the DHCP server, which only its PowerShell module can do.</param>
public sealed class HostNetworkReader(
    IHyperVInventory inventory, IHostConnection? connection = null, IHyperVProcessRunner? runner = null) : IHostNetworkReader
{
    private readonly IHostConnection _connection = connection ?? new HostConnection();
    private readonly IHyperVProcessRunner _runner = runner ?? new PowerShellProcessRunner();

    private const string Network = @"root\StandardCimv2";
    private const string HyperV = @"root\virtualization\v2";

    private const string LocalNameRules = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig";
    private const string PolicyNameRules = @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig";

    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(20);

    private static readonly string[] ServiceNames =
        [HostService.WinNat, HostService.HostNetworkService, HostService.ConnectionSharing, HostService.DhcpServer];

    public async Task<HostNetwork> ReadAsync(HostNetworkParts parts, CancellationToken cancellationToken = default)
    {
        // Routes and switches are tied to adapters.
        if ((parts & (HostNetworkParts.Routes | HostNetworkParts.Switches)) != 0) parts |= HostNetworkParts.Adapters;

        // A container network is found through the host's address in its range, and so is its switch.
        if ((parts & HostNetworkParts.SystemNetworks) != 0) parts |= HostNetworkParts.Switches | HostNetworkParts.Adapters;

        // The router and the DNS servers to test.
        if ((parts & HostNetworkParts.Connection) != 0) parts |= HostNetworkParts.Routes | HostNetworkParts.Adapters;

        var rows = new HostNetworkRows();
        var problems = new ConcurrentBag<HostNetworkProblem>();
        IReadOnlyList<HostPortInUse> ports = [];
        IReadOnlyList<HostPeer> peers = [];
        IReadOnlyList<HostService> services = [];
        IReadOnlyList<HostVirtualMachine> machines = [];
        DhcpRows dhcp = new([], []);
        var platform = ReadPlatform();

        Task ReadPart(HostNetworkParts part, string what, Action read) => (parts & part) == 0
            ? Task.CompletedTask
            : Task.Run(() =>
            {
                try
                {
                    read();
                }
                catch (Exception ex)
                {
                    problems.Add(new HostNetworkProblem(part, $"{what} could not be read: {ex.Message.Trim()}"));
                }
            }, CancellationToken.None);

        await Task.WhenAll(
                ReadPart(HostNetworkParts.Adapters, "The network adapters", () => ReadAdapters(rows)),
                ReadPart(HostNetworkParts.Switches, "The virtual switches", () => ReadSwitches(rows)),
                ReadPart(HostNetworkParts.Routes, "The routes", () => ReadRoutes(rows)),
                ReadPart(HostNetworkParts.Nat, "The NAT networks", () => { ports = ReadPortsInUse(); ReadNat(rows); }),
                ReadPart(HostNetworkParts.NameRules, "The name resolution rules", () => ReadNameRules(rows)),
                ReadPart(HostNetworkParts.SystemNetworks, "The networks of Windows features", () => ReadSystemNetworks(rows)),
                ReadPart(HostNetworkParts.Services, "The network services", () => services = ServiceNames.Select(ServiceStates.Read).ToList()),
                ReadPart(HostNetworkParts.Dhcp, "The DHCP server", () => dhcp = ReadDhcp(platform)),
                ReadPart(HostNetworkParts.Peers, "The open connections", () => peers = ReadPeers()),
                ReadPart(HostNetworkParts.Machines, "The virtual machines", () => machines = inventory.GetVirtualMachines()))
            .WaitAsync(cancellationToken);

        var network = HostNetworkAssembler.Assemble(rows) with { Platform = platform };

        return network with
        {
            ReadAt = DateTimeOffset.Now,
            Parts = parts,
            NameRulesComeFromPolicy = KeyExists(PolicyNameRules),
            PortsInUse = ports,
            Peers = peers,
            KnowsRemoteUser = !network.Platform.IsRemoteSession || (peers.Any(p => p.IsRemoteDesktop) && RemoteSession.UsesTheRemoteDesktopPort()),
            Connection = (parts & HostNetworkParts.Connection) == 0 ? null : await _connection.TestAsync(network, cancellationToken),
            Services = services,
            DhcpScopes = dhcp.Scopes.Select(HostNetworkAssembler.ToScope).ToList(),
            DhcpAdapters = dhcp.Adapters,
            Machines = machines,
            Problems = [.. problems.OrderBy(p => p.Part), .. network.Problems],
        };
    }

    // ---- adapters ----

    private static void ReadAdapters(HostNetworkRows rows)
    {
        rows.Adapters = Query(Network, "SELECT * FROM MSFT_NetAdapter", ("IncludeHidden", true), a => new AdapterRow(
            HostNetworkAssembler.ExtractGuid(Text(a, "InterfaceGuid")), Number(a, "InterfaceIndex"), Text(a, "Name"),
            Text(a, "InterfaceDescription"), Flag(a, "Hidden"), Flag(a, "HardwareInterface"), Text(a, "PermanentAddress"),
            Number(a, "InterfaceAdminStatus"), Number(a, "MediaConnectState"), Speed(a, "TransmitLinkSpeed"),
            Number(a, "NdisPhysicalMedium")));

        rows.IpInterfaces = Query(Network, "SELECT * FROM MSFT_NetIPInterface WHERE AddressFamily=2", null, i => new IpInterfaceRow(
            Number(i, "InterfaceIndex"), Text(i, "InterfaceAlias"), Number(i, "Dhcp") == 1, Number(i, "Forwarding") == 1,
            Number(i, "InterfaceMetric")));

        rows.Addresses = Query(Network, "SELECT * FROM MSFT_NetIPAddress WHERE AddressFamily=2", null, a => new AddressRow(
            Number(a, "InterfaceIndex"), Text(a, "IPAddress"), Number(a, "PrefixLength"), Number(a, "PrefixOrigin"),
            Number(a, "SuffixOrigin")));

        var settings = Query(Network, "SELECT * FROM MSFT_DNSClient", null, d =>
                (Index: Number(d, "InterfaceIndex"), Suffix: Text(d, "ConnectionSpecificSuffix"), Registers: Flag(d, "RegisterThisConnectionsAddress")))
            .DistinctBy(d => d.Index).ToDictionary(d => d.Index);

        rows.Dns = Query(Network, "SELECT * FROM MSFT_DNSClientServerAddress WHERE AddressFamily=2", null, d =>
        {
            var index = Number(d, "InterfaceIndex");
            var other = settings.GetValueOrDefault(index);
            return new DnsRow(index, d["ServerAddresses"] as string[] ?? [], other.Suffix ?? "", other.Registers);
        });

        rows.AdaptersWithOwnDnsServers = ReadAdaptersWithOwnDnsServers();
    }

    /// <summary>Only the registry tells servers that someone set apart from those that came from DHCP.</summary>
    private static List<string> ReadAdaptersWithOwnDnsServers()
    {
        using var interfaces = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces");
        var result = new List<string>();

        foreach (var name in interfaces?.GetSubKeyNames() ?? [])
        {
            using var settings = interfaces!.OpenSubKey(name);
            if (settings?.GetValue("NameServer") is string { Length: > 0 }) result.Add(HostNetworkAssembler.ExtractGuid(name));
        }

        return result;
    }

    // ---- switches ----

    private static void ReadSwitches(HostNetworkRows rows)
    {
        rows.Switches = Query(HyperV, "SELECT Name, ElementName FROM Msvm_VirtualEthernetSwitch", null,
            s => new SwitchRow(Text(s, "Name"), Text(s, "ElementName")));

        // Without the rights to see switches, Hyper-V answers with an empty list instead of an error. The driver's
        // own list of switches shows the difference.
        if (rows.Switches.Count == 0 && CountSubKeys(@"SYSTEM\CurrentControlSet\Services\vmsmp\Parameters\SwitchList") > 0)
            throw new UnauthorizedAccessException("Hyper-V shows them only to an administrator.");

        if (rows.Switches.Count == 0) return;

        rows.SwitchPorts = Query(HyperV, "SELECT InstanceID, ElementName, HostResource FROM Msvm_EthernetPortAllocationSettingData", null,
            p => new SwitchPortRow(Text(p, "InstanceID"), Text(p, "ElementName"), p["HostResource"] as string[]));

        rows.HostPorts = Query(HyperV, "SELECT DeviceID, ElementName FROM Msvm_InternalEthernetPort", null, ToPort);
        rows.ExternalPorts = Query(HyperV, "SELECT DeviceID, ElementName FROM Msvm_ExternalEthernetPort", null, ToPort);
        rows.SwitchConnections = Query(HyperV, "SELECT Antecedent, Dependent FROM Msvm_ActiveConnection", null,
            c => new SwitchConnectionRow(Text(c, "Antecedent"), Text(c, "Dependent")));

        rows.Vlans = Query(HyperV, "SELECT InstanceID, OperationMode, AccessVlanId, NativeVlanId FROM Msvm_EthernetSwitchPortVlanSettingData", null,
            v => new VlanRow(Text(v, "InstanceID"), Number(v, "OperationMode"), Number(v, "AccessVlanId"), Number(v, "NativeVlanId"), ""));
    }

    private static EthernetPortRow ToPort(ManagementBaseObject port) =>
        new(Text(port, "DeviceID"), Text(port, "ElementName"));

    // ---- routes, NAT and name rules ----

    private static void ReadRoutes(HostNetworkRows rows)
    {
        List<RouteRow> Read(string store) => Query(Network, "SELECT * FROM MSFT_NetRoute WHERE AddressFamily=2", ("PolicyStore", store),
            r => new RouteRow(Text(r, "DestinationPrefix"), Text(r, "NextHop"), Number(r, "InterfaceIndex"), Number(r, "RouteMetric"),
                store == "PersistentStore"));

        rows.Routes = [.. Read("ActiveStore"), .. Read("PersistentStore")];
    }

    private static void ReadNat(HostNetworkRows rows)
    {
        rows.Nats = Query(Network, "SELECT * FROM MSFT_NetNat", null,
            n => new NatRow(Text(n, "Name"), Text(n, "InternalIPInterfaceAddressPrefix"), Flag(n, "Active")));

        // An empty answer only counts when it comes from an administrator.
        if (rows.Nats.Count == 0 && !Environment.IsPrivilegedProcess)
            throw new UnauthorizedAccessException("Windows shows them only to an administrator.");

        rows.Mappings = Query(Network, "SELECT * FROM MSFT_NetNatStaticMapping", null, m => new MappingRow(
            Text(m, "NatName"), Number(m, "Protocol"), Text(m, "ExternalIPAddress"), Number(m, "ExternalPort"),
            Text(m, "InternalIPAddress"), Number(m, "InternalPort"), Text(m, "RemoteExternalIPAddressPrefix"), Flag(m, "Active")));
    }

    private static List<HostPortInUse> ReadPortsInUse()
    {
        static IEnumerable<HostPortInUse> Convert(PortProtocol protocol, IEnumerable<IPEndPoint> endpoints) => endpoints
            .Where(e => e.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(e.Address))
            .Select(e => new HostPortInUse(protocol, Ipv4Address.Parse(e.Address.ToString()), e.Port));

        var properties = IPGlobalProperties.GetIPGlobalProperties();
        return [.. Convert(PortProtocol.Tcp, properties.GetActiveTcpListeners()), .. Convert(PortProtocol.Udp, properties.GetActiveUdpListeners())];
    }

    private DhcpRows ReadDhcp(HostPlatform platform)
    {
        var none = new DhcpRows([], []);
        if (!platform.IsServer || ServiceStates.Read(HostService.DhcpServer).State == HostServiceState.NotInstalled) return none;

        var output = _runner.RunAsync(
            new HyperVInvocation("ReadDhcp", NetworkScripts.Compose(NetworkScripts.ReadDhcp), "{}", TimeSpan.FromMinutes(1)), CancellationToken.None).GetAwaiter().GetResult();

        var result = HyperVOperationResult.FromOutput("ReadDhcp", output);
        return result.Success ? result.GetData<DhcpRows>() ?? none : throw new InvalidOperationException(result.Error);
    }

    // ---- open connections ----

    private static List<HostPeer> ReadPeers()
    {
        var properties = IPGlobalProperties.GetIPGlobalProperties();
        var listening = properties.GetActiveTcpListeners().Select(l => l.Port).ToHashSet();

        return ToPeers(properties.GetActiveTcpConnections()
            .Where(c => c.State == TcpState.Established)
            .Select(c => (c.LocalEndPoint, c.RemoteEndPoint)), listening, RemoteSession.Port);
    }

    /// <param name="listening">The ports of this host that others connect to.</param>
    internal static List<HostPeer> ToPeers(
        IEnumerable<(IPEndPoint Local, IPEndPoint Remote)> connections, IReadOnlySet<int> listening, int remoteDesktopPort) =>
        connections
            .Where(c => c.Remote.AddressFamily == AddressFamily.InterNetwork && !c.Remote.Address.Equals(c.Local.Address) && !IPAddress.IsLoopback(c.Remote.Address))
            .Select(c => new HostPeer
            {
                Address = Ipv4Address.Parse(c.Remote.Address.ToString()),
                ServicePort = listening.Contains(c.Local.Port) ? null : c.Remote.Port,
                IsRemoteDesktop = c.Local.Port == remoteDesktopPort,
            })
            .Distinct().OrderBy(p => p.Address).ToList();

    private static void ReadNameRules(HostNetworkRows rows)
    {
        static List<NameRuleRow> Read(string path, bool fromPolicy)
        {
            using var rules = Registry.LocalMachine.OpenSubKey(path);
            var result = new List<NameRuleRow>();

            foreach (var id in rules?.GetSubKeyNames() ?? [])
            {
                using var rule = rules!.OpenSubKey(id);
                if (rule is null) continue;

                result.Add(new NameRuleRow(id, rule.GetValue("Name") as string[] ?? [], rule.GetValue("GenericDNSServers") as string ?? "",
                    rule.GetValue("DisplayName") as string ?? "", rule.GetValue("Comment") as string ?? "", fromPolicy));
            }

            return result;
        }

        rows.NameRules = [.. Read(LocalNameRules, fromPolicy: false), .. Read(PolicyNameRules, fromPolicy: true)];
    }

    // ---- networks of Windows features ----

    private static void ReadSystemNetworks(HostNetworkRows rows)
    {
        // Without the service there are no such networks. When it is only stopped, they exist but cannot be listed.
        if (ServiceStates.Read(HostService.HostNetworkService).State == HostServiceState.NotInstalled) return;

        try
        {
            rows.SystemNetworks = HostComputeNetworks.ReadDocuments();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new NotSupportedException("This version of Windows does not list them.", ex);
        }
    }

    // ---- the computer ----

    private static HostPlatform ReadPlatform()
    {
        using var product = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ProductOptions");
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");

        var model = $"{bios?.GetValue("SystemManufacturer")} {bios?.GetValue("SystemProductName")}";
        string[] virtualModels = ["Virtual Machine", "VMware", "VirtualBox", "QEMU", "KVM", "Xen", "Amazon EC2", "Google Compute Engine"];

        return new HostPlatform
        {
            // "WinNT" is a client, "ServerNT" and "LanmanNT" are servers.
            IsServer = product?.GetValue("ProductType") is string type && type != "WinNT",
            IsVirtualMachine = virtualModels.Any(m => model.Contains(m, StringComparison.OrdinalIgnoreCase)),
            IsRemoteSession = RemoteSession.IsActive,
            DomainName = IPGlobalProperties.GetIPGlobalProperties().DomainName,
        };
    }

    private static bool KeyExists(string path)
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key is not null;
    }

    private static int CountSubKeys(string path)
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key?.SubKeyCount ?? 0;
    }

    // ---- WMI ----

    private static List<T> Query<T>(
        string scope, string query, (string Name, object Value)? option, Func<ManagementBaseObject, T> read)
    {
        using var searcher = new ManagementObjectSearcher(new ManagementScope($@"\\.\{scope}"), new ObjectQuery(query))
        {
            Options = { ReturnImmediately = true, Rewindable = false, Timeout = QueryTimeout },
        };
        if (option is { } o) searcher.Options.Context.Add(o.Name, o.Value);

        using var found = searcher.Get();
        var result = new List<T>();

        foreach (var item in found)
            using (item)
                result.Add(read(item));

        return result;
    }

    private static string Text(ManagementBaseObject item, string property) => item[property] as string ?? "";

    private static bool Flag(ManagementBaseObject item, string property) => item[property] is true;

    private static int Number(ManagementBaseObject item, string property) =>
        item[property] is { } value ? unchecked((int)Convert.ToInt64(value)) : 0;

    /// <summary>Windows reports the largest possible number for an adapter that is not connected.</summary>
    private static long Speed(ManagementBaseObject item, string property) =>
        item[property] is ulong value and < long.MaxValue ? (long)value : 0;
}
