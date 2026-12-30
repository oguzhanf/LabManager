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

    /// <summary>Policies let CredSSP send new and saved credentials to every computer.</summary>
    public bool MaySendCredentials { get; init; }

    /// <summary>CredSSP also talks to computers that never got the fix for CVE-2018-0886.</summary>
    public bool AcceptsUnpatched { get; init; }

    public bool IsReady => TrustsEveryHost && UsesCredSsp && MaySendCredentials && AcceptsUnpatched;
}

/// <summary>What this computer has for labs in Azure. Reading it changes nothing.</summary>
public sealed record AzureHostFacts
{
    public IReadOnlyList<AzureModule> Modules { get; init; } = [];
    public RemotingFacts Remoting { get; init; } = new();

    [SupportedOSPlatform("windows")]
    public static AzureHostFacts Read() => new()
    {
        Modules = FindModules(ModuleFolders()),
        Remoting = FindRemoting((key, name) =>
        {
            using var opened = Registry.LocalMachine.OpenSubKey(key);
            return opened?.GetValue(name);
        }),
    };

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
    /// The values that Test-LabHostRemoting of AutomatedLab 5.60 looks at. That test starts the WinRM service, which a
    /// check must not do.
    /// </summary>
    /// <param name="value">Reads a value below HKEY_LOCAL_MACHINE, from its key and name.</param>
    internal static RemotingFacts FindRemoting(Func<string, string, object?> value)
    {
        const string winRm = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WSMAN\Client";
        const string delegation = @"SOFTWARE\Policies\Microsoft\Windows\CredentialsDelegation";
        const string credSsp = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System\CredSSP\Parameters";

        bool MaySend(string policy, string all) => value($@"{delegation}\{policy}", "1") is string first && (first == "*" || first.Equals(all, StringComparison.OrdinalIgnoreCase));
        return new RemotingFacts
        {
            TrustsEveryHost = (value(winRm, "trusted_hosts") as string)?.Split(',').Any(h => h.Trim() == "*") == true,
            UsesCredSsp = value(winRm, "auth_credssp") is 1,
            MaySendCredentials = MaySend("AllowFreshCredentials", "WSMAN/*") && MaySend("AllowFreshCredentialsWhenNTLMOnly", "WSMAN/*")
                && MaySend("AllowSavedCredentials", "TERMSRV/*") && MaySend("AllowSavedCredentialsWhenNTLMOnly", "TERMSRV/*"),
            AcceptsUnpatched = value(credSsp, "AllowEncryptionOracle") is 2,
        };
    }
}
