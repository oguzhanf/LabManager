using LabManager.Core.PowerShell;
using LabManager.Core.Storage;

namespace LabManager.Automation;

/// <param name="What">As in "could change the access levels".</param>
public sealed record SettingFile(string What, string Path);

/// <summary>
/// The settings in the state folder that decide what may run, and whom the app believes. Whoever could change one of these
/// files may have done so, and the old content does not come back when he loses the right. So the file is set aside then.
/// That counts for the user himself and for other administrators as well: their programs run without administrator rights.
///
/// The same goes for the profile of the jobs, from which PowerShell loads programs as administrator. It is made again.
///
/// Everything else in the folder only loses these rights. Jobs, conversations and logs decide nothing.
/// </summary>
internal static class DecisiveSettings
{
    /// <param name="Folder">Below the state folder. "*" stands for every folder there.</param>
    /// <param name="Files">They only count together: a server says nothing without the addresses that it may name.</param>
    private sealed record Setting(string What, string Folder, params string[] Files);

    private static readonly Setting[] All =
    [
        new("the access levels", "", SecureAccessLevelStore.FileName),
        new("the source of PowerShell modules", "", SecureModuleSourceStore.FileName),
        new("the lab folders", "", LabFolderStore.FileName),
        new("the server of the assistant", @"Users\*", AssistantFiles.Settings, AssistantFiles.Pin),
        new("the pinned SSH host keys", "ssh", "host_pins.json", "known_hosts"), // SshKeyStore in the HyperV project
    ];

    /// <summary>Those that are there. A link is none: it is set aside in any case.</summary>
    public static IReadOnlyList<SettingFile> FindIn(string root)
    {
        try
        {
            return [.. All.SelectMany(setting => FindFolders(root, setting.Folder)
                .SelectMany(folder => setting.Files.Select(name => new SettingFile(setting.What, Path.Combine(folder.FullName, name))))
                .Where(file => Path.Exists(file.Path)))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; } // the whole folder is set aside then
    }

    private static List<DirectoryInfo> FindFolders(string root, string below)
    {
        static bool IsReal(DirectoryInfo folder) => folder.Exists && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint);

        List<DirectoryInfo> found = [.. new[] { new DirectoryInfo(root) }.Where(IsReal)];
        foreach (var part in below.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            found = [.. found.SelectMany(folder => part == "*" ? folder.EnumerateDirectories() : [new DirectoryInfo(Path.Combine(folder.FullName, part))]).Where(IsReal)];
        return found;
    }

    /// <summary>The files that somebody could change, and those that say nothing without them.</summary>
    public static IReadOnlyList<string> FindOpen(IEnumerable<SettingFile> files, Func<string, bool> couldOthersChange) =>
        [.. files.GroupBy(file => (file.What, Path.GetDirectoryName(file.Path))).Where(together => together.Any(file => couldOthersChange(file.Path))).SelectMany(together => together.Select(file => file.Path))];

    /// <summary>The profile of the jobs, when somebody could change something in it. Null otherwise.</summary>
    public static string? FindOpenProfile(string root, Func<string, bool> couldOthersChange)
    {
        var profile = Path.Combine(root, WorkProfile.FolderName);
        var items = new Stack<string>(Path.Exists(profile) ? [profile] : []);
        while (items.TryPop(out var item))
        {
            if (couldOthersChange(item)) return profile; // so is a link, which is not followed
            try { foreach (var found in Directory.Exists(item) ? Directory.EnumerateFileSystemEntries(item) : []) items.Push(found); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Path.Exists(item) ? profile : null; }
        }

        return null;
    }
}
