using System.Text.Json.Nodes;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Prices;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.Azure.Networking;

/// <summary>What connects networks to each other and to the internet: peerings, NAT gateways, Bastion hosts and public addresses.</summary>
public sealed partial class AzureNetworkPlans
{
    // ---- Peerings ----

    /// <summary>Connects two networks. Both sides are made, because one alone carries nothing.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> ConnectAsync(PeeringDraft draft, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Connect '{ArmId.NameOf(draft.NetworkId)}' and '{ArmId.NameOf(draft.RemoteNetworkId)}'", draft.NetworkId, cancellationToken);
        var (local, remote) = (work.Network(draft.NetworkId), work.Network(draft.RemoteNetworkId));
        CheckOwner(work, local);
        CheckOwner(work, remote);

        if (ArmId.Same(local.Id, remote.Id)) work.Block("Choose two different networks.");
        if (Between(local, remote) is not null || Between(remote, local) is not null)
            work.Block($"'{local.Name}' and '{remote.Name}' already have a peering. Change or repair that one.");
        work.Block(FindOverlaps(local.AddressSpace, remote.AddressSpace).Select(o => $"Both networks use the same addresses: {o.First} in '{local.Name}' and {o.Second} in '{remote.Name}'. One of them needs another range."));
        CheckGateway(work, local, remote, draft.Gateway);
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        AddPeerings(work, local, remote, draft.AllowsForwardedTraffic, draft.Gateway);
        work.Plan.Warnings.Add("Azure bills the traffic between the two networks.");
        return await FinishAsync(work, cancellationToken);
    }

    private static AzurePeering? Between(AzureNetwork from, AzureNetwork to) => from.Peerings.FirstOrDefault(p => ArmId.Same(p.RemoteNetworkId, to.Id));

    private static void CheckGateway(Work work, AzureNetwork local, AzureNetwork remote, SharedGateway shared)
    {
        if (shared == SharedGateway.None) return;

        var (owner, user) = shared == SharedGateway.Local ? (local, remote) : (remote, local);
        if (!owner.HasGateway) work.Block($"'{owner.Name}' has no VPN gateway to share. Create one on the Hybrid links page first.");
        if (user.HasGateway) work.Block($"'{user.Name}' has a VPN gateway of its own, so it cannot use the one of '{owner.Name}'.");
        if (user.Peerings.FirstOrDefault(p => p.UsesRemoteGateway && !ArmId.Same(p.RemoteNetworkId, owner.Id)) is { } other)
            work.Block($"'{user.Name}' already uses the VPN gateway of '{ArmId.NameOf(other.RemoteNetworkId)}', and Azure allows one.");
    }

    /// <summary>The side that shares its gateway comes first: Azure refuses to use a gateway that is not offered yet.</summary>
    private static void AddPeerings(Work work, AzureNetwork local, AzureNetwork remote, bool forwards, SharedGateway shared)
    {
        foreach (var (from, to, sharing) in shared == SharedGateway.Remote
            ? new[] { (remote, local, SharedGateway.Local), (local, remote, SharedGateway.Remote) } : [(local, remote, shared), (remote, local, Opposite(shared))])
        {
            // A peering that is left from before can have the name.
            var name = $"to-{to.Name}";
            for (var i = 2; from.Peerings.Any(p => ArmId.Same(p.Name, name)); i++) name = $"to-{to.Name}-{i}";
            work.Plan.Create(ArmId.Child(from.Id, "virtualNetworkPeerings", name), PeeringBody(to.Id, forwards, sharing), [.. PeeringText(to.Name, forwards, sharing)]);
        }
    }

    private static SharedGateway Opposite(SharedGateway shared) =>
        shared switch { SharedGateway.Local => SharedGateway.Remote, SharedGateway.Remote => SharedGateway.Local, _ => SharedGateway.None };

    /// <param name="shared">Seen from the network that gets this side.</param>
    private static JsonObject PeeringBody(string remoteId, bool forwards, SharedGateway shared) => Properties(new JsonObject
    {
        ["remoteVirtualNetwork"] = Reference(remoteId), ["allowVirtualNetworkAccess"] = true, ["allowForwardedTraffic"] = forwards,
        ["allowGatewayTransit"] = shared == SharedGateway.Local, ["useRemoteGateways"] = shared == SharedGateway.Remote,
    });

    private static IEnumerable<PropertyChange> PeeringText(string remote, bool forwards, SharedGateway shared) =>
    [
        new("Other network", null, remote), new("Traffic the other network passes on", null, forwards ? "Allowed" : "Not allowed"), new("VPN gateway", null, GatewayText(shared)),
    ];

    private static string GatewayText(SharedGateway shared) => shared switch
    {
        SharedGateway.Local => "The other network can use the one of this network", SharedGateway.Remote => "Uses the one of the other network", _ => "Not shared",
    };

    /// <summary>Changes both sides of a peering.</summary>
    /// <param name="gateway">Seen from the network of this peering.</param>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> ChangePeeringAsync(string peeringId, bool allowsForwardedTraffic, SharedGateway gateway, CancellationToken cancellationToken = default)
    {
        var (work, local, peering) = await OpenPeeringAsync("Change", peeringId, cancellationToken);
        var remote = work.Azure.Networks.FirstOrDefault(n => ArmId.Same(n.Id, peering.RemoteNetworkId));
        var back = remote is null ? null : Between(remote, local);
        if (remote is null || back is null) work.Block("The other side of this peering is missing or in another subscription. Repair it first, or change it in the Azure portal.");
        else CheckGateway(work, local, remote, gateway);
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        // A gateway is offered before it is used, and not used any more before it is taken back.
        var sides = new[] { (Network: local, Other: remote!, Peering: peering, Shared: gateway), (Network: remote!, Other: local, Peering: back!, Shared: Opposite(gateway)) }
            .OrderBy(s => s.Shared == SharedGateway.Remote || (gateway == SharedGateway.None && s.Peering.SharesItsGateway));
        foreach (var side in sides)
        {
            var now = side.Peering.SharesItsGateway ? SharedGateway.Local : side.Peering.UsesRemoteGateway ? SharedGateway.Remote : SharedGateway.None;
            var shown = PeeringText(side.Other.Name, side.Peering.AllowsForwardedTraffic, now).Zip(PeeringText(side.Other.Name, allowsForwardedTraffic, side.Shared))
                .Where(p => p.First.After != p.Second.After).Select(p => new PropertyChange(p.First.Name, p.First.After, p.Second.After)).ToList();
            if (shown.Count > 0) work.Plan.Update(side.Peering.Id, await work.ReadAsync(side.Peering.Id, cancellationToken), PeeringBody(side.Other.Id, allowsForwardedTraffic, side.Shared), shown);
        }

        return await FinishAsync(work, cancellationToken);
    }

    private async Task<(Work Work, AzureNetwork Network, AzurePeering Peering)> OpenPeeringAsync(string verb, string peeringId, CancellationToken cancellationToken)
    {
        var networkId = ArmId.ParentOf(peeringId);
        var work = await BeginAsync($"{verb} the peering '{ArmId.NameOf(peeringId)}' of '{ArmId.NameOf(networkId)}'", networkId, cancellationToken);
        var network = work.Network(networkId);
        CheckOwner(work, network);
        return (work, network, network.Peerings.FirstOrDefault(p => ArmId.Same(p.Id, peeringId))
            ?? throw new ArmException(404, "ResourceNotFound", $"The peering '{ArmId.NameOf(peeringId)}' does not exist any more."));
    }

    /// <summary>
    /// Makes a peering work again: creates the side that is missing, replaces one whose other side was deleted, and
    /// brings both up to date after a change of the address ranges. When the other network is gone, it deletes what is left.
    /// </summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> RepairPeeringAsync(string peeringId, CancellationToken cancellationToken = default)
    {
        var (work, local, peering) = await OpenPeeringAsync("Repair", peeringId, cancellationToken);
        var remote = work.Azure.Networks.FirstOrDefault(n => ArmId.Same(n.Id, peering.RemoteNetworkId));
        var shared = peering.SharesItsGateway ? SharedGateway.Local : peering.UsesRemoteGateway ? SharedGateway.Remote : SharedGateway.None;

        if (remote is null)
        {
            if (!ArmId.Same(ArmId.SubscriptionOf(peering.RemoteNetworkId), work.Azure.SubscriptionId))
                work.Block("The other network is in another subscription. Repair the peering in the Azure portal.");
            else
                work.Plan.Delete(peering.Id, await work.ReadAsync(peering.Id, cancellationToken), $"The network '{ArmId.NameOf(peering.RemoteNetworkId)}' it led to does not exist any more.", "properties.remoteVirtualNetwork.id");
            return await FinishAsync(work, cancellationToken);
        }

        var back = Between(remote, local);
        var isBroken = peering.PeeringState.Equals("Disconnected", StringComparison.OrdinalIgnoreCase) || back?.PeeringState.Equals("Disconnected", StringComparison.OrdinalIgnoreCase) == true;
        if (isBroken || back is null)
        {
            work.Block(FindOverlaps(local.AddressSpace, remote.AddressSpace).Select(o => $"Both networks use the same addresses: {o.First} in '{local.Name}' and {o.Second} in '{remote.Name}'. One of them needs another range."));
            CheckGateway(work, local, remote, shared);
            if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

            var here = (From: local, To: remote, Side: (AzurePeering?)peering, Sharing: shared);
            var there = (From: remote, To: local, Side: back, Sharing: Opposite(shared));
            static bool IsDead(AzurePeering? side) => side?.PeeringState.Equals("Disconnected", StringComparison.OrdinalIgnoreCase) == true;

            // Azure never connects a side again whose counterpart was deleted. Such sides all go before the first new
            // one comes, because deleting one disconnects whatever is on the other end by then.
            foreach (var side in new[] { peering, back }.Where(IsDead))
                work.Plan.DeleteToRecreate(side!.Id, await work.ReadAsync(side.Id, cancellationToken), "It carries nothing at the moment.", "properties.peeringState");
            foreach (var (from, to, side, sharing) in (shared == SharedGateway.Remote ? new[] { there, here } : [here, there]).Where(s => s.Side is null || IsDead(s.Side)))
                work.Plan.Create(side?.Id ?? ArmId.Child(from.Id, "virtualNetworkPeerings", $"to-{to.Name}"), PeeringBody(to.Id, (side ?? peering).AllowsForwardedTraffic, sharing),
                    [.. PeeringText(to.Name, (side ?? peering).AllowsForwardedTraffic, sharing)]);
        }
        else
        {
            if (peering.HasOldRanges) work.Plan.Sync(peering.Id);
            if (back.HasOldRanges) work.Plan.Sync(back.Id);
        }

        return await FinishAsync(work, cancellationToken);
    }

    /// <summary>Deletes both sides of a peering.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DisconnectAsync(string peeringId, CancellationToken cancellationToken = default)
    {
        var (work, local, peering) = await OpenPeeringAsync("Delete", peeringId, cancellationToken);
        var remote = work.Azure.Networks.FirstOrDefault(n => ArmId.Same(n.Id, peering.RemoteNetworkId));
        var name = remote?.Name ?? ArmId.NameOf(peering.RemoteNetworkId);

        // The side that uses the gateway of the other goes first, or Azure refuses to delete the one that offers it.
        var sides = new[] { peering, remote is null ? null : Between(remote, local) }.OfType<AzurePeering>().OrderByDescending(p => p.UsesRemoteGateway);
        foreach (var side in sides)
            work.Plan.Delete(side.Id, await work.ReadAsync(side.Id, cancellationToken), $"'{local.Name}' and '{name}' do not reach each other any more.", "properties.remoteVirtualNetwork.id");

        if (peering.UsesRemoteGateway || peering.SharesItsGateway)
            work.Plan.Warnings.Add($"'{(peering.UsesRemoteGateway ? local.Name : name)}' also loses the VPN gateway of '{(peering.UsesRemoteGateway ? name : local.Name)}', and with it the networks behind it.");
        work.Plan.ConfirmationName = name;
        return await FinishAsync(work, cancellationToken);
    }

    // ---- NAT gateways ----

    private async Task<string?> AddNatGatewayAsync(Work work, string name, AzurePlace place, int idleTimeout, CancellationToken cancellationToken)
    {
        var id = await NewIdAsync(work, ArmTypes.NatGateways, place.Group, name, cancellationToken);
        var address = await AddAddressAsync(work, $"pip-{name}", place, cancellationToken);
        if (id is null || address is null) return null;

        work.Plan.Create(id, new JsonObject
        {
            ["location"] = place.Region, ["sku"] = new JsonObject { ["name"] = "Standard" },
            ["properties"] = new JsonObject { ["idleTimeoutInMinutes"] = idleTimeout, ["publicIpAddresses"] = new JsonArray(Reference(address)) },
        }, new("Public IP address", null, ArmId.NameOf(address)), new("Lets in", null, "Nothing: only answers to what the machines asked for"));
        work.Costs.Add(prices.NatGatewayAsync($"NAT gateway '{name}'"));
        work.NotIncluded.Add("Data the NAT gateway processes");
        return id;
    }

    private async Task<string?> AddAddressAsync(Work work, string name, AzurePlace place, CancellationToken cancellationToken)
    {
        if (await NewIdAsync(work, ArmTypes.PublicAddresses, place.Group, name, cancellationToken) is not { } id) return null;

        work.Plan.Create(id, new JsonObject
        {
            ["location"] = place.Region, ["sku"] = new JsonObject { ["name"] = "Standard" },
            ["properties"] = new JsonObject { ["publicIPAllocationMethod"] = "Static", ["publicIPAddressVersion"] = "IPv4" },
        }, new PropertyChange("Address", null, "Azure chooses it, and it stays the same"));
        work.Costs.Add(prices.PublicAddressAsync($"Public IP address '{name}'", place.Region));
        return id;
    }

    /// <summary>Creates a NAT gateway with a public address for subnets of one network.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> CreateNatGatewayAsync(NatGatewayDraft draft, CancellationToken cancellationToken = default)
    {
        if (draft.SubnetIds.Count == 0) throw new ArgumentException("A NAT gateway needs a subnet.", nameof(draft));

        var networkId = ArmId.ParentOf(draft.SubnetIds[0]);
        var work = await BeginAsync($"Create the NAT gateway '{draft.Name}'", networkId, cancellationToken);
        var network = work.Network(networkId);
        CheckOwner(work, network);
        if (draft.SubnetIds.Any(s => !ArmId.Same(ArmId.ParentOf(s), networkId))) work.Block("One NAT gateway serves subnets of one network. Choose subnets of the same one.");
        if (draft.IdleTimeoutMinutes is < 4 or > 120) work.Block("The time without traffic is a number of minutes from 4 to 120.");
        work.Block(draft.SubnetIds.Select(s => NetworkRules.CheckPart(ArmId.NameOf(s), ArmTypes.NatGateways)).OfType<string>());
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        if (await AddNatGatewayAsync(work, draft.Name, new AzurePlace(network.Group, network.Location), draft.IdleTimeoutMinutes, cancellationToken) is { } id)
            await AttachAsync(work, draft.SubnetIds, "natGateway", ArmTypes.NatGateways, id, cancellationToken);
        return await FinishAsync(work, cancellationToken);
    }

    /// <summary>Takes a NAT gateway away from its subnets and deletes it with its public addresses.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteNatGatewayAsync(string id, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Delete the NAT gateway '{ArmId.NameOf(id)}'", id, cancellationToken);
        var gateway = work.Azure.NatGateways.FirstOrDefault(n => ArmId.Same(n.Id, id)) ?? throw new ArmException(404, "ResourceNotFound", $"The NAT gateway '{ArmId.NameOf(id)}' does not exist any more.");
        CheckOwner(work, gateway);

        var subnets = work.Azure.Networks.SelectMany(n => n.Subnets).Where(s => ArmId.Same(s.NatGatewayId, id)).ToList();
        work.Plan.Warnings.AddRange(subnets.Where(s => s.DefaultOutboundAccess == false).Select(s => $"Machines in '{s.Name}' cannot reach the internet any more."));
        await AttachAsync(work, subnets.Select(s => s.Id), "natGateway", ArmTypes.NatGateways, null, cancellationToken);
        work.Plan.ConfirmationName = gateway.Name;
        work.Plan.Delete(id, await work.ReadAsync(id, cancellationToken), "It can be created again, with another address.", "properties.resourceGuid");
        foreach (var address in gateway.PublicAddressIds) await AddAddressDeletionAsync(work, address, cancellationToken);
        return await FinishAsync(work, cancellationToken);
    }

    private static async Task AddAddressDeletionAsync(Work work, string id, CancellationToken cancellationToken)
    {
        if (await work.Api.GetAsync(id, cancellationToken) is not { } live) return;
        work.Plan.Delete(id, live, $"Azure gives {(live.Text("properties.ipAddress") is { Length: > 0 } ip ? ip : "the address")} to someone else.", "properties.resourceGuid");
    }

    /// <summary>Deletes a public address that nothing uses. Azure bills it all the same.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteAddressAsync(string id, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Delete the public IP address '{ArmId.NameOf(id)}'", id, cancellationToken);
        var address = work.Azure.PublicAddresses.FirstOrDefault(a => ArmId.Same(a.Id, id)) ?? throw new ArmException(404, "ResourceNotFound", $"The public IP address '{ArmId.NameOf(id)}' does not exist any more.");
        CheckOwner(work, address);
        if (address.UsedBy is { } user) work.Block($"It is in use: {DescribeUser(work.Azure, user)}.");
        await AddAddressDeletionAsync(work, id, cancellationToken);
        return await FinishAsync(work, cancellationToken);
    }

    // ---- Bastion hosts ----

    private const int BastionLength = 26;

    /// <summary>Creates a Bastion host with what it needs, or changes one.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> SaveBastionAsync(BastionDraft draft, CancellationToken cancellationToken = default)
    {
        var now = draft.Id;
        var work = await BeginAsync(now is null ? $"Create the Bastion host '{draft.Name}'" : $"Change the Bastion host '{ArmId.NameOf(now)}'", draft.NetworkId, cancellationToken);
        var tier = BastionDraft.Tiers.FirstOrDefault(t => t.Equals(draft.Tier, StringComparison.OrdinalIgnoreCase));
        if (tier is null) work.Block($"'{draft.Tier}' is not a tier of Bastion. Choose {string.Join(", ", BastionDraft.Tiers)}.");
        if (tier is "Developer" or "Basic" && (draft.Instances != 2 || draft.AllowsNativeClients)) work.Block($"More instances and Windows' own Remote Desktop client need the tier Standard or Premium.");
        if (draft.Instances is < 2 or > 50) work.Block("A Bastion host has 2 to 50 instances.");

        if (now is null) await AddBastionAsync(work, draft, tier, cancellationToken);
        else await AddBastionChangeAsync(work, draft, tier, now, cancellationToken);
        return await FinishAsync(work, cancellationToken);
    }

    private async Task AddBastionAsync(Work work, BastionDraft draft, string? tier, CancellationToken cancellationToken)
    {
        var network = work.Network(draft.NetworkId);
        CheckOwner(work, network);
        if (work.Azure.BastionHosts.FirstOrDefault(b => ArmId.Same(b.NetworkId, network.Id)) is { } other) work.Block($"'{network.Name}' already has the Bastion host '{other.Name}', and a network takes one.");
        var id = await NewIdAsync(work, ArmTypes.BastionHosts, network.Group, draft.Name, cancellationToken);
        if (id is null || tier is null || work.IsBlocked) return;

        var properties = new JsonObject();
        List<PropertyChange> shown = [new("Tier", null, tier), new("Network", null, network.Name)];
        if (tier == "Developer")
        {
            // It shares a host of Azure, so it needs neither a subnet nor an address.
            properties["virtualNetwork"] = Reference(network.Id);
            work.Plan.Warnings.Add("The Developer tier is free, connects to one machine at a time, and Azure does not offer it in every region.");
        }
        else
        {
            var subnet = network.Subnets.FirstOrDefault(s => s.Name.Equals(AzureSubnet.Bastion, StringComparison.OrdinalIgnoreCase))?.Id ?? AddBastionSubnet(work, network, draft.SubnetPrefix);
            var address = await AddAddressAsync(work, $"pip-{draft.Name}", new AzurePlace(network.Group, network.Location), cancellationToken);
            if (subnet is null || address is null) return;

            properties["scaleUnits"] = draft.Instances;
            if (tier != "Basic") properties["enableTunneling"] = draft.AllowsNativeClients;
            properties["ipConfigurations"] = new JsonArray(new JsonObject
            {
                ["name"] = "IpConf",
                ["properties"] = new JsonObject { ["privateIPAllocationMethod"] = "Dynamic", ["subnet"] = Reference(subnet), ["publicIPAddress"] = Reference(address) },
            });
            shown.Add(new("Instances", null, $"{draft.Instances}"));
            if (tier != "Basic") shown.Add(new("Windows' own Remote Desktop client", null, draft.AllowsNativeClients ? "Can connect" : "Cannot connect"));
        }

        work.Plan.Create(id, new JsonObject { ["location"] = network.Location, ["sku"] = new JsonObject { ["name"] = tier }, ["properties"] = properties }, [.. shown]);
        work.Costs.Add(prices.BastionAsync($"Bastion host '{draft.Name}'", network.Location, tier, draft.Instances));
        work.NotIncluded.Add("Traffic out of Azure");
    }

    /// <summary>Bastion takes its own subnet, with the name Azure gave it.</summary>
    private static string? AddBastionSubnet(Work work, AzureNetwork network, string? prefix)
    {
        var taken = network.Subnets.SelectMany(s => s.Prefixes).Select(p => Ipv4Prefix.TryParse(p, out var range) ? range : (Ipv4Prefix?)null).OfType<Ipv4Prefix>().ToList();
        var space = network.AddressSpace.Select(p => Ipv4Prefix.TryParse(p, out var range) ? range : (Ipv4Prefix?)null).OfType<Ipv4Prefix>().ToList();
        prefix ??= Ipv4Space.FindFree(BastionLength, space, taken)?.ToString();
        if (prefix is null)
        {
            work.Block($"'{network.Name}' has no room for the subnet of a Bastion host, a /{BastionLength}. Add an address range to the network first.");
            return null;
        }

        work.Block(NetworkRules.CheckSubnet(AzureSubnet.Bastion, prefix, network.AddressSpace, network.Subnets.SelectMany(s => s.Prefixes.Select(p => (s.Name, p)))));
        if (work.IsBlocked) return null;
        AddSubnet(work, network.Id, new SubnetDraft { Name = AzureSubnet.Bastion, Prefix = prefix });
        return ArmId.Child(network.Id, "subnets", AzureSubnet.Bastion);
    }

    private async Task AddBastionChangeAsync(Work work, BastionDraft draft, string? tier, string id, CancellationToken cancellationToken)
    {
        var host = work.Azure.BastionHosts.FirstOrDefault(b => ArmId.Same(b.Id, id)) ?? throw new ArmException(404, "ResourceNotFound", $"The Bastion host '{ArmId.NameOf(id)}' does not exist any more.");
        CheckOwner(work, host);

        var tiers = BastionDraft.Tiers.ToList();
        var (from, to) = (tiers.FindIndex(t => t.Equals(host.Sku, StringComparison.OrdinalIgnoreCase)), tiers.IndexOf(tier ?? ""));
        if (to >= 0 && to < from) work.Block($"Azure does not change a Bastion host from {host.Sku} to {tier}. Delete it and create another one.");
        if (from == 0 && to > 0) work.Block("A host of the Developer tier has no subnet and no address of its own. Delete it and create another one.");
        if (tier is null || work.IsBlocked) return;

        var (properties, shown) = (new JsonObject(), new List<PropertyChange>());
        if (to != from) shown.Add(new("Tier", host.Sku, tier));
        if (draft.Instances != host.Instances)
        {
            properties["scaleUnits"] = draft.Instances;
            shown.Add(new("Instances", $"{host.Instances}", $"{draft.Instances}"));
        }
        if (draft.AllowsNativeClients != host.AllowsNativeClients)
        {
            properties["enableTunneling"] = draft.AllowsNativeClients;
            shown.Add(new("Windows' own Remote Desktop client", host.AllowsNativeClients ? "Can connect" : "Cannot connect", draft.AllowsNativeClients ? "Can connect" : "Cannot connect"));
        }

        if (shown.Count == 0) return;
        var patch = Properties(properties);
        if (to != from) patch["sku"] = new JsonObject { ["name"] = tier };
        work.Plan.Update(id, await work.ReadAsync(id, cancellationToken), patch, shown);
        work.Costs.Add(prices.BastionAsync($"Bastion host '{host.Name}'", host.Location, tier, draft.Instances));
        work.Plan.Warnings.Add("Open connections through this host are cut while Azure changes it.");
    }

    /// <summary>Deletes a Bastion host with its public address. Its subnet stays and costs nothing.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteBastionAsync(string id, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Delete the Bastion host '{ArmId.NameOf(id)}'", id, cancellationToken);
        var host = work.Azure.BastionHosts.FirstOrDefault(b => ArmId.Same(b.Id, id)) ?? throw new ArmException(404, "ResourceNotFound", $"The Bastion host '{ArmId.NameOf(id)}' does not exist any more.");
        CheckOwner(work, host);
        work.Plan.Delete(id, await work.ReadAsync(id, cancellationToken), "Machines without a public address cannot be reached through it any more.", "properties.dnsName");
        if (host.PublicAddressId is { } address) await AddAddressDeletionAsync(work, address, cancellationToken);
        return await FinishAsync(work, cancellationToken);
    }
}
