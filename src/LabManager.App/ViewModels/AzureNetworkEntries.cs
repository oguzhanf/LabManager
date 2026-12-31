using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Azure;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Networking;
using LabManager.Core.Networking;

namespace LabManager.App.ViewModels;

/// <summary>Turns the networks in Azure into the tabs, rows and panes of their page.</summary>
internal static class AzureNetworkEntries
{
    private const string NetworkGlyph = "\uE968", GroupGlyph = "\uEA18", RouteGlyph = "\uE8F0", InternetGlyph = "\uE774", BastionGlyph = "\uE7F4", AddressGlyph = "\uE707";

    /// <param name="records">The records of the zones that were opened, by the id of the zone.</param>
    public static IReadOnlyList<AzureTab> Create(AzureInventory azure, AzureNetworkActions actions, IReadOnlyDictionary<string, IReadOnlyList<AzureDnsRecord>> records) =>
    [
        new("Networks", [.. Networks(azure, actions)],
            ("No virtual network yet", "A lab in Azure brings its own. For everything else, create one."), actions.FindNew("network")),
        new("Security groups", [.. SecurityGroups(azure, actions)],
            ("No security group yet", "Its rules decide who can connect to what. A subnet or a machine uses one."), actions.FindNew("group")),
        new("Route tables", [.. RouteTables(azure, actions)],
            ("No route table", "Azure routes between the subnets of a network by itself. A table is only needed to send traffic another way."), actions.FindNew("routes")),
        new("Gateways and addresses", [.. Gateways(azure, actions), .. Addresses(azure, actions)],
            ("No gateway and no public address", "Add a NAT gateway or a Bastion host to a network.")),
        new("Private DNS", [.. Zones(azure, actions, records)],
            ("No private DNS zone", "A zone gives machines and services names that only your networks can look up."), actions.FindNew("zone")),
    ];

    // ---- Words ----

    public static string Parts(params string[] parts) => string.Join("  ·  ", parts.Where(p => p.Length > 0));

    private static string List(IEnumerable<string> values, string none = "None") => string.Join(", ", values) is { Length: > 0 } text ? text : none;

    private static string Place(AzureResource resource) => $"{resource.Group}, {AzureMonitor.TitleOf(resource.Location)}";

    private static string NameOf(string? id, string none) => id is null ? none : ArmId.NameOf(id);

    private static IReadOnlyList<AzureFinding> About(AzureResource resource) => [.. AzureMonitor.Findings.Where(f => ArmId.Same(f.ResourceId, resource.Id))];

    /// <summary>The worst of what is wrong, or null.</summary>
    private static StatusLook? LookOf(IReadOnlyList<AzureFinding> findings) =>
        findings.Any(f => f.Severity == FindingSeverity.Problem) ? new(StatusKind.Critical, "Problem")
        : findings.Any(f => f.Severity == FindingSeverity.Warning) ? new(StatusKind.Caution, "Warning")
        : findings.Any(f => f.Severity == FindingSeverity.Suggestion) ? new(StatusKind.Info, "Suggestion") : null;

    /// <summary>What applies to everything that belongs to a lab or to a hybrid link.</summary>
    private static string HintFor(AzureResource resource) =>
        resource.Tags.ContainsKey(AzureTags.Link) ? "A hybrid link made this. It is changed and deleted on the page of the links."
        : AzureChanges.FindLab(resource.Group) is { } lab ? $"It belongs to the lab '{lab.Name}' and is deleted with it." : "";

    private static IEnumerable<Fact> Origin(AzureResource resource) =>
        [new("Resource group", resource.Group), new("Region", AzureMonitor.TitleOf(resource.Location))];

    // ---- Networks ----

    private static IEnumerable<AzureEntry> Networks(AzureInventory azure, AzureNetworkActions actions) => azure.Networks.OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).Select(network =>
    {
        var findings = About(network);
        var machines = azure.Machines.Count(m => ArmId.Same(azure.NetworkOfSubnet(m.SubnetId)?.Id, network.Id));
        var bastion = azure.BastionHosts.FirstOrDefault(b => ArmId.Same(b.NetworkId, network.Id));

        return new AzureEntry
        {
            Id = network.Id, Kind = "Virtual network", Glyph = NetworkGlyph, Title = network.Name, Subtitle = Place(network), Address = string.Join(", ", network.AddressSpace),
            Note = Parts(Format.Count(network.Subnets.Count, "subnet"), !azure.MachinesKnown ? "" : machines == 0 ? "No machine" : Format.Count(machines, "machine"),
                network.Subnets.Any(s => s.NatGatewayId is not null) ? "NAT" : "", bastion is null ? "" : "Bastion", network.HasGateway ? "VPN" : ""),
            Look = LookOf(findings), Findings = findings, Hint = HintFor(network),
            Facts =
            [
                new("Address ranges", List(network.AddressSpace), IsCode: true),
                new("DNS servers", List(network.DnsServers, "Azure's own"), IsCode: network.DnsServers.Count > 0),
                new("Bastion host", bastion?.Name ?? "None"), new("VPN gateway", network.HasGateway ? "In the network" : "None"),
                .. Origin(network),
            ],
            Sections =
            [
                new("Subnets", [.. network.Subnets.Select(s => SubnetCard(network, s, actions))], "The network has no subnet yet, so nothing can be in it.", actions.AddSubnet(network)),
                new("Connected networks", [.. network.Peerings.Select(p => PeeringCard(network, p, actions))], "None. Machines reach only each other.", actions.Connect(network)),
            ],
            Actions = actions.For(network, findings),
        };
    });

    private static CardItem SubnetCard(AzureNetwork network, AzureSubnet subnet, AzureNetworkActions actions)
    {
        var room = subnet.Prefixes.Sum(p => Ipv4Prefix.TryParse(p, out var range) ? NetworkRules.UsableAddresses(range) : 0);
        var wayOut = subnet.NatGatewayId is { } nat ? $"NAT gateway {ArmId.NameOf(nat)}" : subnet.DefaultOutboundAccess == false ? "None" : "Azure's old default";

        return new CardItem(subnet.Name, string.Join(", ", subnet.Prefixes),
            subnet.IsReserved ? [new("For", subnet.Name switch { AzureSubnet.Gateway => "A VPN gateway", AzureSubnet.Bastion => "A Bastion host", _ => "A service of Azure" }), new("In use", subnet.UsedBy.Count > 0 ? "Yes" : "No")]
            :
            [
                new("Addresses in use", $"{subnet.UsedBy.Count} of {room}"), new("Security group", NameOf(subnet.SecurityGroupId, "None")),
                new("Way to the internet", wayOut), new("Routes", NameOf(subnet.RouteTableId, "Azure's own")),
                .. subnet.Delegations.Count > 0 ? [new Fact("Handed to", List(subnet.Delegations))] : Array.Empty<Fact>(),
            ], actions.For(network, subnet));
    }

    private static CardItem PeeringCard(AzureNetwork network, AzurePeering peering, AzureNetworkActions actions)
    {
        var look = peering.PeeringState.ToLowerInvariant() switch
        {
            "connected" when peering.IsInSync => new StatusLook(StatusKind.Success, "Connected"),
            "connected" => new StatusLook(StatusKind.Caution, "Old ranges"),
            "initiated" => new StatusLook(StatusKind.Critical, "One side is missing"),
            _ => new StatusLook(StatusKind.Critical, "Not connected"),
        };

        return new CardItem(ArmId.NameOf(peering.RemoteNetworkId), peering.Name,
        [
            new("Traffic it only passes on", peering.AllowsForwardedTraffic ? "Let in" : "Dropped"),
            new("VPN gateway", peering.SharesItsGateway ? $"The other network uses that of {network.Name}" : peering.UsesRemoteGateway ? "Uses that of the other network" : "Not shared"),
        ], actions.For(network, peering, isBroken: look.Kind != StatusKind.Success), look);
    }

    // ---- Security groups ----

    private static IEnumerable<AzureEntry> SecurityGroups(AzureInventory azure, AzureNetworkActions actions) => azure.SecurityGroups.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).Select(group =>
    {
        var findings = About(group);
        var subnets = azure.Networks.SelectMany(n => n.Subnets.Where(s => ArmId.Same(s.SecurityGroupId, group.Id)).Select(s => $"{n.Name}/{s.Name}")).ToList();
        var machines = azure.Machines.Where(m => m.SecurityGroupIds.Contains(group.Id, StringComparer.OrdinalIgnoreCase)).Select(m => m.Name).ToList();
        var outside = SecurityRules.ManagementPorts.Keys.SelectMany(p => SecurityRules.WhoCanReach([group], p)).Distinct(StringComparer.OrdinalIgnoreCase).Select(AddressText).ToList();

        AzureSection Rules(string title, bool isInbound, string empty) => new(title,
            [.. group.Rules.Where(r => r.IsInbound == isInbound).OrderBy(r => r.Priority).Select(r => RuleCard(group, r, actions))], empty);

        return new AzureEntry
        {
            Id = group.Id, Kind = "Security group", Glyph = GroupGlyph, Title = group.Name, Subtitle = Place(group),
            Address = List(subnets.Concat(machines), ""),
            Note = Parts(Format.Count(group.Rules.Count, "rule"), subnets.Count + machines.Count == 0 ? "Not in use" : ""),
            Look = LookOf(findings), Findings = findings, Hint = HintFor(group),
            Facts =
            [
                new("Subnets", List(subnets)), .. machines.Count > 0 ? [new Fact("Machines", List(machines))] : Array.Empty<Fact>(),
                new("Remote access from", List(outside, "Nowhere outside"), IsCode: outside.Count > 0), .. Origin(group),
            ],
            Sections =
            [
                Rules("Coming in", true, "No rule. Machines in connected networks get in, and nothing from the internet.") with { Add = actions.AddRule(group) },
                Rules("Going out", false, "No rule. Machines can connect to everything."),
            ],
            Actions = actions.For(group, findings),
        };
    });

    private static CardItem RuleCard(AzureSecurityGroup group, AzureSecurityRule rule, AzureNetworkActions actions)
    {
        var look = !rule.Allows ? new StatusLook(StatusKind.Neutral, "Denied", "\uE711")
            : SecurityRules.OpenToEveryone(rule).Count > 0 ? new StatusLook(StatusKind.Critical, "Open to everyone") : new StatusLook(StatusKind.Success, "Allowed");
        var protocol = rule.Protocol == "*" ? "Any protocol" : rule.Protocol.ToUpperInvariant();
        var ports = rule.Ports is not ["*"] ? $" {string.Join(", ", rule.Ports)}" : rule.Protocol.Equals("Icmp", StringComparison.OrdinalIgnoreCase) ? "" : ", all ports";

        return new CardItem(rule.Name, rule.Description,
        [
            new("Traffic", protocol + ports),
            new("From", rule.UsesApplicationGroups && rule.Sources.Count == 0 ? "Application security groups" : List(rule.Sources.Select(AddressText)), IsCode: true),
            new("To", rule.UsesApplicationGroups && rule.Destinations.Count == 0 ? "Application security groups" : List(rule.Destinations.Select(a => a == "*" ? "Every machine behind the group" : a))),
            new("Priority", $"{rule.Priority}"),
        ], actions.For(group, rule), look);
    }

    private static string AddressText(string address) => address == "*" ? "Everywhere" : address;

    // ---- Routes ----

    private static IEnumerable<AzureEntry> RouteTables(AzureInventory azure, AzureNetworkActions actions) => azure.RouteTables.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).Select(table =>
    {
        var subnets = azure.Networks.SelectMany(n => n.Subnets.Where(s => ArmId.Same(s.RouteTableId, table.Id)).Select(s => $"{n.Name}/{s.Name}")).ToList();
        return new AzureEntry
        {
            Id = table.Id, Kind = "Route table", Glyph = RouteGlyph, Title = table.Name, Subtitle = Place(table), Address = List(table.Routes.Select(r => r.Prefix), ""),
            Note = Parts(Format.Count(table.Routes.Count, "route"), subnets.Count == 0 ? "Not in use" : $"for {List(subnets)}"), Hint = HintFor(table),
            Facts = [new("Subnets", List(subnets)), new("Routes of a VPN gateway", table.UsesGatewayRoutes ? "Used as well" : "Ignored"), .. Origin(table)],
            Sections = [new("Routes", [.. table.Routes.Select(r => RouteCard(table, r, actions))], "No route, so the table changes nothing yet.", actions.AddRoute(table))],
            Actions = actions.For(table),
        };
    });

    private static CardItem RouteCard(AzureRouteTable table, AzureRoute route, AzureNetworkActions actions) => new(route.Name, "",
    [
        new("Traffic to", route.Prefix, IsCode: true), new("Goes to", NetworkRules.NextHops.GetValueOrDefault(route.NextHop, route.NextHop)),
        .. route.NextHopAddress is { Length: > 0 } hop ? [new Fact("Address", hop, IsCode: true)] : Array.Empty<Fact>(),
    ], actions.For(table, route));

    // ---- Gateways and addresses ----

    private static IEnumerable<AzureEntry> Gateways(AzureInventory azure, AzureNetworkActions actions)
    {
        string AddressOf(string? id) => azure.PublicAddresses.FirstOrDefault(a => ArmId.Same(a.Id, id))?.Address ?? "";

        foreach (var nat in azure.NatGateways.OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var findings = About(nat);
            var subnets = azure.Networks.SelectMany(n => n.Subnets.Where(s => ArmId.Same(s.NatGatewayId, nat.Id)).Select(s => $"{n.Name}/{s.Name}")).ToList();
            var addresses = nat.PublicAddressIds.Select(AddressOf).Where(a => a.Length > 0).ToList();
            yield return new AzureEntry
            {
                Id = nat.Id, Kind = "NAT gateway", Glyph = InternetGlyph, Title = nat.Name, Subtitle = Place(nat), Group = "NAT gateways", Address = List(addresses, "No address"),
                Note = subnets.Count == 0 ? "Not in use" : $"for {List(subnets)}", Look = LookOf(findings), Findings = findings, Hint = HintFor(nat),
                Facts = [new("Address on the internet", List(addresses), IsCode: true), new("Subnets", List(subnets)), new("Closes idle connections", $"After {Format.Count(nat.IdleTimeoutMinutes, "minute")}"), .. CostOf(nat.Id), .. Origin(nat)],
                Actions = actions.For(nat, findings),
            };
        }

        foreach (var host in azure.BastionHosts.OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase))
            yield return new AzureEntry
            {
                Id = host.Id, Kind = "Bastion host", Glyph = BastionGlyph, Title = host.Name, Subtitle = Place(host), Group = "Bastion hosts", Address = NameOf(host.NetworkId, ""), Note = host.Sku, Hint = HintFor(host),
                Facts =
                [
                    new("Network", NameOf(host.NetworkId, "None")), new("Tier", host.Sku), new("Instances", $"{host.Instances}"),
                    new("Windows' own Remote Desktop client", host.AllowsNativeClients ? "Can connect" : "Only through the Azure portal"), .. CostOf(host.Id), .. Origin(host),
                ],
                Actions = actions.For(host),
            };
    }

    private static IEnumerable<AzureEntry> Addresses(AzureInventory azure, AzureNetworkActions actions) => azure.PublicAddresses.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).Select(address =>
    {
        var findings = About(address);
        return new AzureEntry
        {
            Id = address.Id, Kind = "Public address", Glyph = AddressGlyph, Title = address.Name, Subtitle = Place(address), Group = "Public addresses", Address = address.Address ?? "None yet",
            Note = address.UsedBy is null ? "Nothing uses it" : $"for {ArmId.NameOf(address.UsedBy)}", Look = LookOf(findings), Findings = findings, Hint = HintFor(address),
            Facts = [new("Address", address.Address ?? "Azure has not given one out", IsCode: address.Address is not null), new("Used by", NameOf(address.UsedBy, "Nothing")), .. CostOf(address.Id), .. Origin(address)],
            Actions = actions.For(address, findings),
        };
    });

    /// <summary>What a resource costs, from the lines of its resource group.</summary>
    private static IEnumerable<Fact> CostOf(string id) =>
        AzureMonitor.Bill is { } bill && bill.Resources.TryGetValue(id, out var cost) ? [new Fact("Costs", $"About {Format.Money(cost, bill.Total.Currency)} a month")] : [];

    // ---- Private DNS ----

    private static IEnumerable<AzureEntry> Zones(AzureInventory azure, AzureNetworkActions actions, IReadOnlyDictionary<string, IReadOnlyList<AzureDnsRecord>> records) =>
        azure.PrivateZones.OrderBy(z => z.Name, StringComparer.CurrentCultureIgnoreCase).Select(zone => new AzureEntry
        {
            Id = zone.Id, Kind = "Private DNS zone", Glyph = InternetGlyph, Title = zone.Name, Subtitle = zone.Group, Address = List(zone.Links.Select(l => ArmId.NameOf(l.NetworkId)), "No network linked"),
            Note = Format.Count(zone.RecordCount, "record"), Hint = HintFor(zone),
            Facts = [new("Records", $"{zone.RecordCount}"), .. CostOf(zone.Id), new("Resource group", zone.Group)],
            Sections =
            [
                new("Networks that can look up its names", [.. zone.Links.Select(l => new CardItem(ArmId.NameOf(l.NetworkId), l.RegistersMachines ? "Its machines get a record by themselves" : "Looks names up", null, actions.For(zone, l)))],
                    "None, so nobody can look up a name in the zone.", actions.LinkNetwork(zone)),
                records.TryGetValue(zone.Id, out var known) ? new("Records", [.. known.Select(r => RecordCard(zone, r, actions))], "No record yet.", actions.AddRecord(zone)) : new("Records", [], "Reading them…"),
            ],
            Actions = actions.For(zone),
        });

    private static CardItem RecordCard(AzureDnsZone zone, AzureDnsRecord record, AzureNetworkActions actions) =>
        new(record.Name, record.Type, [new("Value", List(record.Values), IsCode: true), new("Remembered for", record.IsAutomatic ? "Azure keeps this record for a machine" : $"{record.TimeToLiveSeconds} seconds")], actions.For(zone, record));
}
