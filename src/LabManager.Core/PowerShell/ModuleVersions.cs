namespace LabManager.Core.PowerShell;

/// <summary>Reads and compares the versions of modules.</summary>
public static class ModuleVersions
{
    /// <summary>Null for a preview, such as "5.62.0-preview1", and for anything else that is no version.</summary>
    public static Version? Parse(string? text) => Version.TryParse(text, out var version) ? Normalize(version) : null;

    /// <summary>Missing parts count as 0: "5.61" and "5.61.0" are the same release, but not the same <see cref="Version"/>.</summary>
    public static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    /// <returns>False as well when one of the two is not known.</returns>
    public static bool IsNewer(string? installed, string? other) => Parse(installed) is { } have && Parse(other) is { } found && found > have;
}
