using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LabManager.Core.PowerShell;

/// <summary>An installed version of a PowerShell module.</summary>
public sealed record InstalledModule(Version Version, string Folder);

/// <summary>
/// The folders where Windows PowerShell looks for modules when the app starts it: those of Windows and of Program Files,
/// which only administrators can change. By itself it also looks in the user's Documents folder, and there first. The app
/// runs as administrator, so a module that any program of the user puts there would get these rights.
/// </summary>
public static partial class ModuleFolders
{
    private const string Variable = "PSModulePath";

    public static string Windows { get; } = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");

    /// <summary>Where modules are installed for all users.</summary>
    public static string AllUsers { get; } = Below(Environment.SpecialFolder.ProgramFiles);

    /// <summary>Where modules are installed for this user only. Read to explain why the app does not use one, never to load it.</summary>
    public static string ThisUser { get; } = Below(Environment.SpecialFolder.MyDocuments);

    /// <summary>All that the app uses. Windows comes first, so nothing takes the place of a module of Windows.</summary>
    public static IReadOnlyList<string> Trusted { get; } = [Windows, AllUsers];

    /// <summary>Lets a process of Windows PowerShell use only <see cref="Trusted"/>. So do the processes that it starts.</summary>
    public static void Restrict(ProcessStartInfo start) => start.Environment[Variable] = ValueFor(
        Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.Machine), Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.User));

    /// <summary>
    /// The value for the process. Windows PowerShell looks at it again for every runspace, and keeps it unless it is the same
    /// as the setting of the computer or of the user. That it takes for its default, and puts the user's folder in front. A
    /// separator at the end makes the value different.
    /// </summary>
    public static string ValueFor(string? computer, string? user)
    {
        var defaults = new[] { computer, user, $"{user};{computer}" }.Select(d => Environment.ExpandEnvironmentVariables(d ?? "")).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var value = string.Join(';', Trusted);
        while (defaults.Contains(value)) value += ';';
        return value;
    }

    /// <summary>The newest version that the app can use, or null. Asking PowerShell instead takes seconds.</summary>
    public static InstalledModule? Find(string name) => FindIn(name, Trusted);

    public static InstalledModule? FindIn(string name, IEnumerable<string> folders)
    {
        var modules = folders.Select(folder => Path.Combine(folder, name)).Where(Directory.Exists).ToList();

        return modules.SelectMany(Directory.EnumerateDirectories)
            .Select(folder => (Folder: folder, Version: Version.TryParse(Path.GetFileName(folder), out var version) ? version : null))
            .Concat(modules.Select(folder => (Folder: folder, Version: ReadVersion(Path.Combine(folder, name + ".psd1")))))
            .Where(found => found.Version is not null).OrderByDescending(found => found.Version)
            .Select(found => new InstalledModule(found.Version!, found.Folder)).FirstOrDefault();
    }

    /// <summary>A module that somebody copied to its place has no folder for the version. Its manifest has the number.</summary>
    private static Version? ReadVersion(string manifest) =>
        File.Exists(manifest) && Version.TryParse(ModuleVersion().Match(File.ReadAllText(manifest)).Groups[1].Value, out var version) ? version : null;

    [GeneratedRegex("""^\s*ModuleVersion\s*=\s*['"]([\d.]+)['"]""", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex ModuleVersion();

    private static string Below(Environment.SpecialFolder folder) =>
        Path.Combine(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify), @"WindowsPowerShell\Modules");
}
