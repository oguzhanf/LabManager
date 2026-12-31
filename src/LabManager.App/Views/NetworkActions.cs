using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;

namespace LabManager.App.Views;

/// <summary>
/// What can be done to the networks of this host, the same on every page. An action asks for what it needs, plans the
/// change on a new reading of the host, and applies it as a job when the user agrees to the plan.
/// </summary>
/// <param name="root">Where the dialogs go.</param>
internal sealed class NetworkActions(Func<XamlRoot?> root)
{
    private const string FromDhcp = "From DHCP";

    /// <summary>What a form starts with. The page that opens it has read the host already.</summary>
    private static NetworkState State => NetworkMonitor.Shared.Current ?? throw new InvalidOperationException("The networks of this host were not read yet.");

    private static HostNetwork Now => State.Overview.Network;

    private static ResourceAction Change(string text, string glyph, Func<Task> run, bool isEnabled = true, string hint = "") =>
        new(text, glyph, run, CapabilityArea.Network) { IsEnabled = isEnabled, Hint = hint };

    /// <summary>Plans a change, shows the plan, and applies it when the user agrees.</summary>
    /// <param name="confirm">What the user types when something is deleted. Null for the name of the first thing that is.</param>
    /// <returns>The id of the job, or null when the user did not agree.</returns>
    public Task<string?> ReviewAsync(string title, Func<NetworkOverview, AddressPlan, NetworkPlanPart> request, string? confirm = null) =>
        PlanFlow.ReviewAndApplyAsync(root()!, title, ct => NetworkMonitor.Shared.PlanAsync(title, request, confirm, ct));

    private Task<string?> ReviewAsync(string title, Func<NetworkOverview, NetworkPlanPart> request, string? confirm = null) =>
        PlanFlow.ReviewAndApplyAsync(root()!, title, ct => NetworkMonitor.Shared.PlanAsync(title, request, confirm, ct));

    /// <param name="isNew">True for a form that starts empty. It says what is missing only when the user has begun.</param>
    private async Task<string?> AskAsync(NetworkForm form, string title, Func<NetworkRequest> read, bool isNew)
    {
        if (await form.AskAsync(root()!, title, read, isNew) is not { } request) return null;

        return request.NeedsAddresses ? await ReviewAsync(request.Title, request.Plan)
            : await ReviewAsync(request.Title, view => request.Plan(view, State.Addresses));
    }

    // ---- repairs ----

    /// <summary>The repairs of a finding: the best one as the button, the others in the menu.</summary>
    public ResourceActions For(NetworkFinding finding)
    {
        var repairs = finding.Repairs.Select(r => Change(r.Title, "\uE90F", () => ReviewAsync(r.Title, r.Plan))).ToList();
        return new ResourceActions(repairs.FirstOrDefault(), repairs.Skip(1).ToList());
    }

    /// <summary>For a row, where only a short word has room.</summary>
    private ResourceAction? FixOf(IReadOnlyList<NetworkFinding> findings) =>
        findings.FirstOrDefault(f => f.Repairs.Count > 0) is { } finding && For(finding).Main is { } repair ? repair with { Text = "Fix", Hint = repair.Text } : null;

    // ---- something new ----

    /// <summary>What can be created, with the usual one as the button.</summary>
    public ResourceActions New(HostNetwork now) =>
        new(FindNew("network", now), new[] { "switch", "port", "route", "name", "dhcp" }.Select(kind => FindNew(kind, now)!).ToList());

    /// <summary>The action that creates something, by the word the search box uses for it. Null for an unknown word.</summary>
    public ResourceAction? FindNew(string kind, HostNetwork now) => kind switch
    {
        "network" => Change("New network…", "\uE710", () => NewNetworkAsync(), hint: "A switch with an address of this host, and NAT"),
        "switch" => Change("New switch…", "\uE968", () => ChangeSwitchAsync(null), hint: "A switch alone, also for a physical network"),
        "port" => Change("New port mapping…", "\uE71B", () => ChangePortAsync(null), now.NatNetworks.Count > 0,
            now.NatNetworks.Count > 0 ? "Others reach a machine behind NAT through a port of this host" : "This host has no NAT network"),
        "route" => Change("New route…", "\uE8F0", () => ChangeRouteAsync(null), hint: "The way to a network behind a machine"),
        "name" => Change("New name rule…", "\uE8EC", () => ChangeNameRuleAsync(null), !now.NameRulesComeFromPolicy,
            now.NameRulesComeFromPolicy ? ByPolicy : "Asks the DNS servers of a lab for its names"),
        "dhcp" => GiveOut(now, null),
        _ => null,
    };

    private const string ByPolicy = "Group Policy manages the name rules of this host";

    private ResourceAction GiveOut(HostNetwork now, HostSwitch? hostSwitch)
    {
        var obstacle = HostNetworkPlanner.FindDhcpObstacle(now);
        return Change("Give out addresses…", "\uE8FD", () => ChangeScopeAsync(hostSwitch, null), obstacle is null, obstacle ?? "");
    }

    // ---- what each thing offers ----

    public ResourceActions For(HostSwitch hostSwitch, NetworkOverview view, IReadOnlyList<NetworkFinding> findings)
    {
        var now = view.Network;
        var showOnMap = ResourceAction.OpenPage("Show on map", "\uE707", "Map", LabGraphBuilder.SwitchIdPrefix + hostSwitch.Name);
        if (now.FindLock(hostSwitch) is not null) return new ResourceActions(null, [showOnMap]);

        var own = now.AdaptersOn(hostSwitch).ToList();
        var labs = view.LabNetworksOn(hostSwitch.Name).Select(l => l.Lab.Name).Distinct().ToList();
        var isInternal = hostSwitch.Type == SwitchType.Internal;

        return new ResourceActions(FixOf(findings),
        [
            Change("Change…", "\uE70F", () => ChangeSwitchAsync(hostSwitch)),
            Change("Address of this host…", "\uE839", () => ChangeAddressesAsync(own[0]), own.Count == 1,
                own.Count switch { 0 => "This host is not on the switch", 1 => "", _ => "This host has several adapters on it. Choose one on the tab This host" }),
            Change("Add an adapter of this host…", "\uE710", () => AddHostAdapterAsync(hostSwitch), hostSwitch.Type != SwitchType.Private,
                hostSwitch.Type == SwitchType.Private ? "This host cannot be on a private switch" : "For example for another VLAN"),
            isInternal ? GiveOut(now, hostSwitch) : GiveOut(now, hostSwitch) with { IsEnabled = false, Hint = "Only on an internal switch, where no other network is" },
            .. labs.Select(l => ResourceAction.OpenPage($"Open {l}", "\uE821", "LabDetail", l)),
            showOnMap,
            Change("Delete…", "\uE74D", () => ReviewAsync($"Delete '{hostSwitch.Name}'", v => HostNetworkPlanner.DeleteSwitch(v, hostSwitch.Id), confirm: hostSwitch.Name))
                with { StartsGroup = true },
        ]);
    }

    public ResourceActions For(NatNetwork nat, NetworkOverview view, IReadOnlyList<NetworkFinding> findings)
    {
        var showOnMap = ResourceAction.OpenPage("Show on map", "\uE707", "Map", nat.Name);
        if (view.Network.FindLock(nat) is not null) return new ResourceActions(null, [showOnMap]);

        return new ResourceActions(FixOf(findings),
        [
            Change("New port mapping…", "\uE71B", () => ChangePortAsync(null)),
            Change("Change range…", "\uE70F", () => ChangeNatRangeAsync(nat)),
            showOnMap,
            Change("Delete…", "\uE74D", () => ReviewAsync($"Delete '{nat.Name}'", v => HostNetworkPlanner.DeleteNat(v.Network, nat.Name))) with { StartsGroup = true },
        ]);
    }

    public ResourceActions For(PortMapping port, NetworkOverview view, IReadOnlyList<NetworkFinding> findings)
    {
        if (view.Network.NatNetworks.FirstOrDefault(n => string.Equals(n.Name, port.NatName, StringComparison.OrdinalIgnoreCase)) is { } nat && view.Network.FindLock(nat) is not null)
            return ResourceActions.None;

        return new ResourceActions(FixOf(findings),
        [
            Change("Change…", "\uE70F", () => ChangePortAsync(port)),
            Change("Delete…", "\uE74D", () => ReviewAsync($"Delete the port mapping {PortMappingChange.Describe(port)}", v => HostNetworkPlanner.DeletePortMapping(v.Network, port)))
                with { StartsGroup = true },
        ]);
    }

    public ResourceActions For(HostInterface adapter, NetworkOverview view, IReadOnlyList<NetworkFinding> findings)
    {
        var now = view.Network;
        if (now.FindLock(adapter) is not null) return ResourceActions.None;

        var hasAddress = adapter is { HasIpv4: true, IsEnabled: true };
        var whyNot = !adapter.IsEnabled ? "Turn it on first" : !adapter.HasIpv4 ? "The switch has the address" : "";

        var actions = new List<ResourceAction>
        {
            Change("Addresses…", "\uE70F", () => ChangeAddressesAsync(adapter), hasAddress, whyNot),
            Change("DNS servers…", "\uE8EC", () => ChangeDnsAsync(adapter), hasAddress, whyNot),
        };

        if (!adapter.IsEnabled) actions.Insert(0, Change("Turn on", "\uE7E8", () => ReviewAsync($"Turn on '{adapter.Name}'", v => HostNetworkPlanner.EnableAdapter(v, adapter.Id))));

        if (adapter.Kind == HostInterfaceKind.Switch)
        {
            actions.Add(Change("VLAN…", "\uE81E", () => ChangeVlanAsync(adapter)));
            actions.Add(Change("Delete…", "\uE74D", () => ReviewAsync($"Delete '{adapter.Name}'", v => HostNetworkPlanner.DeleteHostAdapter(v, adapter.Id))) with { StartsGroup = true });
        }

        return new ResourceActions(FixOf(findings), actions);
    }

    public ResourceActions For(HostRoute route, NetworkOverview view, IReadOnlyList<NetworkFinding> findings) =>
        !route.IsSaved || HostNetworkPlanner.FindSoftwareLock(view.Network, route) is not null ? ResourceActions.None : new(FixOf(findings),
        [
            Change("Change…", "\uE70F", () => ChangeRouteAsync(route), route.NextHop is not null, route.NextHop is null ? "It goes directly through the adapter" : ""),
            Change("Delete…", "\uE74D", () => ReviewAsync($"Delete the route to {route.Destination}", v => HostNetworkPlanner.DeleteRoute(v.Network, route.Destination, route.NextHop)))
                with { StartsGroup = true },
        ]);

    public ResourceActions For(NameRule rule, NetworkOverview view, IReadOnlyList<NetworkFinding> findings) => !rule.IsOurs ? ResourceActions.None : new(FixOf(findings),
    [
        Change("Change…", "\uE70F", () => ChangeNameRuleAsync(rule), !view.Network.NameRulesComeFromPolicy, view.Network.NameRulesComeFromPolicy ? ByPolicy : ""),
        Change("Delete…", "\uE74D", () => ReviewAsync($"Delete the rule for {NameRuleChange.DomainOf(rule)}", v => HostNetworkPlanner.DeleteNameRule(v.Network, NameRuleChange.DomainOf(rule))))
            with { StartsGroup = true },
    ]);

    public ResourceActions For(DhcpScope scope, NetworkOverview view)
    {
        var hostSwitch = view.Network.Switches.FirstOrDefault(s => view.Network.AdaptersOn(s).Any(i => i.Addresses.Any(a => a.Address.Network == scope.Network)));

        return new ResourceActions(null,
        [
            Change("Change…", "\uE70F", () => ChangeScopeAsync(hostSwitch, scope), hostSwitch is not null, hostSwitch is null ? "This host is not in that network" : ""),
            Change(scope.IsActive ? "Turn off" : "Turn on", "\uE7E8",
                () => ReviewAsync($"Turn the DHCP scope {scope.Network} {(scope.IsActive ? "off" : "on")}", v => HostNetworkPlanner.SetDhcpScope(v, hostSwitch!.Id, scope with { IsActive = !scope.IsActive })),
                hostSwitch is not null),
            Change("Delete…", "\uE74D", () => ReviewAsync($"Delete the DHCP scope {scope.Network}", v => HostNetworkPlanner.DeleteDhcpScope(v, scope.Network))) with { StartsGroup = true },
        ]);
    }

    // ---- networks and switches ----

    /// <param name="wantedRange">What the form starts with. Null for the next free network.</param>
    /// <param name="name">The name that the form starts with.</param>
    /// <returns>The id of the job, or null when the user did not go on.</returns>
    public async Task<string?> NewNetworkAsync(Ipv4Prefix? wantedRange = null, string name = "")
    {
        string Propose(bool withNat) => State.Addresses.FindFreeOnHost(wantedRange?.Length ?? 24, withNat)?.ToString() ?? "";
        var proposal = wantedRange?.ToString() ?? Propose(withNat: true);

        var form = new NetworkForm();
        var title = form.Text("Name", name, "lab-net", "The virtual switch gets this name. A lab whose network has the same name uses it.");
        var range = form.Text("Network", proposal, "192.168.90.0/24", "Filled in with one that nothing uses, as far as Lab Manager knows.");
        var address = form.Text("Address of this host", hint: "The first one", help: "Machines use it as their gateway.");
        var nat = form.Check("Machines reach other networks through this host (NAT)", true);

        // A network without NAT has to be outside of the range of the NAT network. What the user typed stays.
        void OnNatChanged(object sender, RoutedEventArgs e)
        {
            if (range.Text == proposal) range.Text = proposal = Propose(nat.IsChecked == true);
        }

        nat.Checked += OnNatChanged;
        nat.Unchecked += OnNatChanged;

        return await AskAsync(form, "New network", () =>
        {
            var wanted = new NewNetwork
            {
                Name = title.Text.Trim(), Range = Ipv4Prefix.Parse(range.Text), HostAddress = NetworkForm.ReadOptional(address.Text), UseNat = nat.IsChecked == true,
            };
            return new NetworkRequest($"Create the network '{wanted.Name}'", (v, a) => HostNetworkPlanner.CreateNetwork(v, wanted, a)) { NeedsAddresses = true };
        }, isNew: true);
    }

    private async Task ChangeSwitchAsync(HostSwitch? hostSwitch)
    {
        SwitchType[] types = [SwitchType.Internal, SwitchType.External, SwitchType.Private];
        var before = hostSwitch is null ? null : SwitchSettings.From(hostSwitch, Now);
        var devices = Now.Interfaces.Where(i => i.Kind == HostInterfaceKind.Physical).OrderBy(i => i.Name).ToList();

        string Describe(HostInterface device)
        {
            var user = Now.Switches.FirstOrDefault(s => s.Id != hostSwitch?.Id && s.Uplinks.Any(u => string.Equals(u.InterfaceId, device.Id, StringComparison.OrdinalIgnoreCase)));
            return $"{device.Name}: {device.Description}" + (user is not null ? $" (used by {user.Name})" : !device.IsConnected ? " (not connected)" : "");
        }

        var form = new NetworkForm();
        var name = form.Text("Name", before?.Name ?? "", "lab-switch");
        var type = form.Choice("Connects", ["Machines with each other and with this host (internal)", "Machines with the physical network (external)", "Machines with each other only (private)"],
            Math.Max(0, Array.IndexOf(types, before?.Type ?? SwitchType.Internal)));
        var device = form.Choice("Physical adapter", devices.Select(Describe).ToList(), devices.FindIndex(d => d.Description == before?.Device));
        var access = form.Check("This host uses the adapter too", before?.HostHasAccess ?? true, "Turn it off only when this host has another way to its network.");

        form.ShowWhen(device, () => types[type.SelectedIndex] == SwitchType.External);
        form.ShowWhen(access, () => types[type.SelectedIndex] == SwitchType.External);

        await AskAsync(form, before is null ? "New switch" : $"Change '{before.Name}'", () =>
        {
            var wanted = new SwitchSettings
            {
                Name = name.Text.Trim(), Type = types[type.SelectedIndex], HostHasAccess = access.IsChecked == true,
                Device = device.SelectedIndex >= 0 ? devices[device.SelectedIndex].Description : null,
            };
            return hostSwitch is null
                ? new NetworkRequest($"Create the switch '{wanted.Name}'", (v, _) => HostNetworkPlanner.CreateSwitch(v, wanted))
                : new NetworkRequest($"Change the switch '{hostSwitch.Name}'", (v, _) => HostNetworkPlanner.ChangeSwitch(v, hostSwitch.Id, wanted));
        }, isNew: before is null);
    }

    private async Task AddHostAdapterAsync(HostSwitch hostSwitch)
    {
        var form = new NetworkForm();
        var name = form.Text("Name", hint: "backup", help: "Windows calls the adapter \"vEthernet (name)\".");
        var tagged = form.Check("In a VLAN", false);
        var vlan = form.Number("VLAN", 10, "From 1 to 4094.");
        form.ShowWhen(vlan, () => tagged.IsChecked == true);

        await AskAsync(form, $"Add an adapter of this host to '{hostSwitch.Name}'", () =>
        {
            var wanted = new HostAdapterSettings { Name = name.Text.Trim(), VlanId = tagged.IsChecked == true ? NetworkForm.ReadNumber(vlan) : null };
            return new NetworkRequest($"Add the adapter '{wanted.Name}'", (v, _) => HostNetworkPlanner.AddHostAdapter(v, hostSwitch.Id, wanted));
        }, isNew: true);
    }

    // ---- adapters of this host ----

    private async Task ChangeVlanAsync(HostInterface adapter)
    {
        var form = new NetworkForm();
        var tagged = form.Check("In a VLAN", adapter.VlanMode == VlanMode.Access, "It has to be the VLAN of the machines this host should reach.");
        var vlan = form.Number("VLAN", adapter.VlanMode == VlanMode.Access ? adapter.VlanId : 10, "From 1 to 4094.");
        form.ShowWhen(vlan, () => tagged.IsChecked == true);

        await AskAsync(form, $"VLAN of '{adapter.Name}'", () =>
        {
            int? wanted = tagged.IsChecked == true ? NetworkForm.ReadNumber(vlan) : null;
            return new NetworkRequest($"Change the VLAN of '{adapter.Name}'", (v, _) => HostNetworkPlanner.SetHostAdapterVlan(v, adapter.Id, wanted));
        }, isNew: false);
    }

    private async Task ChangeAddressesAsync(HostInterface adapter)
    {
        var before = Ipv4Settings.From(adapter, Now);

        // Starts with the address from DHCP, so it can be kept by setting it by hand.
        var addresses = before.UseDhcp ? adapter.Addresses.Where(a => a.Origin == AddressOrigin.Dhcp).Select(a => a.Address).ToList() : before.Addresses;
        var gateway = before.Gateway ?? (before.UseDhcp && Now.FindConnection()?.Id == adapter.Id ? Now.FindDefaultRoute()?.NextHop : null);

        var form = new NetworkForm();
        var source = form.Choice("Address", [FromDhcp, "Set by hand"], before.UseDhcp ? 0 : 1);
        var list = form.Text("Addresses", string.Join(Environment.NewLine, addresses), "192.168.100.1/24", "One on each line, with the length of its network.", hasManyLines: true);
        var router = form.Text("Gateway", gateway?.ToString() ?? "", "None", "Only on the adapter that leads to all other networks. An adapter in a lab has none.");
        form.ShowWhen(list, () => source.SelectedIndex == 1);
        form.ShowWhen(router, () => source.SelectedIndex == 1);

        await AskAsync(form, $"Addresses of '{adapter.Name}'", () =>
        {
            var wanted = source.SelectedIndex == 0 ? new Ipv4Settings { UseDhcp = true }
                : new Ipv4Settings { Addresses = NetworkForm.Split(list.Text).Select(Ipv4HostAddress.Parse).ToList(), Gateway = NetworkForm.ReadOptional(router.Text) };
            return new NetworkRequest($"Change the addresses of '{adapter.Name}'", (v, _) => HostNetworkPlanner.SetAddresses(v, adapter.Id, wanted));
        }, isNew: false);
    }

    private async Task ChangeDnsAsync(HostInterface adapter)
    {
        var before = DnsClientSettings.From(adapter);

        var form = new NetworkForm();
        var source = form.Choice("DNS servers", [FromDhcp, "These"], before.Servers is null ? 0 : 1);
        var servers = form.Text("Servers", string.Join(Environment.NewLine, adapter.DnsServers), "192.168.1.1", "One on each line, in the order they are asked. Leave it empty for none.", hasManyLines: true);
        var suffix = form.Text("Domain", before.Suffix, "None", "Added to short names: with contoso.com, dc1 is looked up as dc1.contoso.com.");
        var registers = form.Check("Register this host in DNS", before.Registers, "With the address of this adapter.");
        form.ShowWhen(servers, () => source.SelectedIndex == 1);

        await AskAsync(form, $"DNS settings of '{adapter.Name}'", () =>
        {
            var wanted = new DnsClientSettings
            {
                Servers = source.SelectedIndex == 0 ? null : NetworkForm.ReadAddresses(servers.Text), Suffix = suffix.Text, Registers = registers.IsChecked == true,
            };
            return new NetworkRequest($"Change the DNS settings of '{adapter.Name}'", (v, _) => HostNetworkPlanner.SetDnsClient(v, adapter.Id, wanted));
        }, isNew: false);
    }

    // ---- NAT ----

    private async Task ChangeNatRangeAsync(NatNetwork nat)
    {
        var form = new NetworkForm();
        var range = form.Text("Range", nat.Range?.ToString() ?? "", "192.168.100.0/22", "It has to cover the networks of all labs that use NAT, and no other network.");

        await AskAsync(form, $"Range of '{nat.Name}'", () =>
        {
            var wanted = Ipv4Prefix.Parse(range.Text);
            return new NetworkRequest($"Change the range of '{nat.Name}'", (v, _) => HostNetworkPlanner.SetNatRange(v.Network, wanted));
        }, isNew: false);
    }

    /// <summary>The machines whose address is known, as "name (address)".</summary>
    private static List<string> ProposeMachines(Func<Ipv4Address, bool> fits) =>
        State.Overview.Trusted.Host.DistinctMachines
            .Where(m => m.IsDeployed && Ipv4Address.TryParse(m.DisplayIpAddress, out var address) && fits(address))
            .Select(m => $"{m.Name} ({m.DisplayIpAddress})").Order(StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Reads an address, a machine's name, or one of the proposals.</summary>
    private static Ipv4Address ReadMachine(string text)
    {
        text = text.Trim();
        if (text.EndsWith(')') && text.LastIndexOf('(') is >= 0 and var open) return Ipv4Address.Parse(text[(open + 1)..^1]);

        // A lab can give a machine any name, also one that is an address.
        return Ipv4Address.TryParse(text, out var address) ? address : State.Overview.FindAddressOf(text) ?? Ipv4Address.Parse(text);
    }

    private static string Propose(Ipv4Address address) => State.Overview.FindMachine(address) is { } machine ? $"{machine.Name} ({address})" : address.ToString();

    private async Task ChangePortAsync(PortMapping? before)
    {
        var form = new NetworkForm();
        var protocol = form.Choice("Protocol", ["TCP", "UDP"], before?.Protocol == PortProtocol.Udp ? 1 : 0);
        var port = form.Number("Port of this host", before?.ExternalPort ?? 8080);
        var machine = form.Suggest("Machine", ProposeMachines(a => Now.NatNetworks.Any(n => n.Range?.Contains(a) == true)), before is null ? "" : Propose(before.InternalAddress),
            "Its name or address", "It has to be behind NAT.");
        var inside = form.Number("Port of the machine", before?.InternalPort ?? 80);
        var remote = form.Text("Who can connect", before is null || before.RemoteRange.Length == 0 ? "" : before.RemoteRange.ToString(), "Everyone who reaches this host", "Or one network, such as 192.168.1.0/24.");

        await AskAsync(form, before is null ? "New port mapping" : $"Change {PortMappingChange.Describe(before)}", () =>
        {
            var wanted = new PortMapping
            {
                NatName = "",
                Protocol = protocol.SelectedIndex == 1 ? PortProtocol.Udp : PortProtocol.Tcp,
                ExternalAddress = before?.ExternalAddress ?? default,
                ExternalPort = NetworkForm.ReadNumber(port),
                InternalAddress = machine.Text.Trim().Length == 0 ? throw new FormatException("Choose a machine, or type its address.") : ReadMachine(machine.Text),
                InternalPort = NetworkForm.ReadNumber(inside),
                RemoteRange = remote.Text.Trim().Length == 0 ? default : Ipv4Prefix.Parse(remote.Text),
            };
            return new NetworkRequest(before is null ? $"Add the port mapping {PortMappingChange.Describe(wanted)}" : $"Change the port mapping {PortMappingChange.Describe(before)}",
                (v, _) => HostNetworkPlanner.SetPortMapping(v.Network, wanted, before));
        }, isNew: before is null);
    }

    // ---- routes and names ----

    private async Task ChangeRouteAsync(HostRoute? before)
    {
        var form = new NetworkForm();
        var destination = form.Text("Network", before?.Destination.ToString() ?? "", "10.1.0.0/16", "The network that this host should reach.");
        destination.IsEnabled = before is null;
        var router = form.Suggest("Router", ProposeMachines(a => Now.FindInterfaceFor(a) is { } i && Now.IsInternal(i)), before?.NextHop is { } hop ? Propose(hop) : "",
            "The name or address of a machine", "The machine that knows the way, for example the VPN gateway of a lab.");
        var metric = form.Number("Metric", before?.Metric ?? RouteSettings.DefaultMetric, "Of two routes to the same network, Windows uses the one with the lower number.");

        await AskAsync(form, before is null ? "New route" : $"Change the route to {before.Destination}", () =>
        {
            var network = Ipv4Prefix.Parse(destination.Text);
            var through = router.Text.Trim().Length == 0 ? throw new FormatException("Choose the machine that is the router, or type its address.") : ReadMachine(router.Text);
            var number = NetworkForm.ReadNumber(metric);
            return new NetworkRequest(before is null ? $"Add a route to {network}" : $"Change the route to {network}", (v, _) => HostNetworkPlanner.SetRoute(v.Network, network, through, metric: number));
        }, isNew: before is null);
    }

    private async Task ChangeNameRuleAsync(NameRule? before)
    {
        var domains = State.Overview.Trusted.Domains;
        var known = domains.Where(d => !Now.NameRules.Any(r => NameRuleChange.IsFor(r, d.Name))).Select(d => d.Name).ToList();

        var form = new NetworkForm();
        var domain = form.Suggest("Domain", known, before is null ? known.FirstOrDefault() ?? "" : NameRuleChange.DomainOf(before), "contoso.com", "The rule covers it and every name in it.");
        domain.IsEnabled = before is null;

        string ServersOf(string name) => string.Join(Environment.NewLine, domains.FirstOrDefault(d => d.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))?.Servers ?? []);

        var servers = form.Text("DNS servers", before is null ? ServersOf(domain.Text) : string.Join(Environment.NewLine, before.Servers), "192.168.100.10",
            "One on each line. For a lab, its domain controllers.", hasManyLines: true);

        // Follows the domain as long as the user has not typed servers of their own. The box returns other line ends
        // than it gets, so what was filled in is read back.
        var filled = servers.Text;
        domain.TextChanged += (_, _) =>
        {
            if (servers.Text != filled || ServersOf(domain.Text) is not { Length: > 0 } found) return;
            servers.Text = found;
            filled = servers.Text;
        };

        await AskAsync(form, before is null ? "New name rule" : $"Change the rule for {NameRuleChange.DomainOf(before)}", () =>
        {
            var name = domain.Text.Trim();
            var wanted = NetworkForm.ReadAddresses(servers.Text);
            return new NetworkRequest($"Ask the DNS servers of {name} for its names", (v, _) => HostNetworkPlanner.SetNameRule(v.Network, name, wanted));
        }, isNew: before is null);
    }

    // ---- DHCP ----

    private async Task ChangeScopeAsync(HostSwitch? hostSwitch, DhcpScope? before)
    {
        var labs = State.Overview.Trusted;
        var networks = (hostSwitch is null ? Now.Switches.Where(s => s.Type == SwitchType.Internal && Now.FindLock(s) is null) : [hostSwitch])
            .SelectMany(s => Now.AdaptersOn(s).SelectMany(i => i.Addresses).Where(a => a.Origin == AddressOrigin.Manual), (s, a) => (Switch: s, a.Address))
            .Where(n => before is null || n.Address.Network == before.Network).ToList();

        if (networks.Count == 0) throw new InvalidOperationException("This host needs an address on the switch to give out addresses there.");

        var form = new NetworkForm();
        var choice = form.Choice("Network", networks.Select(n => $"{n.Address.Network} on {n.Switch.Name}").ToList());
        choice.IsEnabled = networks.Count > 1;

        // The part in the middle, so there is room for fixed addresses on both sides.
        static (Ipv4Address First, Ipv4Address Last) Middle(Ipv4Prefix network) => network.Length == 24
            ? (network.AddressAt(100), network.AddressAt(199))
            : (network.AddressAt(network.AddressCount * 2 / 5), network.AddressAt(network.AddressCount * 4 / 5));

        var start = networks[0];
        var domain = labs.Domains.FirstOrDefault(d => labs.LabNetworksOn(start.Switch.Name).Any(l => l.Lab.Name == d.LabName));
        var first = form.Text("First address", (before?.First ?? Middle(start.Address.Network).First).ToString());
        var last = form.Text("Last address", (before?.Last ?? Middle(start.Address.Network).Last).ToString());
        var router = form.Text("Gateway", (before is null ? start.Address.Address.ToString() : before.Router?.ToString()) ?? "", "None");
        var servers = form.Text("DNS servers", string.Join(", ", before?.DnsServers ?? domain?.Servers ?? []), "None");
        var suffix = form.Text("Domain", before?.DnsSuffix ?? domain?.Name ?? "", "None");

        choice.SelectionChanged += (_, _) =>
        {
            var chosen = networks[choice.SelectedIndex].Address;
            (first.Text, last.Text, router.Text) = (Middle(chosen.Network).First.ToString(), Middle(chosen.Network).Last.ToString(), chosen.Address.ToString());
        };

        await AskAsync(form, before is null ? "Give out addresses" : $"Change the DHCP scope {before.Network}", () =>
        {
            var (chosen, address) = networks[choice.SelectedIndex];
            var wanted = new DhcpScope
            {
                Network = address.Network, Name = before?.Name ?? chosen.Name, IsActive = before?.IsActive ?? true,
                First = Ipv4Address.Parse(first.Text), Last = Ipv4Address.Parse(last.Text), Router = NetworkForm.ReadOptional(router.Text),
                DnsServers = NetworkForm.ReadAddresses(servers.Text), DnsSuffix = suffix.Text,
            };
            return new NetworkRequest($"Give out addresses in {wanted.Network}", (v, _) => HostNetworkPlanner.SetDhcpScope(v, chosen.Id, wanted));
        }, isNew: false);
    }
}
