using LabManager.Core.Networking;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Diagnosis;

/// <summary>Traffic to test against rules. Without a port it means everything.</summary>
public sealed record Traffic(bool IsInbound, Ipv4Prefix Source, Ipv4Prefix Destination, string Protocol = "*", int? Port = null);

/// <param name="IsTotal">False when other traffic of the same kind still gets through.</param>
public sealed record RuleBlock(SecurityRuleFacts Rule, bool IsTotal);

/// <param name="Detour">The user's route that takes the traffic elsewhere. Null when no route leads to the gateway.</param>
public sealed record RouteProblem(RouteFacts? Detour);

/// <summary>Works out what Azure's security groups and route tables do with traffic. It only looks at facts.</summary>
public static class NetworkRules
{
    /// <summary>How much of the traffic a rule meets.</summary>
    private enum Extent { None, Some, All }

    /// <summary>
    /// The rule that stops this traffic, or null. Rules apply from the lowest number up, and the first one that
    /// meets the traffic decides. Rules about application security groups are passed over, because ranges alone do
    /// not tell whom they meet.
    /// </summary>
    /// <param name="network">What the tag "VirtualNetwork" stands for: the network's own ranges and all linked ones.</param>
    public static RuleBlock? FindBlock(SecurityGroupFacts group, Traffic traffic, IReadOnlyCollection<Ipv4Prefix> network)
    {
        var someAllowed = false;
        RuleBlock? partial = null;

        foreach (var rule in group.Rules
            .Where(r => r.IsInbound == traffic.IsInbound && !r.UsesApplicationGroups)
            .OrderBy(r => r.Priority))
        {
            var meets = new[]
            {
                MeetsProtocol(rule.Protocol, traffic.Protocol),
                MeetsRange(rule.Sources, traffic.Source, network),
                MeetsRange(rule.Destinations, traffic.Destination, network),
                MeetsPort(rule, traffic.Port),
            }.Min();

            if (meets == Extent.None) continue;

            // A rule for a part of the traffic says nothing about the rest, so the search goes on.
            if (meets == Extent.Some)
            {
                if (rule.Allows) someAllowed = true;
                else partial ??= new RuleBlock(rule, IsTotal: false);
                continue;
            }

            return rule.Allows ? partial : someAllowed && partial is not null ? partial : new RuleBlock(rule, IsTotal: !someAllowed);
        }

        return partial;
    }

    /// <summary>
    /// Why traffic for a range behind the gateway does not get to it, or null. The most specific route wins. The
    /// gateway adds a route for the range itself, and a route of the user with the same length beats it.
    /// </summary>
    public static RouteProblem? FindRouteProblem(RouteTableFacts table, Ipv4Prefix range)
    {
        var routes = table.Routes.Where(r => r.Destination is not null).ToList();

        var own = routes.Where(r => IsToGateway(r) && r.Destination!.Value.Contains(range))
            .Select(r => (int?)r.Destination!.Value.Length).Max();
        var fromGateway = table.IgnoresGatewayRoutes ? null : (int?)range.Length;

        var best = own is null ? fromGateway : fromGateway is null ? own : Math.Max(own.Value, fromGateway.Value);
        if (best is null) return new RouteProblem(null);

        var winsTies = best == fromGateway && best != own;
        var detour = routes
            .Where(r => !IsToGateway(r) && r.Destination!.Value.Overlaps(range))
            .Where(r => r.Destination!.Value.Length > best || (winsTies && r.Destination.Value.Length == best))
            .OrderBy(r => r.Destination!.Value.Length)
            .FirstOrDefault();

        return detour is null ? null : new RouteProblem(detour);
    }

    /// <summary>The nearest free number for a rule that has to come before this one, or null when there is none.</summary>
    public static int? PriorityBefore(SecurityGroupFacts group, SecurityRuleFacts blocking)
    {
        const int lowest = 100, highest = 4096;
        var used = group.Rules.Where(r => r.IsInbound == blocking.IsInbound).Select(r => r.Priority).ToHashSet();

        for (var priority = Math.Min(blocking.Priority - 1, highest); priority >= lowest; priority--)
            if (!used.Contains(priority)) return priority;

        return null;
    }

    private static bool IsToGateway(RouteFacts route) =>
        route.NextHop.Equals("VirtualNetworkGateway", StringComparison.OrdinalIgnoreCase);

    private static Extent MeetsProtocol(string rule, string traffic) =>
        rule == "*" || rule.Equals(traffic, StringComparison.OrdinalIgnoreCase) ? Extent.All
        : traffic == "*" ? Extent.Some
        : Extent.None;

    private static Extent MeetsRange(IReadOnlyList<string> texts, Ipv4Prefix range, IReadOnlyCollection<Ipv4Prefix> network) =>
        texts.Select(t => MeetsText(t, range, network)).DefaultIfEmpty(Extent.None).Max();

    private static Extent MeetsText(string text, Ipv4Prefix range, IReadOnlyCollection<Ipv4Prefix> network)
    {
        if (text is "*" or "Any") return Extent.All;

        if (text.Equals("VirtualNetwork", StringComparison.OrdinalIgnoreCase))
            return network.Select(n => Overlap(n, range)).DefaultIfEmpty(Extent.None).Max();

        // The only public addresses tested here belong to Azure gateways, and those are in both tags.
        if (text.Equals("Internet", StringComparison.OrdinalIgnoreCase) || text.StartsWith("AzureCloud", StringComparison.OrdinalIgnoreCase))
            return Ipv4Space.Private.Any(p => p.Overlaps(range)) ? Extent.None : Extent.All;

        // A single address has no length in a rule. Other service tags never stand for a lab or a gateway.
        if (Ipv4Address.TryParse(text, out var address)) return Overlap(Ipv4Prefix.Containing(address, 32), range);
        return Ipv4Prefix.TryParseHost(text, out _, out var prefix) ? Overlap(prefix, range) : Extent.None;
    }

    private static Extent Overlap(Ipv4Prefix rule, Ipv4Prefix range) =>
        rule.Contains(range) ? Extent.All : rule.Overlaps(range) ? Extent.Some : Extent.None;

    private static Extent MeetsPort(SecurityRuleFacts rule, int? port)
    {
        static bool IsAny(IReadOnlyList<string> ports) => ports.Count == 0 || ports.Contains("*");

        // The sender picks its own port freely, so a rule for certain source ports meets some of the traffic.
        var fromAny = IsAny(rule.SourcePorts) ? Extent.All : Extent.Some;

        if (IsAny(rule.DestinationPorts)) return fromAny;
        if (port is not { } wanted) return Extent.Some;
        return rule.DestinationPorts.Any(p => Covers(p, wanted)) ? fromAny : Extent.None;
    }

    /// <param name="ports">"3389" or "1000-2000".</param>
    private static bool Covers(string ports, int port)
    {
        var ends = ports.Split('-');
        return int.TryParse(ends[0], out var from) && int.TryParse(ends[^1], out var to) && port >= from && port <= to;
    }
}
