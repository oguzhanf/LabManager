using LabManager.Core.Plans;

namespace LabManager.Core.Builder;

/// <summary>
/// What the reviews of a lab have in common, on this host and in Azure. A draft can come from the assistant, so a review
/// shows every value that the script takes from it.
/// </summary>
public static class DraftFacts
{
    /// <summary>What counts for the whole of a new lab.</summary>
    public static IReadOnlyList<PropertyChange> OfLab(LabDraft lab)
    {
        List<PropertyChange> shown = [new("Administrator", null, lab.AdminUser)];
        if (lab.Domains.Count > 0) shown.Add(new("Domains", null, string.Join(", ", lab.Domains)));
        return shown;
    }

    public static string SystemOf(MachineDraft machine) => machine.OsVersion.Length > 0 ? $"{machine.Os}, version {machine.OsVersion}" : machine.Os;

    /// <summary>
    /// What follows the address of an adapter: ", gateway 192.168.64.1, DNS servers 1.1.1.1, 8.8.8.8". Empty when AutomatedLab
    /// chooses them.
    /// </summary>
    /// <param name="all">Every machine that the lab has then.</param>
    public static string WayOutOf(MachineDraft machine, NicDraft nic, LabDraft lab, IReadOnlyCollection<MachineDraft> all)
    {
        var way = WayOut.Of(machine, nic, lab, all);
        return (way.Gateway.Length > 0 ? $", gateway {way.Gateway}" : "")
            + (way.Dns.Count > 0 ? $", DNS server{(way.Dns.Count == 1 ? "" : "s")} {string.Join(", ", way.Dns)}" : way.HasDefaultDns ? ", DNS servers of AutomatedLab's settings" : "");
    }

    /// <summary>A row for each machine that has roles: "SQL Server 2022 (InstanceName = 'LAB'), Web server".</summary>
    public static IReadOnlyList<PropertyChange> OfRoles(IEnumerable<MachineDraft> machines) =>
        [.. machines.Where(m => m.Roles.Count > 0).Select(m => new PropertyChange(m.Name, null, string.Join(", ", m.Roles.Select(Describe))))];

    private static string Describe(RoleDraft role)
    {
        // Quoted as in the script, so a value cannot look like the next setting.
        var settings = LabScriptGenerator.SettingsOf(role).Select(s => $"{s.Key} = '{s.Value.Replace("'", "''")}'").ToList();
        return RoleDefaults.TitleOf(role.Name) + (settings.Count > 0 ? $" ({string.Join(", ", settings)})" : "");
    }
}

/// <summary>How a machine gets out of its network through one of its adapters. The script and the review say the same.</summary>
/// <param name="Gateway">Empty when there is none, or AutomatedLab or a DHCP server chooses it.</param>
/// <param name="Dns">None when AutomatedLab chooses them. It takes a domain controller of the lab.</param>
/// <param name="HasDefaultDns">The lab has none, so the servers are those of AutomatedLab's settings.</param>
internal sealed record WayOut(string Gateway, IReadOnlyList<string> Dns, bool HasDefaultDns)
{
    public static WayOut Of(MachineDraft machine, NicDraft nic, LabDraft lab, IReadOnlyCollection<MachineDraft> all)
    {
        var gateway = lab.GatewayOf(machine, nic);
        var dns = LabScriptGenerator.SplitList(nic.Dns);

        // Without a domain controller, AutomatedLab gives a machine no DNS server, or a router of the lab. When this host is
        // the gateway, that router is not connected to the outside and knows no names either.
        var needsDns = dns.Count == 0 && gateway.Length > nic.Gateway.Length && !all.Any(m => m.HasRole("RootDC"));
        return new(nic.Addressing == NicAddressing.Dhcp ? "" : gateway, dns, needsDns);
    }
}
