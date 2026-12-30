using LabManager.Core.Models;

namespace LabManager.Core.Builder;

/// <summary>An image in the Azure Marketplace.</summary>
/// <param name="Skus">Names to look for, the best first. A region does not offer every one.</param>
/// <param name="NeedsTpm">The machine gets a virtual TPM and secure boot, without which Windows 11 does not take updates.</param>
public sealed record AzureImage(string Publisher, string Offer, IReadOnlyList<string> Skus, bool NeedsTpm = false);

/// <summary>
/// Which image a lab machine gets in Azure. A machine on this host is installed from an ISO, one in Azure starts from
/// a finished image, so the choice of systems is another one.
/// </summary>
public static class AzureImages
{
    private const string Desktop = " (Desktop Experience)";

    /// <summary>The systems on offer, by AutomatedLab's name for them, the newest first.</summary>
    public static IReadOnlyList<string> Systems => [.. BySystem.Select(s => s.Os)];

    private static readonly (string Os, AzureImage Image)[] BySystem =
    [
        ("Windows Server 2025 Datacenter" + Desktop, Server("2025-datacenter-g2")),
        ("Windows Server 2025 Datacenter", Server("2025-datacenter-core-g2")),
        ("Windows Server 2022 Datacenter" + Desktop, Server("2022-datacenter-g2")),
        ("Windows Server 2022 Datacenter", Server("2022-datacenter-core-g2")),
        ("Windows Server 2019 Datacenter" + Desktop, Server("2019-datacenter-gensecond")),
        ("Windows Server 2019 Datacenter", Server("2019-datacenter-core-g2")),
        ("Windows Server 2016 Datacenter" + Desktop, Server("2016-datacenter-gensecond")),
        ("Windows Server 2016 Datacenter", Server("2016-datacenter-server-core-g2")),
        ("Windows 11 Enterprise", new("MicrosoftWindowsDesktop", "windows-11", ["win11-25h2-ent", "win11-24h2-ent", "win11-23h2-ent"], NeedsTpm: true)),
        ("Windows 11 Pro", new("MicrosoftWindowsDesktop", "windows-11", ["win11-25h2-pro", "win11-24h2-pro", "win11-23h2-pro"], NeedsTpm: true)),
        ("Windows 10 Enterprise", new("MicrosoftWindowsDesktop", "windows-10", ["win10-22h2-ent-g2"])),
        ("Windows 10 Pro", new("MicrosoftWindowsDesktop", "windows-10", ["win10-22h2-pro-g2"])),
    ];

    /// <summary>
    /// Images that have SQL Server installed, by role and Windows version. The developer edition: it has every
    /// feature and no licence cost, while the standard and enterprise images cost more than the machine itself.
    /// </summary>
    private static readonly (string Role, string Windows, string Offer)[] SqlServer =
    [
        ("SQLServer2025", "2025", "sql2025-ws2025"), ("SQLServer2022", "2022", "sql2022-ws2022"),
        ("SQLServer2019", "2022", "sql2019-ws2022"), ("SQLServer2019", "2019", "sql2019-ws2019"),
        ("SQLServer2017", "2019", "sql2017-ws2019"), ("SQLServer2017", "2016", "sql2017-ws2016"),
        ("SQLServer2016", "2019", "sql2016sp3-ws2019"), ("SQLServer2016", "2016", "sql2016sp2-ws2016"),
    ];

    private static AzureImage Server(string sku) => new("MicrosoftWindowsServer", "WindowsServer", [sku]);

    public static bool IsKnown(string os) => Array.Exists(BySystem, s => s.Os.Equals(os, StringComparison.OrdinalIgnoreCase));

    /// <summary>The image for a machine, or null when Azure has none for its system and roles.</summary>
    public static AzureImage? For(MachineDraft machine)
    {
        if (SqlRoleOf(machine) is { } sql)
            return Array.Find(SqlServer, s => s.Role == sql && machine.Os.StartsWith($"Windows Server {s.Windows} ", StringComparison.OrdinalIgnoreCase)
                    && machine.Os.EndsWith(Desktop, StringComparison.OrdinalIgnoreCase)) is { Offer: { } offer }
                ? new AzureImage("MicrosoftSQLServer", offer, ["sqldev-gen2", "sqldev"]) : null;

        return Array.Find(BySystem, s => s.Os.Equals(machine.Os, StringComparison.OrdinalIgnoreCase)).Image;
    }

    /// <summary>
    /// The SQL Server role that comes with the image. AutomatedLab only uses such an image while the role has no
    /// settings of its own: with any, it installs SQL Server from media on a plain Windows.
    /// </summary>
    public static string? SqlRoleOf(MachineDraft machine) => machine.Roles
        .Where(r => r.Name.StartsWith("SQLServer", StringComparison.OrdinalIgnoreCase) && r.Properties.All(p => p.Value.Length == 0 || p.Key == "InstallSampleDatabase"))
        .Select(r => r.Name).FirstOrDefault();

    /// <summary>Windows versions there is a SQL Server image for: "2022, 2019".</summary>
    internal static string WindowsFor(string sqlRole) => string.Join(" or ", SqlServer.Where(s => s.Role == sqlRole).Select(s => s.Windows));
}
