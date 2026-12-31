using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Networking;
using LabManager.Core.Builder;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

internal sealed partial class AzureNetworkActions
{
    private const string NameIsFixed = "It cannot be changed later.";

    private static string OnLines(IEnumerable<string> values) => string.Join(Environment.NewLine, values);

    // ---- Networks ----

    private async Task NewNetworkAsync()
    {
        var form = new AzureForm();
        var wanted = await form.AskAsync<AzureNetworkDraft>(root()!, "New virtual network", async cancellationToken =>
        {
            var regions = await AzureFeature.Limits.GetRegionsAsync(cancellationToken);
            var free = AzureDraft.FindAddressSpace((await NetworkMonitor.Shared.GetAsync(cancellationToken)).Addresses);
            var first = Ipv4Prefix.TryParse(free, out var space) ? $"default {Ipv4Prefix.Containing(space.Network, 24)}" : "";

            var name = form.Text("Name", hint: "vnet-lab", help: NameIsFixed);
            var place = form.Place(Azure, regions);
            var range = form.Text("Address range", free, "10.64.0.0/16", "Filled in with one that nothing uses, as far as Lab Manager knows. Networks can only be connected while their ranges differ.");
            var subnets = form.Text("Subnets", first, "servers 10.64.0.0/24", "One on each line: a name and a part of the address range.", hasManyLines: true);
            var internet = form.Check("Machines reach the internet through a NAT gateway", true, "Without one, machines in new subnets have no way out. It costs money for as long as it exists.");

            return () => new AzureNetworkDraft
            {
                Name = name.Text.Trim(), Place = place(), AddressSpace = Form.Split(range.Text), HasNatGateway = internet.IsChecked == true,
                Subnets = [.. AzureForm.Lines(subnets).Select(ReadSubnet)],
            };
        }, CheckNetwork, isNew: true);

        if (wanted is not null)
            await ReviewAsync($"Create the network '{wanted.Name}'", async ct => await Plans.SaveNetworkAsync(wanted, (await NetworkMonitor.Shared.GetAsync(ct)).Addresses, ct));
    }

    private static SubnetDraft ReadSubnet(string line) =>
        line.Split((char[])[' ', '\t', '='], StringSplitOptions.RemoveEmptyEntries) is [var name, var range] ? new SubnetDraft { Name = name, Prefix = range }
            : throw new FormatException($"'{line}' is not a subnet. Write a name and a range, such as servers 10.64.0.0/24.");

    private static IEnumerable<string> CheckNetwork(AzureNetworkDraft draft) => (draft.Id is null ? AzureForm.CheckNames(ArmTypes.VirtualNetworks, draft.Name, draft.Place) : [])
        .Concat(NetworkRules.CheckAddressSpace(draft.AddressSpace)).Concat(NetworkRules.CheckDnsServers(draft.DnsServers))
        .Concat(draft.Subnets.SelectMany((s, i) => NetworkRules.CheckSubnet(s.Name, s.Prefix, draft.AddressSpace, draft.Subnets.Take(i).Select(o => (o.Name, o.Prefix)))));

    private async Task ChangeNetworkAsync(AzureNetwork network)
    {
        var form = new AzureForm();
        var ranges = form.Text("Address ranges", OnLines(network.AddressSpace), "10.64.0.0/16", "One on each line. Every subnet has to stay in one of them.", hasManyLines: true);
        var dns = form.Choice("DNS servers of its machines", ["Those of Azure", "These"], network.DnsServers.Count == 0 ? 0 : 1);
        var servers = form.Text("Servers", OnLines(network.DnsServers), "10.64.0.10",
            $"One on each line, usually the domain controllers. They have to pass on what they do not know to {NetworkRules.AzureDns}, Azure's own. Machines use a change after a restart.", hasManyLines: true);
        form.ShowWhen(servers, () => dns.SelectedIndex == 1);

        var wanted = await form.AskAsync(root()!, $"Change '{network.Name}'", () => AzureNetworkDraft.From(network) with
        {
            AddressSpace = Form.Split(ranges.Text), DnsServers = dns.SelectedIndex == 0 ? [] : Form.Split(servers.Text),
        }, d => CheckNetwork(d).Concat(dns.SelectedIndex == 1 && d.DnsServers.Count == 0 ? ["Enter at least one DNS server."] : []), isNew: false);

        if (wanted is not null)
            await ReviewAsync($"Change '{network.Name}'", async ct => await Plans.SaveNetworkAsync(wanted, (await NetworkMonitor.Shared.GetAsync(ct)).Addresses, ct));
    }

    private async Task ChangeSubnetAsync(AzureNetwork network, AzureSubnet? subnet)
    {
        List<T> Near<T>(IReadOnlyList<T> all) where T : AzureResource =>
            [.. all.Where(r => ArmId.Same(r.Location, network.Location)).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)];

        var before = subnet is null ? new SubnetDraft { Prefix = FindFreeSubnet(network) } : SubnetDraft.From(subnet);
        var form = new AzureForm();
        var name = subnet is null ? form.Text("Name", hint: "servers", help: NameIsFixed) : null;
        var range = form.Text("Address range", before.Prefix, "10.64.1.0/24",
            $"Inside {string.Join(" or ", network.AddressSpace)}. Azure keeps {NetworkRules.ReservedAddresses} addresses of each subnet for itself.");
        var group = form.Optional("Security group", Near(Azure.SecurityGroups), before.SecurityGroupId, help: "Its rules decide who can connect to the machines in the subnet.");
        var table = form.Optional("Route table", Near(Azure.RouteTables), before.RouteTableId, "None: Azure's own routes");
        var gateways = Near(Azure.NatGateways).Where(g => !Azure.Networks.Any(n => !ArmId.Same(n.Id, network.Id) && n.Subnets.Any(s => ArmId.Same(s.NatGatewayId, g.Id)))).ToList();
        var gateway = form.Optional("NAT gateway", gateways, before.NatGatewayId, help: gateways.Count > 0
            ? "The way to the internet. All machines behind it have its public address there."
            : "The way to the internet. There is none that this network can use: a gateway serves one network. The menu of the network adds one.");
        var old = before.HasDefaultOutbound && subnet is not null
            ? form.Check("Machines without another way out use the one Azure gives them", true, "An address nobody chose, which can change at any time. Azure no longer does this for new subnets.") : null;

        var wanted = await form.AskAsync(root()!, subnet is null ? $"New subnet in '{network.Name}'" : $"Change '{subnet.Name}'", () => before with
        {
            Name = name?.Text.Trim() ?? before.Name, Prefix = range.Text.Trim(), SecurityGroupId = group(), RouteTableId = table(), NatGatewayId = gateway(),
            HasDefaultOutbound = old?.IsChecked == true,
        }, d => CheckSubnet(d, network), isNew: subnet is null);

        if (wanted is not null) await ReviewAsync($"{(subnet is null ? "Create" : "Change")} the subnet '{wanted.Name}'", ct => Plans.SaveSubnetAsync(network.Id, wanted, ct));
    }

    private static IEnumerable<string> CheckSubnet(SubnetDraft draft, AzureNetwork network)
    {
        var others = network.Subnets.Where(s => !ArmId.Same(s.Id, draft.Id)).SelectMany(s => s.Prefixes.Select(p => (s.Name, p)));
        (string? Id, string Type)[] parts = [(draft.SecurityGroupId, ArmTypes.SecurityGroups), (draft.RouteTableId, ArmTypes.RouteTables), (draft.NatGatewayId, ArmTypes.NatGateways)];
        return NetworkRules.CheckSubnet(draft.Name, draft.Prefix, network.AddressSpace, others)
            .Concat(parts.Where(p => p.Id is not null).Select(p => NetworkRules.CheckPart(draft.Name, p.Type)).OfType<string>());
    }

    /// <summary>A free part of the network for another subnet, as large as there is room for.</summary>
    private static string FindFreeSubnet(AzureNetwork network)
    {
        static List<Ipv4Prefix> Read(IEnumerable<string> ranges) => [.. ranges.Select(r => Ipv4Prefix.TryParse(r, out var range) ? range : (Ipv4Prefix?)null).OfType<Ipv4Prefix>()];

        var (space, used) = (Read(network.AddressSpace), Read(network.Subnets.SelectMany(s => s.Prefixes)));
        return new[] { 24, 26, 28 }.Select(length => Ipv4Space.FindFree(length, space, used)).FirstOrDefault(f => f is not null)?.ToString() ?? "";
    }

    // ---- Connections between networks ----

    private async Task ConnectAsync(AzureNetwork network)
    {
        var others = Azure.Networks.Where(n => !ArmId.Same(n.Id, network.Id) && !network.Peerings.Any(p => ArmId.Same(p.RemoteNetworkId, n.Id)))
            .OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (others.Count == 0) throw new InvalidOperationException($"'{network.Name}' is connected to every other network already.");

        var form = new AzureForm();
        var other = form.Choice("Connect to", [.. others.Select(n => $"{n.Name}, {string.Join(", ", n.AddressSpace)}")]);
        var (forwarded, gateway) = PeeringFields(form, network, "the other network", allowsForwarded: true, SharedGateway.None);

        var wanted = await form.AskAsync(root()!, $"Connect '{network.Name}' to a network",
            () => new PeeringDraft(network.Id, others[other.SelectedIndex].Id) { AllowsForwardedTraffic = forwarded.IsChecked == true, Gateway = (SharedGateway)gateway.SelectedIndex },
            d => CheckGateway(d.Gateway, network, others[other.SelectedIndex]), isNew: false);

        if (wanted is not null) await ReviewAsync($"Connect '{network.Name}' and '{ArmId.NameOf(wanted.RemoteNetworkId)}'", ct => Plans.ConnectAsync(wanted, ct));
    }

    private async Task ChangePeeringAsync(AzureNetwork network, AzurePeering peering)
    {
        var remote = Azure.Networks.FirstOrDefault(n => ArmId.Same(n.Id, peering.RemoteNetworkId));
        var name = ArmId.NameOf(peering.RemoteNetworkId);

        var form = new AzureForm();
        var (forwarded, gateway) = PeeringFields(form, network, $"'{name}'", peering.AllowsForwardedTraffic,
            peering.SharesItsGateway ? SharedGateway.Local : peering.UsesRemoteGateway ? SharedGateway.Remote : SharedGateway.None);

        var wanted = await form.AskAsync(root()!, $"Change the connection to '{name}'",
            () => new PeeringDraft(network.Id, peering.RemoteNetworkId) { AllowsForwardedTraffic = forwarded.IsChecked == true, Gateway = (SharedGateway)gateway.SelectedIndex },
            d => CheckGateway(d.Gateway, network, remote), isNew: false);

        if (wanted is not null) await ReviewAsync($"Change the connection to '{name}'", ct => Plans.ChangePeeringAsync(peering.Id, wanted.AllowsForwardedTraffic, wanted.Gateway, ct));
    }

    private static (CheckBox Forwarded, ComboBox Gateway) PeeringFields(AzureForm form, AzureNetwork network, string other, bool allowsForwarded, SharedGateway gateway) =>
    (
        form.Check("Also let in what the other network only passes on", allowsForwarded, "For example traffic from a third network, or from a VPN."),
        form.Choice("VPN gateway for both networks", ["None", $"That of '{network.Name}'", $"That of {other}"], (int)gateway, "The network without a gateway then reaches what is behind the VPN link of the other.")
    );

    private static IEnumerable<string> CheckGateway(SharedGateway gateway, AzureNetwork network, AzureNetwork? remote)
    {
        var owner = gateway switch { SharedGateway.Local => network, SharedGateway.Remote => remote, _ => null };
        return owner is { HasGateway: false } ? [$"'{owner.Name}' has no VPN gateway to share."] : [];
    }

    // ---- Security groups and routes ----

    /// <summary>A subnet that something new can be put on, or none.</summary>
    private static Func<string?> SubnetField(AzureForm form, string header, Func<AzureSubnet, bool> isFree, string help)
    {
        var subnets = Azure.Networks.SelectMany(n => n.Subnets.Where(s => !s.IsReserved && isFree(s)).Select(s => (s.Id, Title: $"{n.Name}/{s.Name}, {AzureMonitor.TitleOf(n.Location)}"))).ToList();
        var box = form.Choice(header, ["None for now", .. subnets.Select(s => s.Title)], help: help);
        return () => box.SelectedIndex > 0 ? subnets[box.SelectedIndex - 1].Id : null;
    }

    /// <summary>A subnet only takes what is in its own region.</summary>
    private static IEnumerable<string> CheckRegion(AzurePlace place, IReadOnlyList<string> subnetIds) =>
        subnetIds.Select(Azure.NetworkOfSubnet).OfType<AzureNetwork>().Where(n => !ArmId.Same(n.Location, place.Region))
            .Select(n => $"'{n.Name}' is in {AzureMonitor.TitleOf(n.Location)}. Choose that region.");

    private async Task NewSecurityGroupAsync()
    {
        var form = new AzureForm();
        var wanted = await form.AskAsync<SecurityGroupDraft>(root()!, "New security group", async cancellationToken =>
        {
            var regions = await AzureFeature.Limits.GetRegionsAsync(cancellationToken);
            var name = form.Text("Name", hint: "nsg-servers", help: NameIsFixed);
            var place = form.Place(Azure, regions);
            var subnet = SubnetField(form, "Protects the subnet", s => s.SecurityGroupId is null,
                "Nothing comes in from the internet until a rule allows it. Machines in connected networks still reach each other.");
            return () => new SecurityGroupDraft(name.Text.Trim(), place()) { SubnetIds = subnet() is { } id ? [id] : [] };
        }, d => AzureForm.CheckNames(ArmTypes.SecurityGroups, d.Name, d.Place).Concat(CheckRegion(d.Place, d.SubnetIds)), isNew: true);

        if (wanted is not null) await ReviewAsync($"Create the security group '{wanted.Name}'", ct => Plans.CreateSecurityGroupAsync(wanted, ct));
    }

    private async Task ChangeRuleAsync(AzureSecurityGroup group, AzureSecurityRule? rule)
    {
        const string icmp = "Icmp";
        string[] protocols = ["Tcp", "Udp", icmp, "*"];
        var others = group.Rules.Where(r => !ArmId.Same(r.Id, rule?.Id)).ToList();
        var before = rule is null ? new RuleDraft { Priority = NextPriority(others) } : RuleDraft.From(rule);

        var form = new AzureForm();
        var name = rule is null ? form.Text("Name", hint: "allow-https", help: NameIsFixed) : null;
        var direction = form.Choice("Traffic", ["Coming in", "Going out"], before.IsInbound ? 0 : 1);
        var action = form.Choice("This traffic is", ["Allowed", "Denied"], before.Allows ? 0 : 1);
        var protocol = form.Choice("Protocol", ["TCP", "UDP", "ICMP, such as ping", "Any"], Math.Max(0, Array.FindIndex(protocols, p => ArmId.Same(p, before.Protocol))));
        var ports = form.Text("Ports", string.Join(", ", before.Ports), "443, 8080-8090", "Numbers and ranges, or * for all.");
        var from = form.Text("From", string.Join(", ", before.Sources), "203.0.113.10", "Addresses and ranges, one service tag such as VirtualNetwork or Internet, or * for everywhere.");
        var to = form.Text("To", string.Join(", ", before.Destinations), "*", "The same. * means every machine behind the group.");
        var priority = form.Number("Priority", before.Priority, "From 100 to 4096. The rule with the lowest number wins.");
        var description = form.Text("Description", before.Description, "What it is for");
        form.ShowWhen(ports, () => protocols[protocol.SelectedIndex] != icmp);

        var wanted = await form.AskAsync(root()!, rule is null ? $"New rule in '{group.Name}'" : $"Change '{rule.Name}'", () => before with
        {
            Name = name?.Text.Trim() ?? before.Name, IsInbound = direction.SelectedIndex == 0, Allows = action.SelectedIndex == 0, Protocol = protocols[protocol.SelectedIndex],
            Ports = protocols[protocol.SelectedIndex] == icmp ? ["*"] : Form.Split(ports.Text), Sources = Form.Split(from.Text), Destinations = Form.Split(to.Text),
            Priority = Form.ReadNumber(priority), Description = description.Text.Trim(),
        }, d => NetworkRules.CheckRule(d, others).Concat(NetworkRules.CheckExposure(d) is { } open ? [open] : []), isNew: rule is null);

        if (wanted is not null) await ReviewAsync($"{(rule is null ? "Add" : "Change")} the rule '{wanted.Name}'", ct => Plans.SaveRuleAsync(group.Id, wanted, ct));
    }

    /// <summary>The next ten after the last one, so that a rule fits in between later.</summary>
    private static int NextPriority(IReadOnlyList<AzureSecurityRule> rules) => rules.Count == 0 ? 100 : Math.Min(4096, (rules.Max(r => r.Priority) / 10 * 10) + 10);

    private async Task LimitAccessAsync(string groupId)
    {
        var name = ArmId.NameOf(groupId);
        var form = new AzureForm();
        var wanted = await form.AskAsync<IReadOnlyList<string>[]>(root()!, $"Who can connect through '{name}'", async cancellationToken =>
        {
            var own = await AzureFeature.FindOwnAddressAsync(cancellationToken);
            var group = Azure.SecurityGroups.First(g => ArmId.Same(g.Id, groupId));
            var now = AzureNetworkPlans.FindAccessRules(group).SelectMany(r => r.Sources).Where(s => !SecurityRules.IsEveryone(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var addresses = form.Text("Addresses that can connect", OnLines(now.Count > 0 ? now : own is null ? [] : [own]), "203.0.113.10",
                "One address or range on each line. Remote Desktop, SSH and PowerShell remoting then work from there only."
                + (own is null ? "" : $" Azure sees this computer as {own}."), hasManyLines: true);
            return () => new[] { Form.Split(addresses.Text) };
        }, d => d[0].Count == 0 ? ["Enter at least one address."] : d[0].Where(a => !SecurityRules.TryRead(a, out _)).Select(a => $"'{a}' is not an address, or a range such as 203.0.113.0/28."), isNew: false);

        if (wanted is not null) await ReviewAsync($"Limit who can connect through '{name}'", ct => Plans.LimitAccessAsync(groupId, wanted[0], ct));
    }

    private async Task NewRouteTableAsync()
    {
        var form = new AzureForm();
        var wanted = await form.AskAsync<RouteTableDraft>(root()!, "New route table", async cancellationToken =>
        {
            var regions = await AzureFeature.Limits.GetRegionsAsync(cancellationToken);
            var name = form.Text("Name", hint: "routes-servers", help: NameIsFixed);
            var place = form.Place(Azure, regions);
            var subnet = SubnetField(form, "Used by the subnet", s => s.RouteTableId is null, "Nothing changes until the table has a route. Add routes afterwards.");
            var gateway = form.Check("Also use the routes of a VPN gateway", true, "Turn it off when all traffic has to go through a machine that routes.");
            return () => new RouteTableDraft(name.Text.Trim(), place()) { SubnetIds = subnet() is { } id ? [id] : [], UsesGatewayRoutes = gateway.IsChecked == true };
        }, d => AzureForm.CheckNames(ArmTypes.RouteTables, d.Name, d.Place).Concat(CheckRegion(d.Place, d.SubnetIds)), isNew: true);

        if (wanted is not null) await ReviewAsync($"Create the route table '{wanted.Name}'", ct => Plans.CreateRouteTableAsync(wanted, ct));
    }

    private async Task ChangeRouteAsync(AzureRouteTable table, AzureRoute? route)
    {
        const string machine = "VirtualAppliance";
        var hops = NetworkRules.NextHops.ToList();
        var before = route is null ? new RouteDraft { NextHop = machine } : RouteDraft.From(route);

        var form = new AzureForm();
        var name = route is null ? form.Text("Name", hint: "to-branch", help: NameIsFixed) : null;
        var range = form.Text("Traffic to", before.Prefix, "10.50.0.0/16", "An address range, or 0.0.0.0/0 for everything that has no better route.");
        var hop = form.Choice("Goes to", [.. hops.Select(h => h.Value)], Math.Max(0, hops.FindIndex(h => ArmId.Same(h.Key, before.NextHop))));
        var address = form.Text("Address of the machine", before.NextHopAddress ?? "", "10.64.0.4", "Its address in the network. The machine has to forward what is not meant for itself.");
        form.ShowWhen(address, () => hops[hop.SelectedIndex].Key == machine);

        var wanted = await form.AskAsync(root()!, route is null ? $"New route in '{table.Name}'" : $"Change '{route.Name}'", () => before with
        {
            Name = name?.Text.Trim() ?? before.Name, Prefix = range.Text.Trim(), NextHop = hops[hop.SelectedIndex].Key,
            NextHopAddress = hops[hop.SelectedIndex].Key == machine ? address.Text.Trim() : null,
        }, d => NetworkRules.CheckRoute(d, table.Routes.Where(r => !ArmId.Same(r.Id, d.Id))), isNew: route is null);

        if (wanted is not null) await ReviewAsync($"{(route is null ? "Add" : "Change")} the route '{wanted.Name}'", ct => Plans.SaveRouteAsync(table.Id, wanted, ct));
    }

    // ---- NAT and Bastion ----

    private async Task NewNatGatewayAsync(AzureNetwork network)
    {
        var form = new AzureForm();
        var name = form.Text("Name", $"nat-{network.Name}", help: NameIsFixed);
        var subnets = network.Subnets.Where(s => !s.IsReserved && s.NatGatewayId is null).Select(s => (s.Id, Box: form.Check($"For the subnet '{s.Name}'", true))).ToList();
        var timeout = form.Number("Close idle connections after (minutes)", 4, "From 4 to 120.");

        var wanted = await form.AskAsync(root()!, $"New NAT gateway in '{network.Name}'",
            () => new NatGatewayDraft(name.Text.Trim(), [.. subnets.Where(s => s.Box.IsChecked == true).Select(s => s.Id)]) { IdleTimeoutMinutes = Form.ReadNumber(timeout) },
            d => new[]
            {
                NetworkRules.CheckName(ArmTypes.NatGateways, d.Name), d.SubnetIds.Count == 0 ? "Choose at least one subnet." : null,
                d.IdleTimeoutMinutes is < 4 or > 120 ? "The time for idle connections is from 4 to 120 minutes." : null,
            }.OfType<string>(), isNew: false);

        if (wanted is not null) await ReviewAsync($"Create the NAT gateway '{wanted.Name}'", ct => Plans.CreateNatGatewayAsync(wanted, ct));
    }

    /// <param name="network">For a new host.</param>
    private async Task ChangeBastionAsync(AzureNetwork? network, AzureBastionHost? host)
    {
        // In the order of BastionDraft.Tiers.
        string[] tiers =
        [
            "Developer: free, one at a time, for this network only", "Basic: also for connected networks",
            "Standard: more connections, and Windows' own client", "Premium: also records what happens on the screen",
        ];
        var before = host is null ? new BastionDraft { Name = $"bastion-{network!.Name}", NetworkId = network.Id }
            : new BastionDraft { Id = host.Id, Name = host.Name, NetworkId = host.NetworkId, Tier = host.Sku, Instances = host.Instances, AllowsNativeClients = host.AllowsNativeClients };

        var form = new AzureForm();
        var name = host is null ? form.Text("Name", before.Name, help: NameIsFixed) : null;
        var tier = form.Choice("Tier", tiers, Math.Max(0, BastionDraft.Tiers.ToList().FindIndex(t => ArmId.Same(t, before.Tier))), "It can go up later, and never down.");
        var native = form.Check("Windows' own Remote Desktop client can connect", before.AllowsNativeClients);
        var instances = form.Number("Instances", before.Instances, "From 2 to 50. Each one serves about 20 Remote Desktop connections and costs extra.");
        var subnet = network is not null && network.Subnets.All(s => !ArmId.Same(s.Name, AzureSubnet.Bastion))
            ? form.Text("Range of its subnet", hint: "The first free one", help: $"Bastion has a subnet of its own, {AzureSubnet.Bastion}, of /26 or larger.") : null;

        bool IsLarge() => tier.SelectedIndex >= 2;
        form.ShowWhen(native, IsLarge);
        form.ShowWhen(instances, IsLarge);
        if (subnet is not null) form.ShowWhen(subnet, () => tier.SelectedIndex > 0);

        var wanted = await form.AskAsync(root()!, host is null ? $"New Bastion host in '{network!.Name}'" : $"Change '{host.Name}'", () => before with
        {
            Name = name?.Text.Trim() ?? before.Name, Tier = BastionDraft.Tiers[tier.SelectedIndex], AllowsNativeClients = IsLarge() && native.IsChecked == true,
            Instances = IsLarge() ? Form.ReadNumber(instances) : 2, SubnetPrefix = tier.SelectedIndex > 0 && subnet?.Text.Trim() is { Length: > 0 } range ? range : null,
        }, d => new[] { NetworkRules.CheckName(ArmTypes.BastionHosts, d.Name), d.Instances is < 2 or > 50 ? "A Bastion host has from 2 to 50 instances." : null }.OfType<string>(), isNew: false);

        if (wanted is not null) await ReviewAsync($"{(host is null ? "Create" : "Change")} the Bastion host '{wanted.Name}'", ct => Plans.SaveBastionAsync(wanted, ct));
    }

    // ---- Private DNS ----

    private async Task NewZoneAsync()
    {
        var form = new AzureForm();
        var wanted = await form.AskAsync<ZoneDraft>(root()!, "New private DNS zone", async cancellationToken =>
        {
            var regions = await AzureFeature.Limits.GetRegionsAsync(cancellationToken);
            var name = form.Text("Name", hint: "cloud.contoso.com", help: "Names in it end with this. Only networks linked to the zone can look them up.");
            var place = form.Place(Azure, regions, "Where the resource group goes, if it is new. The zone itself works in every region.");
            var links = Azure.Networks.OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).Select(n => (n.Id, Box: form.Check($"Link the network '{n.Name}'", n.DnsServers.Count == 0,
                n.DnsServers.Count == 0 ? "" : "It has DNS servers of its own. Its machines find the names only when these forward them."))).ToList();
            var registers = form.Check("Machines of these networks get a record by themselves",
                links.All(l => l.Box.IsChecked != true || NetworkRules.CheckRegistration(Azure, l.Id, "") is null), "Only one zone can do that for a network.");
            return () => new ZoneDraft(name.Text.Trim().ToLowerInvariant(), place()) { Links = [.. links.Where(l => l.Box.IsChecked == true).Select(l => new ZoneLinkDraft(l.Id, registers.IsChecked == true))] };
        }, d => new[] { NetworkRules.CheckZone(d.Name), NetworkRules.CheckName(ArmTypes.ResourceGroups, d.Place.Group) }.OfType<string>().Concat(d.Links.SelectMany(l => CheckRegistration(l, d.Name))), isNew: true);

        if (wanted is not null) await ReviewAsync($"Create the zone '{wanted.Name}'", ct => Plans.CreateZoneAsync(wanted, ct));
    }

    private static IEnumerable<string> CheckRegistration(ZoneLinkDraft link, string zone) =>
        link.RegistersMachines && NetworkRules.CheckRegistration(Azure, link.NetworkId, zone) is { } taken ? [taken] : [];

    /// <param name="link">Null to link another network.</param>
    private async Task LinkZoneAsync(AzureDnsZone zone, AzureDnsZoneLink? link)
    {
        var others = Azure.Networks.Where(n => !zone.Links.Any(l => ArmId.Same(l.NetworkId, n.Id))).OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        var form = new AzureForm();
        var network = link is null ? form.Choice("Network", [.. others.Select(n => n.Name)]) : null;
        var registers = form.Check("Its machines get a record by themselves", link?.RegistersMachines ?? NetworkRules.CheckRegistration(Azure, others[0].Id, zone.Name) is null, "Only one zone can do that for a network.");

        var wanted = await form.AskAsync(root()!, link is null ? $"Link a network to '{zone.Name}'" : $"Change the link of '{ArmId.NameOf(link.NetworkId)}'",
            () => new ZoneLinkDraft(link?.NetworkId ?? others[network!.SelectedIndex].Id, registers.IsChecked == true), d => CheckRegistration(d, zone.Name), isNew: false);

        if (wanted is not null) await ReviewAsync($"Link '{ArmId.NameOf(wanted.NetworkId)}' to '{zone.Name}'", ct => Plans.LinkZoneAsync(zone.Id, wanted, ct));
    }

    private async Task ChangeRecordAsync(AzureDnsZone zone, AzureDnsRecord? record)
    {
        var before = record is null ? new RecordDraft { ZoneId = zone.Id }
            : new RecordDraft { Id = record.Id, ZoneId = zone.Id, Name = record.Name, Type = record.Type, TimeToLiveSeconds = record.TimeToLiveSeconds, Values = record.Values };

        var form = new AzureForm();
        var name = record is null ? form.Text("Name", hint: "files", help: $"Without .{zone.Name}. Use @ for the zone itself, and * for all names that have no record.") : null;
        var type = record is null ? form.Choice("Type", NetworkRules.RecordTypes) : null;
        var values = form.Text("Values", OnLines(before.Values), "10.64.0.20",
            record is null ? "One on each line. An A record has addresses, and a CNAME another name." : $"One on each line. {NetworkRules.ExampleOf(record.Type)}", hasManyLines: true);
        var life = form.Number("Remembered for (seconds)", before.TimeToLiveSeconds, "How long a computer keeps the answer before it asks again.");

        var wanted = await form.AskAsync(root()!, record is null ? $"New record in '{zone.Name}'" : $"Change '{record.Name}'", () => before with
        {
            Name = name?.Text.Trim() ?? before.Name, Type = type is null ? before.Type : NetworkRules.RecordTypes[type.SelectedIndex],
            Values = AzureForm.Lines(values), TimeToLiveSeconds = Form.ReadNumber(life),
        }, NetworkRules.CheckRecord, isNew: record is null);

        if (wanted is not null) await ReviewAsync($"{(record is null ? "Add" : "Change")} the record '{wanted.Name}'", ct => Plans.SaveRecordAsync(wanted, ct));
    }
}
