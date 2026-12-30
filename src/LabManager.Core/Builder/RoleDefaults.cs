using System.Text.RegularExpressions;
using LabManager.Core.Roles;

namespace LabManager.Core.Builder;

/// <summary>A machine preset offered in the builder's template palette.</summary>
public sealed record MachineTemplate(string Key, string DisplayName, string Description, string? Role, bool IsClient);

/// <summary>Per-role names, sizing and property hints.</summary>
public static partial class RoleDefaults
{
    [GeneratedRegex(@"^(SQLServer|SharePoint|Office|Scvmm|Tfs|VisualStudio)(20\d\d)$")]
    private static partial Regex ProductAndYear();

    /// <summary>A role as people call it: "SQL Server 2022" for SQLServer2022.</summary>
    public static string TitleOf(string role)
    {
        if (ProductAndYear().Match(role) is not { Success: true } match) return RoleCatalog.Find(role)?.DisplayName ?? role;

        var product = match.Groups[1].Value switch
        {
            "SQLServer" => "SQL Server",
            "Scvmm" => "Virtual Machine Manager",
            "Tfs" => "Team Foundation Server",
            "VisualStudio" => "Visual Studio",
            var name => name,
        };
        return $"{product} {match.Groups[2].Value}";
    }

    /// <summary>The same for a card, where there is little room.</summary>
    public static string ShortTitleOf(string role) => role switch
    {
        "RootDC" or "DC" => "Domain controller",
        "FirstChildDC" => "Child domain",
        "CaRoot" => "Root CA",
        "CaSubordinate" => "Subordinate CA",
        "WebServer" => "Web server",
        "Routing" => "Router",
        "HyperV" => "Hyper-V",
        "FileServer" => "File server",
        "ADFSWAP" => "Web app proxy",
        _ => TitleOf(role),
    };

    public static IReadOnlyList<MachineTemplate> Templates { get; } =
    [
        new("dc", "Domain controller", "The first of a new domain", "RootDC", false),
        new("member", "Member server", "Windows Server without a role", null, false),
        new("client", "Client", "Windows for people", null, true),
    ];

    /// <summary>The largest CPU and memory need among the roles, with a floor suited to a Windows server.</summary>
    public static (int Processors, int MemoryMb) Sizing(IEnumerable<string> roleNames)
    {
        var cpu = 2;
        var mem = 2048;

        foreach (var role in roleNames)
        {
            var (c, m) = SizingFor(role);
            cpu = Math.Max(cpu, c);
            mem = Math.Max(mem, m);
        }

        return (cpu, mem);
    }

    private static (int, int) SizingFor(string role) => role switch
    {
        _ when role.StartsWith("SharePoint", StringComparison.OrdinalIgnoreCase) => (4, 8192),
        _ when role.StartsWith("Scom", StringComparison.OrdinalIgnoreCase) => (4, 8192),
        _ when role.StartsWith("Dynamics", StringComparison.OrdinalIgnoreCase) => (4, 8192),
        "ConfigurationManager" => (4, 8192),
        _ when role.StartsWith("Scvmm", StringComparison.OrdinalIgnoreCase) => (2, 4096),
        _ when role.StartsWith("SQLServer", StringComparison.OrdinalIgnoreCase) => (2, 4096),
        _ when role.StartsWith("Tfs", StringComparison.OrdinalIgnoreCase) || role == "AzDevOps" => (2, 4096),
        "HyperV" => (4, 4096),
        _ => (2, 2048),
    };

    /// <summary>Property names AutomatedLab accepts for common roles. Free-form keys are still allowed.</summary>
    public static IReadOnlyList<string> PropertyHints(string role) => role switch
    {
        "RootDC" => ["ForestFunctionalLevel", "DomainFunctionalLevel", "NetBIOSDomainName", "SiteName", "SiteSubnet"],
        "FirstChildDC" => ["ParentDomain", "NewDomain", "DomainFunctionalLevel", "NetBIOSDomainName", "SiteName", "SiteSubnet"],
        "DC" => ["IsReadOnly", "SiteName", "SiteSubnet"],
        "CaRoot" => ["CACommonName", "CAType", "ValidityPeriod", "ValidityPeriodUnits"],
        "CaSubordinate" => ["ParentCA", "ParentCALogicalName", "CACommonName", "CAType"],
        "ADFSProxy" => ["AdfsFullName", "AdfsDomainName"],
        _ when role.StartsWith("SQLServer", StringComparison.OrdinalIgnoreCase) => ["InstanceName", "Features", "Collation"],
        _ => [],
    };

    /// <summary>Properties AutomatedLab refuses to run without.</summary>
    public static IReadOnlyList<string> MandatoryProperties(string role) => role switch
    {
        "FirstChildDC" => ["ParentDomain", "NewDomain"],
        "ADFSProxy" => ["AdfsFullName", "AdfsDomainName"],
        _ => [],
    };

    /// <summary>
    /// True for properties that carry a secret. These never go into the script or the job
    /// log; the builder does not offer them.
    /// </summary>
    public static bool IsSecretProperty(string name) =>
        name.Contains("Password", StringComparison.OrdinalIgnoreCase);
}
