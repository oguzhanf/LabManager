using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>What becomes of something that a link no longer needs.</summary>
internal enum Fate
{
    /// <summary>A step of the plan takes it away.</summary>
    Removed,

    /// <summary>It is not there any more, or someone changed it, so it no longer belongs to the link.</summary>
    Gone,

    /// <summary>It could not be reached or looked at. The plan names it, and a later plan can still remove it.</summary>
    Kept,
}

/// <summary>
/// Adds the steps that take away what the app made around a link: routes, rules, DNS settings, adapters and the VPN
/// interface. Removing a link does that with everything, changing one with what it no longer needs. What someone else
/// changed since then is left alone, and what cannot be reached is named.
/// </summary>
/// <param name="link">The link as it was when these things were made.</param>
/// <param name="isLast">
/// True when the link is removed. Nobody remembers it afterwards, so what a machine in Azure cannot do without must not be
/// left behind.
/// </param>
internal sealed class RemovalSteps(PlanDraft draft, LinkDefinition link, LinkFacts facts, bool isLast)
{
    public const string Undo = "Create the link again.";

    private readonly Dictionary<OwnedItem, Fate> _fates = [];

    public IReadOnlyDictionary<OwnedItem, Fate> Remove(IReadOnlyList<OwnedItem> items)
    {
        foreach (var item in items)
            switch (item.Kind)
            {
                case OwnedKind.AzureRoute: _fates[item] = RemoveRoute(item); break;
                case OwnedKind.AzureSecurityRule: _fates[item] = RemoveRule(item); break;
                case OwnedKind.AzureAdapterDns: _fates[item] = RestoreDns(item); break;
                case OwnedKind.AzureForwarder: _fates[item] = RemoveAzureForwarder(item); break;
                case OwnedKind.Host: _fates[item] = RemoveFromHost(item); break;
            }

        foreach (var inMachine in items.Where(i => i.Machine is not null && i.Kind != OwnedKind.WayOut).GroupBy(i => i.Machine!.Id))
            RemoveFromMachine(inMachine.First().Machine!, [.. inMachine]);

        LeaveWayOut([.. items.Where(i => i.Kind == OwnedKind.WayOut)]);
        return _fates;
    }

    /// <summary>
    /// The way to the internet stays, because others can use it by now. Somebody who had kept the lab away from the internet
    /// on purpose has to know that, and what to delete.
    /// </summary>
    private void LeaveWayOut(IReadOnlyList<OwnedItem> items)
    {
        foreach (var item in items) _fates[item] = Fate.Gone;
        if (link.HyperV.Gateway is not { } machine) return;

        var inside = facts.Machine.Value?.Machine.Id == machine.Id ? facts.Machine.Value : null;
        var isDeleted = IsDeleted(machine);
        var onHost = items.Select(i => WayOutParts.FindOnHost(i, facts.Host.Value?.Network)).OfType<string>().ToList();
        var hasRouter = !isDeleted && items.Any(i => i.Machine is not null && (inside is null || inside.DefaultGateway?.ToString() == i.Value));
        if (onHost.Count == 0 && !hasRouter) return;

        // What cannot be seen counts as there.
        var works = !isDeleted && onHost.Count == items.Count(i => i.Machine is null)
            && (inside is null || facts.Host.Value is not { } host || WayOut.Of(inside, host) is { Kind: WayOutKind.HostNat, Problem: null });
        string?[] places =
        [
            onHost.Count > 0 ? $"{string.Join(" and ", onHost)} on the Networks page" : null,
            hasRouter ? $"the default gateway in '{machine.Name}'" : null,
        ];
        draft.Warn((works ? $"'{machine.Name}' still reaches the internet through this host, because this link has set that up."
                : $"This link has set up a way to the internet for '{machine.Name}', and a part of it stays.")
            + $" If nothing else needs that, delete {string.Join(", and ", places.OfType<string>())}.");
    }

    // --- Azure -----------------------------------------------------------------------------

    private Fate RemoveRoute(OwnedItem item)
    {
        if (FindAccess("The route", item) is not { } access) return Fate.Kept;
        var table = access.RouteTables.FirstOrDefault(t => item.Id.StartsWith($"{t.Id}/", StringComparison.OrdinalIgnoreCase));

        if (table is not null)
        {
            if (table.Routes.FirstOrDefault(r => r.Name.Equals(ResourceIds.NameOf(item.Id), StringComparison.OrdinalIgnoreCase)) is not { NextHop: "VirtualNetworkGateway" }) return Fate.Gone;
        }
        else if (WasNotRead("The route", item, access))
        {
            return Fate.Kept;
        }

        // When no subnet uses the table any more, it was not looked at. The step looks before it deletes.
        return Delete("route", "Route", item, "the lab");
    }

    private Fate RemoveRule(OwnedItem item)
    {
        if (FindAccess("The rule", item) is not { } access) return Fate.Kept;
        var group = access.SecurityGroups.FirstOrDefault(g => item.Id.StartsWith($"{g.Id}/", StringComparison.OrdinalIgnoreCase));

        if (group is not null)
        {
            if (!group.Rules.Any(r => r.Name.Equals(ResourceIds.NameOf(item.Id), StringComparison.OrdinalIgnoreCase))) return Fate.Gone;
        }
        else if (WasNotRead("The rule", item, access))
        {
            return Fate.Kept;
        }

        return Delete("rule", "Security rule", item, "this link");
    }

    private Fate Delete(string kind, string resource, OwnedItem item, string what)
    {
        // The id ends with ".../routeTables/<table>/routes/<route>", and the same for rules.
        var parts = item.Id.Split('/');
        var (owner, name) = (parts[^3], parts[^1]);
        draft.Add($"remove:{kind}:{owner}:{name}".ToLowerInvariant(), ChangeAction.Delete, InAzure(resource, item.Id), $"Delete the {kind} '{name}' for {what} from '{owner}'",
            new DeleteAzureResource(item.Id, null), takes: TimeSpan.FromSeconds(30), undo: Undo);
        return Fate.Removed;
    }

    private Fate RestoreDns(OwnedItem item)
    {
        if (FindAccess("The DNS setting of", item) is not { } access) return Fate.Kept;
        if (access.Adapters.FirstOrDefault(a => ResourceIds.Same(a.Id, item.Id)) is not { } adapter)
            return WasNotRead("The DNS setting of", item, access) ? Fate.Kept : Fate.Gone;

        var name = adapter.MachineName ?? adapter.Name;
        var before = (item.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);

        if (adapter.DnsServers.SequenceEqual(before)) return Fate.Gone;
        if (item.Set is { } ours && string.Join(",", adapter.DnsServers) != ours)
        {
            draft.Warn($"'{name}' in Azure keeps its DNS servers {string.Join(", ", adapter.DnsServers)}, because they were changed after the link was made.");
            return Fate.Gone;
        }

        draft.Add($"remove:dns:{adapter.Name}".ToLowerInvariant(), ChangeAction.Update, InAzure("Network adapter", item.Id), $"Give '{name}' in Azure its earlier DNS servers back",
            new SetAzureDns(item.Id, before),
            [new("DNS servers", string.Join(", ", adapter.DnsServers), before.Length == 0 ? "those of the virtual network" : string.Join(", ", before))],
            TimeSpan.FromSeconds(30), Undo);
        draft.Warn("Machines in Azure use new DNS servers after a restart.");
        return Fate.Removed;
    }

    private Fate RemoveAzureForwarder(OwnedItem item)
    {
        var (name, zone) = (ResourceIds.NameOf(item.Id), item.Value ?? "");
        var server = facts.AzureServers.GetValueOrDefault(item.Id);
        if (server?.IsAbsent == true) return Fate.Gone;

        // A script runs only in a machine that runs. Starting it would cost money.
        if (server is { Value.IsRunning: false } or { IsKnown: false })
        {
            draft.Warn($"'{name}' in Azure keeps its forwarder for {zone}. {server.Problem ?? $"It does not run ({server.Value!.State})."}");
            return Fate.Kept;
        }

        draft.Add($"remove:dns:{name}:{zone}".ToLowerInvariant(), ChangeAction.Delete, InAzure("DNS server", item.Id), $"Delete the forwarder for {zone} on '{name}' in Azure",
            new RemoveAzureForwarder(item.Id, zone, ServersOf(item)), [new("Forward to", item.Set?.Replace(",", ", "), null)], TimeSpan.FromMinutes(2), Undo);
        return Fate.Removed;
    }

    private AccessFacts? FindAccess(string what, OwnedItem item)
    {
        if (facts.Access.Value is null) CannotRead(what, item, facts.Access.Problem);
        return facts.Access.Value;
    }

    /// <summary>Tells "not there" from "not known". Something that was not found only counts as gone when everything could be read.</summary>
    private bool WasNotRead(string what, OwnedItem item, AccessFacts access)
    {
        if (access.NotRead.Count == 0) return false;
        CannotRead(what, item, string.Join(" ", access.NotRead));
        return true;
    }

    private void CannotRead(string what, OwnedItem item, string? why)
    {
        var text = $"{what} '{ResourceIds.NameOf(item.Id)}' stays in Azure as it is, because it could not be read. {why}";

        // Without the link, a machine that asks the DNS servers of the lab resolves nothing.
        if (isLast && item.Kind == OwnedKind.AzureAdapterDns) draft.Block($"{text} After that, nothing would know its earlier DNS servers any more.");
        else draft.Warn(text);
    }

    private static List<Ipv4Address> ServersOf(OwnedItem item) =>
        [.. (item.Set ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Where(s => Ipv4Address.TryParse(s, out _)).Select(Ipv4Address.Parse)];

    // --- This host ------------------------------------------------------------------------------

    private Fate RemoveFromHost(OwnedItem item)
    {
        if (facts.Host.Value is not { } host)
        {
            draft.Block($"The network of this host could not be read. {facts.Host.Problem}");
            return Fate.Kept;
        }

        var before = draft.Count;
        draft.Add(HostParts.Remove(host.Network, item));
        return draft.Count > before ? Fate.Removed : Fate.Gone;
    }

    // --- Machines on this host --------------------------------------------------------------------

    private HostVirtualMachine? FindOnHost(MachineRef machine) =>
        facts.Host.Value?.Network.Machines.FirstOrDefault(m => Guid.TryParse(m.Id, out var id) && id == machine.Id);

    private bool IsDeleted(MachineRef machine) => facts.Host.Value?.Network.Knows(HostNetworkParts.Machines) == true && FindOnHost(machine) is null;

    private void RemoveFromMachine(MachineRef machine, IReadOnlyList<OwnedItem> items)
    {
        var onHost = FindOnHost(machine);

        // Everything in a machine is gone when the machine is.
        if (IsDeleted(machine))
        {
            foreach (var item in items) _fates[item] = Fate.Gone;
            return;
        }

        foreach (var item in items.Where(i => i.Kind == OwnedKind.MachineAdapter)) _fates[item] = RemoveAdapter(machine, onHost, item);

        var inside = items.Where(i => i.Kind != OwnedKind.MachineAdapter).ToList();
        if (inside.Count == 0) return;

        var gateway = facts.Machine.Value?.Machine.Id == machine.Id ? facts.Machine.Value : null;
        var lab = facts.LabMachines.FirstOrDefault(m => m.Machine.Id == machine.Id);
        var reason = lab?.NotRead
            ?? (gateway is null && link.HyperV.Gateway?.Id == machine.Id ? facts.Machine.Problem : null)
            ?? (onHost is { IsRunning: false } ? "It is not running." : null);

        if (reason is not null)
        {
            draft.Warn($"'{machine.Name}' keeps {string.Join(" and ", inside.Select(Describe).Distinct())}. {reason} Remove this there yourself, or make a new plan when the machine can be reached.");
            foreach (var item in inside) _fates[item] = Fate.Kept;
            return;
        }

        foreach (var item in inside.Where(i => i.Kind == OwnedKind.VpnInterface)) _fates[item] = RemoveInterface(machine, gateway, item);
        RemoveRoutes(machine, lab, [.. inside.Where(i => i.Kind == OwnedKind.MachineRoute)]);
        foreach (var item in inside.Where(i => i.Kind == OwnedKind.LabForwarder)) _fates[item] = RemoveForwarder(machine, lab, item);
    }

    private void RemoveRoutes(MachineRef machine, LabMachineFacts? lab, IReadOnlyList<OwnedItem> items)
    {
        foreach (var routes in items.GroupBy(i => i.Value))
        {
            var isKnown = Ipv4Address.TryParse(routes.Key, out var hop);
            var there = routes.Where(i => isKnown && (lab is null || lab.Routes.Any(r => r.Destination.ToString() == i.Id && r.NextHop == hop))).ToList();
            foreach (var item in routes) _fates[item] = there.Contains(item) ? Fate.Removed : Fate.Gone;
            if (there.Count == 0) continue;

            draft.Add($"remove:routes:{machine.Id:N}:{hop}", ChangeAction.Delete, OnHost("Machine", machine.Name), $"Delete the routes to Azure from '{machine.Name}'",
                new RemoveMachineRoutes(machine, [.. there.Select(i => Ipv4Prefix.Parse(i.Id))], hop), [new("Routes", string.Join(", ", there.Select(i => i.Id)), null)], TimeSpan.FromSeconds(30), Undo);
        }
    }

    private Fate RemoveInterface(MachineRef machine, GatewayMachineFacts? gateway, OwnedItem item)
    {
        var isGone = gateway is not null && gateway.FindInterface(item.Id) is null;

        // Windows only shows and removes interfaces while the service runs.
        if (isGone && !gateway!.Service.IsRunning && (gateway.Service.IsSiteToSiteOn || gateway.HasInterface(item.Id)))
        {
            draft.Warn($"'{machine.Name}' may keep the VPN interface '{item.Id}'. Its Routing and Remote Access service does not run, so Windows does not show it. Start the service and make a new plan to remove it.");
            return Fate.Kept;
        }

        if (isGone && gateway!.PingOf(item.Id) is null) return Fate.Gone;

        draft.Add($"remove:interface:{machine.Id:N}", ChangeAction.Delete,
            isGone ? OnHost("Scheduled task", $"{TunnelPing.TaskOf(item.Id)}, in {machine.Name}") : OnHost("VPN interface", $"{item.Id} in {machine.Name}"),
            isGone ? $"Delete the task in '{machine.Name}' that sends a ping into the tunnel" : $"Delete the VPN interface '{item.Id}' from '{machine.Name}'",
            new RemoveVpnInterface(machine, item.Id), takes: TimeSpan.FromMinutes(1), undo: Undo);
        return Fate.Removed;
    }

    private Fate RemoveForwarder(MachineRef machine, LabMachineFacts? lab, OwnedItem item)
    {
        var zone = item.Id;
        if (lab is not null)
        {
            if (lab.Forwarders.FirstOrDefault(f => f.Zone.Equals(zone, StringComparison.OrdinalIgnoreCase)) is not { } current) return Fate.Gone;
            if (string.Join(",", current.Servers) != item.Set)
            {
                draft.Warn($"'{machine.Name}' keeps its forwarder for {zone}, because it was changed after the link was made.");
                return Fate.Gone;
            }
        }

        draft.Add($"remove:dns:{machine.Id:N}:{zone}".ToLowerInvariant(), ChangeAction.Delete, OnHost("DNS server", machine.Name), $"Delete the forwarder for {zone} on '{machine.Name}'",
            new RemoveLabForwarder(machine, zone, ServersOf(item)), [new("Forward to", item.Set?.Replace(",", ", "), null)], TimeSpan.FromSeconds(30), Undo);
        return Fate.Removed;
    }

    private Fate RemoveAdapter(MachineRef machine, HostVirtualMachine? onHost, OwnedItem item)
    {
        if (onHost is null || !onHost.NetworkAdapters.Any(a => a.SwitchId.Equals(item.Id, StringComparison.OrdinalIgnoreCase))) return Fate.Gone;
        var name = facts.Host.Value?.Network.FindSwitch(item.Id)?.Name ?? item.Id;

        if (onHost is { Generation: 1, IsRunning: true })
        {
            draft.Warn($"'{machine.Name}' keeps its network adapter on the switch '{name}'. It is a generation 1 machine, and Hyper-V cannot take an adapter out of it while it runs.");
            return Fate.Kept;
        }

        draft.Add($"remove:adapter:{name}".ToLowerInvariant(), ChangeAction.Delete, OnHost("Network adapter", machine.Name), $"Disconnect '{machine.Name}' from the network '{name}'",
            new RemoveGatewayAdapter(machine, item.Id), [new("Address", item.Value, null)], TimeSpan.FromMinutes(1), Undo);
        return Fate.Removed;
    }

    private static string Describe(OwnedItem item) => item.Kind switch
    {
        OwnedKind.VpnInterface => $"the VPN interface '{item.Id}'",
        OwnedKind.LabForwarder => $"its forwarder for {item.Id}",
        _ => "its routes to Azure",
    };

    private static PlanResource OnHost(string kind, string name) => new(kind, name, Location: LinkPlanner.ThisHost);

    private PlanResource InAzure(string kind, string id) => new(kind, ResourceIds.NameOf(id), id, ResourceIds.LocationText(id, link.Azure.Location));
}