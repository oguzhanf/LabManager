namespace LabManager.Core.Cleanup;

/// <summary>
/// The only places cleanup may delete from. Checked when planning and again just
/// before executing, so a stale or tampered plan cannot reach outside them.
/// </summary>
public sealed class CleanupRoots
{
    public string LabStore { get; }
    public IReadOnlyList<string> VmFolders { get; }
    public string StateDirectory { get; }

    /// <summary>Each VM folder with where it came from, for display.</summary>
    public IReadOnlyList<(string Path, string Source)> VmFolderSources { get; }

    public CleanupRoots(string labStore, IEnumerable<string> vmFolders, string stateDirectory)
        : this(labStore, vmFolders.Select(f => (f, "configured")), stateDirectory) { }

    public CleanupRoots(string labStore, IEnumerable<(string Path, string Source)> vmFolders, string stateDirectory)
    {
        LabStore = Normalize(labStore) ?? throw new ArgumentException("Invalid lab store path.", nameof(labStore));
        StateDirectory = Normalize(stateDirectory) ?? throw new ArgumentException("Invalid state path.", nameof(stateDirectory));
        VmFolderSources = vmFolders
            .Select(f => (Path: Normalize(f.Path), f.Source))
            .Where(f => f.Path is not null && !IsDriveRoot(f.Path))
            .GroupBy(f => f.Path!, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, string.Join("; ", g.Select(x => x.Source).Distinct())))
            .ToList();
        VmFolders = VmFolderSources.Select(f => f.Path).ToList();
    }

    /// <summary>One line per folder cleanup may change, with its source.</summary>
    public IReadOnlyList<string> Describe() =>
    [
        $"{LabStore}  (lab definitions; fixed AutomatedLab location)",
        .. VmFolderSources.Select(f => $"{f.Path}  (virtual disks; {f.Source})"),
        $"{StateDirectory}  (Lab Manager logs and requests; fixed location)",
    ];

    private static readonly string[] DiskExtensions = [".vhd", ".vhdx", ".avhd", ".avhdx"];

    /// <summary>A lab definition folder: a direct child of the lab store.</summary>
    public bool IsLabFolder(string path) =>
        Normalize(path) is { } p && Parent(p) is { } parent
        && string.Equals(parent, LabStore, StringComparison.OrdinalIgnoreCase);

    /// <summary>A virtual disk file somewhere below an AutomatedLab VM folder.</summary>
    public bool IsDiskFile(string path) =>
        Normalize(path) is { } p
        && DiskExtensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase)
        && VmFolders.Any(r => IsStrictlyUnder(r, p));

    /// <summary>A file below the LabManager state directory.</summary>
    public bool IsStateFile(string path) =>
        Normalize(path) is { } p && IsStrictlyUnder(StateDirectory, p);

    /// <summary>Whether a path is below an AutomatedLab VM folder (used to classify VMs).</summary>
    public bool IsUnderVmFolder(string path) =>
        Normalize(path) is { } p && VmFolders.Any(r => IsStrictlyUnder(r, p));

    public bool IsAllowed(CleanupActionKind kind, string target) => kind switch
    {
        CleanupActionKind.DeleteLabFolder => IsLabFolder(target),
        CleanupActionKind.DeleteDiskFile => IsDiskFile(target),
        CleanupActionKind.DeleteStateFile => IsStateFile(target),
        _ => true, // VM / switch / NIC actions have no path.
    };

    /// <summary>
    /// Full, canonical form of an absolute local path, or null when the path is
    /// relative, a device or UNC-style path, or carries a stream/odd-name marker.
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return null; // UNC, \\?\, \\.\
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':'
            || (path[2] != '\\' && path[2] != '/')) return null;
        if (path.IndexOf(':', 2) >= 0 || path.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0) return null;
        if (path.Any(char.IsControl)) return null;

        try
        {
            var full = Path.GetFullPath(path);
            if (full.Length > 3) full = full.TrimEnd('\\');
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsDriveRoot(string full) => full.Length <= 3;

    private static string? Parent(string full) => Path.GetDirectoryName(full)?.TrimEnd('\\');

    private static bool IsStrictlyUnder(string root, string full) =>
        full.Length > root.Length
        && full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
}
