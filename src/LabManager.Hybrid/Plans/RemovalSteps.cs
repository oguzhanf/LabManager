using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>
/// Adds the steps that take away what the app made around a link: routes, rules, DNS settings, adapters and the VPN
/// interface. Removing a link does that with everything, changing one with what it no longer needs. What someone else
/// changed since then is left alone, and what cannot be reached is named.
/// </summary>
/// <param name="link">The link as it was when these things were made.</param>
internal sealed class RemovalSteps(PlanDraft draft, LinkDefinition link, LinkFacts facts)
{
    public const string Undo = "Create the link again.";

    public void Remove(IReadOnlyList<OwnedItem> items)
    {
        foreach (var item in items)
            switch (item.Kind)
            {
                case OwnedKind.AzureRoute: RemoveRoute(item); break;
                case OwnedKind.AzureSecurityRule: RemoveRule(item); break;
                case OwnedKind.AzureAdapterDns: RestoreDns(item); break;
                case OwnedKind.AzureForwarder: RemoveAzureForwarder(item); break;
                case OwnedKind.Host: RemoveFromHost(item); break;
            }

        foreach (var inMachine in items.Where(i => i.Machine is not null).GroupBy(i => i.Machine!.Id))
            RemoveFromMachine(inMachine.First().Machine!, [.. inMachine]);
    }

    // --- Azure -----------------------------------------------------------------------------

    private void RemoveRoute(OwnedItem item)
    {
        if (!TryGetAccess("The route", item, out var access)) return;

        var table = access.RouteTables.FirstOrDefault(t => item.Id.StartsWith($"{t.Id}/", StringComparison.OrdinalIgnoreCase));
        if (table?.Routes.FirstOrDefault(r => r.Name.Equals(ResourceIds.NameOf(item.Id), StringComparison.OrdinalIgnoreCase)) is not { NextHop: "VirtualNetworkGateway" } route) return;

        draft.Add($"remove:route:{table.Name}:{route.Name}".ToLowerInvariant(), ChangeAction.Delete, InAzure("Route", item.Id),
            $"Delete the route '{route.Name}' to the lab from the route table '{table.Name}'", new DeleteAzureResource(item.Id, null), takes: TimeSpan.FromSeconds(30), undo: Undo);
    }

    private void RemoveRule(OwnedItem item)
    {
        if (!TryGetAccess("The rule", item, out var access)) return;

        var group = access.SecurityGroups.FirstOrDefault(g => item.Id.StartsWith($"{g.Id}/", StringComparison.OrdinalIgnoreCase));
        if (group?.Rules.FirstOrDefault(r => r.Name.Equals(ResourceIds.NameOf(item.Id), StringComparison.OrdinalIgnoreCase)) is not { } rule) return;

        draft.Add($"remove:rule:{group.Name}:{rule.Name}".ToLowerInvariant(), ChangeAction.Delete, InAzure("Security rule", item.Id),
            $"Delete the rule '{rule.Name}' from the security group '{group.Name}'", new DeleteAzureResource(item.Id, null), takes: TimeSpan.FromSeconds(30), undo: Undo);
    }

    private void RestoreDns(OwnedItem item)
    {
        if (!TryGetAccess("The DNS setting of", item, out var access)) return;
        if (access.Adapters.FirstOrDefault(a => ResourceIds.Same(a.Id, item.Id)) is not { } adapter) return;

        var name = adapter.MachineName ?? adapter.Name;
        var ours = link.Names.AzureAdapters.FirstOrDefault(a => ResourceIds.Same(a.AdapterId, item.Id))?.Servers.Select(s => s.ToString()).Append(LinkPlanner.AzureDns).Distinct();
        var before = (item.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);

        if (adapter.DnsServers.SequenceEqual(before)) return;
        if (ours is not null && !adapter.DnsServers.SequenceEqual(ours))
        {
            draft.Warn($"'{name}' in Azure keeps its DNS servers {string.Join(", ", adapter.DnsServers)}, because they were changed after the link was made.");
            return;
        }

        draft.Add($"remove:dns:{adapter.Name}".ToLowerInvariant(), ChangeAction.Update, InAzure("Network adapter", item.Id), $"Give '{name}' in Azure its earlier DNS servers back",
            new SetAzureDns(item.Id, before),
            [new("DNS servers", string.Join(", ", adapter.DnsServers), before.Length == 0 ? "those of the virtual network" : string.Join(", ", before))],
            TimeSpan.FromSeconds(30), Undo);
        draft.Warn("Machines in Azure use new DNS servers after a restart.");
    }

    private void RemoveAzureForwarder(OwnedItem item)
    {
        var (name, zone) = (ResourceIds.NameOf(item.Id), item.Value ?? "");
        var server = facts.AzureServers.GetValueOrDefault(item.Id);
        if (server?.IsAbsent == true) return;

        // A script runs only in a machine that runs. Starting it would cost money.
        if (server is { Value.IsRunning: false } or { IsKnown: false })
        {
            draft.Warn($"'{name}' in Azure keeps its forwarder for {zone}. {server.Problem ?? $"It does not run ({server.Value!.State})."}");
            return;
        }

        draft.Add($"remove:dns:{name}:{zone}".ToLowerInvariant(), ChangeAction.Delete, InAzure("DNS server", item.Id), $"Delete the forwarder for {zone} on '{name}' in Azure",
            new RemoveAzureForwarder(item.Id, zone), takes: TimeSpan.FromMinutes(2), undo: Undo);
    }

    private bool TryGetAccess(string what, OwnedItem item, out AccessFacts access)
    {
        access = facts.Access.Value ?? new AccessFacts();
        if (facts.Access.Value is null) draft.Warn($"{what} '{ResourceIds.NameOf(item.Id)}' stays in Azure, because it could not be read. {facts.Access.Problem}");
        return facts.Access.Value is not null;
    }

    // --- This host ------------------------------------------------------------------------------

    private void RemoveFromHost(OwnedItem item)
    {
        if (facts.Host.Value is { } host) draft.Add(HostParts.Remove(host.Network, item));
        else draft.Block($"The network of this host could not be read. {facts.Host.Problem}");
    }

    // --- Machines on this host --------------------------------------------------------------------

    private void RemoveFromMachine(MachineRef machine, IReadOnlyList<OwnedItem> items)
    {
        var onHost = facts.Host.Value?.Network.Machines.FirstOrDefault(m => Guid.TryParse(m.Id, out var id) && id == machine.Id);

        // Everything in a machine is gone when the machine is.
        if (facts.Host.Value?.Network.Knows(HostNetworkParts.Machines) == true && onHost is null) return;

        foreach (var item in items.Where(i => i.Kind == OwnedKind.MachineAdapter)) RemoveAdapter(machine, onHost, item);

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
            return;
        }

        foreach (var item in inside.Where(i => i.Kind == OwnedKind.VpnInterface)) RemoveInterface(machine, gateway, item);

        foreach (var routes in inside.Where(i => i.Kind == OwnedKind.MachineRoute).GroupBy(i => i.Value))
        {
            if (!Ipv4Address.TryParse(routes.Key, out var hop)) continue;
            var ranges = routes.Select(r => Ipv4Prefix.Parse(r.Id)).Where(r => lab is null || lab.Routes.Any(x => x.Destination == r && x.NextHop == hop)).ToList();
            if (ranges.Count == 0) continue;

            draft.Add($"remove:routes:{machine.Id:N}:{hop}", ChangeAction.Delete, OnHost("Machine", machine.Name), $"Delete the routes to Azure from '{machine.Name}'",
                new RemoveMachineRoutes(machine, ranges, hop), [new("Routes", string.Join(", ", ranges), null)], TimeSpan.FromSeconds(30), Undo);
        }

        foreach (var item in inside.Where(i => i.Kind == OwnedKind.LabForwarder)) RemoveForwarder(machine, lab, item.Id);
    }

    private void RemoveInterface(MachineRef machine, GatewayMachineFacts? gateway, OwnedItem item)
    {
        if (gateway is not null && gateway.FindInterface(item.Id) is null)
        {
            // Windows only shows the interfaces while the service runs.
            if (gateway.Service is { IsSiteToSiteOn: true, IsRunning: false })
                draft.Warn($"'{machine.Name}' may keep the VPN interface '{item.Id}'. Its Routing and Remote Access service does not run, so the interface cannot be seen.");
            return;
        }

        draft.Add($"remove:interface:{machine.Id:N}", ChangeAction.Delete, OnHost("VPN interface", $"{item.Id} in {machine.Name}"), $"Delete the VPN interface '{item.Id}' from '{machine.Name}'",
            new RemoveVpnInterface(machine, item.Id), takes: TimeSpan.FromMinutes(1), undo: Undo);
    }

    private void RemoveForwarder(MachineRef machine, LabMachineFacts? lab, string zone)
    {
        if (lab is not null)
        {
            if (lab.Forwarders.FirstOrDefault(f => f.Zone.Equals(zone, StringComparison.OrdinalIgnoreCase)) is not { } current) return;

            var ours = link.Names.Lab.FirstOrDefault(f => f.Server.Id == machine.Id && f.Zone.Equals(zone, StringComparison.OrdinalIgnoreCase));
            if (ours is not null && !current.Servers.SequenceEqual(ours.Servers.Select(s => s.ToString())))
            {
                draft.Warn($"'{machine.Name}' keeps its forwarder for {zone}, because it was changed after the link was made.");
                return;
            }
        }

        draft.Add($"remove:dns:{machine.Id:N}:{zone}".ToLowerInvariant(), ChangeAction.Delete, OnHost("DNS server", machine.Name), $"Delete the forwarder for {zone} on '{machine.Name}'",
            new RemoveLabForwarder(machine, zone), takes: TimeSpan.FromSeconds(30), undo: Undo);
    }

    private void RemoveAdapter(MachineRef machine, HostVirtualMachine? onHost, OwnedItem item)
    {
        if (onHost is null || !onHost.NetworkAdapters.Any(a => a.SwitchId.Equals(item.Id, StringComparison.OrdinalIgnoreCase))) return;
        var name = facts.Host.Value?.Network.FindSwitch(item.Id)?.Name ?? item.Id;

        if (onHost is { Generation: 1, IsRunning: true })
        {
            draft.Warn($"'{machine.Name}' keeps its network adapter on the switch '{name}'. It is a generation 1 machine, and Hyper-V cannot take an adapter out of it while it runs.");
            return;
        }

        draft.Add($"remove:adapter:{name}".ToLowerInvariant(), ChangeAction.Delete, OnHost("Network adapter", machine.Name), $"Disconnect '{machine.Name}' from the network '{name}'",
            new RemoveGatewayAdapter(machine, item.Id), [new("Address", item.Value, null)], TimeSpan.FromMinutes(1), Undo);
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
