using System.Text.Json;
using LabManager.Core.Cleanup;

namespace LabManager.Core.Folders;

/// <summary>The folders for labs that the user chose. Null: Lab Manager finds one.</summary>
/// <param name="FoundSources">
/// The folder for lab sources that Lab Manager found. It stays the one that is used, because every user can make another one
/// on a drive that is looked at earlier.
/// </param>
public sealed record LabFolderSettings(string? Sources = null, string? Machines = null, string? FoundSources = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <exception cref="FormatException">The text is not a complete settings file.</exception>
    public static LabFolderSettings Parse(string json)
    {
        try
        {
            var read = JsonSerializer.Deserialize<LabFolderSettings>(json, Json) ?? throw new FormatException("The file with the lab folders is empty.");
            return new(CleanupRoots.Normalize(read.Sources), CleanupRoots.Normalize(read.Machines), CleanupRoots.Normalize(read.FoundSources));
        }
        catch (JsonException ex)
        {
            throw new FormatException($"The file with the lab folders cannot be read: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// A folder that somebody set in AutomatedLab itself. PSFramework keeps settings as "type:value", such as
    /// "String:D:\LabSources". Null when there is none, or it is not a folder on a drive.
    /// </summary>
    public static string? ParseOwn(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;

        // In a plain path, the first colon belongs to the drive.
        var colon = stored.IndexOf(':');
        return CleanupRoots.Normalize(colon > 1 ? stored[(colon + 1)..] : stored);
    }
}

/// <summary>Where the choice of the user is kept.</summary>
public interface ILabFolderStore
{
    LabFolderSettings Load();

    void Save(LabFolderSettings settings);
}

/// <summary>The folders that labs are built from and in.</summary>
/// <param name="Sources">Null when this computer has none yet.</param>
/// <param name="Machines">Where new labs put their machines. It does not have to exist yet.</param>
/// <param name="NewSources">Where to create the folder for lab sources. Null when no drive has enough room.</param>
public sealed record LabFolders(string? Sources, string Machines, string? NewSources = null);

/// <summary>A drive that can hold labs.</summary>
/// <param name="Name">"D:"</param>
/// <param name="HasSources">It has a folder with AutomatedLab's name for lab sources.</param>
/// <param name="HasMachines">The same for machines.</param>
public sealed record LabDrive(string Name, long FreeBytes, bool HasSources = false, bool HasMachines = false);

/// <summary>Finds the folders that the user did not choose, with the names and places that AutomatedLab uses.</summary>
public static class LabFolderFinder
{
    public const string SourcesName = "LabSources";
    public const string MachinesName = "AutomatedLab-VMs";

    /// <summary>Some ISOs take this much.</summary>
    private const long RoomForSources = 40L << 30;

    /// <param name="drives">The fixed drives. AutomatedLab also looks at removable ones, which anybody can bring along.</param>
    public static LabFolders Find(LabFolderSettings chosen, IReadOnlyCollection<LabDrive> drives)
    {
        // The one from before while it is there. Otherwise the last letter comes first, as in AutomatedLab.
        var there = drives.Where(d => d.HasSources).Select(d => $@"{d.Name}\{SourcesName}").ToList();
        var sources = there.Find(folder => folder.Equals(chosen.FoundSources, StringComparison.OrdinalIgnoreCase)) ?? there.Max(StringComparer.OrdinalIgnoreCase);

        // Base images are used again, so a folder that exists comes first.
        var machines = drives.OrderByDescending(d => d.HasMachines).ThenByDescending(d => d.FreeBytes).FirstOrDefault();

        var roomiest = drives.Where(d => d.FreeBytes >= RoomForSources).MaxBy(d => d.FreeBytes);

        return new LabFolders(
            chosen.Sources ?? sources,
            chosen.Machines ?? $@"{machines?.Name ?? "C:"}\{MachinesName}",
            chosen.Sources ?? (roomiest is null ? null : $@"{roomiest.Name}\{SourcesName}"));
    }

    /// <summary>
    /// Why two folders do not go together, or null. Users may read lab sources but not the disks of machines, so none can be
    /// in the other one.
    /// </summary>
    public static string? FindOverlap(LabFolders folders) =>
        folders.Sources is { } sources && (IsIn(sources, folders.Machines) || IsIn(folders.Machines, sources))
            ? $"'{folders.Machines}' for machines and '{sources}' for lab sources are in one another. Give each a folder of its own."
            : null;

    /// <summary>
    /// Why the rights of a folder must not become those of a lab folder, judged by its path. Null when they can. Windows and
    /// its programs would stop working without the rights that users have in their folders.
    /// </summary>
    /// <param name="ofWindows">Only in tests: the folders that belong to Windows.</param>
    public static string? FindProblem(string path, IReadOnlyCollection<string>? ofWindows = null)
    {
        if (CleanupRoots.Normalize(path) is not { } folder) return $"'{path}' is not the full path of a folder on a drive of this computer, such as D:\\{SourcesName}.";
        if (folder.Length <= 3) return "This is a whole drive. Choose a folder on it.";

        foreach (var taken in ofWindows ?? OfWindows())
        {
            if (IsIn(folder, taken) || IsIn(taken, folder)) return $"'{taken}' belongs to Windows. Choose a folder of its own.";
        }

        // A folder of a user is fine, but not all of them, or everything that one has.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length > 0 && IsIn(profile, folder) ? $"'{profile}' is in it. Choose a folder of its own." : null;
    }

    private static IReadOnlyCollection<string> OfWindows() =>
        [.. new[]
        {
            Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
        }.Select(Environment.GetFolderPath).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Whether a folder is the other one, or somewhere in it.</summary>
    private static bool IsIn(string folder, string other) =>
        folder.Equals(other, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(other.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}
