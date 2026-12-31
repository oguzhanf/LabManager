using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

/// <summary>A network for machines: a switch with this host on it, and NAT when they need to reach other networks.</summary>
public sealed record NewNetwork
{
    public required string Name { get; init; }
    public required Ipv4Prefix Range { get; init; }

    /// <summary>The address of this host in it, which the machines use as their gateway. Null for the first one.</summary>
    public Ipv4Address? HostAddress { get; init; }

    public bool UseNat { get; init; } = true;
}

public static partial class HostNetworkPlanner
{
    // ---- switches ----

    /// <summary>Creates a switch, gives this host an address on it, and NAT when it is wanted.</summary>
    /// <param name="addresses">With the networks of other features. Null to look at this host and its labs only.</param>
    public static NetworkPlanPart CreateNetwork(NetworkOverview view, NewNetwork wanted, AddressPlan? addresses = null)
    {
        var now = view.Network;
        var name = wanted.Name.Trim();
        var range = wanted.Range;

        if (now.FindProblem(wanted.UseNat ? Ways | HostNetworkParts.Nat : Ways) is { } problem) return NetworkPlanPart.Blocked($"The network '{name}' cannot be planned. {problem}");

        var warnings = new List<string>();
        var blockers = FindNameProblems(now, name).ToList();

        if (range.Length > 29) blockers.Add($"{range} has no room for machines. Use a network of /29 or larger.");
        else if (wanted.HostAddress is { } chosen && !range.Contains(chosen)) blockers.Add($"{chosen}, the address of this host, is not in {range}.");

        if (!Ipv4Space.Private.Any(p => p.Contains(range)))
            warnings.Add($"{range} is not private. Machines there cannot reach the computers on the Internet that have these addresses.");

        foreach (var overlap in (addresses ?? new AddressPlan([HostAddresses.From(view)]))
                     .Check(new AddressClaim { Network = HostAddresses.SwitchKey(name), Range = range, Owner = $"the network '{name}'", SharesNat = wanted.UseNat }))
            (overlap.IsConflict ? blockers : warnings).Add(overlap.Text);

        if (blockers.Count > 0) return new NetworkPlanPart { Warnings = warnings, Blockers = blockers };

        var part = Make(now, new SwitchChange { After = new SwitchSettings { Name = name, Type = SwitchType.Internal, HostHasAccess = true } }, warnings)
            .Then(Make(now, new Ipv4Change
            {
                Interface = InterfaceRef.ToNewSwitch(name),
                After = new Ipv4Settings { Addresses = [new Ipv4HostAddress(wanted.HostAddress ?? range.FirstUsable, range.Length)] },
            }));

        return wanted.UseNat ? part.Then(ShareNat(now, range)) : part;
    }

    /// <summary>Creates a switch alone. For machines that need no address of this host, or a physical network.</summary>
    public static NetworkPlanPart CreateSwitch(NetworkOverview view, SwitchSettings wanted)
    {
        var now = view.Network;
        if (now.FindProblem(Ways) is { } problem) return NetworkPlanPart.Blocked($"The switch '{wanted.Name}' cannot be planned. {problem}");

        var after = Complete(wanted);
        var warnings = new List<string>();
        var blockers = FindNameProblems(now, after.Name).ToList();
        CheckDevice(now, after, null, warnings, blockers);

        return Make(now, new SwitchChange { After = after }, warnings, blockers);
    }

    public static NetworkPlanPart ChangeSwitch(NetworkOverview view, string switchId, SwitchSettings wanted)
    {
        var now = view.Network;
        if (now.FindProblem(Ways) is { } problem) return NetworkPlanPart.Blocked($"The switch '{wanted.Name}' cannot be planned. {problem}");
        if (now.FindSwitch(switchId) is not { } hostSwitch) return NetworkPlanPart.Blocked("The switch is gone.");
        if (now.FindLock(hostSwitch) is { } locked) return NetworkPlanPart.Blocked(locked);

        var before = SwitchSettings.From(hostSwitch, now);
        var after = Complete(wanted);
        if (before == after)
            return NetworkPlanPart.Unchanged($"switch:{before.Name}", new PlanResource("Virtual switch", before.Name, hostSwitch.Id, Host), $"Keep the switch '{before.Name}'");

        var warnings = new List<string>();
        var blockers = new List<string>();

        if (hostSwitch.Uplinks.Count > 1) blockers.Add($"'{before.Name}' uses a team of {hostSwitch.Uplinks.Count} adapters. Lab Manager does not change such a switch.");

        if (after.Name != before.Name)
        {
            blockers.AddRange(FindNameProblems(now, after.Name, switchId));

            if (view.LabNetworksOn(before.Name) is { Count: > 0 } labs)
                warnings.Add($"{Name(labs)} the switch '{before.Name}'. The next deployment creates a switch with that name again.");
        }

        if (after.Type != before.Type || after.Device != before.Device) CheckDevice(now, after, hostSwitch, warnings, blockers);

        if (before.HostHasAccess && !after.HostHasAccess)
        {
            var addresses = now.AdaptersOn(hostSwitch).SelectMany(i => Ipv4Settings.From(i, now).Addresses).ToList();
            if (addresses.Count > 0) warnings.Add($"This host loses its address {string.Join(", ", addresses)} on '{before.Name}'. Setting the switch as it was does not bring the address back.");
            if (view.FindNat(hostSwitch) is { } nat) warnings.Add($"Machines on '{before.Name}' lose their connection to other networks, because the NAT network '{nat.Name}' needs this host on the switch.");
        }

        if (before.Type == SwitchType.External && after.Type != SwitchType.External && Machines(view, hostSwitch) is { } machines)
            warnings.Add($"{machines} the physical network.");

        return Make(now, new SwitchChange { SwitchId = hostSwitch.Id, Before = before, After = after }, warnings, blockers);
    }

    /// <summary>
    /// Deletes a switch with everything that only served it: the NAT network when no other switch uses it, and port
    /// mappings and routes to its machines.
    /// </summary>
    public static NetworkPlanPart DeleteSwitch(NetworkOverview view, string switchId)
    {
        var now = view.Network;
        if (now.FindProblem(Everything | Ways | HostNetworkParts.Machines) is { } problem) return NetworkPlanPart.Blocked($"The switch cannot be deleted. {problem}");
        if (now.FindSwitch(switchId) is not { } hostSwitch) return NetworkPlanPart.Blocked("The switch is gone.");
        if (now.FindLock(hostSwitch) is { } locked) return NetworkPlanPart.Blocked(locked);

        var before = SwitchSettings.From(hostSwitch, now);
        var warnings = new List<string>();
        var part = NetworkPlanPart.Empty;

        if (Machines(view, hostSwitch) is { } machines) warnings.Add($"{machines} this network.");
        if (view.LabNetworksOn(before.Name) is { Count: > 0 } labs) warnings.Add($"{Name(labs)} this switch. The next deployment creates it again.");

        if (view.Trusted.FindNat(hostSwitch) is { } nat && now.FindLock(nat) is null)
        {
            var ranges = view.Trusted.RangesOn(hostSwitch);

            // Every lab can say that another switch still needs it.
            if (view.SwitchesBehind(nat).Count > 1)
                part = now.PortMappings.Where(m => ranges.Any(r => r.Contains(m.InternalAddress)))
                    .Aggregate(part, (all, m) => all.Then(DeletePortMapping(now, m)));
            else if (now.NatNetworks.Count > 1)
                warnings.Add($"The NAT network '{nat.Name}' stays, because this host has several of them. Network health can combine them.");
            else
                part = part.Then(DeleteNat(now, nat.Name) with { Warnings = [] });
        }

        // Windows keeps a saved route of an adapter that is gone, and nothing shows it any more.
        var adapters = now.AdaptersOn(hostSwitch).Select(i => i.Id).ToHashSet();
        part = now.Routes.Where(r => r is { IsSaved: true, IsDefault: false } && adapters.Contains(r.InterfaceId))
            .Aggregate(part, (all, r) => all.Then(DeleteRoute(now, r.Destination, r.NextHop)));

        return part.Then(Make(now, new SwitchChange
        {
            SwitchId = hostSwitch.Id, Before = before, MachineAdapters = SwitchChange.CountMachineAdapters(now, hostSwitch),
        }, warnings));
    }

    /// <summary>This host is always on an internal switch and never on a private one. Only an external one has a device.</summary>
    private static SwitchSettings Complete(SwitchSettings wanted) => wanted with
    {
        Name = wanted.Name.Trim(),
        Device = wanted.Type == SwitchType.External ? wanted.Device : null,
        HostHasAccess = wanted.Type switch { SwitchType.Internal => true, SwitchType.Private => false, _ => wanted.HostHasAccess },
    };

    private static IEnumerable<string> FindNameProblems(HostNetwork now, string name, string? except = null)
    {
        const string refused = "<>:\"/\\|?*";

        if (name.Length == 0) yield return "The switch needs a name.";
        else if (name.Length > 80) yield return "The name of a switch can have up to 80 characters.";

        // AutomatedLab writes a file with the name of the switch.
        if (name.Any(c => char.IsControl(c) || refused.Contains(c))) yield return $"The name of a switch cannot have these characters: {string.Join(' ', refused.ToCharArray())}";

        if (now.Switches.Any(s => s.Id != except && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
            yield return $"This host has a switch '{name}' already.";
    }

    /// <param name="hostSwitch">The switch that changes, or null for a new one.</param>
    private static void CheckDevice(HostNetwork now, SwitchSettings wanted, HostSwitch? hostSwitch, List<string> warnings, List<string> blockers)
    {
        if (wanted.Type != SwitchType.External) return;

        if (now.Interfaces.FirstOrDefault(i => i.Kind == HostInterfaceKind.Physical
                && string.Equals(i.Description, wanted.Device, StringComparison.OrdinalIgnoreCase)) is not { } adapter)
        {
            blockers.Add(string.IsNullOrEmpty(wanted.Device)
                ? "An external switch needs a physical adapter."
                : $"This host has no physical adapter '{wanted.Device}'.");
            return;
        }

        if (now.Switches.FirstOrDefault(s => s.Id != hostSwitch?.Id && s.Uplinks.Any(u => string.Equals(u.InterfaceId, adapter.Id, StringComparison.OrdinalIgnoreCase))) is { } other)
            blockers.Add($"'{adapter.Name}' belongs to the switch '{other.Name}'. An adapter can be on one switch only.");

        if (!adapter.IsEnabled) blockers.Add($"'{adapter.Name}' is turned off. Turn it on first.");

        if (!wanted.HostHasAccess && now.FindConnection() is { } connection
            && (connection.Id == adapter.Id || (hostSwitch is not null && string.Equals(connection.SwitchId, hostSwitch.Id, StringComparison.OrdinalIgnoreCase))))
            blockers.Add($"This host reaches other networks through '{connection.Name}'. Keep this host on the switch, or choose another adapter.");

        if (adapter.IsWireless) warnings.Add($"'{adapter.Name}' is Wi-Fi. All machines then share its hardware address, which some networks refuse.");

        if (now.Platform.IsVirtualMachine)
            warnings.Add("This host is a virtual machine itself. Machines on an external switch reach nothing unless the platform it runs on accepts their hardware addresses. Azure does not.");
    }

    /// <summary>"DC1, SRV1 lose", to be followed by what they lose. Null when no machine is on the switch.</summary>
    private static string? Machines(NetworkOverview view, HostSwitch hostSwitch)
    {
        var names = view.MachinesOn(hostSwitch).Select(m => m.Name).ToList();
        return names.Count == 0 ? null : $"{List(names)} {(names.Count == 1 ? "loses" : "lose")}";
    }

    private static string Name(IReadOnlyList<LabNetwork> labs)
    {
        var names = labs.Select(l => $"'{l.Lab.Name}'").Distinct().ToList();
        return names.Count == 1 ? $"The definition of lab {names[0]} names" : $"The definitions of the labs {List(names)} name";
    }

    private static string List(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" and {names.Count - 5} more" : "");

    // ---- adapters of the host ----

    /// <summary>Adds an adapter of this host to a switch, for example for another VLAN.</summary>
    public static NetworkPlanPart AddHostAdapter(NetworkOverview view, string switchId, HostAdapterSettings wanted)
    {
        var now = view.Network;
        var name = wanted.Name.Trim();

        if (now.FindProblem(Ways) is { } problem) return NetworkPlanPart.Blocked($"The adapter '{name}' cannot be planned. {problem}");
        if (now.FindSwitch(switchId) is not { } hostSwitch) return NetworkPlanPart.Blocked("The switch is gone.");
        if (now.FindLock(hostSwitch) is { } locked) return NetworkPlanPart.Blocked(locked);
        if (hostSwitch.Type == SwitchType.Private) return NetworkPlanPart.Blocked($"'{hostSwitch.Name}' is a private switch. This host cannot be on it.");

        var blockers = FindVlanProblems(wanted.VlanId).ToList();
        if (name.Length == 0) blockers.Add("The adapter needs a name.");

        // Windows calls it "vEthernet (name)", whatever switch it is on.
        if (now.Interfaces.Any(i => string.Equals(i.PortName, name, StringComparison.OrdinalIgnoreCase))) blockers.Add($"This host has an adapter '{name}' on a switch already.");

        return Make(now, new HostAdapterChange { SwitchName = hostSwitch.Name, SwitchId = hostSwitch.Id, After = wanted with { Name = name } }, [], blockers);
    }

    /// <param name="vlanId">Null for no VLAN.</param>
    public static NetworkPlanPart SetHostAdapterVlan(NetworkOverview view, string adapterId, int? vlanId)
    {
        if (FindHostAdapter(view.Network, adapterId, out var change) is { } blocked) return blocked;

        var name = $"vEthernet ({change.Before!.Name})";
        return change.Before.VlanId == vlanId
            ? NetworkPlanPart.Unchanged($"adapter:{change.SwitchName}/{change.Before.Name}", new PlanResource("Adapter of this host", name, Location: Host), $"Keep the VLAN of '{name}'")
            : Make(view.Network, change with { After = change.Before with { VlanId = vlanId } }, [], FindVlanProblems(vlanId).ToList());
    }

    public static NetworkPlanPart DeleteHostAdapter(NetworkOverview view, string adapterId)
    {
        if (FindHostAdapter(view.Network, adapterId, out var change) is { } blocked) return blocked;

        var now = view.Network;
        var adapter = now.FindInterface(adapterId)!;

        // Nothing could undo that, because the addresses are gone with the adapter.
        if (now.FindConnection()?.Id == adapter.Id) return NetworkPlanPart.Blocked($"This host reaches other networks through '{adapter.Name}'. Without it, this host has no connection.");

        var addresses = Ipv4Settings.From(adapter, now).Addresses;
        return Make(now, change, addresses.Count == 0 ? [] : [$"This host loses its address {string.Join(", ", addresses)}.", .. FindUsesOf(view, addresses)]);
    }

    private static NetworkPlanPart? FindHostAdapter(HostNetwork now, string adapterId, out HostAdapterChange change)
    {
        change = new HostAdapterChange { SwitchName = "" };

        if (now.FindProblem(Ways) is { } problem) return NetworkPlanPart.Blocked($"The adapter cannot be planned. {problem}");
        if (now.FindInterface(adapterId) is not { } adapter || now.FindSwitch(adapter.SwitchId) is not { } hostSwitch) return NetworkPlanPart.Blocked("This host has no such adapter on a switch.");
        if (now.FindLock(hostSwitch) is { } locked) return NetworkPlanPart.Blocked(locked);
        if (adapter.VlanMode is not (VlanMode.Untagged or VlanMode.Access)) return NetworkPlanPart.Blocked($"'{adapter.Name}' carries several VLANs. Lab Manager does not change that.");

        change = new HostAdapterChange
        {
            SwitchName = hostSwitch.Name,
            SwitchId = hostSwitch.Id,
            Before = new HostAdapterSettings { Name = adapter.PortName, VlanId = adapter.VlanMode == VlanMode.Access ? adapter.VlanId : null },
        };
        return null;
    }

    private static IEnumerable<string> FindVlanProblems(int? vlanId)
    {
        if (vlanId is < 1 or > 4094) yield return "A VLAN is a number from 1 to 4094.";
    }

    /// <summary>Sets how an adapter of this host gets its address, also for a physical one.</summary>
    public static NetworkPlanPart SetAddresses(NetworkOverview view, string adapterId, Ipv4Settings wanted)
    {
        var now = view.Network;
        if (FindAdapter(now, adapterId, out var adapter) is { } blocked) return blocked;

        var before = Ipv4Settings.From(adapter, now);
        var after = wanted.UseDhcp ? new Ipv4Settings { UseDhcp = true } : wanted;
        if (before == after)
            return NetworkPlanPart.Unchanged($"address:{adapter.Name}", new PlanResource("Address of this host", adapter.Name, Location: Host), $"Keep the address of '{adapter.Name}'");

        var warnings = new List<string>();
        var blockers = FindAddressProblems(now, adapter, after.Addresses.Except(before.Addresses));

        if (after.Addresses.GroupBy(a => a.Address).FirstOrDefault(g => g.Count() > 1) is { } twice) blockers.Add($"{twice.Key} is there twice.");

        if (after.Gateway is { } gateway && !after.Addresses.Any(a => a.Network.Contains(gateway) && a.Address != gateway))
            blockers.Add($"The gateway {gateway} has to be another computer in the network of an address of '{adapter.Name}'.");

        if (after.UseDhcp && now.IsInternal(adapter))
            warnings.Add($"Nothing gives out addresses on '{now.FindSwitch(adapter.SwitchId)!.Name}', unless a machine there is a DHCP server.");

        var lost = adapter.Addresses.Where(a => a.Origin != AddressOrigin.LinkLocal).Select(a => a.Address).Where(a => !after.Addresses.Any(b => b.Address == a.Address)).ToList();
        if (lost.Count > 0 && !(before.UseDhcp && after.UseDhcp))
        {
            if (!now.IsInternal(adapter)) warnings.Add($"Others no longer reach this host at {string.Join(", ", lost.Select(a => a.Address))}.");
            warnings.AddRange(FindUsesOf(view, lost));
        }

        return Make(now, new Ipv4Change { Interface = InterfaceRef.To(adapter), Before = before, After = after }, warnings, blockers);
    }

    /// <summary>What stops working when this host gives up addresses in a lab.</summary>
    private static IEnumerable<string> FindUsesOf(NetworkOverview view, IReadOnlyList<Ipv4HostAddress> addresses)
    {
        var lost = addresses.Select(a => a.Address.ToString()).ToHashSet();
        var machines = view.Host.DistinctMachines.Where(m => m.Definition?.NetworkAdapters.Any(a => lost.Contains(a.Ipv4Gateway)) == true).Select(m => m.Name).ToList();

        if (machines.Count > 0) yield return $"{List(machines)} {(machines.Count == 1 ? "uses" : "use")} it as the way to other networks.";
    }

    public static NetworkPlanPart SetDnsClient(NetworkOverview view, string adapterId, DnsClientSettings wanted)
    {
        var now = view.Network;
        if (FindAdapter(now, adapterId, out var adapter) is { } blocked) return blocked;

        var before = DnsClientSettings.From(adapter);
        var after = wanted with { Suffix = wanted.Suffix.Trim().Trim('.') };
        if (before == after)
            return NetworkPlanPart.Unchanged($"dns:{adapter.Name}", new PlanResource("DNS settings of this host", adapter.Name, Location: Host), $"Keep the DNS settings of '{adapter.Name}'");

        var blockers = new List<string>();
        if (after.Suffix.Length > 0 && Uri.CheckHostName(after.Suffix) != UriHostNameType.Dns) blockers.Add($"'{after.Suffix}' is not a domain name.");
        if (after.Servers?.Distinct().Count() != after.Servers?.Count) blockers.Add("A DNS server is there twice.");

        // Windows can ask the servers of every adapter for every name.
        return Make(now, new DnsClientChange { Interface = InterfaceRef.To(adapter), Before = before, After = after },
            after.Servers is { Count: > 0 } servers && now.IsInternal(adapter) && !before.HasSameServers(after)
                ? [$"Windows then asks {string.Join(", ", servers)} for all names, not only for those of the lab. A rule for the lab's domain is the better way."]
                : [], blockers);
    }

    /// <summary>Turns on an adapter that belongs to a switch: that of this host on it, or the physical one behind it.</summary>
    public static NetworkPlanPart EnableAdapter(NetworkOverview view, string adapterId)
    {
        var now = view.Network;
        if (now.FindProblem(Ways) is { } problem) return NetworkPlanPart.Blocked($"The adapter cannot be planned. {problem}");
        if (now.FindInterface(adapterId) is not { } adapter) return NetworkPlanPart.Blocked("The adapter is gone.");
        if (now.FindLock(adapter) is { } locked) return NetworkPlanPart.Blocked(locked);

        return adapter.IsEnabled
            ? NetworkPlanPart.Unchanged($"enable:{adapter.Name}", new PlanResource("Adapter of this host", adapter.Name, Location: Host), $"Keep '{adapter.Name}' on")
            : Make(now, new EnableAdapterChange { Interface = InterfaceRef.To(adapter) });
    }

    private static NetworkPlanPart? FindAdapter(HostNetwork now, string adapterId, out HostInterface adapter)
    {
        adapter = null!;

        if (now.FindProblem(Ways) is { } problem) return NetworkPlanPart.Blocked($"The adapter cannot be planned. {problem}");
        if (now.FindInterface(adapterId) is not { } found) return NetworkPlanPart.Blocked("The adapter is gone.");
        if (now.FindLock(found) is { } locked) return NetworkPlanPart.Blocked(locked);
        if (!found.IsEnabled) return NetworkPlanPart.Blocked($"'{found.Name}' is turned off. Turn it on first.");
        if (!found.HasIpv4)
            return NetworkPlanPart.Blocked(now.Switches.FirstOrDefault(s => s.Uplinks.Any(u => string.Equals(u.InterfaceId, found.Id, StringComparison.OrdinalIgnoreCase))) is { } owner
                ? $"'{found.Name}' belongs to the switch '{owner.Name}' and has no address of its own. This host's address is on its adapter on that switch."
                : $"IPv4 is turned off for '{found.Name}'.");

        adapter = found;
        return null;
    }

    // ---- what networks depend on ----

    /// <param name="name">One of the constants in <see cref="HostService"/>.</param>
    public static NetworkPlanPart StartService(NetworkOverview view, string name)
    {
        var now = view.Network;
        if (now.FindProblem(HostNetworkParts.Services) is { } problem) return NetworkPlanPart.Blocked($"The service cannot be planned. {problem}");

        var title = HostService.TitleOf(name);
        var service = now.FindService(name);

        // Windows also translates the addresses of these networks with it, and does not set that up again when it starts.
        var others = name == HostService.WinNat ? now.SystemNetworks.Where(n => n.Type.Equals("ICS", StringComparison.OrdinalIgnoreCase)).Select(n => n.Title).Distinct().ToList() : [];
        string[] warnings = others.Count == 0 ? []
            : [$"When it stopped, {string.Join(" and ", others)} lost the connection to other networks. That may not come back before this computer restarts."];

        return service is null or { State: HostServiceState.NotInstalled } ? NetworkPlanPart.Blocked($"{title} is not installed on this host.")
            : service.IsDisabled ? NetworkPlanPart.Blocked($"The service {title} ({name}) is disabled. Someone or a policy did that, so turn it on in the Services app if it is not wanted.")
            : service.State == HostServiceState.Running ? NetworkPlanPart.Unchanged($"service:{name}", new PlanResource("Windows service", title, name, Host), $"Keep {title} running")
            : Make(now, new StartServiceChange { Name = name, Title = title }, warnings);
    }

    /// <summary>Sets the VLAN of a machine's adapter. The plan then also needs the Machines area.</summary>
    public static NetworkPlanPart SetMachineVlan(NetworkOverview view, MachineOverview machine, HostNetworkAdapter adapter, int? vlanId)
    {
        if (machine.Host is not { } host) return NetworkPlanPart.Blocked($"'{machine.Name}' is not on this host.");
        if (adapter.VlanMode is not (VlanMode.Untagged or VlanMode.Access)) return NetworkPlanPart.Blocked($"The adapter '{adapter.Name}' of '{machine.Name}' carries several VLANs. Change it on the machine's own page.");

        int? before = adapter.VlanMode == VlanMode.Access ? adapter.VlanId : null;
        return before == vlanId
            ? NetworkPlanPart.Unchanged($"vlan:{machine.Name}/{adapter.Name}", new PlanResource("Adapter of a machine", $"{machine.Name}: {adapter.Name}", adapter.Id, Host), $"Keep the VLAN of '{machine.Name}'")
            : NetworkPlanPart.For(new MachineVlanChange
            {
                MachineId = host.Id, MachineName = machine.Name, AdapterId = adapter.Id, AdapterName = adapter.Name, Before = before, After = vlanId,
            }, [], FindVlanProblems(vlanId).ToList());
    }

    // ---- labs ----

    /// <summary>
    /// Gives this host what a lab needs from it: its address on the lab's switch, and NAT when the lab asks for it.
    /// The switch itself comes with the deployment of the lab.
    /// </summary>
    public static NetworkPlanPart PrepareLab(NetworkOverview view, LabNetwork network)
    {
        if (TrustedDefinition.WhyNot(network.Lab.Definition) is { } distrust) return NetworkPlanPart.Blocked(distrust);
        if (network.Range is not { } range) return NetworkPlanPart.Blocked($"The definition of lab '{network.Lab.Name}' has no address range for '{network.SwitchName}'.");
        if (view.FindHostAddress(network) is not { } address) return NetworkPlanPart.Blocked($"This host cannot have an address on '{network.SwitchName}'.");

        var own = FindAddressIn(view, network, range) ?? address;
        var part = SetHostAddress(view.Network, network.SwitchName, own);

        // Such a lab does not choose the address of this host. The user should know of it before it matters.
        var ignored = view.Host.DistinctMachines
            .Where(m => view.FindDistrust(m.LabName) is not null && m.Definition!.NetworkAdapters.Any(a =>
                a.Ipv4Address == own.Address.ToString() && string.Equals(a.SwitchName, network.SwitchName, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(m => m.LabName).Select(g => $"Lab '{g.Key}' gives {own.Address} to {List(g.Select(m => m.Name).ToList())}. This does not count, because somebody besides administrators can change that lab.");
        part = part with { Warnings = [.. part.Warnings, .. ignored] };

        return network.Definition.UseNat ? part.Then(ShareNat(view.Network, range)) : part;
    }

    /// <summary>The address this host has in the range of a lab already, or null.</summary>
    private static Ipv4HostAddress? FindAddressIn(NetworkOverview view, LabNetwork network, Ipv4Prefix range) =>
        view.Network.Switches.Where(s => string.Equals(s.Name, network.SwitchName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(view.Network.AdaptersOn).SelectMany(i => i.Addresses).Select(a => (Ipv4HostAddress?)a.Address)
            .FirstOrDefault(a => a!.Value.Network == range);
}
