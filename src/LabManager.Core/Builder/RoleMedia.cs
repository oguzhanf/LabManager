namespace LabManager.Core.Builder;

/// <summary>An ISO file that roles can be installed from.</summary>
public sealed record MediaFile(string Path, long SizeBytes)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>Which roles AutomatedLab installs from an ISO, and which file fits. All others need none or download it.</summary>
public static class RoleMedia
{
    /// <summary>The name under which AutomatedLab looks for the ISO of a role, or null when the role needs none.</summary>
    public static string? NameFor(string role) =>
        Keywords(role) is null ? null : role.StartsWith("Scom", StringComparison.OrdinalIgnoreCase) ? "Scom" : role;

    /// <summary>
    /// The file that fits best, or null. Of several the largest: an update or a language pack is smaller than the product.
    /// </summary>
    /// <param name="name">A role, or what <see cref="NameFor"/> gave for it.</param>
    public static MediaFile? Find(string name, IEnumerable<MediaFile> media) =>
        Keywords(name) is not { } keywords ? null : media
            .Where(m => m.Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)
                && keywords.All(k => k.Split('|').Any(word => m.Name.Contains(word, StringComparison.OrdinalIgnoreCase))))
            .MaxBy(m => m.SizeBytes);

    /// <summary>What the name of the file has to contain. All are required, and '|' separates alternatives.</summary>
    private static string[]? Keywords(string role)
    {
        var year = role.Length >= 4 && int.TryParse(role[^4..], out _) ? role[^4..] : null;
        string[] WithYear(string words) => year is null ? [words] : [words, year];
        bool Is(string start) => role.StartsWith(start, StringComparison.OrdinalIgnoreCase);

        return Is("SQLServer") ? WithYear("sql")
            : Is("SharePoint") ? WithYear("sharepoint")
            : Is("Scom") ? ["scom|operations"]
            : Is("Scvmm") ? WithYear("vmm|virtual machine manager|virtual_machine_manager")
            : Is("Orchestrator") ? ["orchestrator"]
            : Is("VisualStudio") ? WithYear("visual|vs")
            : Is("Office") ? WithYear("office")
            : role.Equals("AzDevOps", StringComparison.OrdinalIgnoreCase) ? ["devops"]
            : Is("Tfs") && year is not null ? WithYear("tfs|team foundation|team_foundation")
            : null;
    }
}