using System.Diagnostics;

namespace LabManager.Core.PowerShell;

/// <summary>
/// The user profile of the PowerShell processes that the app starts. AutomatedLab and the modules that it uses read, write
/// and delete files in the profile, load programs from it, and keep a log there that can have passwords of labs in it. In
/// the profile of the user, every program of his could read and change all that. So these processes work in a folder below
/// the state folder, which stays from one start to the next.
/// </summary>
public static class WorkProfile
{
    /// <summary>The folder, below the state folder. The check at the start of the app covers what is in it.</summary>
    public const string FolderName = "Home";

    private const string Local = @"AppData\Local", Roaming = @"AppData\Roaming";

    private static volatile string? _folder;

    /// <summary>The folders that have to exist. Windows does not name one of a profile that is missing.</summary>
    public static IReadOnlyList<string> FoldersIn(string profile) =>
        [profile, Path.Combine(profile, "AppData"), Path.Combine(profile, Local), Path.Combine(profile, Roaming)];

    /// <summary>From now on, <see cref="Apply(ProcessStartInfo)"/> gives this profile. Before, a process gets the one of the user.</summary>
    public static void Use(string folder) => _folder = folder;

    /// <summary>For every process of Windows PowerShell: this profile, and the modules of <see cref="ModuleFolders"/>.</summary>
    public static void Apply(ProcessStartInfo start)
    {
        if (_folder is { } folder) Apply(start, folder);
        ModuleFolders.Restrict(start);
    }

    /// <summary>Makes a folder the profile of a process.</summary>
    public static void Apply(ProcessStartInfo start, string folder)
    {
        var environment = start.Environment;
        environment["USERPROFILE"] = folder;
        (environment["HOMEDRIVE"], environment["HOMEPATH"]) = (folder[..2], folder[2..]); // PowerShell takes $HOME from these
        environment["LOCALAPPDATA"] = Path.Combine(folder, Local);
        environment["APPDATA"] = Path.Combine(folder, Roaming);
    }
}
