using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.Core.Networking;

/// <summary>A network that a lab defines. AutomatedLab makes a virtual switch with the same name for it.</summary>
/// <param name="Range">Null when the definition has none that can be read.</param>
public sealed record LabNetwork(LabOverview Lab, VirtualNetworkDefinition Definition, Ipv4Prefix? Range)
{
    public string SwitchName => Definition.Name;

    /// <summary>True for a switch that only machines and this host are on.</summary>
    public bool IsInternal => Definition.SwitchType.Equals(nameof(SwitchType.Internal), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when at least one machine of the lab exists.</summary>
    public bool IsDeployed => Lab.DeployedCount > 0;
}

/// <summary>A domain of a lab that is on this host, with the machines that know its names.</summary>
/// <param name="Servers">Its domain controllers.</param>
public sealed record LabDomain(string Name, string LabName, IReadOnlyList<Ipv4Address> Servers);

/// <summary>The networking of this host joined with its labs and machines: who uses what.</summary>
public sealed class NetworkOverview
{
    private static readonly string[] DomainControllerRoles = ["RootDC", "FirstChildDC", "DC"];

    /// <param name="network">Read without <see cref="HostNetworkParts.Machines"/>: these come from the host view.</param>
    /// <param name="host">With everything the app knows. Only what is on this host is used.</param>
    /// <param name="labProblem">Why the labs could not be read, or null. Without them, much looks unused that is not.</param>
    public NetworkOverview(HostNetwork network, HostOverview host, string? labProblem = null)
    {
        host = OnThisHost(host);

        Network = host.HostStateKnown && (network.Parts & HostNetworkParts.Machines) == 0
            ? network with
            {
                Parts = network.Parts | HostNetworkParts.Machines,
                Machines = host.DistinctMachines.Select(m => m.Host).OfType<HostVirtualMachine>().ToList(),
            }
            : network;
        Host = host;
        LabProblem = labProblem;

        // A copy of a lab names the same networks as the lab itself.
        LabNetworks = host.Labs.Where(l => !l.IsDuplicateOfAnotherLab)
            .SelectMany(l => l.Definition.Networks.Where(n => n.Platform == LabPlatform.HyperV),
                (l, n) => new LabNetwork(l, n, Ipv4Prefix.TryParse(n.AddressSpace, out var range) ? range : null))
            .ToList();

        Domains = host.DistinctMachines
            .Where(m => m is { IsDeployed: true, Definition.DomainName.Length: > 0 } && m.RoleNames.Any(DomainControllerRoles.Contains))
            .SelectMany(m => m.Definition!.NetworkAdapters, (m, a) => (Domain: m.Definition!.DomainName.ToLowerInvariant(), m.LabName, a.Ipv4Address))
            .Where(x => Ipv4Address.TryParse(x.Ipv4Address, out _)).GroupBy(x => x.Domain).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new LabDomain(g.Key, g.First().LabName, g.Select(x => Ipv4Address.Parse(x.Ipv4Address)).Distinct().ToList()))
            .ToList();
    }

    /// <summary>
    /// A lab can have machines and networks in Azure. Neither their names nor their addresses mean anything here: a
    /// virtual network with the name of a switch is another network. The Azure feature adds them to the address plan.
    /// </summary>
    private static HostOverview OnThisHost(HostOverview host) => host with
    {
        Labs = host.Labs.Select(l => l with { Machines = l.Machines.Where(m => m.Platform == LabPlatform.HyperV).ToList() }).ToList(),
    };

    public HostNetwork Network { get; }

    /// <summary>The labs with the machines they have on this host. What they have in Azure is left out.</summary>
    public HostOverview Host { get; }

    /// <summary>Why the lab definitions are missing here, ready to show, or null when they were read.</summary>
    public string? LabProblem { get; }

    /// <summary>Every network that a lab has on this host, also of labs that are not deployed.</summary>
    public IReadOnlyList<LabNetwork> LabNetworks { get; }

    /// <summary>The domains of deployed labs that have a domain controller.</summary>
    public IReadOnlyList<LabDomain> Domains { get; }

    /// <summary>The networks that labs define for a switch. An extension of a lab names the switch of that lab.</summary>
    public IReadOnlyList<LabNetwork> LabNetworksOn(string switchName) =>
        LabNetworks.Where(n => string.Equals(n.SwitchName, switchName, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>The machines with an adapter on a switch.</summary>
    public IReadOnlyList<MachineOverview> MachinesOn(HostSwitch hostSwitch) =>
        Host.DistinctMachines
            .Where(m => m.Host?.NetworkAdapters.Any(a => string.Equals(a.SwitchId, hostSwitch.Id, StringComparison.OrdinalIgnoreCase)) == true)
            .OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>
    /// The networks on a switch: those this host has an address in, and those labs define for it. Normally that is
    /// one and the same.
    /// </summary>
    public IReadOnlyList<Ipv4Prefix> RangesOn(HostSwitch hostSwitch) =>
        Network.AdaptersOn(hostSwitch).SelectMany(i => i.Addresses)
            .Where(a => a.Origin != AddressOrigin.LinkLocal).Select(a => a.Address.Network)
            .Concat(LabNetworksOn(hostSwitch.Name).Select(n => n.Range).OfType<Ipv4Prefix>())
            .Distinct().Order().ToList();

    /// <summary>The switches whose machines reach other networks through a NAT network.</summary>
    public IReadOnlyList<HostSwitch> SwitchesBehind(NatNetwork nat) =>
        nat.Range is not { } range ? []
        : Network.Switches.Where(s => s.Type == SwitchType.Internal && RangesOn(s).Any(range.Contains)).ToList();

    /// <summary>The NAT network that serves a switch, or null.</summary>
    public NatNetwork? FindNat(HostSwitch hostSwitch) =>
        Network.NatNetworks.FirstOrDefault(n => SwitchesBehind(n).Contains(hostSwitch));

    /// <summary>
    /// The machine that has an address: as the machine itself reports it, or else as its lab plans it. Reported
    /// addresses are only there when the overview was loaded with them.
    /// </summary>
    public MachineOverview? FindMachine(Ipv4Address address)
    {
        var text = address.ToString();

        return Host.DistinctMachines.FirstOrDefault(m => m.Host?.GuestIpAddresses.Contains(text) == true
                || m.Host?.NetworkAdapters.Any(a => a.GuestIpAddresses.Contains(text)) == true)
            ?? Host.DistinctMachines.FirstOrDefault(m => m.Definition?.NetworkAdapters.Any(a => a.Ipv4Address == text) == true);
    }

    /// <summary>
    /// True when no machine of this host has an address for certain. So it is false as well when the labs or the
    /// machines could not be read, and when a machine that can have it does not tell its address: it is off and in no
    /// lab, it uses DHCP, or its addresses were not asked for yet.
    /// </summary>
    public bool IsUnused(Ipv4Address address) =>
        LabProblem is null && Host.HostStateKnown && FindMachine(address) is null
        && !Network.Switches
            .Where(s => s.Type != SwitchType.External && RangesOn(s) is var ranges && (ranges.Count == 0 || ranges.Any(r => r.Contains(address))))
            .SelectMany(MachinesOn).Any(HidesAddress);

    private static bool HidesAddress(MachineOverview machine) =>
        machine.Host is { GuestIpAddresses.Count: 0 } host && host.NetworkAdapters.All(a => a.GuestIpAddresses.Count == 0)
        && (machine.Definition is not { NetworkAdapters.Count: > 0 } plan || plan.NetworkAdapters.Any(a => string.IsNullOrWhiteSpace(a.Ipv4Address)));

    /// <summary>
    /// The address this host should have on the switch of a lab: like AutomatedLab, the first one that no machine
    /// has. Null when the network has no range or this host is not on it.
    /// </summary>
    public Ipv4HostAddress? FindHostAddress(LabNetwork network)
    {
        if (!network.IsInternal || network.Range is not { Length: < 31 } range) return null;

        var taken = Host.Labs.SelectMany(l => l.Machines).SelectMany(m => m.Definition?.NetworkAdapters ?? [])
            .Select(a => a.Ipv4Address)
            .Concat(Host.DistinctMachines.SelectMany(m => m.Host?.GuestIpAddresses ?? [])).ToHashSet();

        for (long i = 1; i < range.AddressCount - 1; i++)
            if (!taken.Contains(range.AddressAt(i).ToString())) return new Ipv4HostAddress(range.AddressAt(i), range.Length);

        return null;
    }
}
