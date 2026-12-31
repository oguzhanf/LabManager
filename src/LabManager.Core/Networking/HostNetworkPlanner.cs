using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

/// <summary>
/// Turns what someone wants from host networking into changes, warnings and blockers. It only looks at the state it
/// is given and never at the host, so read the host right before planning.
///
/// Every method returns a part of a plan. Another feature adds the parts it needs to its own plan.
/// </summary>
public static partial class HostNetworkPlanner
{
    private const string Host = "This host";

    private const HostNetworkParts Everything =
        HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.Routes | HostNetworkParts.Nat | HostNetworkParts.SystemNetworks;

    /// <summary>For changes that can take traffic from a connection this host has now.</summary>
    private const HostNetworkParts Ways =
        HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.Routes | HostNetworkParts.SystemNetworks | HostNetworkParts.Peers;

    // ---- NAT ----

    /// <summary>
    /// Gives a network NAT. Windows supports one NAT network per host, so the one there is gets a range that also
    /// covers this network, or a shared one is created. NAT networks that belong to Windows features stay as they are.
    /// </summary>
    public static NetworkPlanPart ShareNat(HostNetwork now, Ipv4Prefix network)
    {
        if (now.FindProblem(Everything) is { } problem) return NetworkPlanPart.Blocked($"NAT for {network} cannot be planned. {problem}");

        if (now.NatNetworks is [var only] && only.Range?.Contains(network) == true)
            return NetworkPlanPart.Unchanged("nat", new PlanResource("NAT network", only.Name, Location: Host),
                $"Keep the NAT network '{only.Name}': its range {only.Range} covers {network}");

        var obstacles = now.NatNetworks.Select(nat => now.FindLock(nat) is { } locked
                ? $"{locked} Windows supports one NAT network, so {network} cannot have NAT while that one exists."
                : nat.Range is null ? $"The range of the NAT network '{nat.Name}' could not be read." : null)
            .OfType<string>().ToList();

        if (obstacles.Count > 0) return new NetworkPlanPart { Blockers = obstacles };

        var ranges = now.NatNetworks.Select(n => n.Range!.Value).ToList();
        var range = Ipv4Prefix.Covering(ranges.Append(network));

        return range == network || Ipv4Space.Private.Any(p => p.Contains(range))
            ? SetNatRange(now, range, network)
            : NetworkPlanPart.Blocked(
                $"Windows supports one NAT network, and no private range holds both {string.Join(", ", ranges)} and {network}. " +
                "Use a network that is close to the existing one.");
    }

    /// <summary>
    /// Makes the one NAT network of the host cover exactly this range. Port mappings to machines that are no longer
    /// in it are dropped, because Windows refuses them.
    /// </summary>
    public static NetworkPlanPart SetNatRange(HostNetwork now, Ipv4Prefix range) => SetNatRange(now, range, null);

    /// <param name="wanted">The network that asked for NAT, or null.</param>
    private static NetworkPlanPart SetNatRange(HostNetwork now, Ipv4Prefix range, Ipv4Prefix? wanted)
    {
        if (now.FindProblem(Everything) is { } problem) return NetworkPlanPart.Blocked($"NAT for {range} cannot be planned. {problem}");
        if (now.NatNetworks.Select(now.FindLock).FirstOrDefault(l => l is not null) is { } locked) return NetworkPlanPart.Blocked(locked);

        if (now.NatNetworks is [var only] && only.Range == range)
            return NetworkPlanPart.Unchanged("nat", new PlanResource("NAT network", only.Name, Location: Host), $"Keep the NAT network '{only.Name}' for {range}");

        var before = now.NatNetworks.Select(n => NatSettings.From(n, now)).ToList();
        var mappings = before.SelectMany(b => b.Mappings).ToLookup(m => range.Contains(m.InternalAddress));
        var warnings = new List<string>();

        if (before.Count > 0)
            warnings.Add("Windows cannot change the range of a NAT network, so it is made again. Machines behind it lose their open connections to other networks.");

        if (mappings[false].Any())
            warnings.Add($"These port mappings go to machines outside {range} and are lost: {string.Join(", ", mappings[false].Select(PortMappingChange.Describe))}.");

        warnings.AddRange(FindSwitchesThatGainOrLoseNat(now, range, wanted));
        warnings.AddRange(FindUnreachableThroughNat(now, range));

        var change = new NatChange
        {
            Before = before,
            After = new NatSettings { Name = NatChange.SharedName, Range = range, Mappings = mappings[true].Select(m => m with { NatName = NatChange.SharedName }).ToList() },
        };

        return NetworkPlanPart.For(change, [.. warnings, .. FindLeftovers(now, change.Names)], FindNatRangeProblems(now, range).ToList());
    }

    /// <summary>The script cleans up under the names it works with, because Windows can refuse a new port mapping otherwise.</summary>
    private static IEnumerable<string> FindLeftovers(HostNetwork now, IReadOnlyList<string> natNames)
    {
        var old = now.LeftoverMappings.Where(m => natNames.Any(n => NatSettings.IsName(n, m.NatName))).Select(PortMappingChange.Describe).Distinct().ToList();
        if (old.Count > 0) yield return $"Port mappings of a NAT network that was deleted earlier do nothing any more, and are removed: {string.Join(", ", old)}.";
    }

    public static NetworkPlanPart DeleteNat(HostNetwork now, string name)
    {
        if (now.FindProblem(Everything) is { } problem) return NetworkPlanPart.Blocked($"'{name}' cannot be deleted. {problem}");
        if (now.NatNetworks.FirstOrDefault(n => NatSettings.IsName(n.Name, name)) is not { } nat)
            return NetworkPlanPart.Blocked($"There is no NAT network '{name}'.");
        if (now.FindLock(nat) is { } locked) return NetworkPlanPart.Blocked(locked);

        // The change replaces or deletes every NAT network it lists, so with several only this one may be listed.
        if (now.NatNetworks.Count > 1)
            return NetworkPlanPart.Blocked("This host has several NAT networks, which Windows does not support. Combine them first.");

        var behind = now.Interfaces
            .Where(i => now.IsInternal(i) && i.Addresses.Any(a => nat.Range?.Contains(a.Address.Address) == true))
            .Select(i => $"'{now.FindSwitch(i.SwitchId)!.Name}'").Distinct().ToList();

        return NetworkPlanPart.For(new NatChange { Before = [NatSettings.From(nat, now)] },
        [
            .. behind.Count == 0 ? [] : new[] { $"Machines on {string.Join(", ", behind)} lose their connection to other networks." },
            .. FindLeftovers(now, [nat.Name]),
        ]);
    }

    /// <summary>
    /// What stops a range from being used for NAT. Windows does not support a range that holds an address of the
    /// host's own network: traffic to that network would look as if it were inside.
    /// </summary>
    private static IEnumerable<string> FindNatRangeProblems(HostNetwork now, Ipv4Prefix range)
    {
        foreach (var adapter in now.Interfaces.Where(i => !now.IsInternal(i) && now.FindOwner(i) is null))
            foreach (var address in adapter.Addresses.Where(a => a.Origin != AddressOrigin.LinkLocal && range.Overlaps(a.Address.Network)))
                yield return $"The NAT range {range} overlaps the network of '{adapter.Name}' ({address.Address.Network}), which this host uses to reach others. Windows does not support that.";

        foreach (var system in now.SystemNetworks)
            foreach (var used in system.Ranges.Where(range.Overlaps))
                yield return $"The NAT range {range} overlaps {used}, which belongs to {system.Title}.";
    }

    /// <summary>
    /// The range covers whatever is between the labs that need it. A switch without NAT is often meant to be on its
    /// own, so nobody should find out later that it has a way out.
    /// </summary>
    private static IEnumerable<string> FindSwitchesThatGainOrLoseNat(HostNetwork now, Ipv4Prefix range, Ipv4Prefix? wanted)
    {
        var networks = now.Interfaces.Where(i => now.IsInternal(i) && now.FindOwner(i) is null)
            .SelectMany(i => i.Addresses, (i, a) => (Switch: now.FindSwitch(i.SwitchId)!.Name, Range: a.Address.Network)).Distinct()
            .ToLookup(n => (HasNat: now.NatNetworks.Any(nat => nat.Range?.Contains(n.Range) == true), GetsNat: range.Contains(n.Range)));

        if (Name(networks[(true, false)]) is { Length: > 0 } lose)
            yield return $"Machines on {lose} lose their connection to other networks, because the NAT range {range} does not cover them.";

        if (Name(networks[(false, true)].Where(n => wanted?.Overlaps(n.Range) != true)) is { Length: > 0 } gain)
            yield return $"Machines on {gain} can reach other networks too, because the NAT range {range} also covers them.";

        static string Name(IEnumerable<(string Switch, Ipv4Prefix Range)> networks) => string.Join(", ", networks.Select(n => $"'{n.Switch}' ({n.Range})"));
    }

    private static IEnumerable<string> FindUnreachableThroughNat(HostNetwork now, Ipv4Prefix range) =>
        now.Routes
            .Where(r => !now.IsOwnNetwork(r) && !r.IsDefault && range.Contains(r.Destination)
                        && now.FindInterface(r.InterfaceId) is { } adapter && !now.IsInternal(adapter))
            .Select(r => $"Machines behind NAT cannot reach {r.Destination}, because it is inside the NAT range {range}.");

    // ---- port mappings ----

    /// <param name="wanted">Its NAT network is found by the address, so <see cref="PortMapping.NatName"/> can be empty.</param>
    /// <param name="replaces">The mapping to change, or null to add one.</param>
    public static NetworkPlanPart SetPortMapping(HostNetwork now, PortMapping wanted, PortMapping? replaces = null)
    {
        if (now.FindProblem(Everything) is { } problem) return NetworkPlanPart.Blocked($"The port mapping cannot be planned. {problem}");

        if (wanted.ExternalPort is < 1 or > 65535 || wanted.InternalPort is < 1 or > 65535)
            return NetworkPlanPart.Blocked("A port is a number from 1 to 65535.");

        if (now.NatNetworks.FirstOrDefault(n => n.Range?.Contains(wanted.InternalAddress) == true) is not { } nat)
            return NetworkPlanPart.Blocked($"No NAT network covers {wanted.InternalAddress}. Give its network NAT first.");

        if (now.FindLock(nat) is { } locked) return NetworkPlanPart.Blocked(locked);

        var after = wanted with { NatName = nat.Name };
        if (after == replaces || now.PortMappings.Contains(after))
            return NetworkPlanPart.Unchanged("port", new PlanResource("Port mapping", PortMappingChange.Describe(after), Location: Host),
                $"Keep the port mapping {PortMappingChange.Describe(after)} to {after.InternalAddress}");

        var blockers = new List<string>();

        if (now.PortMappings.FirstOrDefault(m => m != replaces && PortMappingChange.Collide(m, after)) is { } other)
            blockers.Add($"{PortMappingChange.Describe(other)} already goes to {other.InternalAddress}. A port can go to one machine only.");

        if (now.PortsInUse.Any(p => p.Protocol == after.Protocol && p.Port == after.ExternalPort
                && (p.Address == after.ExternalAddress || p.Address == default || after.ExternalAddress == default)))
            blockers.Add($"This host uses {PortMappingChange.Describe(after)} itself. Choose another port.");

        return NetworkPlanPart.For(new PortMappingChange { Before = replaces, After = after },
            ["This host itself cannot use the mapped port to reach the machine. From here, use the machine's own address.", .. FindLeftovers(now, [nat.Name])], blockers);
    }

    /// <summary>Deletes all port mappings that were left behind when their NAT network was deleted.</summary>
    public static NetworkPlanPart DeleteLeftoverMappings(HostNetwork now)
    {
        if (now.FindProblem(HostNetworkParts.Nat) is { } problem) return NetworkPlanPart.Blocked($"The port mappings cannot be deleted. {problem}");

        return now.LeftoverMappings.Count == 0
            ? NetworkPlanPart.Blocked("There are no old port mappings any more.")
            : NetworkPlanPart.For(new LeftoverMappingsChange { Mappings = now.LeftoverMappings });
    }

    public static NetworkPlanPart DeletePortMapping(HostNetwork now, PortMapping mapping)
    {
        if (now.FindProblem(Everything) is { } problem) return NetworkPlanPart.Blocked($"The port mapping cannot be deleted. {problem}");
        if (!now.PortMappings.Contains(mapping)) return NetworkPlanPart.Blocked($"The port mapping {PortMappingChange.Describe(mapping)} is gone or was changed.");

        var nat = now.NatNetworks.FirstOrDefault(n => NatSettings.IsName(n.Name, mapping.NatName));

        return nat is not null && now.FindLock(nat) is { } locked
            ? NetworkPlanPart.Blocked(locked)
            : NetworkPlanPart.For(new PortMappingChange { Before = mapping });
    }

    // ---- routes ----

    /// <summary>Adds a saved route, or changes the one there is to this network.</summary>
    /// <param name="nextHop">The router: for a VPN that runs in a machine, the address of that machine.</param>
    /// <param name="through">
    /// The adapter, or null for the one with an address in the router's network. Needed for a switch that the same
    /// plan creates, because the host has no address on it yet.
    /// </param>
    public static NetworkPlanPart SetRoute(
        HostNetwork now, Ipv4Prefix destination, Ipv4Address nextHop, InterfaceRef? through = null, int metric = RouteSettings.DefaultMetric)
    {
        if (now.FindProblem(Ways) is { } problem) return NetworkPlanPart.Blocked($"The route to {destination} cannot be planned. {problem}");

        if (through is null)
        {
            if (now.FindInterfaceFor(nextHop) is not { } adapter)
                return NetworkPlanPart.Blocked($"This host has no address in the network of {nextHop}, so it cannot use it as a router.");

            through = InterfaceRef.To(adapter);
        }

        if (now.Interfaces.Any(i => i.Addresses.Any(a => a.Address.Address == nextHop)))
            return NetworkPlanPart.Blocked($"{nextHop} is an address of this host. A route needs the address of another router.");

        var after = new RouteSettings { Destination = destination, NextHop = nextHop, Interface = through, Metric = metric };
        var adapterId = through.Find(now)?.Id;
        RouteSettings? before = null;
        var warnings = new List<string>();
        var blockers = new List<string>();

        foreach (var route in now.Routes.Where(r => r.Destination == destination))
        {
            var name = now.FindInterface(route.InterfaceId)?.Name ?? "an adapter that is gone";

            if (route.IsSaved && FindSoftwareLock(now, route) is not null)
            {
                blockers.Add($"A VPN connection or another program already sends {destination} through '{name}'.");
            }
            else if (route.IsSaved && before is null)
            {
                before = new RouteSettings
                {
                    Destination = destination,
                    NextHop = route.NextHop,
                    Interface = new InterfaceRef { Id = route.InterfaceId, Name = name },
                    Metric = route.Metric,
                };
            }
            else if (route.IsSaved)
            {
                blockers.Add($"This host has several routes to {destination}. Delete the ones that are not needed first.");
            }
            else if (now.IsOwnNetwork(route))
            {
                blockers.Add($"This host is in {destination} itself, through '{name}'. A route would not be used.");
            }
            else if (destination.Length > 0)
            {
                blockers.Add($"Windows or a VPN connection already sends {destination} through '{name}'.");
            }
        }

        if (before is not null && before.NextHop == nextHop && before.Interface.Id == adapterId && before.Metric == metric)
            return NetworkPlanPart.Unchanged($"route:{destination}", new PlanResource("Route", destination.ToString(), Location: Host),
                $"Keep the route to {destination} through {nextHop}");

        if (before is not null) warnings.Add($"This host has a route to {destination} already, through {before.NextHop?.ToString() ?? before.Interface.Name}. It is replaced.");

        return Make(now, new RouteChange { Before = before, After = after }, warnings, blockers.Distinct().ToList());
    }

    /// <param name="nextHop">The router of the route, or null for one that goes directly through an adapter.</param>
    public static NetworkPlanPart DeleteRoute(HostNetwork now, Ipv4Prefix destination, Ipv4Address? nextHop)
    {
        if (now.FindProblem(Ways) is { } problem) return NetworkPlanPart.Blocked($"The route to {destination} cannot be deleted. {problem}");

        if (now.Routes.FirstOrDefault(r => r.Destination == destination && r.NextHop == nextHop) is not { } route)
            return NetworkPlanPart.Blocked($"There is no such route to {destination}.");

        if (!route.IsSaved)
            return NetworkPlanPart.Blocked($"The route to {destination} comes from Windows, DHCP or a VPN connection. It would come back, so it is not deleted.");

        if (FindSoftwareLock(now, route) is { } locked) return NetworkPlanPart.Blocked(locked);

        return Make(now, new RouteChange
        {
            Before = new RouteSettings
            {
                Destination = destination,
                NextHop = nextHop,
                Interface = new InterfaceRef { Id = route.InterfaceId, Name = now.FindInterface(route.InterfaceId)?.Name ?? "an adapter that is gone" },
                Metric = route.Metric,
            },
        });
    }

    /// <summary>Why a route is left alone that a VPN connection or another program saved with its own adapter.</summary>
    public static string? FindSoftwareLock(HostNetwork now, HostRoute route) =>
        now.FindInterface(route.InterfaceId) is { Kind: HostInterfaceKind.Other } adapter ? now.FindLock(adapter) : null;

    // ---- addresses of the host ----

    /// <summary>
    /// Gives this host an address on the switch of a lab, next to those it has there. Machines on the switch use it
    /// as their gateway, and NAT does not work without it.
    /// </summary>
    public static NetworkPlanPart SetHostAddress(HostNetwork now, string switchName, Ipv4HostAddress address)
    {
        if (now.FindProblem(Ways) is { } problem) return NetworkPlanPart.Blocked($"The address {address} cannot be planned. {problem}");

        var switches = now.Switches.Where(s => string.Equals(s.Name, switchName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (switches is not [var hostSwitch])
            return NetworkPlanPart.Blocked(switches.Count == 0
                ? $"This host has no switch '{switchName}'."
                : $"This host has {switches.Count} switches named '{switchName}', so it is not clear which one is meant.");

        if (now.FindLock(hostSwitch) is { } locked) return NetworkPlanPart.Blocked(locked);

        if (hostSwitch.Type != SwitchType.Internal)
            return NetworkPlanPart.Blocked(hostSwitch.Type == SwitchType.Private
                ? $"'{switchName}' is a private switch, so this host is not on it."
                : $"'{switchName}' is an external switch. This host's address there belongs to your own network, not to a lab.");

        if (now.AdaptersOn(hostSwitch).ToList() is not [var adapter])
            return NetworkPlanPart.Blocked($"This host does not have exactly one adapter on '{switchName}', so it is not clear which one gets the address.");

        var before = Ipv4Settings.From(adapter, now);
        if (before.Addresses.Contains(address))
            return NetworkPlanPart.Unchanged($"address:{adapter.Name}", new PlanResource("Address of this host", adapter.Name, Location: Host),
                $"Keep the address {address} on '{adapter.Name}'");

        // With the same address in another network length, the longer one would stay in force.
        var after = new Ipv4Settings
        {
            Addresses = [.. before.Addresses.Where(a => a.Address != address.Address), address],
            Gateway = before.Gateway,
        };

        return Make(now, new Ipv4Change { Interface = InterfaceRef.To(adapter), Before = before, After = after }, [], FindAddressProblems(now, adapter, [address]));
    }

    /// <summary>What stops an adapter of this host from getting these addresses.</summary>
    private static List<string> FindAddressProblems(HostNetwork now, HostInterface adapter, IEnumerable<Ipv4HostAddress> added)
    {
        var problems = new List<string>();

        foreach (var address in added)
        {
            var network = address.Network;

            if (network.Length < 31 && (address.Address == network.Network || address.Address == network.Last))
                problems.Add($"{address.Address} is the first or last address of {network}, which no computer can have. Use one from {network.FirstUsable} to {network.LastUsable}.");

            problems.AddRange(now.Interfaces.Where(i => i.Id != adapter.Id)
                .SelectMany(i => i.Addresses, (i, a) => (Adapter: i, a.Address.Network))
                .Where(x => x.Network.Overlaps(network))
                .Select(x => $"{network} overlaps {x.Network}, where this host is through '{x.Adapter.Name}'. It could then no longer tell the two networks apart."));

            problems.AddRange(now.Routes.Where(r => r.Destination == network && !now.IsOwnNetwork(r))
                .Select(r => $"This host reaches {network} through {(r.NextHop is { } hop ? $"the router {hop}" : $"'{now.FindInterface(r.InterfaceId)?.Name}'")} already."));
        }

        return problems.Distinct().ToList();
    }

    // ---- name resolution ----

    /// <summary>Sends names in a domain to these DNS servers, or changes the rule Lab Manager made for it before.</summary>
    public static NetworkPlanPart SetNameRule(HostNetwork now, string domain, IReadOnlyList<Ipv4Address> servers)
    {
        domain = domain.Trim().Trim('.').ToLowerInvariant();

        if (now.FindProblem(HostNetworkParts.NameRules) is { } problem)
            return NetworkPlanPart.Blocked($"Name resolution for {domain} cannot be planned. {problem}");

        if (!IsDomainName(domain)) return NetworkPlanPart.Blocked($"'{domain}' is not a domain name with at least one dot, such as contoso.com.");
        if (servers.Count == 0) return NetworkPlanPart.Blocked($"A rule for {domain} needs a DNS server.");

        if (now.NameRulesComeFromPolicy)
            return NetworkPlanPart.Blocked("Group Policy manages the name resolution rules of this host. Windows then ignores rules made on the host itself.");

        // The host finds its own domain controllers through this name.
        if (IsInDomain(now.Platform.DomainName, domain))
            return NetworkPlanPart.Blocked($"This host is in the domain {now.Platform.DomainName} itself. A rule for {domain} would send it to the wrong domain controllers.");

        var rules = now.NameRules.Where(r => NameRuleChange.IsFor(r, domain)).ToList();
        if (rules.FirstOrDefault(r => !r.IsOurs) is { } other)
            return NetworkPlanPart.Blocked($"Another program made a rule for {domain}{(other.DisplayName.Length > 0 ? $" ('{other.DisplayName}')" : "")}. Lab Manager does not change it.");

        var before = rules.Count == 0 ? null : ReadServers(rules[0]);
        if (rules.Count == 1 && NameRuleChange.HasServers(rules[0], servers))
            return NetworkPlanPart.Unchanged($"name:{domain}", new PlanResource("Name resolution rule", domain, Location: Host),
                $"Keep asking {string.Join(", ", servers)} for names in {domain}");

        var warnings = now.Interfaces.Any(i => IsInDomain(i.DnsSuffix, domain))
            ? new[] { $"A network of this host uses names in {domain} too. With this rule the host asks the lab for them." }
            : [];

        return NetworkPlanPart.For(new NameRuleChange { Domain = domain, Before = before, After = servers }, warnings);
    }

    public static NetworkPlanPart DeleteNameRule(HostNetwork now, string domain)
    {
        domain = domain.Trim().Trim('.').ToLowerInvariant();

        if (now.FindProblem(HostNetworkParts.NameRules) is { } problem)
            return NetworkPlanPart.Blocked($"The rule for {domain} cannot be deleted. {problem}");

        return now.NameRules.FirstOrDefault(r => r.IsOurs && NameRuleChange.IsFor(r, domain)) is { } rule
            ? NetworkPlanPart.For(new NameRuleChange { Domain = domain, Before = ReadServers(rule) })
            : NetworkPlanPart.Blocked($"Lab Manager made no rule for {domain}, so there is nothing it may delete.");
    }

    private static List<Ipv4Address> ReadServers(NameRule rule) =>
        rule.Servers.Select(s => Ipv4Address.TryParse(s, out var server) ? server : (Ipv4Address?)null).OfType<Ipv4Address>().ToList();

    /// <summary>True when a name is this domain or in it.</summary>
    private static bool IsInDomain(string name, string domain) =>
        name.Equals(domain, StringComparison.OrdinalIgnoreCase) || name.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase);

    private static bool IsDomainName(string text) =>
        text.Length <= 253 && text.Contains('.') && text.Split('.').All(label =>
            label.Length is > 0 and <= 63 && label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && !label.StartsWith('-') && !label.EndsWith('-'));

    // ---- shared ----

    /// <summary>
    /// Makes the part of a plan for a change, with what the review has to say about the connections of this host. The
    /// change remembers it, and the executor keeps to it.
    /// </summary>
    private static NetworkPlanPart Make(
        HostNetwork now, NetworkChange change, IReadOnlyList<string>? warnings = null, IReadOnlyList<string>? blockers = null)
    {
        var risks = change.FindRisks(now);
        if (risks.Count == 0) return NetworkPlanPart.For(change, warnings, blockers);

        var said = (warnings ?? []).Concat(risks.Select(r => r.Text)).ToList();

        if (now.Platform.IsRemoteSession && risks.Contains(NetworkChange.LosesConnection))
            said.Add("You use this host through a remote session, which can end.");

        if (!risks.Any(r => r.IsNoticed))
            return NetworkPlanPart.For(change with { Notice = CutOffNotice.WillNotBeUndone }, said, blockers);

        var whyNot = change.Reverse() is null ? "Nothing undoes this change by itself."
            : now.NoticesLoss ? null
            : now.Connection is null ? "The connection of this host was not tested, so nothing undoes this change by itself."
            : "Neither the router nor a DNS server of this host answers a test. So a lost connection would not be noticed, and nothing undoes this change by itself.";

        if (whyNot is not null)
            return NetworkPlanPart.For(change with { Notice = CutOffNotice.WillNotBeUndone }, [.. said, whyNot], blockers);

        said.Add($"If a connection does not come back within {NetworkChange.ConnectionReturnTime.TotalSeconds:0} seconds, the change is undone."
            + (now.Platform.IsRemoteSession ? " That includes your own session, so stay connected during this time." : "")
            + (change is RouteChange { After: { NextHop: { } router, Destination.Length: > 0 } } ? $" {router} has to answer for that. If it does not, the change is not made." : ""));

        var atRisk = change.FindDiverted(now);
        var part = NetworkPlanPart.For(change with { Notice = CutOffNotice.WillBeUndone, AtRisk = atRisk }, said, blockers);

        // A session that has ended shows only after a while, so the step takes the whole time.
        return !now.Platform.IsRemoteSession && !atRisk.Any(p => p.IsRemoteDesktop) ? part
            : part with { Steps = part.Steps.Select(s => s with { ExpectedDuration = s.ExpectedDuration + NetworkChange.ConnectionReturnTime }).ToList() };
    }
}
