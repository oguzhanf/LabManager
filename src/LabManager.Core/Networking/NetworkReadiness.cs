using LabManager.Core.Capabilities;
using LabManager.Core.Models;

namespace LabManager.Core.Networking;

/// <summary>
/// What the networks of this host can do, for the Capabilities page: each answer with what it is based on and, where
/// something is missing, a repair.
/// </summary>
/// <param name="fix">Makes a fix out of a repair. The app reads the host again when the user picks it.</param>
public sealed class NetworkReadiness(NetworkOverview view, Func<string, NetworkRepair, CapabilityFix> fix)
{
    private readonly HostNetwork _now = view.Network;

    private CapabilityReport? FindUnknown(HostNetworkParts parts) =>
        _now.FindProblem(parts) is { } problem ? CapabilityReport.Unknown(problem) : null;

    private static CapabilityEvidence Fact(string label, string value, EvidenceOutcome outcome = EvidenceOutcome.Info, string? source = null) => new(label, value, outcome, source);

    private static string List(IEnumerable<string> names) => names.ToList() is { Count: > 0 } all ? string.Join(", ", all.Take(5)) + (all.Count > 5 ? $" and {all.Count - 5} more" : "") : "None";

    public CapabilityReport Switches()
    {
        if (FindUnknown(HostNetworkParts.Switches | HostNetworkParts.SystemNetworks) is { } unknown) return unknown;

        var system = _now.Switches.Where(s => _now.FindOwner(s) is not null).ToList();
        var own = _now.Switches.Except(system).ToList();
        CapabilityEvidence Of(SwitchType type, string label) => Fact(label, List(own.Where(s => s.Type == type).Select(s => s.Name)), source: "Hyper-V");

        return CapabilityReport.Ready(own.Count == 0 ? "There is no switch for labs yet. A lab creates its own." : $"{own.Count} for labs and machines.",
            Of(SwitchType.Internal, "Internal"), Of(SwitchType.External, "External"), Of(SwitchType.Private, "Private"),
            Fact("Of Windows, WSL and containers", List(system.Select(s => s.Name)), source: "Host Compute Network"));
    }

    /// <summary>Machines on the physical network, next to this host.</summary>
    public CapabilityReport External()
    {
        if (FindUnknown(HostNetworkParts.Switches | HostNetworkParts.Adapters) is { } unknown) return unknown;

        var switches = _now.Switches.Where(s => s.Type == SwitchType.External)
            .Select(s => (Switch: s, Adapter: s.Uplinks.Select(u => _now.FindInterface(u.InterfaceId)).OfType<HostInterface>().FirstOrDefault())).ToList();
        var works = switches.Where(x => x.Adapter is { IsEnabled: true, IsConnected: true }).ToList();

        var evidence = switches.Select(x => Fact(x.Switch.Name, x.Adapter switch
        {
            null => "Its physical adapter is gone",
            { IsEnabled: false } => $"{x.Adapter.Name} is turned off",
            { IsConnected: false } => $"{x.Adapter.Name} is not connected",
            _ => $"{x.Adapter.Name}, {x.Adapter.Description}",
        }, x.Adapter is { IsEnabled: true, IsConnected: true } ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "Hyper-V")).ToList();

        if (_now.Platform.IsVirtualMachine)
            evidence.Add(Fact("This host", "A virtual machine itself", EvidenceOutcome.Warning, "Win32_ComputerSystem"));

        const string nested = "Machines reach the physical network only when the platform this host runs on accepts their hardware addresses. Azure does not.";

        if (works.Count > 0)
            return _now.Platform.IsVirtualMachine
                ? CapabilityReport.Limited(nested, [.. evidence])
                : CapabilityReport.Ready($"{List(works.Select(x => $"'{x.Switch.Name}'"))} {(works.Count == 1 ? "connects" : "connect")} machines to the physical network.", [.. evidence]);

        // The best adapter that is free: with a cable, connected, fast.
        var used = switches.SelectMany(x => x.Switch.Uplinks).Select(u => u.InterfaceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var free = _now.Interfaces.Where(i => i is { Kind: HostInterfaceKind.Physical, IsEnabled: true } && !used.Contains(i.Id))
            .OrderBy(i => i.IsWireless).ThenByDescending(i => i.IsConnected).ThenByDescending(i => i.BitsPerSecond).FirstOrDefault();
        evidence.Add(Fact("Free physical adapter", free?.Name ?? "None", free is null ? EvidenceOutcome.Fail : EvidenceOutcome.Pass));

        return CapabilityReport.NeedsSetup(switches.Count == 0 ? "No external switch yet. Labs can still reach other networks through NAT." : "No external switch is connected.", [.. evidence]) with
        {
            Fixes = free is null || switches.Count > 0 ? [] :
            [
                fix("external", new NetworkRepair($"Create an external switch on '{free.Name}'", v => HostNetworkPlanner.CreateSwitch(v,
                    new SwitchSettings { Name = FindFreeName(v, "External"), Type = SwitchType.External, Device = free.Description, HostHasAccess = true }))),
            ],
            ManualAction = switches.Count > 0 ? "See Network health." : free is null ? "Connect a network adapter to this computer." : null,
        };
    }

    private static string FindFreeName(NetworkOverview view, string name) =>
        Enumerable.Range(1, 99).Select(i => i == 1 ? name : $"{name} {i}")
            .First(n => view.Network.Switches.All(s => !string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Labs reach other networks through the address of this host.</summary>
    public CapabilityReport Nat()
    {
        if (FindUnknown(HostNetworkParts.Nat | HostNetworkParts.Services | HostNetworkParts.SystemNetworks | HostNetworkParts.Adapters | HostNetworkParts.Switches) is { } unknown) return unknown;

        var service = _now.FindService(HostService.WinNat);
        var foreign = _now.NatNetworks.FirstOrDefault(n => _now.FindLock(n) is not null);
        var own = _now.NatNetworks.Where(n => _now.FindLock(n) is null).ToList();

        CapabilityEvidence[] evidence =
        [
            Fact("Windows NAT", service?.State.ToString() ?? "Not found", service?.State == HostServiceState.Running ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "Win32_Service WinNat"),
            Fact("NAT networks", List(_now.NatNetworks.Select(n => $"{n.Name} ({n.Range})")), foreign is null ? EvidenceOutcome.Info : EvidenceOutcome.Warning, "MSFT_NetNat"),
            .. own.Select(n => Fact($"Behind {n.Name}", List(view.SwitchesBehind(n).Select(s => s.Name)))),
        ];

        if (service?.State != HostServiceState.Running)
            return CapabilityReport.NeedsSetup("Windows NAT is not running.", evidence) with
            {
                Fixes = service is { State: HostServiceState.Stopped, IsDisabled: false } ? [fix("nat", new NetworkRepair("Start Windows NAT", v => HostNetworkPlanner.StartService(v, HostService.WinNat)))] : [],
                ManualAction = service is { IsDisabled: true } ? "The service WinNat is disabled. Allow it again in the Services app." : null,
            };

        if (foreign is not null)
            return CapabilityReport.Limited($"Windows supports one NAT network, and '{foreign.Name}' belongs to WSL or containers. Labs can use the Default Switch or an external switch.", evidence);

        return CapabilityReport.Ready(own.Count == 0 ? "Works. No lab uses it yet." : "Labs reach other networks through this host.", evidence);
    }

    /// <summary>This host finds the machines of a lab by name.</summary>
    /// <param name="findings">The rules that are missing are among them, with their repairs.</param>
    public CapabilityReport Names(IReadOnlyList<NetworkFinding> findings)
    {
        if (FindUnknown(HostNetworkParts.NameRules) is { } unknown) return unknown;

        var own = _now.NameRules.Where(r => r.IsOurs).ToList();
        CapabilityEvidence[] evidence =
        [
            Fact("Rules of Lab Manager", List(own.Select(NameRuleChange.DomainOf)), source: "Name resolution policy"),
            Fact("Rules of other programs", $"{_now.NameRules.Count - own.Count}"),
            Fact("Group Policy", _now.NameRulesComeFromPolicy ? "Manages the rules" : "Does not manage them", _now.NameRulesComeFromPolicy ? EvidenceOutcome.Fail : EvidenceOutcome.Pass, @"HKLM\SOFTWARE\Policies"),
        ];

        if (_now.NameRulesComeFromPolicy)
            return CapabilityReport.Unsupported("Group Policy manages name rules on this host, so Windows ignores rules made here. Reach machines by address, or ask the administrator of the policy.", evidence);

        var missing = findings.Where(f => f.Id.StartsWith("name.", StringComparison.Ordinal) && f.Repairs.Count > 0).ToList();
        return missing.Count == 0
            ? CapabilityReport.Ready(own.Count == 0 ? "Works. No deployed lab has a domain." : $"This host finds machines in {List(own.Select(NameRuleChange.DomainOf))}.", evidence)
            : CapabilityReport.NeedsSetup("This host does not find the machines of every lab by name.", evidence)
                with { Fixes = missing.Select(f => fix(f.Id, f.Repairs[0])).ToList() };
    }

    public CapabilityReport Dhcp()
    {
        var edition = Fact("Windows edition", _now.Platform.IsServer ? "Server" : "Client", source: "Registry");
        if (HostNetworkPlanner.FindDhcpObstacle(_now) is { } obstacle) return CapabilityReport.Unsupported(obstacle, edition);
        if (FindUnknown(HostNetworkParts.Dhcp | HostNetworkParts.Services) is { } unknown) return unknown;

        var service = _now.FindService(HostService.DhcpServer);
        if (service is null or { State: HostServiceState.NotInstalled })
            return CapabilityReport.NeedsSetup("The DHCP Server role is not installed.", edition, Fact("DHCP Server", "Not installed", EvidenceOutcome.Fail, "Win32_Service DHCPServer"))
                with { ManualAction = "Give out addresses on a lab switch on the Networks page. That installs the role, limited to that switch." };

        return CapabilityReport.Ready(_now.DhcpScopes.Count == 0 ? "Installed. It gives out no addresses yet." : $"Gives out addresses in {List(_now.DhcpScopes.Select(s => s.Network.ToString()))}.",
            edition, Fact("DHCP Server", service.State.ToString(), service.State == HostServiceState.Running ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "Win32_Service DHCPServer"),
            Fact("Answers on", List(_now.DhcpAdapters)));
    }

    public CapabilityReport Health(IReadOnlyList<NetworkFinding> findings)
    {
        var (problems, warnings, unknown) = (Of(FindingSeverity.Problem), Of(FindingSeverity.Warning), Of(FindingSeverity.NotChecked));

        var evidence = problems.Select(f => Fact(f.Title, f.Detail, EvidenceOutcome.Fail))
            .Concat(warnings.Select(f => Fact(f.Title, f.Detail, EvidenceOutcome.Warning)))
            .Concat(unknown.Select(f => Fact("Not checked", f.Title, EvidenceOutcome.Warning))).ToArray();

        var fixes = problems.Concat(warnings).Where(f => f.Repairs.Count > 0).Select(f => fix(f.Id, f.Repairs[0])).ToList();

        return (problems.Count, warnings.Count, unknown.Count) switch
        {
            (0, 0, 0) => CapabilityReport.Ready("No problem found."),
            (0, 0, _) => CapabilityReport.Unknown("Not everything could be checked.", evidence),
            (0, _, _) => CapabilityReport.Limited(warnings.Count == 1 ? warnings[0].Title : $"{warnings.Count} things stand in the way.", evidence) with { Fixes = fixes },
            _ => CapabilityReport.NeedsSetup(problems.Count == 1 ? problems[0].Title : $"{problems.Count} problems.", evidence) with { Fixes = fixes },
        };

        List<NetworkFinding> Of(FindingSeverity severity) => findings.Where(f => f.Severity == severity).ToList();
    }
}
