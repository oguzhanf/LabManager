using LabManager.Core.Models;

namespace LabManager.Core.Networking;

/// <summary>
/// What the assistant is told about the networks of this host. Short on purpose: a small model has to find its way
/// in it.
/// </summary>
public static class NetworkReport
{
    public static object Describe(NetworkOverview view)
    {
        var now = view.Network;

        return new
        {
            switches = now.Switches.Select(s => new
            {
                s.Name,
                type = s.Type.ToString(),
                ownAddress = Some(now.AdaptersOn(s).SelectMany(i => i.Addresses).Select(a => a.Address.ToString())),
                physicalAdapter = s.Uplinks.Count > 0 ? string.Join(", ", s.Uplinks.Select(u => u.Description)) : null,
                labs = Some(view.LabNetworksOn(s.Name).Select(l => l.Lab.Name)),
                machines = Some(view.MachinesOn(s).Select(m => m.Name)),
                nat = view.FindNat(s)?.Name,
                cannotBeChanged = now.FindLock(s),
            }),
            natNetworks = now.NatNetworks.Select(n => new
            {
                n.Name,
                range = n.Range?.ToString(),
                portMappings = Some(now.PortMappings.Where(m => NatSettings.IsName(m.NatName, n.Name)).Select(m => $"{PortMappingChange.Describe(m)} -> {m.InternalAddress}:{m.InternalPort}")),
                cannotBeChanged = now.FindLock(n),
            }),
            hostAdapters = now.Interfaces.Where(i => i.Addresses.Count > 0 || i.Kind == HostInterfaceKind.Physical).Select(i => new
            {
                i.Name,
                kind = i.Kind.ToString(),
                state = !i.IsEnabled ? "off" : i.IsConnected ? "connected" : "not connected",
                addresses = Some(i.Addresses.Select(a => a.Address.ToString())),
                dhcp = i.UsesDhcp,
                dnsServers = Some(i.DnsServers.Select(d => d.ToString())),
                vlan = i.VlanId > 0 ? i.VlanId : (int?)null,
                connectsThisHost = now.FindConnection()?.Id == i.Id,
            }),
            savedRoutes = now.Routes.Where(r => r.IsSaved && !r.IsDefault).Select(r => new { destination = r.Destination.ToString(), through = r.NextHop?.ToString(), adapter = now.FindInterface(r.InterfaceId)?.Name }),
            nameRules = now.NameRules.Select(r => new { domain = NameRuleChange.DomainOf(r), servers = r.Servers, madeByLabManager = r.IsOurs }),
            dhcp = HostNetworkPlanner.FindDhcpObstacle(now) ?? (now.DhcpScopes.Count == 0 ? "No scope" : string.Join(", ", now.DhcpScopes.Select(s => $"{s.Network}: {s.First} to {s.Last}"))),
            notRead = Some(now.Problems.Select(p => p.Message)),
        };
    }

    public static object Describe(AddressPlan plan) => new
    {
        used = plan.Claims.Select(c => new { range = c.Range.ToString(), c.Owner, c.Description, use = c.Use.ToString(), onlyPlanned = c.Exists ? (bool?)null : true }),
        conflicts = Some(plan.Overlaps.Where(o => o.IsConflict).Select(o => o.Text)),
        notes = Some(plan.Overlaps.Where(o => !o.IsConflict).Select(o => o.Text)),
        nextFree = plan.FindFreeOnHost()?.ToString(),
        missing = Some(plan.Problems),
    };

    /// <param name="view">To tell which repairs delete something. Those need another tool.</param>
    public static object Describe(IReadOnlyList<NetworkFinding> findings, NetworkOverview view) => new
    {
        summary = findings.Count == 0 ? "No problem found." : $"{findings.Count} findings.",
        findings = findings.Select(f => new
        {
            f.Id,
            severity = f.Severity.ToString(),
            f.Title,
            detail = f.Detail.Length > 0 ? f.Detail : null,
            evidence = Some(f.Evidence.Select(e => $"{e.Label}: {e.Value}")),
            repairs = Some(f.Repairs.Select((r, i) => $"{i + 1}. {r.Title}{(r.Plan(view).Steps.Any(s => s.IsDestructive) ? " (deletes something)" : "")}")),
            byHand = f.ManualAction,
        }),
    };

    private static IReadOnlyList<string>? Some(IEnumerable<string> values) => values.ToList() is { Count: > 0 } list ? list : null;
}
