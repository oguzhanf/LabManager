using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using LabManager.Core.Models;
using LabManager.Core.Networking;

namespace LabManager.HyperV.Networking;

/// <summary>One MSFT_NetAdapter row.</summary>
internal sealed record AdapterRow(
    string Id, int Index, string Name, string Description, bool IsHidden, bool IsHardware, string Mac,
    int AdminStatus, int MediaState, long BitsPerSecond, int PhysicalMedium);

/// <summary>One MSFT_NetIPInterface row for IPv4.</summary>
internal sealed record IpInterfaceRow(int Index, string Name, bool UsesDhcp, bool Forwards, int Metric);

/// <summary>One MSFT_NetIPAddress row for IPv4.</summary>
internal sealed record AddressRow(int Index, string Address, int PrefixLength, int PrefixOrigin, int SuffixOrigin);

/// <summary>One MSFT_NetRoute row for IPv4, from the active or the persistent store.</summary>
internal sealed record RouteRow(string Destination, string NextHop, int Index, int Metric, bool IsSaved);

/// <summary>DNS client settings of one adapter, from MSFT_DNSClientServerAddress and MSFT_DNSClient.</summary>
internal sealed record DnsRow(int Index, string[] Servers, string Suffix, bool Registers);

/// <summary>One MSFT_NetNat row.</summary>
internal sealed record NatRow(string Name, string InternalPrefix, bool IsActive = true);

/// <summary>One MSFT_NetNatStaticMapping row.</summary>
internal sealed record MappingRow(
    string NatName, int Protocol, string ExternalAddress, int ExternalPort, string InternalAddress, int InternalPort,
    string RemotePrefix, bool IsActive = true);

/// <summary>One Msvm_VirtualEthernetSwitch row.</summary>
internal sealed record SwitchRow(string Id, string Name);

/// <summary>One Msvm_EthernetPortAllocationSettingData row, seen from the switch.</summary>
internal sealed record SwitchPortRow(string InstanceId, string Name, string Mac, string[]? HostResource);

/// <summary>One Msvm_InternalEthernetPort row (an adapter of the host) or Msvm_ExternalEthernetPort row (a physical one).</summary>
internal sealed record EthernetPortRow(string DeviceId, string Name, string Mac);

/// <summary>One name resolution rule in the registry.</summary>
internal sealed record NameRuleRow(
    string Id, string[] Namespaces, string Servers, string DisplayName, string Comment, bool ComesFromPolicy);

/// <summary>A scope of the DHCP server, as the script returns it. Texts are empty when an option is not set.</summary>
internal sealed record DhcpScopeRow(
    string ScopeId, string SubnetMask, string Name, string First, string Last, bool IsActive, string Router, string[] DnsServers, string DnsSuffix);

/// <param name="Adapters">The names of those on which the server answers.</param>
internal sealed record DhcpRows(DhcpScopeRow[] Scopes, string[] Adapters);

/// <summary>Everything that was read, as it came. A part that was not read or failed stays empty.</summary>
internal sealed class HostNetworkRows
{
    public IReadOnlyList<AdapterRow> Adapters { get; set; } = [];
    public IReadOnlyList<IpInterfaceRow> IpInterfaces { get; set; } = [];
    public IReadOnlyList<AddressRow> Addresses { get; set; } = [];
    public IReadOnlyList<DnsRow> Dns { get; set; } = [];

    /// <summary>Ids of the adapters whose DNS servers were set by hand.</summary>
    public IReadOnlyList<string> AdaptersWithOwnDnsServers { get; set; } = [];

    public IReadOnlyList<RouteRow> Routes { get; set; } = [];
    public IReadOnlyList<NatRow> Nats { get; set; } = [];
    public IReadOnlyList<MappingRow> Mappings { get; set; } = [];
    public IReadOnlyList<SwitchRow> Switches { get; set; } = [];
    public IReadOnlyList<SwitchPortRow> SwitchPorts { get; set; } = [];
    public IReadOnlyList<EthernetPortRow> HostPorts { get; set; } = [];
    public IReadOnlyList<EthernetPortRow> ExternalPorts { get; set; } = [];
    public IReadOnlyList<VlanRow> Vlans { get; set; } = [];
    public IReadOnlyList<NameRuleRow> NameRules { get; set; } = [];

    /// <summary>The network documents of the Host Compute Network API, as JSON.</summary>
    public IReadOnlyList<string> SystemNetworks { get; set; } = [];
}

/// <summary>
/// Turns rows into the picture of the host. It has no access to the host itself, so the rules can be tested with
/// recorded rows.
/// </summary>
internal static partial class HostNetworkAssembler
{
    private static readonly Ipv4Prefix Loopback = Ipv4Prefix.Parse("127.0.0.0/8");
    private static readonly Ipv4Prefix LinkLocal = Ipv4Prefix.Parse("169.254.0.0/16");

    /// <summary>Multicast, broadcast and link-local: Windows adds such routes to every adapter.</summary>
    private static readonly Ipv4Prefix[] NotNetworks =
        [Ipv4Prefix.Parse("224.0.0.0/4"), Ipv4Prefix.Parse("255.255.255.255/32"), LinkLocal];

    [GeneratedRegex("[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}", RegexOptions.IgnoreCase)]
    private static partial Regex GuidPattern();

    public static HostNetwork Assemble(HostNetworkRows rows)
    {
        var switches = Switches(rows);
        var interfaces = Interfaces(rows, switches);

        return new HostNetwork
        {
            Interfaces = interfaces,
            Switches = switches,
            Routes = Routes(rows, interfaces),
            NatNetworks = rows.Nats
                .Select(n => new NatNetwork { Name = n.Name, Range = Ipv4Prefix.TryParseHost(n.InternalPrefix, out _, out var range) ? range : null })
                .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            PortMappings = Mappings(rows, leftovers: false),
            LeftoverMappings = Mappings(rows, leftovers: true),
            NameRules = rows.NameRules.Select(ToNameRule)
                .OrderBy(r => r.Namespaces.FirstOrDefault(), StringComparer.OrdinalIgnoreCase).ToList(),
            SystemNetworks = SystemNetworks(rows, switches, interfaces),
            Problems = rows.SystemNetworks.Any(document => ParseSystemNetwork(document) is null)
                ? [new HostNetworkProblem(HostNetworkParts.SystemNetworks, "Windows described one of its networks in a form that this version of Lab Manager cannot read.")]
                : [],
        };
    }

    // ---- adapters of the host ----

    private static List<HostInterface> Interfaces(HostNetworkRows rows, IReadOnlyList<HostSwitch> switches)
    {
        var ip = rows.IpInterfaces.DistinctBy(i => i.Index).ToDictionary(i => i.Index);
        var dns = rows.Dns.DistinctBy(d => d.Index).ToDictionary(d => d.Index);
        var addresses = rows.Addresses.ToLookup(a => a.Index);
        var ports = FindPorts(rows, switches);

        // Windows hides dozens of adapters that are only parts of its own network stack. One that has an address,
        // such as the adapter of WSL, is of interest all the same.
        var result = rows.Adapters
            .Where(a => !a.IsHidden || ip.ContainsKey(a.Index))
            .Select(a => ToInterface(a, ip.GetValueOrDefault(a.Index), dns.GetValueOrDefault(a.Index), addresses[a.Index],
                ports.GetValueOrDefault(a.Id), rows))
            .ToList();

        // VPN connections have an IP interface but no adapter.
        var known = rows.Adapters.Select(a => a.Index).ToHashSet();
        result.AddRange(ip.Values
            .Where(i => !known.Contains(i.Index) && !addresses[i.Index].Any(IsLoopback))
            .Select(i => new HostInterface
            {
                Id = $"IP-INTERFACE-{i.Index}",
                Index = i.Index,
                Name = i.Name,
                Kind = HostInterfaceKind.Other,
                UsesDhcp = i.UsesDhcp,
                ForwardsPackets = i.Forwards,
                Metric = i.Metric,
                Addresses = ToAddresses(addresses[i.Index]),
                DnsServers = ToServers(dns.GetValueOrDefault(i.Index)),
                DnsSuffix = dns.GetValueOrDefault(i.Index)?.Suffix ?? "",
            }));

        return result.OrderBy(i => i.Kind).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsLoopback(AddressRow row) =>
        Ipv4Address.TryParse(row.Address, out var address) && Loopback.Contains(address);

    private static HostInterface ToInterface(
        AdapterRow adapter, IpInterfaceRow? ip, DnsRow? dns, IEnumerable<AddressRow> addresses, HostPort? port, HostNetworkRows rows) => new()
    {
        Id = adapter.Id,
        Index = adapter.Index,
        Name = adapter.Name,
        Description = adapter.Description,
        Kind = port is not null || adapter.Description.StartsWith("Hyper-V Virtual Ethernet Adapter", StringComparison.OrdinalIgnoreCase)
            ? HostInterfaceKind.Switch
            : adapter.IsHardware ? HostInterfaceKind.Physical : HostInterfaceKind.Other,
        MacAddress = NormalizeMac(adapter.Mac),
        IsEnabled = adapter.AdminStatus != 2,
        IsConnected = adapter.MediaState != 2,
        // Wireless LAN, wireless WAN and native 802.11.
        IsWireless = adapter.PhysicalMedium is 1 or 8 or 9,
        BitsPerSecond = adapter.BitsPerSecond,
        HasIpv4 = ip is not null,
        UsesDhcp = ip?.UsesDhcp ?? false,
        ForwardsPackets = ip?.Forwards ?? false,
        Metric = ip?.Metric ?? 0,
        Addresses = ToAddresses(addresses),
        DnsServers = ToServers(dns),
        HasOwnDnsServers = rows.AdaptersWithOwnDnsServers.Contains(adapter.Id, StringComparer.OrdinalIgnoreCase),
        DnsSuffix = dns?.Suffix ?? "",
        RegistersInDns = dns?.Registers ?? true,
        SwitchId = port?.SwitchId ?? "",
        PortName = port?.Name ?? "",
        VlanMode = port?.VlanMode ?? VlanMode.Untagged,
        VlanId = port?.VlanId ?? 0,
    };

    private static List<Ipv4Address> ToServers(DnsRow? dns) =>
        (dns?.Servers ?? []).Select(s => Ipv4Address.TryParse(s, out var server) ? server : (Ipv4Address?)null)
            .OfType<Ipv4Address>().ToList();

    private static List<InterfaceAddress> ToAddresses(IEnumerable<AddressRow> rows)
    {
        var result = new List<InterfaceAddress>();

        foreach (var row in rows)
        {
            if (row.PrefixLength is < 0 or > 32 || !Ipv4Address.TryParse(row.Address, out var address)) continue;

            result.Add(new InterfaceAddress(new Ipv4HostAddress(address, row.PrefixLength),
                LinkLocal.Contains(address) ? AddressOrigin.LinkLocal
                // 3 is Dhcp in both enumerations.
                : row.PrefixOrigin == 3 || row.SuffixOrigin == 3 ? AddressOrigin.Dhcp
                : AddressOrigin.Manual));
        }

        return result.OrderBy(a => a.Address.Address).ToList();
    }

    // ---- switches ----

    /// <summary>An adapter of the host as Hyper-V knows it.</summary>
    private sealed record HostPort(string Name, string SwitchId, VlanMode VlanMode, int VlanId);

    private static List<HostSwitch> Switches(HostNetworkRows rows)
    {
        var external = rows.ExternalPorts.DistinctBy(p => p.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(p => p.DeviceId, StringComparer.OrdinalIgnoreCase);

        var ports = rows.SwitchPorts
            .Where(p => p.HostResource is { Length: > 0 })
            .ToLookup(p => HyperVInventory.VmIdFromInstanceId(p.InstanceId) ?? "", StringComparer.OrdinalIgnoreCase);

        return rows.Switches
            .Select(s =>
            {
                var uplinks = ports[s.Id]
                    .Where(p => IsReferenceTo(p, "Msvm_ExternalEthernetPort"))
                    .Select(p => HyperVInventory.ExtractQuotedValue(p.HostResource![0], "DeviceID") ?? "")
                    .Select(device => new SwitchUplink(ExtractGuid(device), external.GetValueOrDefault(device)?.Name ?? ""))
                    .ToList();

                return new HostSwitch
                {
                    Id = s.Id.ToUpperInvariant(),
                    Name = s.Name,
                    Uplinks = uplinks,
                    // Hyper-V has no property for the type: it follows from what is connected to the switch.
                    Type = uplinks.Count > 0 ? SwitchType.External
                        : ports[s.Id].Any(IsHostPort) ? SwitchType.Internal
                        : SwitchType.Private,
                };
            })
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsReferenceTo(SwitchPortRow port, string className) =>
        port.HostResource![0].Contains($":{className}.", StringComparison.OrdinalIgnoreCase);

    /// <summary>A switch port of the host points at the host itself.</summary>
    private static bool IsHostPort(SwitchPortRow port) => IsReferenceTo(port, "Msvm_ComputerSystem");

    /// <summary>The switch and VLAN of every adapter of the host that is on a switch, by adapter id.</summary>
    private static Dictionary<string, HostPort> FindPorts(HostNetworkRows rows, IReadOnlyList<HostSwitch> switches)
    {
        var switchIds = switches.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var switchPorts = rows.SwitchPorts
            .Where(p => p.HostResource is { Length: > 0 } && IsHostPort(p)
                        && HyperVInventory.VmIdFromInstanceId(p.InstanceId) is { } owner && switchIds.Contains(owner))
            .ToList();

        var vlans = new Dictionary<string, VlanRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var vlan in rows.Vlans)
            if (NetworkAdapterAssembler.PortKey(vlan.InstanceId) is { } key) vlans[key] = vlan;

        var result = new Dictionary<string, HostPort>(StringComparer.OrdinalIgnoreCase);

        foreach (var port in rows.HostPorts)
        {
            // Two adapters of the host can have the same name on different switches. Their MAC addresses then tell
            // them apart. Without that the adapter is shown without a switch, because a guess could change the
            // wrong one later.
            var candidates = switchPorts.Where(p => string.Equals(p.Name, port.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count > 1)
                candidates = candidates.Where(p => NormalizeMac(p.Mac) is { Length: > 0 } mac && mac == NormalizeMac(port.Mac)).ToList();

            if (candidates is not [var found] || FindAdapter(rows, port) is not { } adapter) continue;

            var (mode, vlanId, _) = NetworkAdapterAssembler.MapVlan(
                NetworkAdapterAssembler.PortKey(found.InstanceId) is { } key ? vlans.GetValueOrDefault(key) : null);

            result[adapter.Id] = new HostPort(
                port.Name, HyperVInventory.VmIdFromInstanceId(found.InstanceId)!.ToUpperInvariant(), mode, vlanId);
        }

        return result;
    }

    /// <summary>The network adapter behind an adapter in Hyper-V: by id, else by MAC address, else by name.</summary>
    private static AdapterRow? FindAdapter(HostNetworkRows rows, EthernetPortRow port)
    {
        var id = ExtractGuid(port.DeviceId);
        if (rows.Adapters.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) is { } byId) return byId;

        var mac = NormalizeMac(port.Mac);
        var byMac = rows.Adapters.Where(a => !a.IsHardware && mac.Length > 0 && NormalizeMac(a.Mac) == mac).ToList();
        if (byMac is [var only]) return only;

        return rows.Adapters.FirstOrDefault(a => string.Equals(a.Name, $"vEthernet ({port.Name})", StringComparison.OrdinalIgnoreCase));
    }

    // ---- routes ----

    private static List<HostRoute> Routes(HostNetworkRows rows, IReadOnlyList<HostInterface> interfaces)
    {
        var byIndex = interfaces.DistinctBy(i => i.Index).ToDictionary(i => i.Index);
        var routes = new List<HostRoute>();

        foreach (var group in rows.Routes.GroupBy(r => (r.Destination, r.NextHop, r.Index)))
        {
            if (!byIndex.TryGetValue(group.Key.Index, out var adapter)
                || !Ipv4Prefix.TryParse(group.Key.Destination, out var destination)
                || !Ipv4Address.TryParse(group.Key.NextHop, out var hop)) continue;

            Ipv4Address? nextHop = hop == default ? null : hop;
            if (nextHop is null && IsHousekeeping(destination, adapter)) continue;

            routes.Add(new HostRoute
            {
                Destination = destination,
                NextHop = nextHop,
                InterfaceId = adapter.Id,
                Metric = group.OrderBy(r => r.IsSaved).First().Metric,
                IsActive = group.Any(r => !r.IsSaved),
                IsSaved = group.Any(r => r.IsSaved),
            });
        }

        return routes.OrderBy(r => r.Destination).ThenBy(r => r.Metric).ToList();
    }

    /// <summary>
    /// A route that Windows adds for every address: multicast, broadcast, and the address itself. They say nothing
    /// about the network.
    /// </summary>
    private static bool IsHousekeeping(Ipv4Prefix destination, HostInterface adapter) =>
        NotNetworks.Any(n => n.Contains(destination))
        || (destination.Length == 32 && adapter.Addresses.Any(a =>
            a.Address.Address == destination.Network || a.Address.Network.Last == destination.Network));

    // ---- NAT and name resolution ----

    private static List<PortMapping> Mappings(HostNetworkRows rows, bool leftovers) => rows.Mappings
        // While the NAT service is stopped, nothing is active. That says nothing about the mappings.
        .Where(m => leftovers == (!m.IsActive && !rows.Nats.Any(n => !n.IsActive && NatSettings.IsName(n.Name, m.NatName))))
        .Select(ToMapping).OfType<PortMapping>()
        .OrderBy(m => m.ExternalPort).ThenBy(m => m.Protocol).ToList();

    private static PortMapping? ToMapping(MappingRow row) =>
        Ipv4Address.TryParse(row.InternalAddress, out var inside)
            ? new PortMapping
            {
                NatName = row.NatName,
                // IP protocol numbers.
                Protocol = row.Protocol == 17 ? PortProtocol.Udp : PortProtocol.Tcp,
                ExternalAddress = Ipv4Address.TryParse(row.ExternalAddress, out var outside) ? outside : default,
                ExternalPort = row.ExternalPort,
                InternalAddress = inside,
                InternalPort = row.InternalPort == 0 ? row.ExternalPort : row.InternalPort,
                RemoteRange = Ipv4Prefix.TryParse(row.RemotePrefix, out var remote) ? remote : default,
            }
            : null;

    private static NameRule ToNameRule(NameRuleRow row) => new()
    {
        Id = row.Id,
        Namespaces = row.Namespaces.Where(n => n.Length > 0).ToList(),
        Servers = row.Servers.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        DisplayName = row.DisplayName,
        Comment = row.Comment,
        ComesFromPolicy = row.ComesFromPolicy,
    };

    // ---- networks of Windows features ----

    private static List<SystemNetwork> SystemNetworks(
        HostNetworkRows rows, IReadOnlyList<HostSwitch> switches, IReadOnlyList<HostInterface> interfaces)
    {
        var networks = rows.SystemNetworks.Select(ParseSystemNetwork).OfType<SystemNetwork>()
            .Where(n => !IsSwitchOfHyperV(n, rows, switches))
            // The short form that "docker network ls" shows.
            .Select(n => DockerIdPattern().IsMatch(n.Name) ? n with { Name = n.Name[..12] } : n).ToList();

        // Two switches have ids that are the same on every computer, so they are known even when Windows refuses to
        // list the networks of its features.
        foreach (var hostSwitch in switches)
            if (networks.All(n => !string.Equals(n.Id, hostSwitch.Id, StringComparison.OrdinalIgnoreCase))
                && SystemNetwork.FromWellKnownSwitch(hostSwitch.Id, hostSwitch.Name) is { } known)
                networks.Add(known);

        return networks
            .Select(n => n.Ranges.Count > 0 ? n : n with
            {
                Ranges = interfaces
                    .Where(i => string.Equals(i.SwitchId, n.Id, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(i => i.Addresses).Where(a => a.Origin != AddressOrigin.LinkLocal)
                    .Select(a => a.Address.Network).Distinct().ToList(),
            })
            .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Windows lists every switch of Hyper-V next to the networks of its features, with a range that it made up and
    /// nobody uses. Such an entry must not look like an owner, or nothing could change the switch of a lab.
    ///
    /// Containers can have networks of the same three types. What gives them away is a name from Docker, or an adapter
    /// that the Host Network Service put on the switch.
    /// </summary>
    private static bool IsSwitchOfHyperV(SystemNetwork network, HostNetworkRows rows, IReadOnlyList<HostSwitch> switches) =>
        // An external switch is "Transparent" here.
        network.Type is "Internal" or "Private" or "Transparent"
        && switches.Any(s => string.Equals(s.Id, network.Id, StringComparison.OrdinalIgnoreCase))
        && !DockerIdPattern().IsMatch(network.Name)
        && !rows.SwitchPorts.Any(p =>
            string.Equals(HyperVInventory.VmIdFromInstanceId(p.InstanceId), network.Id, StringComparison.OrdinalIgnoreCase)
            && (p.Name.StartsWith("Host Vnic", StringComparison.OrdinalIgnoreCase) || p.Name.StartsWith("Container NIC", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The name of a network that someone made with "docker network create".</summary>
    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.IgnoreCase)]
    private static partial Regex DockerIdPattern();

    /// <summary>Reads a network document in the HCN 2.x schema. Null when it is not one.</summary>
    internal static SystemNetwork? ParseSystemNetwork(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (Find(root, "ID") is not { } idValue || ExtractGuid(idValue.ToString()) is not { Length: > 0 } id) return null;

            var ranges = Items(Find(root, "Ipams"))
                .SelectMany(ipam => Items(Find(ipam, "Subnets")))
                .Select(subnet => Ipv4Prefix.TryParse(Find(subnet, "IpAddressPrefix")?.ToString(), out var range) ? range : (Ipv4Prefix?)null)
                .OfType<Ipv4Prefix>().Distinct().ToList();

            return new SystemNetwork
            {
                Id = id,
                Name = Find(root, "Name")?.ToString() is { Length: > 0 } name ? name : id,
                // Windows leaves out a value that is the default, and NAT is the default type.
                Type = Find(root, "Type")?.ToString() switch { null or "0" => "NAT", "1" => "ICS", "2" => "Transparent", var type => type },
                SwitchId = ExtractGuid(Find(Find(Find(root, "Health"), "Extra"), "SwitchGuid")?.ToString() ?? ""),
                Ranges = ranges,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? Find(JsonElement? element, string name)
    {
        if (element is not { ValueKind: JsonValueKind.Object } parent) return null;

        foreach (var property in parent.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;

        return null;
    }

    private static IEnumerable<JsonElement> Items(JsonElement? element) =>
        element is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    // ---- DHCP server ----

    internal static DhcpScope ToScope(DhcpScopeRow row) => new()
    {
        Network = Ipv4Prefix.Containing(Ipv4Address.Parse(row.ScopeId), BitOperations.PopCount(Ipv4Address.Parse(row.SubnetMask).Value)),
        Name = row.Name,
        First = Ipv4Address.Parse(row.First),
        Last = Ipv4Address.Parse(row.Last),
        IsActive = row.IsActive,
        Router = Ipv4Address.TryParse(row.Router, out var router) ? router : null,
        DnsServers = row.DnsServers.Select(Ipv4Address.Parse).ToList(),
        DnsSuffix = row.DnsSuffix,
    };

    // ---- text ----

    /// <summary>"Microsoft:{guid}" and "{guid}" as an upper-case GUID without braces, or empty.</summary>
    internal static string ExtractGuid(string text) => GuidPattern().Match(text).Value.ToUpperInvariant();

    private static string NormalizeMac(string mac)
    {
        var digits = new string(mac.Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant();
        return digits.All(d => d == '0') ? "" : digits;
    }
}
