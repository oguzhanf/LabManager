using LabManager.Azure.Arm;
using LabManager.Azure.Labs;
using LabManager.Azure.Networking;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Azure.Inventory;

/// <summary>Finds a resource by the name a person or the assistant uses for it.</summary>
public static class AzureLookup
{
    /// <param name="id">The resource id of an item.</param>
    /// <param name="text">"hub", or "rg-hub/hub" when several resource groups have one of that name.</param>
    /// <param name="what">"virtual network"</param>
    /// <exception cref="ArgumentException">There is none, or there are several. The message helps to do better.</exception>
    public static T Find<T>(IEnumerable<T> items, Func<T, string> id, string text, string what) where T : class
    {
        var all = items.ToList();
        var parts = text.Trim().Split('/', 2, StringSplitOptions.TrimEntries);
        var found = all.Where(i => ArmId.Same(ArmId.NameOf(id(i)), parts[^1]) && (parts.Length == 1 || ArmId.Same(ArmId.GroupOf(id(i)), parts[0]))).ToList();

        return found switch
        {
            [var only] => only,
            [] => throw new ArgumentException($"There is no {what} '{text}'. {(all.Count == 0 ? "There are none at all." : $"There is {string.Join(", ", all.Select(i => ArmId.NameOf(id(i))).Take(20))}.")}"),
            _ => throw new ArgumentException($"{found.Count} resource groups have a {what} '{text}'. Name the group as well: {string.Join(" or ", found.Select(i => $"{ArmId.GroupOf(id(i))}/{ArmId.NameOf(id(i))}"))}."),
        };
    }

    /// <summary>The same for a part of another resource, such as a subnet: "hub/shared".</summary>
    public static (TParent Parent, TChild Child) FindPart<TParent, TChild>(
        IEnumerable<TParent> parents, Func<TParent, IEnumerable<TChild>> parts, string text, string parentWhat, string what)
        where TParent : AzureResource where TChild : AzureResource
    {
        var cut = text.LastIndexOf('/');
        if (cut <= 0) throw new ArgumentException($"Name a {what} together with its {parentWhat}, like 'hub/{text}'.");

        var parent = Find(parents, p => p.Id, text[..cut], parentWhat);
        var name = text[(cut + 1)..].Trim();
        return (parent, parts(parent).FirstOrDefault(p => ArmId.Same(p.Name, name))
            ?? throw new ArgumentException($"'{parent.Name}' has no {what} '{name}'. It has {string.Join(", ", parts(parent).Select(p => p.Name)) switch { "" => "none", var names => names }}."));
    }

    /// <summary>
    /// The other way round, the shortest name that fits only this resource: "hub", "hub/shared" for a part, or "rg-hub/hub" when
    /// another resource group has one of the same type and name. A record of a DNS zone is "cloud.contoso.com/A/files".
    /// </summary>
    public static string NameFor(string resourceId, AzureInventory azure)
    {
        const string providers = "/providers/";
        var start = resourceId.LastIndexOf(providers, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return ArmId.NameOf(resourceId); // a resource group

        // Microsoft.Network, virtualNetworks, hub, subnets, shared
        var parts = resourceId[(start + providers.Length)..].Split('/');
        var isRecord = parts.Length > 3 && ArmId.Same($"{parts[0]}/{parts[1]}", ArmTypes.PrivateZones) && !ArmId.Same($"{parts[0]}/{parts[1]}/{parts[3]}", ArmTypes.PrivateZoneLinks);
        var name = string.Join('/', parts.Skip(2).Where((_, i) => isRecord || i % 2 == 0));

        var owner = resourceId[..(start + providers.Length)] + string.Join('/', parts.Take(3));
        var isShared = IdsOf(azure).Any(id => !ArmId.Same(id, owner) && ArmId.Same(ArmId.NameOf(id), parts[2]) && ArmId.Same(ArmId.TypeOf(id), $"{parts[0]}/{parts[1]}"));
        return isShared ? $"{ArmId.GroupOf(resourceId)}/{name}" : name;
    }

    /// <summary>
    /// A plan that deletes something, with a name to type that fits nothing else. On a page the user has chosen the resource,
    /// but the assistant only names it.
    /// </summary>
    /// <param name="deleted">The id of what the user wants to have deleted.</param>
    public static ChangePlan WithFullName(ChangePlan plan, string deleted, AzureInventory azure) =>
        plan.ConfirmationName is not null && plan.Steps.Any(s => s.Action == ChangeAction.Delete && ArmId.Same(s.Resource.Id, deleted))
            ? plan with { ConfirmationName = NameFor(deleted, azure) } : plan;

    /// <summary>Everything that has a resource group, without its parts.</summary>
    private static IEnumerable<string> IdsOf(AzureInventory azure) => new IEnumerable<AzureResource>[]
        {
            azure.Networks, azure.SecurityGroups, azure.RouteTables, azure.NatGateways, azure.BastionHosts, azure.PublicAddresses, azure.LoadBalancers, azure.PrivateZones, azure.Adapters, azure.Disks, azure.Snapshots,
        }.SelectMany(all => all).Select(r => r.Id).Concat(azure.Machines.Select(m => m.Id));
}

/// <summary>
/// What the assistant is told about Azure. Short on purpose: a small model has to find its way in it, and a long answer
/// is cut off.
/// </summary>
public static class AzureReport
{
    private const int MostItems = 40;

    /// <param name="azure">What was read last. Null for nothing.</param>
    public static object Describe(AzureSessionInfo session, AzureInventory? azure) => new
    {
        state = session.State.ToString(),
        note = session.Detail,
        account = session.Account?.UserName,
        directory = session.Tenant?.DisplayName,
        subscription = session.Subscription?.DisplayName,
        read = azure?.ReadAt.ToString("HH:mm"),
        resourceGroups = Some(azure?.Groups.Select(g => $"{g.Name} ({g.Location}{(g.Tags.TryGetValue(AzureTags.AutomatedLab, out var lab) ? $", lab {lab}" : "")})")),
        networks = azure?.Networks.Count,
        machines = azure?.Machines.Count,
        runningMachines = azure?.Machines.Count(m => m.State == VmState.Running),
        notRead = Some(azure?.Problems),
    };

    /// <param name="name">One network in detail. Empty for all of them in short.</param>
    public static object DescribeNetworks(AzureInventory azure, string name = "")
    {
        if (name.Length == 0)
            return new
            {
                networks = azure.Networks.Take(MostItems).Select(n => new
                {
                    name = $"{n.Group}/{n.Name}", region = n.Location, range = string.Join(", ", n.AddressSpace), subnets = Some(n.Subnets.Select(s => $"{s.Name} {string.Join(", ", s.Prefixes)}")),
                    connectedTo = Some(n.Peerings.Select(p => $"{ArmId.NameOf(p.RemoteNetworkId)} ({p.PeeringState})")), hasVpnGateway = n.HasGateway ? true : (bool?)null,
                }),
                securityGroups = Some(azure.SecurityGroups.Select(g => g.Name)), routeTables = Some(azure.RouteTables.Select(t => t.Name)),
                natGateways = Some(azure.NatGateways.Select(g => g.Name)), bastionHosts = Some(azure.BastionHosts.Select(b => $"{b.Name} ({b.Sku}) in {ArmId.NameOf(b.NetworkId)}")),
                publicAddresses = Some(azure.PublicAddresses.Select(a => $"{a.Name} {a.Address}{(a.UsedBy is null ? ", unused" : "")}")), privateDnsZones = Some(azure.PrivateZones.Select(z => z.Name)),
            };

        var network = AzureLookup.Find(azure.Networks, n => n.Id, name, "virtual network");
        var groups = network.Subnets.Select(s => s.SecurityGroupId).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var tables = network.Subnets.Select(s => s.RouteTableId).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new
        {
            name = network.Name, group = network.Group, region = network.Location, range = string.Join(", ", network.AddressSpace),
            dnsServers = network.DnsServers.Count == 0 ? "Azure's own" : string.Join(", ", network.DnsServers),
            subnets = network.Subnets.Select(s => new
            {
                s.Name, range = string.Join(", ", s.Prefixes), securityGroup = NameOf(s.SecurityGroupId), routeTable = NameOf(s.RouteTableId), natGateway = NameOf(s.NatGatewayId),
                internet = s.NatGatewayId is not null ? null : s.DefaultOutboundAccess == false ? "no way out" : "an address Azure chooses",
                machines = Some(azure.Machines.Where(m => ArmId.Same(m.SubnetId, s.Id)).Select(m => m.Name)),
            }),
            peerings = Some(network.Peerings.Select(p => $"{p.Name} to {ArmId.NameOf(p.RemoteNetworkId)}: {p.PeeringState}{(p.UsesRemoteGateway ? ", uses its VPN gateway" : p.SharesItsGateway ? ", shares its VPN gateway" : "")}")),
            securityRules = Some(azure.SecurityGroups.Where(g => groups.Contains(g.Id, StringComparer.OrdinalIgnoreCase)).SelectMany(g => g.Rules.Select(r => $"{g.Name}/{r.Name}: {Describe(r)}"))),
            routes = Some(azure.RouteTables.Where(t => tables.Contains(t.Id, StringComparer.OrdinalIgnoreCase)).SelectMany(t => t.Routes.Select(r => $"{t.Name}/{r.Name}: {r.Prefix} to {r.NextHopAddress ?? r.NextHop}"))),
            bastion = azure.BastionHosts.FirstOrDefault(b => ArmId.Same(b.NetworkId, network.Id)) is { } bastion ? $"{bastion.Name} ({bastion.Sku})" : null,
            privateDnsZones = Some(azure.PrivateZones.Where(z => z.Links.Any(l => ArmId.Same(l.NetworkId, network.Id))).Select(z => z.Name)),
        };
    }

    private static string Describe(AzureSecurityRule rule) =>
        $"{rule.Priority} {(rule.IsInbound ? "in" : "out")} {(rule.Allows ? "allow" : "deny")} {rule.Protocol} {string.Join(",", rule.Ports)} from {string.Join(",", rule.Sources)} to {string.Join(",", rule.Destinations)}";

    /// <param name="filter">Text in the name, the resource group or the size. Empty for all.</param>
    public static object DescribeMachines(AzureInventory azure, string filter = "")
    {
        var all = azure.Machines.Where(m => new[] { m.Name, m.ResourceGroup, m.Size }.Any(t => t.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
        return new
        {
            total = all.Count,
            machines = all.Take(MostItems).Select(m => new
            {
                name = $"{m.ResourceGroup}/{m.Name}", state = m.IsBilledWhileOff ? "Off, but still billed" : m.State.ToString(), m.Size, region = m.Location,
                system = m.IsWindows ? "Windows" : "Linux", privateAddress = m.PrivateAddress, publicAddress = m.PublicAddress ?? m.Endpoints.FirstOrDefault()?.Address,
                stopsEveryDayAt = m.Shutdown is { IsEnabled: true } s ? $"{s.Time:HH\\:mm} {s.TimeZoneId}" : null,
                lab = m.Tags.GetValueOrDefault(AzureTags.AutomatedLab),
            }),
        };
    }

    public static object Describe(IReadOnlyList<AzureFinding> findings, IReadOnlyList<AzureLeftover> leftovers) => new
    {
        summary = findings.Count + leftovers.Count == 0 ? "No problem found." : null,
        problems = Some(findings.Select(f => new { f.Id, severity = f.Severity.ToString(), f.Title, f.Detail, repair = f.Repair?.Title, byHand = f.Repair is null ? f.ManualAction : null })),
        leftovers = Some(leftovers.Select(l => new
        {
            resourceGroup = l.Group, l.Reason, items = Some(l.Items.Where(i => i.Kept is null).Select(i => i.Title)), leftAlone = l.Kept ?? (l.CanBeRemoved ? null : "Nothing proves whose it is."),
            costPerMonth = l.Cost is { MonthlyTotal: > 0 } cost ? $"{cost.MonthlyTotal:0.00} {cost.Currency}" : null,
        })),
    };

    private static string? NameOf(string? id) => id is null ? null : ArmId.NameOf(id);

    /// <summary>Null instead of an empty list, so that the answer does not mention it.</summary>
    private static IReadOnlyList<T>? Some<T>(IEnumerable<T>? values) => values?.ToList() is { Count: > 0 } list ? list : null;
}
