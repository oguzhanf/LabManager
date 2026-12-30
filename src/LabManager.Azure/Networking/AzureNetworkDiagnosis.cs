using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.Azure.Networking;

/// <summary>A way to fix a finding.</summary>
/// <param name="Title">What the button says: "Delete the address".</param>
/// <param name="PlanAsync">Plans the change for Azure as it is then, not as it was when the problem was found.</param>
public sealed record AzureRepair(string Title, Func<AzureNetworkPlans, CancellationToken, Task<ChangePlan>> PlanAsync);

/// <summary>Something about the networks in Azure that does not work, lets everyone in, or costs money for nothing.</summary>
public sealed record AzureFinding
{
    /// <summary>The check and the resource, so the same problem has the same id later: "ports:/subscriptions/...".</summary>
    public required string Id { get; init; }

    public required FindingSeverity Severity { get; init; }

    /// <summary>What is wrong, in one sentence.</summary>
    public required string Title { get; init; }

    /// <summary>What that means.</summary>
    public required string Detail { get; init; }

    /// <summary>The resource to look at. Null when a part of Azure could not be read.</summary>
    public string? ResourceId { get; init; }

    /// <summary>Null when only a person can fix it, or has to say something first.</summary>
    public AzureRepair? Repair { get; init; }

    /// <summary>What to do when there is no repair.</summary>
    public string? ManualAction { get; init; }
}

/// <summary>Looks through what was read from Azure. It asks nothing.</summary>
public static class AzureNetworkDiagnosis
{
    public static IReadOnlyList<AzureFinding> Run(AzureInventory azure) =>
    [
        .. FindOpenPorts(azure).Concat(FindBrokenPeerings(azure)).Concat(FindSubnetsWithoutInternet(azure)).Concat(FindDnsProblems(azure)).Concat(FindUnused(azure))
            .Concat(azure.Problems.Select((p, i) => new AzureFinding
            {
                Id = $"read:{i}", Severity = FindingSeverity.NotChecked, Title = "A part of Azure could not be read", Detail = p, ManualAction = "Refresh, or ask for the permission to read it.",
            }))
            .OrderBy(f => f.Severity).ThenBy(f => f.Title, StringComparer.CurrentCultureIgnoreCase),
    ];

    /// <summary>A port counts as open when every group in the way lets everyone in, and as a problem when a machine can be reached there.</summary>
    private static IEnumerable<AzureFinding> FindOpenPorts(AzureInventory azure)
    {
        foreach (var group in azure.SecurityGroups)
        {
            var open = SecurityRules.ManagementPorts.Where(p => SecurityRules.WhoCanReach([group], p.Key).Contains("*")).ToList();
            var subnets = azure.Networks.SelectMany(n => n.Subnets).Where(s => ArmId.Same(s.SecurityGroupId, group.Id)).ToList();
            var machines = azure.Machines.Where(m => m.SecurityGroupIds.Contains(group.Id, StringComparer.OrdinalIgnoreCase) || subnets.Any(s => ArmId.Same(s.Id, m.SubnetId))).ToList();
            if (open.Count == 0 || (subnets.Count == 0 && machines.Count == 0)) continue;

            bool IsExposed(AzureMachine machine) => open.Any(p => (machine.PublicAddress is not null || machine.Endpoints.Any(e => e.MachinePort == p.Key))
                && SecurityRules.WhoCanReach(azure.SecurityGroupsOf(machine), p.Key).Contains("*"));

            var exposed = machines.Where(IsExposed).Select(m => m.Name).ToList();
            yield return new AzureFinding
            {
                Id = $"ports:{group.Id.ToLowerInvariant()}",
                Severity = exposed.Count > 0 ? FindingSeverity.Problem : FindingSeverity.Warning,
                Title = $"'{group.Name}' lets everyone connect to port {string.Join(", ", open.Select(p => $"{p.Key} ({p.Value})"))}",
                Detail = exposed.Count > 0
                    ? $"Anyone on the internet can try passwords on {string.Join(", ", exposed)}."
                    : "No machine behind it can be reached from the internet now. The next one with a public address can.",
                ResourceId = group.Id,
                ManualAction = "Limit it to the addresses that need it, or connect through Bastion.",
            };
        }
    }

    private static IEnumerable<AzureFinding> FindBrokenPeerings(AzureInventory azure)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var network in azure.Networks)
            foreach (var peering in network.Peerings)
            {
                // Both sides of one connection are one finding.
                if (!seen.Add(string.Join('|', new[] { network.Id, peering.RemoteNetworkId }.Order(StringComparer.OrdinalIgnoreCase)))) continue;

                var remote = azure.Networks.FirstOrDefault(n => ArmId.Same(n.Id, peering.RemoteNetworkId));
                var back = remote?.Peerings.FirstOrDefault(p => ArmId.Same(p.RemoteNetworkId, network.Id));
                var other = ArmId.NameOf(peering.RemoteNetworkId);
                var isHere = ArmId.Same(ArmId.SubscriptionOf(peering.RemoteNetworkId), azure.SubscriptionId);
                static bool Works(AzurePeering side) => side.PeeringState.Equals("Connected", StringComparison.OrdinalIgnoreCase);

                AzureFinding Finding(FindingSeverity severity, string title, string detail, string? repair) => new()
                {
                    Id = $"peering:{peering.Id.ToLowerInvariant()}", Severity = severity, Title = title, Detail = detail, ResourceId = network.Id,
                    Repair = repair is null ? null : new AzureRepair(repair, (plans, cancellationToken) => plans.RepairPeeringAsync(peering.Id, cancellationToken)),
                    ManualAction = repair is null ? "The other network is in another subscription. Repair the peering in the Azure portal." : null,
                };

                // Without the list of networks, nobody can say that one is gone.
                if (remote is null && isHere && azure.Problems.Count == 0)
                    yield return Finding(FindingSeverity.Warning, $"A peering of '{network.Name}' leads nowhere", $"The network '{other}' does not exist any more.", "Delete the peering");
                else if (!Works(peering) || (remote is not null && (back is null || !Works(back))))
                    yield return Finding(FindingSeverity.Problem, $"'{network.Name}' and '{other}' are not connected", "A peering only works when both networks have one, and one side is missing or was deleted.", isHere ? "Connect them again" : null);
                else if (!peering.IsInSync || back is { IsInSync: false })
                    yield return Finding(FindingSeverity.Problem, $"'{network.Name}' and '{other}' do not know all addresses of each other",
                        "The address ranges of one of them have changed. Machines in the new ranges do not reach the other network.", isHere ? "Bring the peering up to date" : null);
            }
    }

    private static IEnumerable<AzureFinding> FindSubnetsWithoutInternet(AzureInventory azure)
    {
        foreach (var network in azure.Networks)
            foreach (var subnet in network.Subnets.Where(s => s is { IsReserved: false, DefaultOutboundAccess: false, NatGatewayId: null }))
            {
                // A route to a machine or a gateway can be the way out, and so can an address of the machine's own or a load balancer.
                if (azure.RouteTables.FirstOrDefault(t => ArmId.Same(t.Id, subnet.RouteTableId))?.Routes.Any(r => r.Prefix == "0.0.0.0/0") == true) continue;
                var cutOff = azure.Machines.Where(m => ArmId.Same(m.SubnetId, subnet.Id) && m.PublicAddress is null && m.Endpoints.Count == 0).Select(m => m.Name).ToList();
                if (cutOff.Count == 0) continue;

                var gateway = network.Subnets.Select(s => s.NatGatewayId).OfType<string>().FirstOrDefault();
                yield return new AzureFinding
                {
                    Id = $"outbound:{subnet.Id.ToLowerInvariant()}",
                    Severity = FindingSeverity.Warning,
                    Title = $"Machines in '{subnet.Name}' of '{network.Name}' cannot reach the internet",
                    Detail = $"Windows cannot activate or update there: {string.Join(", ", cutOff)}.",
                    ResourceId = network.Id,
                    Repair = gateway is not null
                        ? new AzureRepair($"Use the NAT gateway '{ArmId.NameOf(gateway)}'", (plans, cancellationToken) => plans.SaveSubnetAsync(network.Id, SubnetDraft.From(subnet) with { NatGatewayId = gateway }, cancellationToken))
                        : new AzureRepair("Create a NAT gateway", (plans, cancellationToken) => plans.CreateNatGatewayAsync(new NatGatewayDraft($"nat-{network.Name}", [subnet.Id]), cancellationToken)),
                };
            }
    }

    private static IEnumerable<AzureFinding> FindDnsProblems(AzureInventory azure)
    {
        foreach (var network in azure.Networks.Where(n => n.HasGateway && n.DnsServers.Count > 0))
        {
            var inAzure = azure.Networks.SelectMany(n => n.AddressSpace).Select(p => Ipv4Prefix.TryParse(p, out var range) ? range : (Ipv4Prefix?)null).OfType<Ipv4Prefix>().ToList();
            var outside = network.DnsServers.Where(s => !Ipv4Address.TryParse(s, out var address) || !inAzure.Any(r => r.Contains(address))).Where(s => s != NetworkRules.AzureDns).ToList();
            if (outside.Count == 0) continue;

            yield return new AzureFinding
            {
                Id = $"dns:{network.Id.ToLowerInvariant()}",
                Severity = FindingSeverity.Warning,
                Title = $"The DNS servers of '{network.Name}' are not in Azure",
                Detail = $"The VPN gateway in this network has to resolve public names of Azure. A DNS server must forward these to {NetworkRules.AzureDns}, and {string.Join(", ", outside)} cannot reach that address.",
                ResourceId = network.Id,
                ManualAction = "Use a DNS server in Azure that forwards to the others, or Azure's own.",
            };
        }
    }

    private static IEnumerable<AzureFinding> FindUnused(AzureInventory azure)
    {
        // What a lab or a hybrid link does not use any more is a matter of theirs.
        bool IsSomebodys(AzureResource resource) => resource.Tags.ContainsKey(AzureTags.Link) || resource.Tags.ContainsKey(AzureTags.AutomatedLab)
            || azure.Groups.Any(g => ArmId.Same(g.Name, resource.Group) && g.Tags.ContainsKey(AzureTags.AutomatedLab));

        foreach (var address in azure.PublicAddresses.Where(a => a.UsedBy is null && !IsSomebodys(a)))
            yield return new AzureFinding
            {
                Id = $"address:{address.Id.ToLowerInvariant()}",
                Severity = FindingSeverity.Suggestion,
                Title = $"Nothing uses the public IP address '{address.Name}'",
                Detail = $"Azure bills it all the same{(address.Address is { } ip ? $". It is {ip}" : "")}.",
                ResourceId = address.Id,
                Repair = new AzureRepair("Delete the address", (plans, cancellationToken) => plans.DeleteAddressAsync(address.Id, cancellationToken)),
            };

        foreach (var gateway in azure.NatGateways.Where(g => !IsSomebodys(g) && azure.Problems.Count == 0 && !azure.Networks.Any(n => n.Subnets.Any(s => ArmId.Same(s.NatGatewayId, g.Id)))))
            yield return new AzureFinding
            {
                Id = $"nat:{gateway.Id.ToLowerInvariant()}",
                Severity = FindingSeverity.Suggestion,
                Title = $"No subnet uses the NAT gateway '{gateway.Name}'",
                Detail = "Azure bills it and its address all the same.",
                ResourceId = gateway.Id,
                Repair = new AzureRepair("Delete the NAT gateway", (plans, cancellationToken) => plans.DeleteNatGatewayAsync(gateway.Id, cancellationToken)),
            };
    }
}
