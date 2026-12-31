using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LabManager.Core.PowerShell;

/// <summary>
/// The surroundings of a PowerShell process that installs modules. The commands for that read their sources, their settings
/// and even programs from the profile of the user, unpack into it, and start what the environment names. Every program of
/// the user can change all of this. So the process gets a new, empty profile, and nothing from the environment of the user.
/// </summary>
public static class CleanProfile
{
    /// <summary>The folder for these profiles, below the state folder. What is in it is never read again.</summary>
    public const string FolderName = "Profiles";

    /// <summary>In the same folder, the temporary files of everything that needs no profile of its own.</summary>
    public const string TemporaryFolderName = "Temp";

    /// <summary>
    /// Has to run in the process before the first of these commands. Two things do not follow the environment: Windows
    /// can keep the folder for local data somewhere else, and the registry can name programs that PackageManagement loads.
    /// </summary>
    public const string Check = """
        if ([Environment]::GetFolderPath('LocalApplicationData') -ne $env:LOCALAPPDATA) {
            throw 'Nothing was installed. Windows keeps the local application data of this user in a folder of its own (registry key HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders), and PowerShell would load programs from there.'
        }
        $providers = Get-Item -LiteralPath 'HKCU:\SOFTWARE\Microsoft\PackageManagement' -ErrorAction SilentlyContinue
        if ($providers -and $providers.ValueCount) {
            throw 'Nothing was installed. PowerShell would load the programs that are named in the registry key HKEY_CURRENT_USER\SOFTWARE\Microsoft\PackageManagement, and every program of this user can add some. Delete the values of this key, then try again.'
        }
        """;

    /// <param name="folder">New and empty, and only administrators can change it.</param>
    public static void Apply(ProcessStartInfo start, string folder)
    {
        // Windows looks for the first of them exactly there.
        var (local, roaming, temporary) = (Path.Combine(folder, @"AppData\Local"), Path.Combine(folder, @"AppData\Roaming"), Path.Combine(folder, "Temp"));
        foreach (var path in new[] { local, roaming, temporary }) Directory.CreateDirectory(path);

        // Asked from Windows, because the user can also change the variables with these names.
        static string Find(Environment.SpecialFolder known) => Environment.GetFolderPath(known);
        var (windows, system, programs, data) = (Find(Environment.SpecialFolder.Windows), Environment.SystemDirectory, Find(Environment.SpecialFolder.ProgramFiles), Find(Environment.SpecialFolder.CommonApplicationData));

        var environment = start.Environment;
        environment.Clear();
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["SystemRoot"] = windows, ["windir"] = windows, ["SystemDrive"] = Path.GetPathRoot(windows)!.TrimEnd('\\'), ["OS"] = "Windows_NT",
            ["ComSpec"] = Path.Combine(system, "cmd.exe"), ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            ["PATH"] = string.Join(';', system, windows, Path.Combine(system, "Wbem"), Path.Combine(system, @"WindowsPowerShell\v1.0")),
            ["PROCESSOR_ARCHITECTURE"] = RuntimeInformation.OSArchitecture == Architecture.X64 ? "AMD64" : $"{RuntimeInformation.OSArchitecture}".ToUpperInvariant(),
            ["NUMBER_OF_PROCESSORS"] = $"{Environment.ProcessorCount}",
            ["ProgramData"] = data, ["ALLUSERSPROFILE"] = data, ["ProgramFiles"] = programs, ["ProgramW6432"] = programs,
            ["ProgramFiles(x86)"] = Find(Environment.SpecialFolder.ProgramFilesX86),
            ["CommonProgramFiles"] = Find(Environment.SpecialFolder.CommonProgramFiles), ["CommonProgramFiles(x86)"] = Find(Environment.SpecialFolder.CommonProgramFilesX86),
            ["COMPUTERNAME"] = Environment.MachineName, ["USERNAME"] = Environment.UserName, ["USERDOMAIN"] = Environment.UserDomainName,

            // PowerShell takes $HOME from the second and third.
            ["USERPROFILE"] = folder, ["HOMEDRIVE"] = folder[..2], ["HOMEPATH"] = folder[2..],
            ["LOCALAPPDATA"] = local, ["APPDATA"] = roaming, ["TEMP"] = temporary, ["TMP"] = temporary,
        }) environment[name] = value;

        ModuleFolders.Restrict(start);
        start.WorkingDirectory = folder;
    }
}
