using System.Text.Json.Nodes;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.Azure.Networking;

/// <summary>Network security groups and route tables: what may pass, and which way it goes.</summary>
public sealed partial class AzureNetworkPlans
{
    // ---- Security groups ----

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> CreateSecurityGroupAsync(SecurityGroupDraft draft, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Create the network security group '{draft.Name}'", ArmId.Of(Subscription, draft.Place.Group, ArmTypes.SecurityGroups, draft.Name), cancellationToken);
        AddPlace(work, draft.Place);
        var id = await NewIdAsync(work, ArmTypes.SecurityGroups, draft.Place.Group, draft.Name, cancellationToken);
        foreach (var (rule, i) in draft.Rules.Select((r, i) => (r, i))) work.Block(NetworkRules.CheckRule(rule, draft.Rules.Take(i).Select(r => r.ToRule())));
        CheckOpenPorts(work, null, new AzureSecurityGroup { Rules = [.. draft.Rules.Select(r => r.ToRule())] });
        CheckRegion(work, draft.SubnetIds, draft.Place.Region);
        if (id is null || work.IsBlocked) return await FinishAsync(work, cancellationToken);

        work.Plan.Create(id, Resource(draft.Place.Region, []));
        foreach (var rule in draft.Rules) AddRule(work, id, rule);
        await AttachAsync(work, draft.SubnetIds, "networkSecurityGroup", ArmTypes.SecurityGroups, id, cancellationToken);
        if (draft.SubnetIds.Count == 0) work.Plan.Warnings.Add("The group has no effect until a subnet uses it.");
        return await FinishAsync(work, cancellationToken);
    }

    private static void CheckRegion(Work work, IEnumerable<string> subnetIds, string region)
    {
        foreach (var network in subnetIds.Select(s => work.Azure.NetworkOfSubnet(s)).OfType<AzureNetwork>().Distinct().Where(n => !ArmId.Same(n.Location, region)))
            work.Block($"The network '{network.Name}' is in {network.Location}. Its subnets only take parts from the same region.");
    }

    /// <summary>Adds a rule to a group or changes one.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> SaveRuleAsync(string groupId, RuleDraft draft, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"{(draft.Id is null ? "Add" : "Change")} the rule '{draft.Name}' in '{ArmId.NameOf(groupId)}'", groupId, cancellationToken);
        var group = Group(work, groupId);
        var now = draft.Id is null ? null : group.Rules.FirstOrDefault(r => ArmId.Same(r.Id, draft.Id)) ?? throw new ArmException(404, "ResourceNotFound", $"The rule '{draft.Name}' does not exist any more.");
        CheckOwner(work, group);

        var others = group.Rules.Where(r => r != now).ToList();
        if (now?.UsesApplicationGroups == true) work.Block($"The rule '{now.Name}' names application security groups. Change it in the Azure portal.");
        else work.Block(NetworkRules.CheckRule(draft, others));
        CheckOpenPorts(work, group, group with { Rules = [.. others, draft.ToRule()] });
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        if (now is null) AddRule(work, groupId, draft);
        else AddRuleChange(work, now, await work.ReadAsync(now.Id, cancellationToken), draft);
        return await FinishAsync(work, cancellationToken);
    }

    private static AzureSecurityGroup Group(Work work, string id) => work.Azure.SecurityGroups.FirstOrDefault(g => ArmId.Same(g.Id, id))
        ?? throw new ArmException(404, "ResourceNotFound", $"The network security group '{ArmId.NameOf(id)}' does not exist any more.");

    /// <summary>
    /// No change may open a port that gives control over machines to everyone. It counts what the group lets in as a
    /// whole: also deleting a rule that denies something can open a port.
    /// </summary>
    private static void CheckOpenPorts(Work work, AzureSecurityGroup? before, AzureSecurityGroup after)
    {
        static bool IsOpen(AzureSecurityGroup? group, int port) => group is not null && SecurityRules.WhoCanReach([group], port).Contains("*");

        var opened = SecurityRules.ManagementPorts.Where(p => IsOpen(after, p.Key) && !IsOpen(before, p.Key)).Select(p => $"{p.Key} ({p.Value})").ToList();
        if (opened.Count > 0)
            work.Block($"This would let everyone on the internet try passwords on port {string.Join(", ", opened)}. Name the addresses that need it, or connect through Bastion.");
    }

    private static void AddRule(Work work, string groupId, RuleDraft draft) =>
        work.Plan.Create(ArmId.Child(groupId, "securityRules", draft.Name), Properties(RuleValues(draft, isPatch: false)),
            [.. RuleText(draft).Where(t => t.Value.Length > 0).Select(t => new PropertyChange(t.Label, null, t.Value))]);

    private static void AddRuleChange(Work work, AzureSecurityRule now, JsonObject live, RuleDraft draft)
    {
        var shown = RuleText(RuleDraft.From(now)).Zip(RuleText(draft)).Where(p => p.First.Value != p.Second.Value)
            .Select(p => new PropertyChange(p.First.Label, p.First.Value is "" ? null : p.First.Value, p.Second.Value is "" ? null : p.Second.Value)).ToList();
        if (shown.Count > 0) work.Plan.Update(now.Id, live, Properties(RuleValues(draft, isPatch: true)), shown);
    }

    /// <param name="isPatch">True to also clear what Azure keeps in the other of the two properties, for one value and for several.</param>
    private static JsonObject RuleValues(RuleDraft draft, bool isPatch)
    {
        var values = new JsonObject
        {
            ["priority"] = draft.Priority, ["direction"] = draft.IsInbound ? "Inbound" : "Outbound", ["access"] = draft.Allows ? "Allow" : "Deny", ["protocol"] = draft.Protocol,
        };
        if (!isPatch) values["sourcePortRange"] = "*"; // clients choose their port themselves
        if (isPatch || draft.Description.Length > 0) values["description"] = draft.Description;

        void Add(string one, string many, IReadOnlyList<string> list)
        {
            if (list.Count == 1) values[one] = list[0];
            else if (isPatch) values[one] = null;
            if (list.Count != 1) values[many] = Texts(list);
            else if (isPatch) values[many] = new JsonArray();
        }

        Add("sourceAddressPrefix", "sourceAddressPrefixes", draft.Sources);
        Add("destinationAddressPrefix", "destinationAddressPrefixes", draft.Destinations);
        Add("destinationPortRange", "destinationPortRanges", draft.Ports);
        return values;
    }

    private static IEnumerable<(string Label, string Value)> RuleText(RuleDraft rule) =>
    [
        ("Action", $"{(rule.Allows ? "Allow" : "Deny")}, {(rule.IsInbound ? "coming in" : "going out")}"),
        ("Ports", $"{string.Join(", ", rule.Ports.Select(p => p == "*" ? "All" : p))} {(rule.Protocol == "*" ? "of every protocol" : rule.Protocol.ToUpperInvariant())}"),
        ("From", AddressText(rule.Sources, isInside: !rule.IsInbound)), ("To", AddressText(rule.Destinations, isInside: rule.IsInbound)),
        ("Priority", $"{rule.Priority}"), ("Description", rule.Description),
    ];

    /// <param name="isInside">True for the side on which the machines behind the group are.</param>
    private static string AddressText(IReadOnlyList<string> addresses, bool isInside) =>
        string.Join(", ", addresses.Select(a => a != "*" ? a : isInside ? "Every machine behind the group" : "Everywhere"));

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteRuleAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        var groupId = ArmId.ParentOf(ruleId);
        var work = await BeginAsync($"Delete the rule '{ArmId.NameOf(ruleId)}' in '{ArmId.NameOf(groupId)}'", groupId, cancellationToken);
        var group = Group(work, groupId);
        CheckOwner(work, group);
        CheckOpenPorts(work, group, group with { Rules = [.. group.Rules.Where(r => !ArmId.Same(r.Id, ruleId))] });

        var live = await work.ReadAsync(ruleId, cancellationToken);
        var rule = RuleDraft.From(AzureReader.ToRule(live));
        work.Plan.Delete(ruleId, live, $"It was: {string.Join("; ", RuleText(rule).Where(t => t.Value.Length > 0).Select(t => $"{t.Label.ToLowerInvariant()} {t.Value}"))}.",
            "properties.priority", "properties.access", "properties.direction");
        return await FinishAsync(work, cancellationToken);
    }

    /// <summary>
    /// Lets these addresses reach the management ports, and nobody else outside the network. It changes every rule of the group
    /// that lets somebody in there. For a lab after the address of this computer has changed, and for ports that are
    /// open to everyone.
    /// </summary>
    /// <param name="addresses">Addresses and ranges. "203.0.113.10" or "203.0.113.0/28".</param>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> LimitAccessAsync(string groupId, IReadOnlyList<string> addresses, CancellationToken cancellationToken = default)
    {
        const int largest = 16;
        var work = await BeginAsync($"Limit who can connect through '{ArmId.NameOf(groupId)}'", groupId, cancellationToken);
        var group = Group(work, groupId);
        CheckOwner(work, group);

        if (addresses.Count == 0) work.Block("Enter the addresses that may connect.");
        work.Block(addresses.Where(a => !SecurityRules.TryRead(a, out var range) || range.Length < largest).Select(a => $"'{a}' is not an address, or a range of up to /{largest}."));

        var rules = FindAccessRules(group).ToList();
        if (rules.Count == 0) work.Block($"No rule in '{group.Name}' lets anyone connect to machines from outside. Add one.");
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        foreach (var rule in rules) AddRuleChange(work, rule, await work.ReadAsync(rule.Id, cancellationToken), RuleDraft.From(rule) with { Sources = [.. addresses] });
        return await FinishAsync(work, cancellationToken);
    }

    /// <summary>The rules that let somebody outside the network reach a management port.</summary>
    public static IEnumerable<AzureSecurityRule> FindAccessRules(AzureSecurityGroup group) => group.Rules.Where(r =>
        r is { IsInbound: true, Allows: true, UsesApplicationGroups: false } && SecurityRules.ManagementPorts.Keys.Any(p => SecurityRules.Covers(r, p))
        && r.Sources.Any(s => SecurityRules.IsEveryone(s) || (SecurityRules.TryRead(s, out var range) && NetworkRules.IsPublic(range))));

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteSecurityGroupAsync(string id, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Delete the network security group '{ArmId.NameOf(id)}'", id, cancellationToken);
        CheckOwner(work, Group(work, id));
        BlockIfUsed(work, id, s => s.SecurityGroupId, "security group");
        if (work.Azure.Machines.Where(m => m.SecurityGroupIds.Contains(id, StringComparer.OrdinalIgnoreCase)).Select(m => m.Name).ToList() is { Count: > 0 } machines)
            work.Block($"Network adapters use it: {string.Join(", ", machines)}. Give them another group in the Azure portal first.");

        work.Plan.Delete(id, await work.ReadAsync(id, cancellationToken), "Its rules are lost.", "properties.resourceGuid");
        return await FinishAsync(work, cancellationToken);
    }

    private static void BlockIfUsed(Work work, string id, Func<AzureSubnet, string?> part, string what)
    {
        foreach (var network in work.Azure.Networks)
            if (network.Subnets.Where(s => ArmId.Same(part(s), id)).Select(s => s.Name).ToList() is { Count: > 0 } subnets)
                work.Block($"Subnets of '{network.Name}' use it: {string.Join(", ", subnets)}. Give them another {what}, or none, first.");
    }

    // ---- Route tables ----

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> CreateRouteTableAsync(RouteTableDraft draft, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Create the route table '{draft.Name}'", ArmId.Of(Subscription, draft.Place.Group, ArmTypes.RouteTables, draft.Name), cancellationToken);
        AddPlace(work, draft.Place);
        var id = await NewIdAsync(work, ArmTypes.RouteTables, draft.Place.Group, draft.Name, cancellationToken);
        foreach (var (route, i) in draft.Routes.Select((r, i) => (r, i)))
            work.Block(NetworkRules.CheckRoute(route, draft.Routes.Take(i).Select(r => new AzureRoute { Name = r.Name, Prefix = r.Prefix })));
        CheckRegion(work, draft.SubnetIds, draft.Place.Region);
        if (id is null || work.IsBlocked) return await FinishAsync(work, cancellationToken);

        work.Plan.Create(id, Resource(draft.Place.Region, new JsonObject { ["disableBgpRoutePropagation"] = !draft.UsesGatewayRoutes }),
            new PropertyChange("Routes of the VPN gateway", null, GatewayRoutesText(draft.UsesGatewayRoutes)));
        foreach (var route in draft.Routes)
        {
            WarnAboutRoute(work, route);
            work.Plan.Create(ArmId.Child(id, "routes", route.Name), Properties(RouteValues(route)), new("For", null, route.Prefix), new("Leads to", null, RouteText(route)));
        }

        await AttachAsync(work, draft.SubnetIds, "routeTable", ArmTypes.RouteTables, id, cancellationToken);
        if (draft.SubnetIds.Count == 0) work.Plan.Warnings.Add("The table has no effect until a subnet uses it.");
        return await FinishAsync(work, cancellationToken);
    }

    private static string GatewayRoutesText(bool used) => used ? "Used" : "Not used";

    private static JsonObject RouteValues(RouteDraft route) => new()
    {
        ["addressPrefix"] = route.Prefix, ["nextHopType"] = route.NextHop, ["nextHopIpAddress"] = IsMachine(route) ? route.NextHopAddress : null,
    };

    private static bool IsMachine(RouteDraft route) => route.NextHop.Equals("VirtualAppliance", StringComparison.OrdinalIgnoreCase);

    private static string RouteText(RouteDraft route) => IsMachine(route) ? $"The machine {route.NextHopAddress}" : NetworkRules.NextHops.GetValueOrDefault(route.NextHop, route.NextHop);

    private static void WarnAboutRoute(Work work, RouteDraft route)
    {
        if (route.Prefix != "0.0.0.0/0" || route.NextHop.Equals("Internet", StringComparison.OrdinalIgnoreCase)) return;
        work.Plan.Warnings.Add(route.NextHop.Equals("None", StringComparison.OrdinalIgnoreCase)
            ? "Machines in its subnets lose the internet. Windows cannot activate or update there, and you cannot connect to them from outside."
            : $"All traffic of its subnets to the internet goes a new way: {RouteText(route)}. If that does not pass it on, the machines lose the internet. Connections from outside to their public addresses stop working.");
    }

    private static AzureRouteTable Table(Work work, string id) => work.Azure.RouteTables.FirstOrDefault(t => ArmId.Same(t.Id, id))
        ?? throw new ArmException(404, "ResourceNotFound", $"The route table '{ArmId.NameOf(id)}' does not exist any more.");

    /// <summary>Adds a route to a table or changes one.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> SaveRouteAsync(string tableId, RouteDraft draft, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"{(draft.Id is null ? "Add" : "Change")} the route '{draft.Name}' in '{ArmId.NameOf(tableId)}'", tableId, cancellationToken);
        var table = Table(work, tableId);
        var now = draft.Id is null ? null : table.Routes.FirstOrDefault(r => ArmId.Same(r.Id, draft.Id)) ?? throw new ArmException(404, "ResourceNotFound", $"The route '{draft.Name}' does not exist any more.");
        CheckOwner(work, table);
        work.Block(NetworkRules.CheckRoute(draft, table.Routes.Where(r => r != now)));
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        WarnAboutRoute(work, draft);
        if (now is null)
        {
            work.Plan.Create(ArmId.Child(tableId, "routes", draft.Name), Properties(RouteValues(draft)), new("For", null, draft.Prefix), new("Leads to", null, RouteText(draft)));
        }
        else
        {
            var before = RouteDraft.From(now);
            List<PropertyChange> shown = [];
            if (before.Prefix != draft.Prefix) shown.Add(new("For", before.Prefix, draft.Prefix));
            if (RouteText(before) != RouteText(draft)) shown.Add(new("Leads to", RouteText(before), RouteText(draft)));
            if (shown.Count > 0) work.Plan.Update(now.Id, await work.ReadAsync(now.Id, cancellationToken), Properties(RouteValues(draft)), shown);
        }

        return await FinishAsync(work, cancellationToken);
    }

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteRouteAsync(string routeId, CancellationToken cancellationToken = default)
    {
        var tableId = ArmId.ParentOf(routeId);
        var work = await BeginAsync($"Delete the route '{ArmId.NameOf(routeId)}' in '{ArmId.NameOf(tableId)}'", tableId, cancellationToken);
        CheckOwner(work, Table(work, tableId));
        var live = await work.ReadAsync(routeId, cancellationToken);
        work.Plan.Delete(routeId, live, $"Traffic to {live.Text("properties.addressPrefix")} goes the way Azure chooses.", "properties.addressPrefix", "properties.nextHopType");
        return await FinishAsync(work, cancellationToken);
    }

    /// <param name="used">False when the subnets should ignore the routes a VPN gateway learns from the other side.</param>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> SetGatewayRoutesAsync(string tableId, bool used, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Change the route table '{ArmId.NameOf(tableId)}'", tableId, cancellationToken);
        CheckOwner(work, Table(work, tableId));
        var live = await work.ReadAsync(tableId, cancellationToken);
        work.Plan.Update(tableId, live, Properties(new JsonObject { ["disableBgpRoutePropagation"] = !used }), [new("Routes of the VPN gateway", GatewayRoutesText(!used), GatewayRoutesText(used))]);
        if (!used) work.Plan.Warnings.Add("Machines in its subnets do not reach the networks behind the VPN gateway any more, unless a route of this table leads there.");
        return await FinishAsync(work, cancellationToken);
    }

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteRouteTableAsync(string id, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Delete the route table '{ArmId.NameOf(id)}'", id, cancellationToken);
        CheckOwner(work, Table(work, id));
        BlockIfUsed(work, id, s => s.RouteTableId, "route table");
        work.Plan.Delete(id, await work.ReadAsync(id, cancellationToken), "Its routes are lost.", "properties.resourceGuid");
        return await FinishAsync(work, cancellationToken);
    }
}
