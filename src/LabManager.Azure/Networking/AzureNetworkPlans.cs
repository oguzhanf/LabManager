using System.Text.Json.Nodes;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Prices;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.Azure.Networking;

/// <summary>
/// Plans for networks in Azure. Each reads the subscription again first, so none rests on what a page showed some
/// minutes ago.
///
/// Subnets, rules, routes and peerings are resources of their own here. A plan changes what it shows and nothing
/// else, so what another feature added to the same network stays.
/// </summary>
public sealed partial class AzureNetworkPlans(IAzureSession session, AzureLimits limits, AzurePrices prices)
{
    /// <summary>A plan that is being built, with the subscription as it is now.</summary>
    private sealed record Work(ArmApi Api, AzureInventory Azure, ArmPlanBuilder Plan)
    {
        public List<Task<CostLine>> Costs { get; } = [];
        public List<string> NotIncluded { get; } = [];
        public bool IsBlocked => Plan.Blockers.Count > 0;

        public void Block(IEnumerable<string> problems) => Plan.Blockers.AddRange(problems);

        public void Block(string? problem)
        {
            if (problem is not null) Plan.Blockers.Add(problem);
        }

        public AzureNetwork Network(string id) => Azure.Networks.FirstOrDefault(n => ArmId.Same(n.Id, id)) ?? throw Gone(id);

        /// <exception cref="ArmException">It does not exist any more.</exception>
        public async Task<JsonObject> ReadAsync(string id, CancellationToken cancellationToken) => await Api.GetAsync(id, cancellationToken) ?? throw Gone(id);

        private static ArmException Gone(string id) => new(404, "ResourceNotFound", $"{ArmTypes.NameOf(ArmId.TypeOf(id))} '{ArmId.NameOf(id)}' does not exist any more.");
    }

    private string Subscription => session.Current is { IsSignedIn: true, Subscription: { } subscription } ? subscription.SubscriptionId : throw new AzureNotSignedInException(session.Current);

    /// <param name="resourceId">What the plan changes as a whole. Two plans for the same resource do not run at the same time.</param>
    private async Task<Work> BeginAsync(string title, string resourceId, CancellationToken cancellationToken)
    {
        var api = new ArmApi(session.GetArmClient());
        var azure = await AzureReader.ReadAsync(api, session.Current, cancellationToken);
        return new Work(api, azure, new ArmPlanBuilder(session.Current, title, ArmId.MapNode(resourceId)));
    }

    private async Task<ChangePlan> FinishAsync(Work work, CancellationToken cancellationToken)
    {
        if (work.Costs.Count > 0) work.Plan.Cost = prices.Estimate(await Task.WhenAll(work.Costs), [.. work.NotIncluded]);
        await PlanCheck.AddAsync(work.Plan, limits, cancellationToken);
        return work.Plan.Build();
    }

    // ---- Shared ----

    private static JsonObject Reference(string id) => new() { ["id"] = id };

    private static JsonArray Texts(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);

    private static JsonObject Properties(JsonObject properties) => new() { ["properties"] = properties };

    private static JsonObject Resource(string location, JsonObject properties) => new() { ["location"] = location, ["properties"] = properties };

    private static string? Name(string? id) => id is null ? null : ArmId.NameOf(id);

    /// <summary>"virtual machine 'web1'", for whatever an id inside of a subnet belongs to.</summary>
    private static string DescribeUser(AzureInventory azure, string id)
    {
        var resource = new global::Azure.Core.ResourceIdentifier(id);
        while (resource.Parent is { ResourceType.Type: not "resourceGroups" } parent && parent.ResourceType.Type != "subscriptions") resource = parent;

        var top = resource.ToString();
        return azure.Machines.FirstOrDefault(m => m.AdapterIds.Contains(top, StringComparer.OrdinalIgnoreCase)) is { } machine
            ? $"virtual machine '{machine.Name}'" : $"{ArmTypes.NameInText(ArmId.TypeOf(top))} '{ArmId.NameOf(top)}'";
    }

    private static string DescribeUsers(AzureInventory azure, AzureSubnet subnet) =>
        string.Join(", ", subnet.UsedBy.Select(id => DescribeUser(azure, id)).Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>Checks the place of a new resource, and creates its group when there is none.</summary>
    private static void AddPlace(Work work, AzurePlace place)
    {
        if (place.Region.Length == 0) work.Block("Choose a region.");
        if (work.Azure.Groups.FirstOrDefault(g => ArmId.Same(g.Name, place.Group)) is { } group)
        {
            if (group.Tags.GetValueOrDefault(AzureTags.AutomatedLab) is { } lab)
                work.Plan.Warnings.Add($"The resource group '{group.Name}' belongs to the lab '{lab}'. The lab cannot be removed while something else is in it.");
            return;
        }

        if (NetworkRules.CheckName(ArmTypes.ResourceGroups, place.Group) is { } problem) work.Block(problem);
        else if (place.Region.Length > 0)
            work.Plan.Create(ArmId.Group(work.Azure.SubscriptionId, place.Group), new JsonObject { ["location"] = place.Region }, new PropertyChange("Region", null, place.Region));
    }

    /// <summary>The id of a new resource, or null when Azure would not take the name or has it already.</summary>
    private static async Task<string?> NewIdAsync(Work work, string type, string group, string name, CancellationToken cancellationToken)
    {
        if (NetworkRules.CheckName(type, name) is { } problem)
        {
            work.Block(problem);
            return null;
        }

        if (NetworkRules.CheckName(ArmTypes.ResourceGroups, group) is not null) return null; // reported with the place

        var id = ArmId.Of(work.Azure.SubscriptionId, group, type, name);
        if (work.Azure.Groups.All(g => !ArmId.Same(g.Name, group)) || await work.Api.GetAsync(id, cancellationToken) is null) return id;
        work.Block($"There is already a {ArmTypes.NameInText(type)} '{name}' in '{group}'.");
        return null;
    }

    /// <summary>What a hybrid link created is changed with the link, or the two ends do not fit any more.</summary>
    private static void CheckOwner(Work work, AzureResource resource)
    {
        if (resource.Tags.GetValueOrDefault(AzureTags.Link) is { } link)
            work.Block($"'{resource.Name}' is a part of the hybrid link '{link}'. Change it on the Hybrid links page.");
        if (resource.Tags.GetValueOrDefault(AzureTags.AutomatedLab) is { } lab)
            work.Plan.Warnings.Add($"'{resource.Name}' is a part of the lab '{lab}'. What you change here stays when the lab gets more machines, and goes when the lab is removed.");
    }

    /// <summary>Gives subnets a security group, a route table or a NAT gateway.</summary>
    /// <param name="property">"natGateway"</param>
    /// <param name="partId">What they get, or null to take it away.</param>
    private static async Task AttachAsync(Work work, IEnumerable<string> subnetIds, string property, string type, string? partId, CancellationToken cancellationToken)
    {
        foreach (var id in subnetIds)
        {
            var live = await work.ReadAsync(id, cancellationToken);
            if (partId is not null) work.Block(NetworkRules.CheckPart(ArmId.NameOf(id), type));

            work.Plan.Update(id, live, Properties(new JsonObject { [property] = partId is null ? null : Reference(partId) }),
                [new(ArmTypes.NameOf(type), Name(live.Text($"properties.{property}.id") is { Length: > 0 } before ? before : null), Name(partId))],
                title: $"{(partId is null ? "Take" : "Use")} the {ArmTypes.NameInText(type)} '{Name(partId) ?? Name(live.Text($"properties.{property}.id"))}' {(partId is null ? "away from" : "for")} the subnet '{ArmId.NameOf(id)}'");
        }
    }

    /// <summary>Says what a new address range would collide with, on this host, in the labs and in Azure.</summary>
    private static void AddOverlaps(Work work, AddressPlan? addresses, string networkId, IEnumerable<string> ranges)
    {
        if (addresses is null) return;

        var node = ArmId.MapNode(networkId);
        foreach (var range in ranges.Select(Ipv4Prefix.Parse))
            work.Plan.Warnings.AddRange(addresses.Check(new AddressClaim { Network = node, Zone = node, Range = range, Owner = $"virtual network '{ArmId.NameOf(networkId)}'" }).Select(o => o.Text));

        if (addresses.Problems.Count > 0) work.Plan.Warnings.Add($"The addresses were not compared with everything. {string.Join(" ", addresses.Problems)}");
    }

    private static void WarnAboutPublic(Work work, IEnumerable<string> ranges) => work.Plan.Warnings.AddRange(ranges.Select(Ipv4Prefix.Parse).Where(NetworkRules.IsPublic)
        .Select(r => $"{r} is not a private range. Machines in the network cannot reach the computers on the internet that have these addresses."));

    // ---- Virtual networks ----

    /// <param name="addresses">What is in use elsewhere, to warn about ranges that collide. Null to leave that out.</param>
    /// <exception cref="InvalidOperationException">Not signed in. An <see cref="ArmException"/> when Azure did not answer.</exception>
    public Task<ChangePlan> SaveNetworkAsync(AzureNetworkDraft draft, AddressPlan? addresses = null, CancellationToken cancellationToken = default) =>
        draft.Id is null ? CreateNetworkAsync(draft, addresses, cancellationToken) : ChangeNetworkAsync(draft, draft.Id, addresses, cancellationToken);

    private async Task<ChangePlan> CreateNetworkAsync(AzureNetworkDraft draft, AddressPlan? addresses, CancellationToken cancellationToken)
    {
        var work = await BeginAsync($"Create the virtual network '{draft.Name}'", ArmId.Of(Subscription, draft.Place.Group, ArmTypes.VirtualNetworks, draft.Name), cancellationToken);
        AddPlace(work, draft.Place);
        var id = await NewIdAsync(work, ArmTypes.VirtualNetworks, draft.Place.Group, draft.Name, cancellationToken);

        work.Block(NetworkRules.CheckAddressSpace(draft.AddressSpace));
        work.Block(NetworkRules.CheckDnsServers(draft.DnsServers));
        foreach (var (subnet, i) in draft.Subnets.Select((s, i) => (s, i)))
            work.Block(NetworkRules.CheckSubnet(subnet.Name, subnet.Prefix, draft.AddressSpace, draft.Subnets.Take(i).Select(s => (s.Name, s.Prefix))));
        if (id is null || work.IsBlocked) return await FinishAsync(work, cancellationToken);

        WarnAboutPublic(work, draft.AddressSpace);
        AddOverlaps(work, addresses, id, draft.AddressSpace);

        var withInternet = draft.Subnets.Where(s => draft.HasNatGateway && !new AzureSubnet { Name = s.Name }.IsReserved).ToList();
        var nat = withInternet.Count == 0 ? null : await AddNatGatewayAsync(work, $"nat-{draft.Name}", draft.Place, 4, cancellationToken);

        var properties = new JsonObject { ["addressSpace"] = new JsonObject { ["addressPrefixes"] = Texts(draft.AddressSpace) } };
        if (draft.DnsServers.Count > 0) properties["dhcpOptions"] = new JsonObject { ["dnsServers"] = Texts(draft.DnsServers) };
        work.Plan.Create(id, Resource(draft.Place.Region, properties),
            new PropertyChange("Address range", null, string.Join(", ", draft.AddressSpace)), new PropertyChange("DNS servers", null, DnsText(draft.DnsServers)));

        foreach (var subnet in draft.Subnets) AddSubnet(work, id, withInternet.Contains(subnet) ? subnet with { NatGatewayId = nat } : subnet);
        return await FinishAsync(work, cancellationToken);
    }

    private static string DnsText(IReadOnlyList<string> servers) => servers.Count == 0 ? "Azure's own" : string.Join(", ", servers);

    private async Task<ChangePlan> ChangeNetworkAsync(AzureNetworkDraft draft, string id, AddressPlan? addresses, CancellationToken cancellationToken)
    {
        var work = await BeginAsync($"Change the virtual network '{ArmId.NameOf(id)}'", id, cancellationToken);
        var (network, live) = (work.Network(id), await work.ReadAsync(id, cancellationToken));
        CheckOwner(work, network);

        work.Block(NetworkRules.CheckAddressSpace(draft.AddressSpace));
        work.Block(NetworkRules.CheckDnsServers(draft.DnsServers));
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        var (properties, shown) = (new JsonObject(), new List<PropertyChange>());
        var added = draft.AddressSpace.Except(network.AddressSpace).ToList();
        var hasNewRanges = added.Count > 0 || network.AddressSpace.Except(draft.AddressSpace).Any();
        if (hasNewRanges)
        {
            properties["addressSpace"] = new JsonObject { ["addressPrefixes"] = Texts(draft.AddressSpace) };
            shown.Add(new("Address range", string.Join(", ", network.AddressSpace), string.Join(", ", draft.AddressSpace)));
            CheckRanges(work, network, draft.AddressSpace);
            WarnAboutPublic(work, added);
            AddOverlaps(work, addresses, id, added);
        }

        if (!draft.DnsServers.SequenceEqual(network.DnsServers))
        {
            properties["dhcpOptions"] = new JsonObject { ["dnsServers"] = Texts(draft.DnsServers) };
            shown.Add(new("DNS servers", DnsText(network.DnsServers), DnsText(draft.DnsServers)));
            WarnAboutDns(work, network, draft.DnsServers);
        }

        if (shown.Count > 0) work.Plan.Update(id, live, Properties(properties), shown);
        if (hasNewRanges) AddSync(work, network);
        return await FinishAsync(work, cancellationToken);
    }

    /// <summary>The new ranges have to hold every subnet and must not collide with a peered network.</summary>
    private static void CheckRanges(Work work, AzureNetwork network, IReadOnlyList<string> space)
    {
        var ranges = space.Select(Ipv4Prefix.Parse).ToList();
        foreach (var subnet in network.Subnets)
            work.Block(subnet.Prefixes.Where(p => Ipv4Prefix.TryParse(p, out var prefix) && !ranges.Any(r => r.Contains(prefix)))
                .Select(p => $"The subnet '{subnet.Name}' ({p}) would be outside of the new address range."));

        foreach (var remote in network.Peerings.Select(p => work.Azure.Networks.FirstOrDefault(n => ArmId.Same(n.Id, p.RemoteNetworkId))).OfType<AzureNetwork>())
            work.Block(FindOverlaps(space, remote.AddressSpace).Select(o => $"{o.First} overlaps {o.Second} of '{remote.Name}', and the two networks are peered."));
    }

    private static IEnumerable<(Ipv4Prefix First, Ipv4Prefix Second)> FindOverlaps(IEnumerable<string> first, IReadOnlyList<string> second)
    {
        foreach (var a in first)
            foreach (var b in second)
                if (Ipv4Prefix.TryParse(a, out var one) && Ipv4Prefix.TryParse(b, out var other) && one.Overlaps(other)) yield return (one, other);
    }

    private static void AddSync(Work work, AzureNetwork network)
    {
        // Only the other sides have to learn something: each keeps a copy of the ranges of this network.
        foreach (var peering in network.Peerings)
        {
            if (work.Azure.Networks.FirstOrDefault(n => ArmId.Same(n.Id, peering.RemoteNetworkId)) is not { } remote)
                work.Plan.Warnings.Add($"The other side of the peering '{peering.Name}' is in another subscription. It has to be synchronized there.");
            else if (remote.Peerings.FirstOrDefault(p => ArmId.Same(p.RemoteNetworkId, network.Id)) is { } back)
                work.Plan.Sync(back.Id);
        }

        if (network.HasGateway || network.Peerings.Any(p => p.UsesRemoteGateway))
            work.Plan.Warnings.Add("A VPN gateway serves this network. The other end of its link has to know the new ranges: check the link on the Hybrid links page afterwards.");
    }

    private static void WarnAboutDns(Work work, AzureNetwork network, IReadOnlyList<string> servers)
    {
        if (network.Subnets.Any(s => s.UsedBy.Count > 0)) work.Plan.Warnings.Add("Machines use the new DNS servers after a restart.");
        if (servers.Count == 0) return;

        if (network.HasGateway)
            work.Plan.Warnings.Add($"The network has a VPN gateway, which has to resolve public names of Azure. The DNS servers must forward these to {NetworkRules.AzureDns}, and only servers inside Azure can do that.");
        if (work.Azure.PrivateZones.Where(z => z.Links.Any(l => ArmId.Same(l.NetworkId, network.Id))).Select(z => z.Name).ToList() is { Count: > 0 } zones)
            work.Plan.Warnings.Add($"Names in {string.Join(", ", zones)} are only found when the DNS servers forward them to {NetworkRules.AzureDns}, and only servers inside Azure can do that.");
    }

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteNetworkAsync(string id, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Delete the virtual network '{ArmId.NameOf(id)}'", id, cancellationToken);
        var (network, live) = (work.Network(id), await work.ReadAsync(id, cancellationToken));
        CheckOwner(work, network);
        work.Block(network.Subnets.Where(s => s.UsedBy.Count > 0).Select(s => $"The subnet '{s.Name}' is in use: {DescribeUsers(work.Azure, s)}."));

        foreach (var link in work.Azure.PrivateZones.SelectMany(z => z.Links).Where(l => ArmId.Same(l.NetworkId, id)))
            work.Plan.Delete(link.Id, await work.ReadAsync(link.Id, cancellationToken), $"The network does not look up names in the zone '{ArmId.NameOf(ArmId.ParentOf(link.Id))}' any more.", "properties.virtualNetwork.id");
        foreach (var back in work.Azure.Networks.SelectMany(n => n.Peerings).Where(p => ArmId.Same(p.RemoteNetworkId, id)))
            work.Plan.Delete(back.Id, await work.ReadAsync(back.Id, cancellationToken), $"'{ArmId.NameOf(ArmId.ParentOf(back.Id))}' does not reach the network any more.", "properties.remoteVirtualNetwork.id");

        work.Plan.ConfirmationName = network.Name;
        work.Plan.Delete(id, live, network.Subnets.Count == 0 ? "It can be created again." : $"Its subnets go with it: {string.Join(", ", network.Subnets.Select(s => s.Name))}.", "properties.resourceGuid");
        return await FinishAsync(work, cancellationToken);
    }

    // ---- Subnets ----

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> SaveSubnetAsync(string networkId, SubnetDraft draft, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"{(draft.Id is null ? "Create" : "Change")} the subnet '{draft.Name}' in '{ArmId.NameOf(networkId)}'", networkId, cancellationToken);
        var network = work.Network(networkId);
        var now = draft.Id is null ? null : network.Subnets.FirstOrDefault(s => ArmId.Same(s.Id, draft.Id)) ?? throw new ArmException(404, "ResourceNotFound", $"The subnet '{draft.Name}' does not exist any more.");
        CheckOwner(work, network);

        work.Block(NetworkRules.CheckSubnet(draft.Name, draft.Prefix, network.AddressSpace, network.Subnets.Where(s => s != now).SelectMany(s => s.Prefixes.Select(p => (s.Name, p)))));
        CheckParts(work, network, draft, now);
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        if (now is null) AddSubnet(work, networkId, draft);
        else AddSubnetChange(work, now, await work.ReadAsync(now.Id, cancellationToken), draft);
        return await FinishAsync(work, cancellationToken);
    }

    /// <summary>The parts have to be in the region of the network, and some subnets do not take them.</summary>
    private static void CheckParts(Work work, AzureNetwork network, SubnetDraft draft, AzureSubnet? now)
    {
        IEnumerable<(string Type, string? Id, string? Before, AzureResource? Found)> parts =
        [
            (ArmTypes.SecurityGroups, draft.SecurityGroupId, now?.SecurityGroupId, work.Azure.SecurityGroups.FirstOrDefault(g => ArmId.Same(g.Id, draft.SecurityGroupId))),
            (ArmTypes.RouteTables, draft.RouteTableId, now?.RouteTableId, work.Azure.RouteTables.FirstOrDefault(t => ArmId.Same(t.Id, draft.RouteTableId))),
            (ArmTypes.NatGateways, draft.NatGatewayId, now?.NatGatewayId, work.Azure.NatGateways.FirstOrDefault(n => ArmId.Same(n.Id, draft.NatGatewayId))),
        ];

        foreach (var (type, id, before, found) in parts.Where(p => p.Id is not null && !ArmId.Same(p.Id, p.Before)))
        {
            work.Block(NetworkRules.CheckPart(draft.Name, type));
            if (found is null) work.Block($"There is no {ArmTypes.NameInText(type)} '{Name(id)}' any more.");
            else if (!ArmId.Same(found.Location, network.Location)) work.Block($"The {ArmTypes.NameInText(type)} '{found.Name}' is in {found.Location}, and the network is in {network.Location}. Both have to be in one region.");
            if (found is AzureSecurityGroup group) CheckOpenPorts(work, null, group);
        }

        if (draft.NatGatewayId is not null && work.Azure.Networks.FirstOrDefault(n => !ArmId.Same(n.Id, network.Id) && n.Subnets.Any(s => ArmId.Same(s.NatGatewayId, draft.NatGatewayId))) is { } other)
            work.Block($"The NAT gateway '{Name(draft.NatGatewayId)}' serves the network '{other.Name}', and one gateway cannot serve two networks.");
        if (now is { Prefixes.Count: > 1 } && draft.Prefix != now.Prefixes[0]) work.Block($"The subnet '{now.Name}' has several address ranges. Change them in the Azure portal.");
        if (now is { UsedBy.Count: > 0 } && now.Prefixes.Count == 1 && draft.Prefix != now.Prefixes[0])
            work.Block($"Azure does not change the address range of a subnet that is in use: {DescribeUsers(work.Azure, now)}.");
    }

    private static void AddSubnet(Work work, string networkId, SubnetDraft draft)
    {
        var properties = new JsonObject { ["addressPrefix"] = draft.Prefix };
        var isReserved = new AzureSubnet { Name = draft.Name }.IsReserved;
        var usable = NetworkRules.UsableAddresses(Ipv4Prefix.Parse(draft.Prefix));
        var shown = new List<PropertyChange> { new("Address range", null, isReserved ? draft.Prefix : $"{draft.Prefix}, {usable} addresses for machines") };

        void Add(string property, string type, string? id)
        {
            if (id is null) return;
            properties[property] = Reference(id);
            shown.Add(new(ArmTypes.NameOf(type), null, Name(id)));
        }

        Add("networkSecurityGroup", ArmTypes.SecurityGroups, draft.SecurityGroupId);
        Add("routeTable", ArmTypes.RouteTables, draft.RouteTableId);
        Add("natGateway", ArmTypes.NatGateways, draft.NatGatewayId);

        // Azure's own subnets have their own way out, and Azure decides about it.
        if (!isReserved)
        {
            properties["defaultOutboundAccess"] = draft.HasDefaultOutbound;
            shown.Add(new("Way to the internet", null, OutboundText(draft)));
            if (draft is { HasDefaultOutbound: false, NatGatewayId: null, RouteTableId: null }) work.Plan.Warnings.Add(NoInternet(draft.Name));
        }

        work.Plan.Create(ArmId.Child(networkId, "subnets", draft.Name), Properties(properties), [.. shown]);
    }

    private static string OutboundText(SubnetDraft draft) =>
        draft.NatGatewayId is { } nat ? $"The NAT gateway '{Name(nat)}'" : draft.HasDefaultOutbound ? "An address that Azure chooses and can change" : "None";

    private static string NoInternet(string subnet) =>
        $"Machines in '{subnet}' cannot reach the internet, so Windows cannot activate or update there. A NAT gateway gives them a way out.";

    private static void AddSubnetChange(Work work, AzureSubnet now, JsonObject live, SubnetDraft draft)
    {
        var (properties, shown, before) = (new JsonObject(), new List<PropertyChange>(), SubnetDraft.From(now));

        void Change(string property, string type, string? old, string? id)
        {
            if (ArmId.Same(old, id)) return;
            properties[property] = id is null ? null : Reference(id);
            shown.Add(new(ArmTypes.NameOf(type), Name(old), Name(id)));
        }

        if (draft.Prefix != before.Prefix)
        {
            if (live.At("properties.addressPrefixes") is JsonArray { Count: > 0 }) properties["addressPrefixes"] = Texts([draft.Prefix]);
            else properties["addressPrefix"] = draft.Prefix;
            shown.Add(new("Address range", before.Prefix, draft.Prefix));
        }

        Change("networkSecurityGroup", ArmTypes.SecurityGroups, now.SecurityGroupId, draft.SecurityGroupId);
        Change("routeTable", ArmTypes.RouteTables, now.RouteTableId, draft.RouteTableId);
        Change("natGateway", ArmTypes.NatGateways, now.NatGatewayId, draft.NatGatewayId);
        if (!now.IsReserved && draft.HasDefaultOutbound != before.HasDefaultOutbound)
        {
            properties["defaultOutboundAccess"] = draft.HasDefaultOutbound;
            if (now.UsedBy.Count > 0) work.Plan.Warnings.Add($"For the machines in '{now.Name}' the other way to the internet counts after they were stopped in Azure and started again.");
        }

        if (OutboundText(draft) != OutboundText(before)) shown.Add(new("Way to the internet", OutboundText(before), OutboundText(draft)));
        if (!now.IsReserved && draft is { HasDefaultOutbound: false, NatGatewayId: null } && (before.HasDefaultOutbound || before.NatGatewayId is not null)) work.Plan.Warnings.Add(NoInternet(now.Name));
        if (now.SecurityGroupId is not null && draft.SecurityGroupId is null)
            work.Plan.Warnings.Add($"Without a security group on '{now.Name}', nothing limits what its machines receive from other networks. Machines with a group of their own keep it.");

        if (shown.Count > 0) work.Plan.Update(now.Id, live, Properties(properties), shown);
    }

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteSubnetAsync(string id, CancellationToken cancellationToken = default)
    {
        var networkId = ArmId.ParentOf(id);
        var work = await BeginAsync($"Delete the subnet '{ArmId.NameOf(id)}' in '{ArmId.NameOf(networkId)}'", networkId, cancellationToken);
        var network = work.Network(networkId);
        CheckOwner(work, network);
        if (network.Subnets.FirstOrDefault(s => ArmId.Same(s.Id, id)) is { UsedBy.Count: > 0 } used) work.Block($"The subnet '{used.Name}' is in use: {DescribeUsers(work.Azure, used)}.");

        var live = await work.ReadAsync(id, cancellationToken);
        work.Plan.Delete(id, live, "It can be created again.", "properties.addressPrefix", "properties.addressPrefixes");
        return await FinishAsync(work, cancellationToken);
    }
}
