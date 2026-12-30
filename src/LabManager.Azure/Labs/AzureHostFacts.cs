using System.Runtime.Versioning;
using LabManager.Core.Builder;
using Microsoft.Win32;

namespace LabManager.Azure.Labs;

/// <summary>A PowerShell module that AutomatedLab needs for labs in Azure.</summary>
/// <param name="Needed">The lowest version AutomatedLab accepts.</param>
/// <param name="Installed">The newest version Windows PowerShell finds, or null when it finds none.</param>
public sealed record AzureModule(string Name, Version Needed, Version? Installed)
{
    public bool IsReady => Installed >= Needed;
}

/// <summary>
/// What AutomatedLab changes on this computer before it connects to machines: Windows PowerShell may then send credentials
/// to every computer.
/// </summary>
public sealed record RemotingFacts
{
    /// <summary>WinRM connects to computers it cannot identify.</summary>
    public bool TrustsEveryHost { get; init; }

    /// <summary>CredSSP is on, which passes credentials on to the other computer.</summary>
    public bool UsesCredSsp { get; init; }

    /// <summary>Policies let CredSSP send new and saved credentials.</summary>
    public bool MaySendCredentials { get; init; }

    public bool IsReady => TrustsEveryHost && UsesCredSsp && MaySendCredentials;
}

/// <summary>What this computer has for labs in Azure. Reading it changes nothing.</summary>
public sealed record AzureHostFacts
{
    public IReadOnlyList<AzureModule> Modules { get; init; } = [];
    public RemotingFacts Remoting { get; init; } = new();

    [SupportedOSPlatform("windows")]
    public static AzureHostFacts Read() => new() { Modules = FindModules(ModuleFolders()), Remoting = ReadRemoting() };

    /// <summary>Every folder where Windows PowerShell looks for modules when this user starts it.</summary>
    private static IEnumerable<string> ModuleFolders()
    {
        static string Of(Environment.SpecialFolder folder) => Path.Combine(Environment.GetFolderPath(folder), "WindowsPowerShell", "Modules");
        static IEnumerable<string> Named(EnvironmentVariableTarget target) => (Environment.GetEnvironmentVariable("PSModulePath", target) ?? "").Split(Path.PathSeparator);

        return new[] { Of(Environment.SpecialFolder.MyDocuments), Of(Environment.SpecialFolder.ProgramFiles) }
            .Concat(Named(EnvironmentVariableTarget.User)).Concat(Named(EnvironmentVariableTarget.Machine))
            .Select(f => Environment.ExpandEnvironmentVariables(f.Trim())).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A module has a folder for each of its versions. Asking PowerShell instead takes many seconds.</summary>
    internal static IReadOnlyList<AzureModule> FindModules(IEnumerable<string> folders)
    {
        var all = folders.ToList();
        return [.. AzureLabModules.Needed.Select(m => new AzureModule(m.Name, Version.Parse(m.Version), all.Select(f => Path.Combine(f, m.Name)).Where(Directory.Exists)
            .SelectMany(Directory.EnumerateDirectories).Select(v => Version.TryParse(Path.GetFileName(v), out var version) ? version : null).Max()))];
    }

    /// <summary>
    /// AutomatedLab's own test starts the WinRM service, which a check must not do. These are the values behind it.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static RemotingFacts ReadRemoting()
    {
        const string winRm = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WSMAN\Client";
        const string delegation = @"SOFTWARE\Policies\Microsoft\Windows\CredentialsDelegation";

        static object? Value(string key, string name)
        {
            using var opened = Registry.LocalMachine.OpenSubKey(key);
            return opened?.GetValue(name);
        }

        string[] policies = ["AllowFreshCredentials", "AllowFreshCredentialsWhenNTLMOnly", "AllowSavedCredentials", "AllowSavedCredentialsWhenNTLMOnly"];
        return new RemotingFacts
        {
            TrustsEveryHost = (Value(winRm, "trusted_hosts") as string)?.Split(',').Any(h => h.Trim() == "*") == true,
            UsesCredSsp = Value(winRm, "auth_credssp") is 1,
            MaySendCredentials = policies.All(p => Value(delegation, p) is 1),
        };
    }
}
