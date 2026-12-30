using LabManager.Core.Builder;

namespace LabManager.Azure.Labs;

/// <summary>A PowerShell module that AutomatedLab needs for labs in Azure.</summary>
/// <param name="Needed">The lowest version AutomatedLab accepts.</param>
/// <param name="Installed">The newest version Windows PowerShell finds, or null when it finds none.</param>
public sealed record AzureModule(string Name, Version Needed, Version? Installed)
{
    public bool IsReady => Installed >= Needed;
}

/// <summary>Finds the modules AutomatedLab needs on this computer. Changes nothing.</summary>
public static class AzureModules
{
    public static IReadOnlyList<AzureModule> Find() => FindIn(Folders());

    /// <summary>Every folder where Windows PowerShell looks for modules when this user starts it.</summary>
    private static IEnumerable<string> Folders()
    {
        static string Of(Environment.SpecialFolder folder) => Path.Combine(Environment.GetFolderPath(folder), "WindowsPowerShell", "Modules");
        static IEnumerable<string> Named(EnvironmentVariableTarget target) => (Environment.GetEnvironmentVariable("PSModulePath", target) ?? "").Split(Path.PathSeparator);

        return new[] { Of(Environment.SpecialFolder.MyDocuments), Of(Environment.SpecialFolder.ProgramFiles) }
            .Concat(Named(EnvironmentVariableTarget.User)).Concat(Named(EnvironmentVariableTarget.Machine))
            .Select(f => Environment.ExpandEnvironmentVariables(f.Trim())).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A module has a folder for each of its versions. Asking PowerShell instead takes many seconds.</summary>
    internal static IReadOnlyList<AzureModule> FindIn(IEnumerable<string> folders)
    {
        var all = folders.ToList();
        return [.. AzureLabModules.Needed.Select(m => new AzureModule(m.Name, Version.Parse(m.Version), all.Select(f => Path.Combine(f, m.Name)).Where(Directory.Exists)
            .SelectMany(Directory.EnumerateDirectories).Select(v => Version.TryParse(Path.GetFileName(v), out var version) ? version : null).Max()))];
    }
}
