using LabManager.Core.Networking;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Diagnosis;

/// <summary>Why machines in a subnet, or one machine, cannot talk to a lab although the tunnel works.</summary>
public sealed record AccessProblem
{
    public required SubnetFacts Subnet { get; init; }

    /// <summary>The machine's adapter, when its own security group is the reason. Null for the whole subnet.</summary>
    public AzureAdapterFacts? Adapter { get; init; }

    /// <summary>The lab network that is affected.</summary>
    public required Ipv4Prefix Lab { get; init; }

    public RouteTableFacts? Table { get; init; }

    /// <summary>The user's route that leads elsewhere, or null when no route leads to the gateway.</summary>
    public RouteFacts? Detour { get; init; }

    public SecurityGroupFacts? Group { get; init; }
    public SecurityRuleFacts? Rule { get; init; }

    /// <summary>For a rule: whether it stops traffic from the lab, or traffic to it.</summary>
    public bool IsInbound { get; init; }

    /// <summary>False when the rule leaves some traffic through. That is usually meant to be so.</summary>
    public bool IsTotal { get; init; } = true;

    private string Where => Adapter is null ? $"the subnet '{Subnet.Name}'" : $"'{Adapter.MachineName ?? Adapter.Name}'";

    public override string ToString() => this switch
    {
        { Detour: { } route } =>
            $"Route '{route.Name}' of the route table '{Table!.Name}' sends traffic from {Where} for {Lab} to " +
            $"{(route.NextHop == "None" ? "nowhere" : route.NextHopAddress ?? route.NextHop)} instead of the gateway.",
        { Table: { } table } =>
            $"The route table '{table.Name}' keeps routes of the gateway out of {Where}, so it has no route to {Lab}.",
        _ => $"Rule '{Rule!.Name}' of the security group '{Group!.Name}' blocks {(IsTotal ? "all" : "some")} traffic " +
            $"{(IsInbound ? $"from {Lab} to {Where}" : $"from {Where} to {Lab}")}.",
    };
}

/// <summary>What is on the GatewaySubnet although Azure does not support it there.</summary>
/// <param name="HasBadRouteTable">True when its route table has a setting that Azure does not support there. Other tables can stay.</param>
/// <param name="Texts">As sentences. There is at least one.</param>
public sealed record GatewaySubnetProblems(bool HasSecurityGroup, bool HasBadRouteTable, IReadOnlyList<string> Texts);

/// <summary>Finds what keeps machines of a virtual network and a lab apart. It only looks at facts.</summary>
public static class AccessCheck
{
    public static IReadOnlyList<AccessProblem> Find(NetworkFacts network, AccessFacts access, IReadOnlyList<Ipv4Prefix> labs)
    {
        var problems = new List<AccessProblem>();

        // What "VirtualNetwork" stands for in a rule: the network, its peers and everything behind the gateway.
        var linked = network.AddressSpace.Concat(network.Peerings.SelectMany(p => p.RemoteAddressSpace)).Concat(labs).ToList();

        void TestRules(SubnetFacts subnet, AzureAdapterFacts? adapter, string? groupId, Ipv4Prefix lab, IEnumerable<Ipv4Prefix> ranges)
        {
            if (access.FindSecurityGroup(groupId) is not { } rules) return;

            foreach (var range in ranges)
                foreach (var isInbound in new[] { true, false })
                {
                    var traffic = isInbound ? new Traffic(true, lab, range) : new Traffic(false, range, lab);
                    if (NetworkRules.FindBlock(rules, traffic, linked) is { } block)
                        problems.Add(new AccessProblem
                        {
                            Subnet = subnet, Adapter = adapter, Lab = lab, Group = rules, Rule = block.Rule, IsInbound = isInbound, IsTotal = block.IsTotal,
                        });
                }
        }

        foreach (var subnet in network.MachineSubnets)
            foreach (var lab in labs)
            {
                if (access.FindRouteTable(subnet.RouteTableId) is { } table && NetworkRules.FindRouteProblem(table, lab) is { } route)
                    problems.Add(new AccessProblem { Subnet = subnet, Lab = lab, Table = table, Detour = route.Detour });

                // Azure applies the rules of the subnet and those of the adapter, so both have to let the traffic through.
                TestRules(subnet, null, subnet.SecurityGroupId, lab, subnet.Prefixes);
                foreach (var adapter in access.Adapters.Where(a => ResourceIds.Same(a.SubnetId, subnet.Id)))
                    TestRules(subnet, adapter, adapter.SecurityGroupId, lab, adapter.Addresses.Select(a => Ipv4Prefix.Containing(a, 32)));
            }

        return problems;
    }

    /// <summary>What Azure does not support on the GatewaySubnet, or null when all is well.</summary>
    public static GatewaySubnetProblems? FindGatewaySubnetProblems(NetworkFacts network, AccessFacts? access)
    {
        if (network.GatewaySubnet is not { } subnet) return null;
        var problems = new List<string>();

        if (subnet.SecurityGroupId is { } group)
            problems.Add($"The security group '{ResourceIds.NameOf(group)}' is on the GatewaySubnet. Azure does not support that.");
        var ofGroup = problems.Count;

        if (access?.FindRouteTable(subnet.RouteTableId) is { } table)
        {
            if (table.IgnoresGatewayRoutes)
                problems.Add($"The route table '{table.Name}' on the GatewaySubnet ignores routes of the gateway. The gateway then does not work.");
            if (table.Routes.FirstOrDefault(r => r.Destination?.Length == 0) is { } route)
                problems.Add($"Route '{route.Name}' of the route table '{table.Name}' on the GatewaySubnet is for all addresses. Azure does not support that.");
        }

        return problems.Count == 0 ? null : new GatewaySubnetProblems(ofGroup > 0, problems.Count > ofGroup, problems);
    }
}
