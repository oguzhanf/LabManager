namespace LabManager.Core.Builder;

/// <summary>
/// Generates machine names that never collide.
///
/// The old wizard mapped SQLServer2016 and SQLServer2019 both to "SQL", so a lab with
/// both got two machines named lab-SQL01. Names here carry the version where the role
/// has one, and a counter walks forward past every name already taken.
/// </summary>
public static class DraftNaming
{
    /// <summary>NetBIOS limit; also AutomatedLab's own limit.</summary>
    public const int MaxMachineNameLength = 15;

    public static string ShortNameFor(string? roleName)
    {
        if (string.IsNullOrEmpty(roleName)) return "SRV";

        string Versioned(string stem, string prefix) =>
            roleName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && roleName.Length >= prefix.Length + 4
                ? stem + roleName[^2..]
                : stem;

        return roleName switch
        {
            "RootDC" => "DC",
            "FirstChildDC" => "CDC",
            "DC" => "RDC",
            "FileServer" => "FS",
            "WebServer" => "WEB",
            "DHCP" => "DHCP",
            "Routing" => "RTR",
            "CaRoot" => "CAROOT",
            "CaSubordinate" => "CASUB",
            "HyperV" => "HV",
            "FailoverNode" => "CLN",
            "FailoverStorage" => "CLS",
            "ConfigurationManager" => "CM",
            "WindowsAdminCenter" => "WAC",
            "DSCPullServer" => "DSC",
            _ when roleName.StartsWith("SQLServer", StringComparison.OrdinalIgnoreCase) => Versioned("SQL", "SQLServer"),
            _ when roleName.StartsWith("SharePoint", StringComparison.OrdinalIgnoreCase) => Versioned("SP", "SharePoint"),
            _ when roleName.StartsWith("Scvmm", StringComparison.OrdinalIgnoreCase) => Versioned("VMM", "Scvmm"),
            _ when roleName.StartsWith("Office", StringComparison.OrdinalIgnoreCase) => Versioned("OFF", "Office"),
            _ when roleName.StartsWith("VisualStudio", StringComparison.OrdinalIgnoreCase) => Versioned("VS", "VisualStudio"),
            _ when roleName.StartsWith("RemoteDesktop", StringComparison.OrdinalIgnoreCase) => "RDS",
            _ when roleName.StartsWith("Scom", StringComparison.OrdinalIgnoreCase) => "SCOM",
            _ when roleName.StartsWith("Dynamics", StringComparison.OrdinalIgnoreCase) => "CRM",
            _ => Initials(roleName),
        };
    }

    private static string Initials(string roleName)
    {
        var letters = new string(roleName.Where(char.IsLetterOrDigit).ToArray());
        var upper = new string(letters.Where(char.IsUpper).Take(4).ToArray());
        return upper.Length >= 2 ? upper : letters[..Math.Min(4, letters.Length)].ToUpperInvariant();
    }

    /// <summary>The first free name for a machine with this role, unique in the draft and among reserved names.</summary>
    /// <param name="isClient">Whether the machine has a Windows for people. Without a role it is then no server.</param>
    public static string NextMachineName(LabDraft draft, string? roleName, IEnumerable<string>? reservedNames = null, bool isClient = false)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in draft.Machines) taken.Add(m.Name);
        if (reservedNames is not null) foreach (var n in reservedNames) taken.Add(n);

        var prefix = SanitizeForName(draft.Name);
        var shortName = isClient && string.IsNullOrEmpty(roleName) ? "CL" : ShortNameFor(roleName);

        for (var i = 1; i < 1000; i++)
        {
            var candidate = Fit(prefix, $"{shortName}{i:00}");
            if (!taken.Contains(candidate)) return candidate;
        }

        return Guid.NewGuid().ToString("N")[..MaxMachineNameLength];
    }

    /// <summary>Joins prefix and tail with '-', shortening the prefix so the result fits the NetBIOS limit.</summary>
    private static string Fit(string prefix, string tail)
    {
        var room = MaxMachineNameLength - tail.Length - 1;
        if (prefix.Length == 0 || room < 2)
            return tail.Length <= MaxMachineNameLength ? tail : tail[..MaxMachineNameLength];

        return $"{prefix[..Math.Min(prefix.Length, room)]}-{tail}";
    }

    private static string SanitizeForName(string labName) =>
        new(labName.Where(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')).ToArray());
}
