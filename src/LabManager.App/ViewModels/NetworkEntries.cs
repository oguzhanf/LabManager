using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Models;
using LabManager.Core.Networking;

namespace LabManager.App.ViewModels;

/// <summary>One tab of the Networks page.</summary>
/// <param name="Parts">What has to be known for it. Otherwise the tab says what is missing.</param>
/// <param name="Others">The heading above what Lab Manager leaves alone.</param>
/// <param name="Empty">What the tab says when it has no row, and what that means.</param>
internal sealed record NetworkTab(
    string Title, HostNetworkParts Parts, string Others, (string Title, string Message) Empty,
    Func<NetworkState, NetworkActions, IEnumerable<NetworkEntry>> List)
{
    /// <summary>What an empty tab offers.</summary>
    public Func<NetworkActions, HostNetwork, ResourceAction?>? Create { get; init; }

    /// <summary>Why this host can have no such thing, or null when it can.</summary>
    public Func<HostNetwork, string?>? FindObstacle { get; init; }
}

/// <summary>Turns the networks of this host into rows.</summary>
internal static class NetworkEntries
{
    /// <summary>How the keys of rows start. Another key names something of another feature.</summary>
    public static IReadOnlySet<string> Keys { get; } = new HashSet<string> { "switch", "system", "nat", "port", "adapter", "route", "name", "dhcp" };

    public static IReadOnlyList<NetworkTab> Tabs { get; } =
    [
        new("Switches", HostNetworkParts.Switches, "Of Windows, WSL and containers",
            ("No virtual switch yet", "A lab creates its own. For machines without a lab, create a network."), Switches)
        {
            Create = (actions, now) => actions.FindNew("network", now),
        },
        new("NAT", HostNetworkParts.Nat, "Of Windows, WSL and containers",
            ("No NAT network", "Machines on internal switches reach only each other and this host. A new network brings NAT with it, and a lab that needs it shows up in Network health."), Nat),
        new("This host", HostNetworkParts.Adapters, "VPN connections, WSL and containers", ("No network adapter", ""), Adapters),
        new("Routes", HostNetworkParts.Routes, "From Windows, DHCP and VPN connections", ("No routes", "This host reaches only the networks it is in."), Routes)
        {
            Create = (actions, now) => actions.FindNew("route", now),
        },
        new("Names", HostNetworkParts.NameRules, "Of other programs and Group Policy",
            ("No name rules", "A rule sends the names of one domain to its own DNS servers. This host then finds the machines of a lab by name."), Names)
        {
            Create = (actions, now) => actions.FindNew("name", now),
        },
        new("DHCP", HostNetworkParts.Dhcp, "",
            ("This host gives out no addresses", "The machines of a lab have fixed addresses. For other machines, give out addresses on their switch."), Dhcp)
        {
            Create = (actions, now) => actions.FindNew("dhcp", now),
            FindObstacle = HostNetworkPlanner.FindDhcpObstacle,
        },
    ];

    private static IReadOnlyList<NetworkFinding> About(NetworkState state, params IReadOnlyList<string> keys) =>
        state.Findings.Where(f => f.About.Intersect(keys, StringComparer.OrdinalIgnoreCase).Any()).ToList();

    /// <summary>The worst of what is wrong, or else what the caller has to say.</summary>
    private static StatusLook? LookOf(IReadOnlyList<NetworkFinding> findings, StatusLook? otherwise = null) =>
        findings.Any(f => f.Severity == FindingSeverity.Problem) ? new(StatusKind.Critical, "Problem")
        : findings.Any(f => f.Severity == FindingSeverity.Warning) ? new(StatusKind.Caution, "Warning")
        : otherwise;

    private static string List(IEnumerable<string> parts, string none = "None") => string.Join(", ", parts) is { Length: > 0 } text ? text : none;

    private static string Parts(params string[] parts) => string.Join("  ·  ", parts.Where(p => p.Length > 0));

    private static string Describe(InterfaceAddress address) => address.Address + (address.Origin == AddressOrigin.LinkLocal ? " (made up by Windows)" : "");

    private static string For(string type, IReadOnlyList<string> labs) => labs.Count == 0 ? type : $"{type}, for {List(labs)}";

    // ---- switches ----

    private static IEnumerable<NetworkEntry> Switches(NetworkState state, NetworkActions actions) =>
        [.. OnHost(state, actions), .. WithoutSwitch(state.Overview.Network), .. OnlyDefined(state)];

    private static IEnumerable<NetworkEntry> OnHost(NetworkState state, NetworkActions actions)
    {
        var view = state.Overview;
        var now = view.Network;

        return now.Switches.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).Select(s =>
        {
            var owner = now.FindOwner(s);
            IReadOnlyList<string> keys = owner is null ? [HostAddresses.SwitchKey(s.Name)] : [HostAddresses.SwitchKey(s.Name), $"system:{owner.Id}"];
            var labs = view.LabNetworksOn(s.Name).Select(l => l.Lab.Name).Distinct().ToList();
            var machines = view.MachinesOn(s).Select(m => m.Name).ToList();
            var ranges = view.RangesOn(s);
            var own = now.AdaptersOn(s).ToList();
            var uplinks = s.Uplinks.Select(u => now.FindInterface(u.InterfaceId)?.Name ?? "an adapter that is gone").ToList();
            var findings = About(state, keys);

            var adapters = view.MachinesOn(s).SelectMany(m => m.Host!.NetworkAdapters).Where(a => string.Equals(a.SwitchId, s.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            var vlans = adapters.Where(a => a.VlanMode == VlanMode.Access).Select(a => a.VlanId).Distinct().Order().Select(v => v.ToString())
                .Concat(adapters.Any(a => a.VlanMode == VlanMode.Trunk) ? ["several on one adapter"] : Array.Empty<string>()).ToList();

            return new NetworkEntry
            {
                Id = $"switch:{s.Id}",
                Keys = keys,
                Kind = "Virtual switch",
                Glyph = "\uE968",
                Title = s.Name,
                Subtitle = For(s.Type.ToString(), labs),
                Address = string.Join(", ", ranges),
                Note = Parts(!view.Host.HostStateKnown ? "Machines not known" : machines.Count == 0 ? "No machine" : Format.Count(machines.Count, "machine"), uplinks.Count > 0 ? List(uplinks) : "", view.FindNat(s) is not null ? "NAT" : ""),
                Look = LookOf(findings),
                Lock = now.FindLock(s),
                Findings = findings,
                Machines = machines,
                Facts =
                [
                    new("Connects", s.Type switch
                    {
                        SwitchType.Internal => "Machines with each other and with this host",
                        SwitchType.External => "Machines with the physical network",
                        _ => "Machines with each other only",
                    }),
                    .. s.Type == SwitchType.External ? [new Fact("Physical adapter", List(uplinks))] : Array.Empty<Fact>(),
                    new("This host", !now.Knows(HostNetworkParts.Adapters) ? "Not known" : own.Count == 0 ? "Not on this switch" : List(own.SelectMany(i => i.Addresses).Select(Describe), "No address"), IsCode: own.Count > 0),
                    new("NAT", view.FindNat(s) is { } nat ? $"{nat.Name}, {nat.Range}" : now.Knows(HostNetworkParts.Nat) ? "None" : "Not known"),
                    new("Labs", List(labs)),
                    .. owner is not null ? [new Fact("Belongs to", owner.Title)] : Array.Empty<Fact>(),
                    .. vlans.Count > 0 ? [new Fact("VLANs of machines", List(vlans))] : Array.Empty<Fact>(),
                    new("Id", s.Id, IsCode: true),
                ],
                Actions = actions.For(s, view, findings),
            };
        });
    }

    /// <summary>Networks of Windows features whose switch Hyper-V does not show, which is usual for WSL.</summary>
    private static IEnumerable<NetworkEntry> WithoutSwitch(HostNetwork now) =>
        now.SystemNetworks.Where(n => now.Switches.All(s => now.FindOwner(s)?.Id != n.Id)).Select(n => new NetworkEntry
        {
            Id = $"system:{n.Id}",
            Keys = [$"system:{n.Id}"],
            Kind = "Network of Windows",
            Glyph = "\uE968",
            Title = n.Name,
            Subtitle = char.ToUpperInvariant(n.Title[0]) + n.Title[1..],
            Address = List(n.Ranges.Select(r => r.ToString()), "Range not known"),
            Note = n.Type,
            Lock = $"This network belongs to {n.Title}. Lab Manager does not change it.",
            Facts =
            [
                new("Belongs to", n.Title),
                new("Range", List(n.Ranges.Select(r => r.ToString()), "Not known"), IsCode: true),
                new("Way to others", n.Type.Length > 0 ? n.Type : "Not known"),
                new("Id", n.Id, IsCode: true),
            ],
        });

    /// <summary>Networks that a lab defines and that have no switch here, because the lab is not deployed or the switch was deleted.</summary>
    private static IEnumerable<NetworkEntry> OnlyDefined(NetworkState state)
    {
        var view = state.Overview;
        if (!view.Network.Knows(HostNetworkParts.Switches)) return [];

        var names = view.Network.Switches.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return view.LabNetworks.Where(n => !names.Contains(n.SwitchName)).GroupBy(n => n.SwitchName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).Select(g =>
            {
                var labs = g.Select(n => n.Lab.Name).Distinct().ToList();
                var ranges = List(g.Select(n => n.Range).OfType<Ipv4Prefix>().Distinct().Select(r => r.ToString()), "No range");
                var findings = About(state, HostAddresses.SwitchKey(g.Key));

                return new NetworkEntry
                {
                    Id = $"defined:{g.Key}",
                    Keys = [HostAddresses.SwitchKey(g.Key)],
                    Kind = "Network of a lab",
                    Glyph = "\uE968",
                    Title = g.Key,
                    Subtitle = For(g.First().Definition.SwitchType, labs),
                    Address = ranges,
                    Note = "The switch comes with the deployment",
                    Look = LookOf(findings, new(StatusKind.Neutral, "Not on this host")),
                    Group = "Defined by labs, not on this host",
                    Findings = findings,
                    Facts =
                    [
                        new("Labs", List(labs)),
                        new("Range", ranges, IsCode: true),
                        new("Type", g.First().Definition.SwitchType),
                        new("NAT", g.Any(n => n.Definition.UseNat) ? "The lab asks for it" : "The lab does not ask for it"),
                    ],
                    Actions = new ResourceActions(null, labs.Select(l => ResourceAction.OpenPage($"Open {l}", "\uE821", "LabDetail", l)).ToList()),
                };
            });
    }

    // ---- NAT ----

    private static IEnumerable<NetworkEntry> Nat(NetworkState state, NetworkActions actions)
    {
        var view = state.Overview;
        var now = view.Network;
        var knowsSwitches = now.Knows(HostNetworkParts.Switches | HostNetworkParts.Adapters);

        foreach (var nat in now.NatNetworks)
        {
            var key = $"nat:{nat.Name}";
            var behind = view.SwitchesBehind(nat);
            var ports = now.PortMappings.Where(m => string.Equals(m.NatName, nat.Name, StringComparison.OrdinalIgnoreCase)).OrderBy(m => m.ExternalPort).ToList();
            var findings = About(state, key);
            var locked = now.FindLock(nat);

            yield return new NetworkEntry
            {
                Id = key,
                Keys = [key],
                Kind = "NAT network",
                Glyph = "\uE8AB",
                Title = nat.Name,
                Subtitle = "NAT network",
                Address = nat.Range?.ToString() ?? "Range not known",
                Note = behind.Count > 0 ? $"Behind it: {List(behind.Select(s => s.Name))}" : knowsSwitches ? "No switch behind it" : "",
                Look = LookOf(findings),
                Lock = locked,
                Findings = findings,
                Machines = behind.SelectMany(view.MachinesOn).Select(m => m.Name).Distinct().ToList(),
                Facts =
                [
                    new("Range", nat.Range?.ToString() ?? "Not known", IsCode: true),
                    new("Switches", List(behind.Select(s => s.Name), knowsSwitches ? "None" : "Not known")),
                    new("Port mappings", ports.Count == 0 ? "None" : List(ports.Select(PortMappingChange.Describe))),
                    new("Good to know", "Windows supports one NAT network. All labs share it, so its range covers them all."),
                ],
                Actions = actions.For(nat, view, findings),
            };

            foreach (var port in ports)
            {
                var name = PortMappingChange.Describe(port);
                var machine = view.FindMachine(port.InternalAddress);
                var about = About(state, $"port:{name}");

                yield return new NetworkEntry
                {
                    Id = $"port:{nat.Name}/{name}/{port.RemoteRange}",
                    Keys = [$"port:{name}"],
                    Kind = "Port mapping",
                    Glyph = "\uE71B",
                    Title = name,
                    Subtitle = "Port of this host",
                    Address = $"{port.InternalAddress}:{port.InternalPort}",
                    Note = Parts(machine?.Name ?? "", port.RemoteRange.Length == 0 ? "" : $"Only from {port.RemoteRange}"),
                    Look = LookOf(about),
                    Lock = locked,
                    Findings = about,
                    Machines = machine is null ? [] : [machine.Name],
                    Facts =
                    [
                        new("Listens on", port.ExternalAddress == default ? "Every address of this host" : port.ExternalAddress.ToString()),
                        new("Port", $"{port.ExternalPort}, {port.Protocol.ToString().ToUpperInvariant()}"),
                        new("Goes to", $"{port.InternalAddress}:{port.InternalPort}", IsCode: true),
                        new("Who can connect", port.RemoteRange.Length == 0 ? "Everyone who reaches this host" : port.RemoteRange.ToString()),
                        new("Good to know", "This host itself cannot use the mapped port. From here, use the address of the machine."),
                    ],
                    Actions = actions.For(port, view, about),
                };
            }
        }
    }

    // ---- adapters of this host ----

    private static IEnumerable<NetworkEntry> Adapters(NetworkState state, NetworkActions actions)
    {
        var view = state.Overview;
        var now = view.Network;
        var connection = now.FindConnection();

        return now.Interfaces
            .OrderByDescending(i => i.Id == connection?.Id).ThenBy(i => i.Kind).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(i =>
            {
                var key = $"adapter:{i.Id}";
                var findings = About(state, key);
                var onSwitch = now.FindSwitch(i.SwitchId);
                var usedBy = now.Switches.FirstOrDefault(s => s.Uplinks.Any(u => string.Equals(u.InterfaceId, i.Id, StringComparison.OrdinalIgnoreCase)));
                var addresses = i.Addresses.Where(a => a.Origin != AddressOrigin.LinkLocal).ToList();
                var isConnection = i.Id == connection?.Id;
                var locked = now.FindLock(i);
                var origin = i.UsesDhcp ? "From DHCP" : i.Kind == HostInterfaceKind.Other ? "Set by its program" : locked is not null ? "Set by Windows" : "Set by hand";

                return new NetworkEntry
                {
                    Id = key,
                    Keys = [key],
                    Kind = i.Kind switch { HostInterfaceKind.Physical => "Physical adapter", HostInterfaceKind.Switch => "Adapter on a switch", _ => "Software adapter" },
                    Glyph = i.IsWireless ? "\uE701" : i.Kind switch { HostInterfaceKind.Physical => "\uE839", HostInterfaceKind.Switch => "\uE968", _ => "\uE705" },
                    Title = i.Name,
                    Subtitle = onSwitch is not null ? $"On the switch {onSwitch.Name}" : usedBy is not null ? $"Belongs to the switch {usedBy.Name}" : i.Description,
                    Address = List(addresses.Select(a => a.Address.ToString()), usedBy is null ? "No address" : ""),
                    Note = Parts(
                        usedBy is not null ? "The switch has the address" : i.UsesDhcp || addresses.Count > 0 ? origin : "",
                        i.VlanMode == VlanMode.Access ? $"VLAN {i.VlanId}" : i.VlanMode == VlanMode.Trunk ? "Several VLANs" : ""),
                    Look = LookOf(findings, !i.IsEnabled ? new(StatusKind.Neutral, "Off")
                        : !i.IsConnected ? new(StatusKind.Neutral, "Not connected")
                        : isConnection ? new(StatusKind.Success, "Connects this host") : null),
                    Lock = locked,
                    Findings = findings,
                    Facts =
                    [
                        new("Device", i.Description),
                        new("Addresses", List(i.Addresses.Select(Describe)), IsCode: true),
                        new("How it got them", origin),
                        .. isConnection ? [new Fact("Router", now.FindDefaultRoute()?.NextHop?.ToString() ?? "None", IsCode: true)] : Array.Empty<Fact>(),
                        new("DNS servers", List(i.DnsServers.Select(d => d.ToString())), IsCode: true),
                        .. i.DnsSuffix.Length > 0 ? [new Fact("Domain", i.DnsSuffix)] : Array.Empty<Fact>(),
                        .. i.BitsPerSecond > 0 && i.IsConnected ? [new Fact("Speed", i.BitsPerSecond >= 1_000_000_000 ? $"{i.BitsPerSecond / 1e9:0.#} Gbit/s" : $"{i.BitsPerSecond / 1e6:0} Mbit/s")] : Array.Empty<Fact>(),
                        .. i.MacAddress.Length == 12 ? [new Fact("MAC address", string.Join('-', i.MacAddress.Chunk(2).Select(c => new string(c))), IsCode: true)] : Array.Empty<Fact>(),
                    ],
                    Actions = actions.For(i, view, findings),
                };
            });
    }

    // ---- routes ----

    private static IEnumerable<NetworkEntry> Routes(NetworkState state, NetworkActions actions)
    {
        var view = state.Overview;
        var now = view.Network;

        // The network an adapter is in is shown with the adapter.
        return now.Routes.Where(r => !now.IsOwnNetwork(r) || r.IsSaved).OrderByDescending(r => r.IsDefault).ThenBy(r => r.Destination).Select(r =>
        {
            var key = $"route:{r.Destination}";
            var findings = About(state, key);
            var machine = r.NextHop is { } hop ? view.FindMachine(hop) : null;
            var adapter = now.FindInterface(r.InterfaceId);

            return new NetworkEntry
            {
                Id = $"{key}/{r.NextHop}/{r.InterfaceId}",
                Keys = [key],
                Kind = "Route",
                Glyph = "\uE8F0",
                Title = r.IsDefault ? "All other networks" : r.Destination.ToString(),
                Subtitle = r.IsDefault ? "Default route" : r.IsSaved ? "Saved route" : "Route",
                Address = r.NextHop is null ? "Directly" : $"through {r.NextHop}",
                Note = Parts(machine?.Name ?? "", adapter?.Name ?? "Its adapter is gone"),
                Look = LookOf(findings, r.IsActive ? null : new(StatusKind.Neutral, "Not in use")),
                Lock = r.IsSaved ? HostNetworkPlanner.FindSoftwareLock(now, r)
                    : "This route comes from Windows, DHCP or a VPN connection, and comes back when it is deleted. Lab Manager does not change it.",
                Findings = findings,
                Machines = machine is null ? [] : [machine.Name],
                Facts =
                [
                    new("Network", r.Destination.ToString(), IsCode: true),
                    new("Router", r.NextHop?.ToString() ?? "None", IsCode: true),
                    new("Adapter", adapter?.Name ?? "Gone"),
                    new("Metric", (r.Metric + (adapter?.Metric ?? 0)).ToString()),
                    new("After a restart", r.IsSaved ? "Stays" : "Made again by what it comes from"),
                ],
                Actions = actions.For(r, view, findings),
            };
        });
    }

    // ---- name rules ----

    private static IEnumerable<NetworkEntry> Names(NetworkState state, NetworkActions actions)
    {
        var view = state.Overview;

        return view.Network.NameRules.OrderBy(NameRuleChange.DomainOf, StringComparer.OrdinalIgnoreCase).Select(rule =>
        {
            var domain = NameRuleChange.DomainOf(rule);
            var key = $"name:{domain}";
            var findings = rule.IsOurs ? About(state, key) : [];
            var servers = rule.Servers.Select(s => Ipv4Address.TryParse(s, out var a) ? view.FindMachine(a)?.Name : null).OfType<string>().ToList();

            return new NetworkEntry
            {
                Id = $"name:{rule.Id}",
                Keys = [key],
                Kind = "Name rule",
                Glyph = "\uE8EC",
                Title = domain.Length > 0 ? domain : "All names",
                Subtitle = rule.IsOurs ? "Rule of Lab Manager" : rule.ComesFromPolicy ? "Rule from Group Policy" : rule.DisplayName.Length > 0 ? rule.DisplayName : "Rule of another program",
                Address = List(rule.Servers, "No server"),
                Note = servers.Count > 0 ? List(servers) : "",
                Look = LookOf(findings),
                Lock = rule.IsOurs ? null : $"This rule {(rule.ComesFromPolicy ? "comes from Group Policy" : "was made by another program")}. Lab Manager only changes its own.",
                Findings = findings,
                Machines = servers,
                Facts =
                [
                    new("Names", string.Join(Environment.NewLine, rule.Namespaces.Select(n => n.StartsWith('.') ? $"everything in {n[1..]}" : n))),
                    new("Are asked from", List(rule.Servers), IsCode: true),
                    new("All other names", "Stay with the DNS servers of this host"),
                ],
                Actions = actions.For(rule, view, findings),
            };
        });
    }

    // ---- DHCP ----

    /// <summary>".199" after 192.168.100.100, so that both fit in a row.</summary>
    private static string Shorten(Ipv4Address first, Ipv4Address last) =>
        Ipv4Prefix.Containing(first, 24).Contains(last) ? last.ToString()[last.ToString().LastIndexOf('.')..] : last.ToString();

    private static IEnumerable<NetworkEntry> Dhcp(NetworkState state, NetworkActions actions)
    {
        var view = state.Overview;

        return view.Network.DhcpScopes.OrderBy(s => s.Network).Select(s => new NetworkEntry
        {
            Id = $"dhcp:{s.Network}",
            Keys = [$"dhcp:{s.Network}"],
            Kind = "DHCP scope",
            Glyph = "\uE8FD",
            Title = s.Network.ToString(),
            Subtitle = s.Name,
            Address = $"{s.First} to {Shorten(s.First, s.Last)}",
            Note = s.Router is { } router ? $"Gateway {router}" : "No gateway",
            Look = s.IsActive ? new(StatusKind.Success, "Gives out addresses") : new(StatusKind.Neutral, "Off"),
            Facts =
            [
                new("Addresses", $"{s.First} to {s.Last}", IsCode: true),
                new("Gateway", s.Router?.ToString() ?? "None", IsCode: true),
                new("DNS servers", List(s.DnsServers.Select(d => d.ToString())), IsCode: true),
                new("Domain", s.DnsSuffix.Length > 0 ? s.DnsSuffix : "None"),
                new("Server answers on", List(view.Network.DhcpAdapters)),
            ],
            Actions = actions.For(s, view),
        });
    }
}
