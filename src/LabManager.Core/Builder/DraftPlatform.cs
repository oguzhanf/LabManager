using System.Text.RegularExpressions;

namespace LabManager.Core.Builder;

/// <summary>
/// Moves the draft of a new lab between this host and Azure, so that the user can choose the place at any time. What
/// both have stays: names, roles, domains, and which machine is in which network. The rest is chosen again.
/// </summary>
public static partial class DraftPlatform
{
    /// <summary>Azure refuses this name, and AutomatedLab's Hyper-V machines have it by default.</summary>
    private const string HostAdministrator = "Administrator";
    private const string AzureAdministrator = "labadmin";

    [GeneratedRegex("[^A-Za-z0-9_.-]+")]
    private static partial Regex NotInSubnetName();

    [GeneratedRegex(@"\b(20\d\d|1[01])\b")]
    private static partial Regex WindowsVersion();

    [GeneratedRegex(@"^(Windows (?:Server )?(?:20\d\d(?: R2)?|1[01]))\b(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsTitle();

    /// <param name="azure">Where the lab goes in Azure. Its machines have no size yet afterwards.</param>
    /// <param name="systems">The names of the operating systems Azure has images for.</param>
    public static void MoveToAzure(LabDraft draft, AzureDraft azure, IReadOnlyCollection<string> systems)
    {
        draft.Azure = azure;
        if (draft.AdminUser.Equals(HostAdministrator, StringComparison.OrdinalIgnoreCase)) draft.AdminUser = AzureAdministrator;

        foreach (var network in draft.Networks.ToList())
        {
            var name = NotInSubnetName().Replace(network.Name, "-").Trim('-', '.');
            if (name != network.Name && name.Length > 0 && draft.FindNetwork(name) is null) draft.RenameNetwork(network, name);
            (network.IsExisting, network.SwitchType, network.AdapterName) = (false, DraftSwitchType.Internal, "");
        }

        Restart(draft, systems);

        // Azure routes between the subnets, so a machine needs only one adapter.
        foreach (var machine in draft.Machines.Where(m => m.Nics.Count > 1)) machine.Nics.RemoveRange(1, machine.Nics.Count - 1);
    }

    /// <param name="systems">The names of the operating systems this host has an ISO for.</param>
    public static void MoveToHost(LabDraft draft, IReadOnlyCollection<string> systems)
    {
        draft.Azure = null;
        if (draft.AdminUser == AzureAdministrator) draft.AdminUser = HostAdministrator;
        Restart(draft, systems);
    }

    /// <summary>Forgets what fits only one of the places: addresses, sizes, and systems the other does not have.</summary>
    private static void Restart(LabDraft draft, IReadOnlyCollection<string> systems)
    {
        foreach (var network in draft.Networks.Where(n => !n.IsExisting)) network.AddressSpace = "";

        foreach (var machine in draft.Machines)
        {
            machine.AzureSize = "";
            if (FindClosest(machine.Os, systems) is { } os && os != machine.Os) (machine.Os, machine.OsVersion) = (os, "");
            foreach (var nic in machine.Nics) (nic.Addressing, nic.Ipv4, nic.Gateway, nic.Dns) = (NicAddressing.Auto, "", "", "");
        }

        if (draft.Addresses is { } addresses) draft.UseAddresses(addresses);
    }

    /// <summary>
    /// The system that is most like another one: a server for a server, then the same version, then with a desktop or
    /// without, then the same edition. Null when there is none of the same kind.
    /// </summary>
    public static string? FindClosest(string os, IReadOnlyCollection<string> systems)
    {
        if (systems.FirstOrDefault(s => s.Equals(os, StringComparison.OrdinalIgnoreCase)) is { } same) return same;

        bool Has(string system, string word) => system.Contains(word, StringComparison.OrdinalIgnoreCase);
        bool Agree(string system, string word) => Has(system, word) == Has(os, word);

        return systems.Where(s => Agree(s, "Server"))
            .OrderByDescending(s => WindowsVersion().Match(s).Value == WindowsVersion().Match(os).Value)
            .ThenByDescending(s => Agree(s, "Desktop")).ThenByDescending(s => Agree(s, "Datacenter") && Agree(s, "Enterprise"))
            .ThenByDescending(s => WindowsVersion().Match(s).Value, StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>
    /// A system in two parts, for where there is little room: "Windows Server 2022" and "Datacenter Evaluation, with desktop".
    /// One without a desktop is a "Windows Server 2022 Core".
    /// </summary>
    public static (string Title, string Edition) Split(string os)
    {
        if (WindowsTitle().Match(os) is not { Success: true } match) return (os, "");

        const string desktop = "(Desktop Experience)";
        var (title, edition) = (match.Groups[1].Value, match.Groups[2].Value.Replace(desktop, "", StringComparison.OrdinalIgnoreCase).Trim());
        if (!os.Contains("Server", StringComparison.OrdinalIgnoreCase)) return (title, edition);

        var hasDesktop = os.Contains(desktop, StringComparison.OrdinalIgnoreCase);
        return (hasDesktop ? title : $"{title} Core", string.Join(", ", new[] { edition, hasDesktop ? "with desktop" : "no desktop" }.Where(t => t.Length > 0)));
    }

    /// <summary>A Windows for people, not for services.</summary>
    public static bool IsClient(string os) => os.Contains("Windows 1", StringComparison.OrdinalIgnoreCase) && !os.Contains("Server", StringComparison.OrdinalIgnoreCase);
}
