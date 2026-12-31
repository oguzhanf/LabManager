using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.Core.Networking;

public enum FindingSeverity
{
    /// <summary>Something does not work now.</summary>
    Problem,

    /// <summary>It works, and something can stop it or stands in the way.</summary>
    Warning,

    /// <summary>Nothing is wrong, and something could work better.</summary>
    Suggestion,

    /// <summary>It is not known, because a part of the host could not be read. Never the same as "fine".</summary>
    NotChecked,
}

/// <summary>A way to fix a finding.</summary>
/// <param name="Title">What the button says: "Give this host 192.168.100.1".</param>
/// <param name="Plan">Plans the changes for the host as it is then, not as it was when the problem was found.</param>
public sealed record NetworkRepair(string Title, Func<NetworkOverview, NetworkPlanPart> Plan);

/// <summary>One problem with the networks of this host.</summary>
public sealed record NetworkFinding
{
    /// <summary>The check and the item, so the same problem has the same id later: "lab.address:lab1".</summary>
    public required string Id { get; init; }

    public required FindingSeverity Severity { get; init; }

    /// <summary>What it is about, named like <see cref="AddressClaim.Network"/>: "switch:lab1", "port:TCP 8080".</summary>
    public IReadOnlyList<string> About { get; init; } = [];

    /// <summary>What is wrong, in one sentence.</summary>
    public required string Title { get; init; }

    /// <summary>What that means for the machines or this host.</summary>
    public string Detail { get; init; } = "";

    public IReadOnlyList<CapabilityEvidence> Evidence { get; init; } = [];

    /// <summary>The best one first. Empty when only a person can fix it.</summary>
    public IReadOnlyList<NetworkRepair> Repairs { get; init; } = [];

    /// <summary>What to do by hand when no repair can.</summary>
    public string? ManualAction { get; init; }
}

/// <summary>
/// Looks for problems with the networks of this host, its labs and what they need from Windows. It only compares
/// what was read. A check whose data is missing reports nothing, and the missing part is a finding of its own.
/// </summary>
public static class NetworkDiagnosis
{
    /// <param name="plan">The addresses of all features, for conflicts and the next free network.</param>
    public static IReadOnlyList<NetworkFinding> Run(NetworkOverview view, AddressPlan plan) =>
        [
            .. new[]
            {
                CheckAddresses(view, plan), CheckNat(view), CheckLabs(view), CheckGateways(view), CheckSwitches(view), CheckAdapters(view),
                CheckServices(view), CheckVlans(view), CheckPortMappings(view), CheckRoutes(view), CheckDuplicates(view), CheckNames(view), CheckUnknown(view, plan),
            }.SelectMany(f => f).OrderBy(f => f.Severity),
        ];

    private static CapabilityEvidence Seen(string label, string value) => new(label, value);

    private static CapabilityEvidence Wrong(string label, string value) => new(label, value, EvidenceOutcome.Fail);

    private static CapabilityEvidence Expected(string label, string value) => new(label, value, EvidenceOutcome.Pass);

    // ---- addresses ----

    private static IEnumerable<NetworkFinding> CheckAddresses(NetworkOverview view, AddressPlan plan)
    {
        var known = new Lazy<IReadOnlyList<AddressClaim>>(() => HostAddresses.From(view.Trusted).Claims);

        foreach (var overlap in plan.Overlaps.Where(o => o.IsConflict))
        {
            var (a, b) = (overlap.First, overlap.Second);

            // Two networks in Azure can be in each other's way too.
            var free = new[] { a, b }.Any(c => c.Zone == AddressClaim.HostZone) ? plan.FindFreeOnHost() : plan.FindFree();

            // A NAT range that is too wide can be made again. Everything else needs new addresses for its machines.
            var labs = a.Use != AddressUse.Container ? [] : known.Value.Where(c => a.Holds.Contains(c.Network) && c.Use == AddressUse.Network).Select(c => c.Range).Distinct().ToList();
            var smaller = labs.Count > 0 && Ipv4Prefix.Covering(labs) is var covering && !covering.Overlaps(b.Range) ? covering : (Ipv4Prefix?)null;

            yield return new NetworkFinding
            {
                Id = $"address:{a.Network}/{b.Network}",
                About = [a.Network, b.Network],
                Severity = a.Exists && b.Exists ? FindingSeverity.Problem : FindingSeverity.Warning,
                Title = overlap.Text,
                Detail = a.Exists && b.Exists ? "" : "One of them is only planned. It will not work when it is created.",
                Evidence = [Seen(Capitalize(a.Owner), Describe(a)), Seen(Capitalize(b.Owner), Describe(b)), Wrong("Used by both", overlap.Range.ToString())],
                Repairs = smaller is { } range ? [new NetworkRepair($"Limit NAT to {range}", v => HostNetworkPlanner.SetNatRange(v.Network, range))] : [],
                ManualAction = smaller is not null ? null
                    : $"Give one of them other addresses.{(free is { } next ? $" {next} is free." : "")}"
                      + (b.Network.StartsWith("system:", StringComparison.Ordinal) || a.Network.StartsWith("system:", StringComparison.Ordinal)
                          ? " Windows chooses new addresses for its own networks after a restart." : ""),
            };
        }

        static string Describe(AddressClaim claim) => claim.Description.Length > 0 ? $"{claim.Range}. {claim.Description}" : claim.Range.ToString();
    }

    private static string Capitalize(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    // ---- NAT ----

    private static IEnumerable<NetworkFinding> CheckNat(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.Nat | HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.SystemNetworks)) yield break;

        var ours = now.NatNetworks.Where(n => now.FindLock(n) is null && n.Range is not null).ToList();

        if (ours.Count > 1)
        {
            yield return new NetworkFinding
            {
                Id = "nat.several",
                About = ours.Select(n => $"nat:{n.Name}").ToList(),
                Severity = FindingSeverity.Problem,
                Title = $"This host has {ours.Count} NAT networks, and Windows supports one.",
                Detail = "Which of them works can change from one restart to the next.",
                Evidence = ours.Select(n => Wrong(n.Name, n.Range.ToString()!)).ToList(),
                Repairs = [new NetworkRepair("Combine them into one", v => v.Network.NatNetworks.FirstOrDefault(n => n.Range is not null) is { } first
                    ? HostNetworkPlanner.ShareNat(v.Network, first.Range!.Value) : NetworkPlanPart.Blocked("There is no NAT network any more."))],
            };
        }

        foreach (var nat in ours)
        {
            var range = nat.Range!.Value;
            var planned = view.LabNetworks.Any(l => l.Range is { } lab && range.Contains(lab));

            if (view.LabProblem is null && view.SwitchesBehind(nat).Count == 0 && !planned)
                yield return new NetworkFinding
                {
                    Id = $"nat.unused:{nat.Name}",
                    About = [$"nat:{nat.Name}"],
                    Severity = FindingSeverity.Warning,
                    Title = $"The NAT network '{nat.Name}' serves no switch.",
                    Detail = "Windows supports one NAT network, so this one stands in the way of the next lab that needs it.",
                    Evidence = [Seen("Range", range.ToString()), Wrong("Switches in this range", "None")],
                    Repairs = [new NetworkRepair($"Delete '{nat.Name}'", v => HostNetworkPlanner.DeleteNat(v.Network, nat.Name))],
                };
        }
    }

    // ---- what labs need from this host ----

    private static IEnumerable<NetworkFinding> CheckLabs(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.SystemNetworks)) yield break;

        foreach (var lab in view.LabNetworks.Where(l => l is { IsInternal: true, Range: not null }).DistinctBy(l => l.SwitchName, StringComparer.OrdinalIgnoreCase))
        {
            // Without its switch the lab is not deployed, and then nothing is missing yet.
            if (FindSwitch(view, lab.SwitchName) is not { } hostSwitch || now.FindOwner(hostSwitch) is not null) continue;

            var range = lab.Range!.Value;
            var name = $"lab '{lab.Lab.Name}'";
            var repair = new NetworkRepair("Set up this host for the lab", v => v.LabNetworks.FirstOrDefault(l => l.Lab.Name == lab.Lab.Name && l.SwitchName == lab.SwitchName) is { } network
                ? HostNetworkPlanner.PrepareLab(v, network) : NetworkPlanPart.Blocked($"There is no {name} any more."));

            var addresses = now.AdaptersOn(hostSwitch).SelectMany(i => i.Addresses).Select(a => a.Address).ToList();
            var isIn = addresses.Any(a => range.Contains(a.Address));
            var hasNat = now.NatNetworks.Any(n => n.Range?.Contains(range) == true);
            var knowsNat = now.Knows(HostNetworkParts.Nat);

            if (!isIn)
                yield return new NetworkFinding
                {
                    Id = $"lab.address:{lab.SwitchName}",
                    About = [HostAddresses.SwitchKey(lab.SwitchName), .. now.AdaptersOn(hostSwitch).Select(i => $"adapter:{i.Id}")],
                    Severity = FindingSeverity.Problem,
                    Title = $"This host has no address in the network of {name}.",
                    Detail = "It cannot reach the machines of the lab, and AutomatedLab cannot set them up." + (lab.Definition.UseNat ? " The machines do not reach other networks either." : ""),
                    Evidence =
                    [
                        Seen("Network of the lab", range.ToString()),
                        Wrong($"This host on '{hostSwitch.Name}'", addresses.Count == 0 ? "No address" : string.Join(", ", addresses)),
                        .. view.FindHostAddress(lab) is { } wanted ? [Expected("Should be", wanted.ToString())] : Array.Empty<CapabilityEvidence>(),
                    ],
                    Repairs = [repair],
                };
            else if (lab.Definition.UseNat && knowsNat && !hasNat)
                yield return new NetworkFinding
                {
                    Id = $"lab.nat:{lab.SwitchName}",
                    About = [HostAddresses.SwitchKey(lab.SwitchName)],
                    Severity = FindingSeverity.Problem,
                    Title = $"The machines of {name} do not reach other networks.",
                    Detail = "The lab is set up to use NAT, and no NAT network covers it.",
                    Evidence =
                    [
                        Seen("Network of the lab", range.ToString()),
                        Wrong("NAT networks of this host", now.NatNetworks.Count == 0 ? "None" : string.Join(", ", now.NatNetworks.Select(n => $"{n.Name} ({n.Range})"))),
                    ],
                    Repairs = [repair],
                };
        }
    }

    private static HostSwitch? FindSwitch(NetworkOverview view, string name) =>
        view.Network.Switches.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The plan of a repair with values from lab files. They are looked up again, in the labs that nobody else can change:
    /// a lab can be gone or be another one since the problem was found.
    /// </summary>
    /// <param name="labs">The labs that the finding is about.</param>
    /// <param name="plan">Gets <see cref="NetworkOverview.Trusted"/>. Null when the values are not there.</param>
    private static NetworkPlanPart FromLabs(NetworkOverview view, IEnumerable<string> labs, Func<NetworkOverview, NetworkPlanPart?> plan) =>
        plan(view.Trusted) ?? NetworkPlanPart.Blocked(labs.Select(view.FindDistrust).FirstOrDefault(d => d is not null) ?? "The labs have changed since this problem was found. Check again.");

    /// <summary>The adapters of the machines on this host, as their labs define them.</summary>
    private static IEnumerable<(MachineOverview Machine, LabNetworkAdapter Adapter)> FindAdapters(NetworkOverview view) =>
        view.Host.DistinctMachines.Where(m => m is { IsDeployed: true, Definition: not null }).SelectMany(m => m.Definition!.NetworkAdapters, (m, a) => (m, a));

    private static bool IsOn(LabNetworkAdapter adapter, string switchName) => string.Equals(adapter.SwitchName, switchName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The machines whose gateway nobody has.</summary>
    private static IEnumerable<NetworkFinding> CheckGateways(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.Adapters | HostNetworkParts.Switches)) yield break;

        static Ipv4Prefix? FindRange(NetworkOverview view, string switchName, Ipv4Address address) =>
            view.LabNetworksOn(switchName).Select(l => l.Range).FirstOrDefault(r => r?.Contains(address) == true);

        var adapters = FindAdapters(view)
            .Where(x => !x.Adapter.UseDhcp && Ipv4Address.TryParse(x.Adapter.Ipv4Gateway, out _) && Ipv4Address.TryParse(x.Adapter.Ipv4Address, out _));

        foreach (var group in adapters.GroupBy(x => (Switch: x.Adapter.SwitchName.ToUpperInvariant(), x.Adapter.Ipv4Gateway)))
        {
            var gateway = Ipv4Address.Parse(group.Key.Ipv4Gateway);
            var switchName = group.First().Adapter.SwitchName;
            if (FindSwitch(view, switchName) is not { } hostSwitch || hostSwitch.Type == SwitchType.External || now.FindOwner(hostSwitch) is not null) continue;
            if (now.AdaptersOn(hostSwitch).Any(i => i.Addresses.Any(a => a.Address.Address == gateway)) || !view.IsUnused(gateway)) continue;

            // Then the finding about the missing address says it all.
            var ranges = view.LabNetworksOn(switchName).Select(l => l.Range).OfType<Ipv4Prefix>().ToList();
            if (ranges.Count > 0 && !now.AdaptersOn(hostSwitch).SelectMany(i => i.Addresses).Any(a => ranges.Any(r => r.Contains(a.Address.Address)))) continue;

            var names = group.Select(x => x.Machine.Name).Distinct().ToList();
            var range = FindRange(view, switchName, gateway);

            yield return new NetworkFinding
            {
                Id = $"machine.gateway:{switchName}/{gateway}",
                About = [HostAddresses.SwitchKey(switchName)],
                Severity = FindingSeverity.Problem,
                Title = $"{Join(names)} {(names.Count == 1 ? "uses" : "use")} the gateway {gateway}, and nothing has that address.",
                Detail = "They do not reach other networks.",
                Evidence =
                [
                    Seen("Switch", hostSwitch.Name),
                    Seen("Gateway in the lab definition", gateway.ToString()),
                    Wrong("This host on the switch", string.Join(", ", now.AdaptersOn(hostSwitch).SelectMany(i => i.Addresses).Select(a => a.Address)) is { Length: > 0 } own ? own : "No address"),
                ],
                Repairs = range is not null && now.AdaptersOn(hostSwitch).Any()
                    ? [new NetworkRepair($"Give this host {gateway}", v => FromLabs(v, group.Select(x => x.Machine.LabName), known =>
                        FindRange(known, switchName, gateway) is { } network && FindAdapters(known).Any(x => IsOn(x.Adapter, switchName) && x.Adapter.Ipv4Gateway == group.Key.Ipv4Gateway)
                            ? HostNetworkPlanner.SetHostAddress(v.Network, switchName, new Ipv4HostAddress(gateway, network.Length)) : null))]
                    : [],
                ManualAction = range is null ? "Give the machines a gateway that is in their network." : null,
            };
        }
    }

    private static string Join(IReadOnlyList<string> names) => string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" and {names.Count - 5} more" : "");

    // ---- switches and adapters ----

    private static IEnumerable<NetworkFinding> CheckSwitches(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.Adapters | HostNetworkParts.Switches)) yield break;

        foreach (var hostSwitch in now.Switches.Where(s => s.Type == SwitchType.External))
        {
            var machines = view.MachinesOn(hostSwitch).Select(m => m.Name).ToList();
            var affected = machines.Count == 0 ? "No machine uses it now." : $"{Join(machines)} {(machines.Count == 1 ? "has" : "have")} no connection to the physical network.";
            var uplinks = hostSwitch.Uplinks.Select(u => now.FindInterface(u.InterfaceId)).OfType<HostInterface>().ToList();

            if (uplinks.Count == 0)
            {
                var used = now.Switches.SelectMany(s => s.Uplinks).Select(u => u.InterfaceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var free = now.Interfaces.Where(i => i is { Kind: HostInterfaceKind.Physical, IsEnabled: true } && !used.Contains(i.Id)).OrderByDescending(i => i.IsConnected).ToList();

                yield return new NetworkFinding
                {
                    Id = $"switch.adapter:{hostSwitch.Name}",
                    About = [HostAddresses.SwitchKey(hostSwitch.Name)],
                    Severity = machines.Count > 0 ? FindingSeverity.Problem : FindingSeverity.Warning,
                    Title = $"The external switch '{hostSwitch.Name}' has lost its physical adapter.",
                    Detail = affected,
                    Evidence = [Wrong("Physical adapter", "Not on this host any more"), Seen("Free adapters", free.Count == 0 ? "None" : string.Join(", ", free.Select(i => i.Name)))],
                    Repairs = free.Take(3).Select(i => new NetworkRepair($"Connect it to '{i.Name}'", v => v.Network.FindSwitch(hostSwitch.Id) is { } live
                        ? HostNetworkPlanner.ChangeSwitch(v, live.Id, SwitchSettings.From(live, v.Network) with { Device = i.Description })
                        : NetworkPlanPart.Blocked("The switch is gone."))).ToList(),
                    ManualAction = free.Count == 0 ? "Connect the adapter again, or install one." : null,
                };
            }
            else if (uplinks.All(i => i.IsEnabled && !i.IsConnected))
                yield return new NetworkFinding
                {
                    Id = $"switch.cable:{hostSwitch.Name}",
                    About = [HostAddresses.SwitchKey(hostSwitch.Name), .. uplinks.Select(i => $"adapter:{i.Id}")],
                    Severity = machines.Count > 0 ? FindingSeverity.Problem : FindingSeverity.Warning,
                    Title = $"The adapter of the external switch '{hostSwitch.Name}' is not connected.",
                    Detail = affected,
                    Evidence = uplinks.Select(i => Wrong(i.Name, i.IsWireless ? "Not connected to Wi-Fi" : "No cable")).ToList(),
                    ManualAction = uplinks.All(i => i.IsWireless) ? "Connect Wi-Fi." : "Check the cable and the device at its other end.",
                };
        }
    }

    private static IEnumerable<NetworkFinding> CheckAdapters(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.SystemNetworks)) yield break;

        foreach (var adapter in now.Interfaces.Where(i => !i.IsEnabled))
        {
            var owner = now.FindSwitch(adapter.SwitchId)
                ?? now.Switches.FirstOrDefault(s => s.Uplinks.Any(u => string.Equals(u.InterfaceId, adapter.Id, StringComparison.OrdinalIgnoreCase)));
            if (owner is null || now.FindOwner(owner) is not null) continue;

            yield return new NetworkFinding
            {
                Id = $"adapter.off:{adapter.Name}",
                About = [$"adapter:{adapter.Id}", HostAddresses.SwitchKey(owner.Name)],
                Severity = FindingSeverity.Problem,
                Title = $"The adapter '{adapter.Name}' is turned off.",
                Detail = adapter.SwitchId.Length > 0 ? $"This host does not reach machines on the switch '{owner.Name}'." : $"Machines on the switch '{owner.Name}' do not reach the physical network.",
                Evidence = [Seen("Switch", owner.Name), Wrong("State", "Off")],
                Repairs = [new NetworkRepair("Turn it on", v => HostNetworkPlanner.EnableAdapter(v, adapter.Id))],
            };
        }
    }

    // ---- services ----

    private static IEnumerable<NetworkFinding> CheckServices(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.Services)) yield break;

        var systemSwitches = now.Switches.Select(s => (Switch: s, Owner: now.FindOwner(s) ?? SystemNetwork.FromWellKnownSwitch(s.Id, s.Name))).Where(x => x.Owner is not null).ToList();
        var onDefaultSwitch = systemSwitches.Where(x => x.Owner!.Feature == SystemFeature.DefaultSwitch).SelectMany(x => view.MachinesOn(x.Switch)).Select(m => m.Name).ToList();
        var needsNat = now.NatNetworks.Count > 0 || view.LabNetworks.Any(l => l is { IsInternal: true, IsDeployed: true } && l.Definition.UseNat);

        foreach (var (name, isNeeded, effect) in new[]
                 {
                     (HostService.WinNat, needsNat, "Machines behind NAT do not reach other networks."),
                     (HostService.HostNetworkService, systemSwitches.Count > 0, $"{Join(systemSwitches.Select(x => x.Owner!.Title).Distinct().ToList())} cannot work without it."),
                     (HostService.ConnectionSharing, onDefaultSwitch.Count > 0, $"{Join(onDefaultSwitch)} on the Default Switch get no address and no connection to other networks."),
                 })
        {
            if (!isNeeded || now.FindService(name) is not { State: HostServiceState.Stopped } service) continue;

            yield return new NetworkFinding
            {
                Id = $"service:{name}",
                Severity = FindingSeverity.Problem,
                Title = $"{HostService.TitleOf(name)} is not running.",
                Detail = Capitalize(effect),
                Evidence = [new CapabilityEvidence($"Service {name}", service.IsDisabled ? "Disabled" : "Stopped", EvidenceOutcome.Fail, $"Win32_Service {name}")],
                Repairs = service.IsDisabled ? [] : [new NetworkRepair("Start it", v => HostNetworkPlanner.StartService(v, name))],
                ManualAction = service.IsDisabled ? "Someone or a policy disabled it. Allow it again in the Services app." : null,
            };
        }
    }

    // ---- VLANs ----

    /// <summary>Machines in another VLAN than their lab defines, and this host in another one than all of them.</summary>
    private static IEnumerable<NetworkFinding> CheckVlans(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.Switches | HostNetworkParts.Adapters | HostNetworkParts.SystemNetworks)) yield break;

        static string Text(int? vlanId) => vlanId is { } id ? $"VLAN {id}" : "no VLAN";
        static int? Planned(LabNetworkAdapter plan) => plan.AccessVlanId > 0 ? plan.AccessVlanId : null;
        var live = new List<(HostSwitch Switch, int? VlanId)>();

        foreach (var machine in view.Host.DistinctMachines.Where(m => m is { Host: not null, Definition: not null }))
        {
            foreach (var hostSwitch in now.Switches)
            {
                var adapters = machine.Host!.NetworkAdapters.Where(a => string.Equals(a.SwitchId, hostSwitch.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                var planned = machine.Definition!.NetworkAdapters.Where(a => IsOn(a, hostSwitch.Name)).ToList();

                // With several on one switch nothing tells which is which.
                if (adapters is not [var adapter] || planned is not [var plan] || adapter.VlanMode is not (VlanMode.Untagged or VlanMode.Access)) continue;

                int? isIn = adapter.VlanMode == VlanMode.Access ? adapter.VlanId : null;
                var shouldBe = Planned(plan);
                live.Add((hostSwitch, isIn));
                if (isIn == shouldBe) continue;

                yield return new NetworkFinding
                {
                    Id = $"machine.vlan:{machine.Name}/{hostSwitch.Name}",
                    About = [HostAddresses.SwitchKey(hostSwitch.Name)],
                    Severity = FindingSeverity.Warning,
                    Title = $"'{machine.Name}' is in another VLAN than its lab defines.",
                    Detail = "It does not reach machines that are in the VLAN of the lab.",
                    Evidence = [Seen("Switch", hostSwitch.Name), Wrong("Is in", Text(isIn)), Expected("The lab defines", Text(shouldBe))],
                    Repairs = [new NetworkRepair($"Set it to {Text(shouldBe)}", v => FromLabs(v, [machine.LabName], known =>
                        FindAdapters(known).FirstOrDefault(x => x.Machine.Host?.Id == machine.Host.Id && IsOn(x.Adapter, hostSwitch.Name)) is ({ Host: { } host } found, { } wanted) && Planned(wanted) == shouldBe
                        && host.NetworkAdapters.FirstOrDefault(a => a.Id == adapter.Id) is { } current ? HostNetworkPlanner.SetMachineVlan(v, found, current, shouldBe) : null))],
                };
            }
        }

        foreach (var group in live.GroupBy(x => x.Switch))
        {
            if (now.FindOwner(group.Key) is not null || group.Select(x => x.VlanId).Distinct().ToList() is not [var machines] || now.AdaptersOn(group.Key).ToList() is not [var own]) continue;

            int? host = own.VlanMode == VlanMode.Access ? own.VlanId : null;
            if (own.VlanMode is not (VlanMode.Untagged or VlanMode.Access) || host == machines || group.Key.Type != SwitchType.Internal) continue;

            yield return new NetworkFinding
            {
                Id = $"host.vlan:{group.Key.Name}",
                About = [HostAddresses.SwitchKey(group.Key.Name), $"adapter:{own.Id}"],
                Severity = FindingSeverity.Problem,
                Title = $"This host is in another VLAN than the machines on '{group.Key.Name}'.",
                Detail = "It does not reach them, and they do not reach other networks through it.",
                Evidence = [Wrong("This host", Text(host)), Seen("The machines", Text(machines))],
                Repairs = [new NetworkRepair($"Set this host to {Text(machines)}", v => HostNetworkPlanner.SetHostAdapterVlan(v, own.Id, machines))],
            };
        }
    }

    // ---- port mappings and routes ----

    private static IEnumerable<NetworkFinding> CheckPortMappings(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.Nat)) yield break;

        foreach (var mapping in now.PortMappings.Where(m => view.IsUnused(m.InternalAddress)))
        {
            var name = PortMappingChange.Describe(mapping);

            yield return new NetworkFinding
            {
                Id = $"port:{name}",
                About = [$"port:{name}"],
                Severity = FindingSeverity.Warning,
                Title = $"{name} of this host goes to {mapping.InternalAddress}, and no machine has that address.",
                Detail = "Connections to this port lead nowhere.",
                Evidence = [Seen("NAT network", mapping.NatName), Wrong(mapping.InternalAddress.ToString(), "No machine")],
                Repairs = [new NetworkRepair("Delete the port mapping", v => HostNetworkPlanner.DeletePortMapping(v.Network, mapping))],
            };
        }

        if (now.LeftoverMappings.Count > 0)
            yield return new NetworkFinding
            {
                Id = "port.leftover",
                Severity = FindingSeverity.Suggestion,
                Title = now.LeftoverMappings.Count == 1
                    ? "A port mapping does nothing, because its NAT network was deleted."
                    : $"{now.LeftoverMappings.Count} port mappings do nothing, because their NAT network was deleted.",
                Detail = "Windows keeps the port mappings of a NAT network that is deleted, and never uses them again.",
                Evidence = now.LeftoverMappings.Select(m => Wrong(PortMappingChange.Describe(m), $"{m.InternalAddress}, in '{m.NatName}'")).ToList(),
                Repairs = [new NetworkRepair(now.LeftoverMappings.Count == 1 ? "Delete it" : "Delete them", v => HostNetworkPlanner.DeleteLeftoverMappings(v.Network))],
            };
    }

    private static IEnumerable<NetworkFinding> CheckRoutes(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.Routes | HostNetworkParts.Adapters | HostNetworkParts.Switches)) yield break;

        foreach (var route in now.Routes.Where(r => r is { IsSaved: true, NextHop: not null, IsDefault: false }))
        {
            if (now.FindInterface(route.InterfaceId) is not { } adapter || !now.IsInternal(adapter) || !view.IsUnused(route.NextHop!.Value)) continue;

            yield return new NetworkFinding
            {
                Id = $"route:{route.Destination}",
                About = [$"route:{route.Destination}"],
                Severity = FindingSeverity.Warning,
                Title = $"The route to {route.Destination} goes through {route.NextHop}, and no machine has that address.",
                Detail = $"This host does not reach {route.Destination}.",
                Evidence = [Seen("Adapter", adapter.Name), Wrong(route.NextHop.ToString()!, "No machine")],
                Repairs = [new NetworkRepair("Delete the route", v => HostNetworkPlanner.DeleteRoute(v.Network, route.Destination, route.NextHop))],
            };
        }
    }

    // ---- the same address twice ----

    private static IEnumerable<NetworkFinding> CheckDuplicates(NetworkOverview view)
    {
        var now = view.Network;

        // What a machine reports counts more than what its lab planned: someone may have solved this already.
        static IEnumerable<(MachineOverview Machine, LabNetworkAdapter Adapter)> FindUsed(NetworkOverview view) => FindAdapters(view).Where(x =>
            !x.Adapter.UseDhcp && Ipv4Address.TryParse(x.Adapter.Ipv4Address, out _) && x.Machine.Host!.GuestIpAddresses is var reported && (reported.Count == 0 || reported.Contains(x.Adapter.Ipv4Address)));

        static Ipv4HostAddress? FindBetter(NetworkOverview view, string switchName) => view.LabNetworksOn(switchName).Select(view.FindHostAddress).FirstOrDefault(a => a is not null);

        foreach (var group in FindUsed(view).GroupBy(x => (Switch: x.Adapter.SwitchName.ToUpperInvariant(), x.Adapter.Ipv4Address)))
        {
            var names = group.Select(x => x.Machine.Name).Distinct().ToList();
            var address = Ipv4Address.Parse(group.Key.Ipv4Address);
            var switchName = group.First().Adapter.SwitchName;
            var own = FindSwitch(view, switchName) is { } hostSwitch ? now.AdaptersOn(hostSwitch).FirstOrDefault(i => i.Addresses.Any(a => a.Address.Address == address)) : null;

            if (own is not null)
            {
                yield return new NetworkFinding
                {
                    Id = $"address.host:{address}",
                    About = [HostAddresses.SwitchKey(switchName), $"adapter:{own.Id}"],
                    Severity = FindingSeverity.Problem,
                    Title = $"This host and '{names[0]}' both have the address {address}.",
                    Detail = "Which of them answers is a matter of chance.",
                    Evidence = [Wrong($"This host on '{own.Name}'", address.ToString()), Wrong(names[0], address.ToString())],
                    Repairs = FindBetter(view, switchName) is { } free
                        ? [new NetworkRepair($"Give this host {free}", v => FromLabs(v, group.Select(x => x.Machine.LabName), known =>
                            FindUsed(known).Any(x => IsOn(x.Adapter, switchName) && x.Adapter.Ipv4Address == group.Key.Ipv4Address) && FindBetter(known, switchName) == free && v.Network.FindInterface(own.Id) is { } adapter
                                ? HostNetworkPlanner.SetAddresses(v, own.Id, Ipv4Settings.From(adapter, v.Network) is var settings
                                    ? settings with { Addresses = [.. settings.Addresses.Where(a => a.Address != address), free] } : settings) : null))]
                        : [],
                };
            }
            else if (names.Count > 1)
                yield return new NetworkFinding
                {
                    Id = $"address.machines:{switchName}/{address}",
                    About = [HostAddresses.SwitchKey(switchName)],
                    Severity = FindingSeverity.Problem,
                    Title = $"{Join(names)} have the same address {address}.",
                    Detail = "Windows turns the address off on all of them but one.",
                    Evidence = names.Select(n => Wrong(n, address.ToString())).ToList(),
                    ManualAction = "Give each of them an address of its own, in Windows on the machine.",
                };
        }
    }

    // ---- names ----

    private static IEnumerable<NetworkFinding> CheckNames(NetworkOverview view)
    {
        var now = view.Network;
        if (!now.Knows(HostNetworkParts.NameRules)) yield break;

        static NetworkRepair Ask(LabDomain domain) =>
            new($"Use the DNS servers of '{domain.LabName}'", v => FromLabs(v, [domain.LabName], known =>
                known.Domains.FirstOrDefault(d => d.Name == domain.Name) is { } live ? HostNetworkPlanner.SetNameRule(v.Network, live.Name, live.Servers) : null));

        foreach (var rule in now.NameRules.Where(r => r.IsOurs))
        {
            var domain = NameRuleChange.DomainOf(rule);

            if (now.NameRulesComeFromPolicy)
            {
                yield return new NetworkFinding
                {
                    Id = $"name.policy:{domain}",
                    About = [$"name:{domain}"],
                    Severity = FindingSeverity.Warning,
                    Title = $"Windows ignores the name rule for {domain}.",
                    Detail = "Group Policy manages name rules on this host, and then only its rules count.",
                    Evidence = [Seen("Rule", $"{domain}: {string.Join(", ", rule.Servers)}"), Wrong("Name rules from Group Policy", "In use")],
                    ManualAction = "Ask the administrator of the policy to add the rule, or delete it here.",
                    Repairs = [new NetworkRepair("Delete the rule", v => HostNetworkPlanner.DeleteNameRule(v.Network, domain))],
                };
                continue;
            }

            // A server elsewhere, for example behind a VPN, is not known here. That is no reason to doubt it, unless
            // nothing leads there and no lab has the domain: then the rule is left over from one.
            var servers = rule.Servers.Select(s => Ipv4Address.TryParse(s, out var server) ? server : (Ipv4Address?)null).OfType<Ipv4Address>().ToList();
            var lab = view.Domains.FirstOrDefault(d => d.Name == domain);
            var isLocal = servers.All(s => now.FindInterfaceFor(s) is { } adapter && now.IsInternal(adapter));
            var isLeftOver = view.LabProblem is null && servers.All(s => now.FindRouteTo(s) is null or { IsDefault: true })
                && !view.Host.Labs.SelectMany(l => l.Definition.DomainNames).Contains(domain, StringComparer.OrdinalIgnoreCase);

            if (servers.Count == 0 || !now.Knows(HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.Routes)
                || !servers.All(view.IsUnused) || !(isLocal || isLeftOver)) continue;

            yield return new NetworkFinding
            {
                Id = $"name.server:{domain}",
                About = [$"name:{domain}"],
                Severity = isLocal ? FindingSeverity.Problem : FindingSeverity.Warning,
                Title = isLocal ? $"Names in {domain} are asked from {string.Join(", ", rule.Servers)}, and no machine has that address."
                    : $"The name rule for {domain} seems to be left over from a lab.",
                Detail = isLocal ? $"This host cannot resolve names in {domain}." : "No lab on this host has this domain, and nothing leads to its DNS server.",
                Evidence = [Wrong("Rule asks", string.Join(", ", rule.Servers)), .. lab is not null ? [Expected("Domain controllers", string.Join(", ", lab.Servers))] : Array.Empty<CapabilityEvidence>()],
                Repairs = [.. lab is not null ? [Ask(lab)] : Array.Empty<NetworkRepair>(), new NetworkRepair("Delete the rule", v => HostNetworkPlanner.DeleteNameRule(v.Network, domain))],
            };
        }

        if (now.NameRulesComeFromPolicy) yield break;

        foreach (var domain in view.Domains)
        {
            var asked = now.Interfaces.SelectMany(i => i.DnsServers);
            if (now.NameRules.Any(r => r.Covers(domain.Name)) || domain.Servers.Any(asked.Contains)
                || HostNetworkPlanner.SetNameRule(now, domain.Name, domain.Servers).Blockers.Count > 0) continue;

            yield return new NetworkFinding
            {
                Id = $"name.missing:{domain.Name}",
                Severity = FindingSeverity.Suggestion,
                Title = $"This host does not know the names in {domain.Name}.",
                Detail = $"A rule can send only these names to the domain controllers of lab '{domain.LabName}'. All other names stay with your own DNS servers.",
                Evidence = [Seen("Domain controllers", string.Join(", ", domain.Servers)), Seen("Rule for this domain", "None")],
                Repairs = [Ask(domain)],
            };
        }
    }

    // ---- what could not be checked ----

    private static IEnumerable<NetworkFinding> CheckUnknown(NetworkOverview view, AddressPlan plan)
    {
        var known = new HashSet<string>();

        foreach (var problem in view.Network.Problems)
        {
            known.Add(problem.Message);
            yield return NotChecked($"unknown:{problem.Part}", problem.Message);
        }

        if (!view.Host.HostStateKnown) yield return NotChecked("unknown:machines", "The virtual machines could not be read.");
        if (view.LabProblem is { } labs)
        {
            known.Add(labs);
            yield return NotChecked("unknown:labs", labs);
        }

        // The address plan repeats the parts of this host.
        foreach (var problem in plan.Problems.Where(p => !known.Any(p.Contains))) yield return NotChecked($"unknown:{problem}", problem);

        static NetworkFinding NotChecked(string id, string message) => new()
        {
            Id = id,
            Severity = FindingSeverity.NotChecked,
            Title = message,
            Detail = "Problems there are not shown.",
        };
    }
}
