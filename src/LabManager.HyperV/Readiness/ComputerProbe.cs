using System.Management;
using System.Security.Principal;
using LabManager.Core.PowerShell;
using Microsoft.Win32;

namespace LabManager.HyperV.Readiness;

public enum ServiceState
{
    Missing,
    Stopped,
    Running,
}

/// <summary>What was found on this computer. Null means that it could not be read, never a guess.</summary>
public sealed record ComputerFacts
{
    /// <summary>"Microsoft Windows 11 Enterprise, build 26100".</summary>
    public string Windows { get; init; } = "";

    /// <summary>False on the Home editions, which do not have Hyper-V.</summary>
    public bool? EditionHasHyperV { get; init; }

    /// <summary>Whether virtualization is on in the processor and the firmware.</summary>
    public bool? VirtualizationIsOn { get; init; }

    /// <summary>Windows has to restart before a change to its features takes effect.</summary>
    public bool RestartIsPending { get; init; }

    public ServiceState HyperVService { get; init; }
    public bool HasHyperVModule { get; init; }

    /// <summary>vmconnect.exe, which shows the screen of a machine.</summary>
    public bool HasConsole { get; init; }

    public bool HasSshClient { get; init; }
    public string? PowerShellVersion { get; init; }

    /// <summary>The newest version of AutomatedLab that is installed for all users, or null when there is none.</summary>
    public string? AutomatedLabVersion { get; init; }

    public string? AutomatedLabFolder { get; init; }

    /// <summary>The newest version in the user's Documents folder, which the app does not use. See <see cref="ModuleFolders"/>.</summary>
    public InstalledModule? AutomatedLabInDocuments { get; init; }

    public RemotingFacts Remoting { get; init; } = new();
    public bool IsElevated { get; init; }
}

/// <summary>
/// What AutomatedLab needs before it loads a lab: Windows PowerShell on this computer may then send credentials to every
/// other one.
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

    /// <summary>Group Policy sets the first or the second to something else, so it cannot be changed here.</summary>
    public bool IsRefusedByPolicy { get; init; }

    public bool IsReady => TrustsEveryHost && UsesCredSsp && MaySendCredentials && AcceptsUnpatched;
}

/// <summary>Reads the facts that the capability checks judge. Replaceable, for tests and sample data.</summary>
public interface IComputerProbe
{
    ComputerFacts Read();
}

/// <summary>Reads this computer. Changes nothing, and needs no administrator rights.</summary>
public sealed class ComputerProbe : IComputerProbe
{
    /// <summary>Windows Home and its variants: Core N, Core Country Specific, Core Single Language, Core.</summary>
    private static readonly HashSet<uint> HomeEditions = [98, 99, 100, 101];

    public ComputerFacts Read()
    {
        var system = First("SELECT HypervisorPresent FROM Win32_ComputerSystem");
        var windows = First("SELECT Caption, BuildNumber, OperatingSystemSKU FROM Win32_OperatingSystem");
        var service = First("SELECT State FROM Win32_Service WHERE Name='vmms'");
        var automatedLab = ModuleFolders.Find("AutomatedLab");

        return new ComputerFacts
        {
            Windows = windows is null ? "" : $"{windows["Caption"]}, build {windows["BuildNumber"]}".Trim(),
            EditionHasHyperV = windows?["OperatingSystemSKU"] is uint sku ? !HomeEditions.Contains(sku) : null,

            // A processor hides its virtualization features from a system that already runs on a hypervisor.
            VirtualizationIsOn = system?["HypervisorPresent"] is true
                ? true
                : First("SELECT VirtualizationFirmwareEnabled FROM Win32_Processor")?["VirtualizationFirmwareEnabled"] as bool?,

            RestartIsPending = KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"),
            HyperVService = service is null ? ServiceState.Missing
                : service["State"] as string == "Running" ? ServiceState.Running
                : ServiceState.Stopped,
            HasHyperVModule = Directory.Exists(Path.Combine(ModuleFolders.Windows, "Hyper-V")),
            HasConsole = File.Exists(Path.Combine(Environment.SystemDirectory, "vmconnect.exe")),
            HasSshClient = File.Exists(Guest.SshLauncher.SshPath),
            PowerShellVersion = Value(@"SOFTWARE\Microsoft\PowerShell\3\PowerShellEngine", "PowerShellVersion"),
            AutomatedLabVersion = automatedLab?.Version.ToString(),
            AutomatedLabFolder = automatedLab?.Folder,
            AutomatedLabInDocuments = ModuleFolders.FindIn("AutomatedLab", [ModuleFolders.ThisUser]),
            Remoting = FindRemoting((key, name) =>
            {
                using var opened = Registry.LocalMachine.OpenSubKey(key);
                return opened?.GetValue(name);
            }),
            IsElevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
        };
    }

    /// <summary>
    /// The values that Test-LabHostRemoting and Import-Lab of AutomatedLab 5.60 look at. Those start the WinRM service,
    /// which a check must not do.
    /// </summary>
    /// <param name="value">Reads a value below HKEY_LOCAL_MACHINE, from its key and name.</param>
    internal static RemotingFacts FindRemoting(Func<string, string, object?> value)
    {
        const string winRm = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WSMAN\Client";
        const string winRmPolicy = @"SOFTWARE\Policies\Microsoft\Windows\WinRM\Client";
        const string delegation = @"SOFTWARE\Policies\Microsoft\Windows\CredentialsDelegation";
        const string credSsp = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System\CredSSP\Parameters";

        // A policy comes before what is set on the computer.
        var hosts = value(winRmPolicy, "TrustedHosts") is 1 ? value(winRmPolicy, "TrustedHostsList") as string ?? "" : null;
        var passesOn = value(winRmPolicy, "AllowCredSSP") as int?;

        // The first computer in the list of a policy, which is all that AutomatedLab reads.
        bool MaySend(string policy, string all) => value($@"{delegation}\{policy}", "1") is string first && (first == "*" || first.Equals(all, StringComparison.OrdinalIgnoreCase));

        return new RemotingFacts
        {
            TrustsEveryHost = (hosts ?? value(winRm, "trusted_hosts") as string) == "*",
            UsesCredSsp = (passesOn ?? value(winRm, "auth_credssp")) is 1,
            MaySendCredentials = MaySend("AllowFreshCredentials", "WSMAN/*") && MaySend("AllowFreshCredentialsWhenNTLMOnly", "WSMAN/*")
                && MaySend("AllowSavedCredentials", "TERMSRV/*") && MaySend("AllowSavedCredentialsWhenNTLMOnly", "TERMSRV/*"),
            AcceptsUnpatched = value(credSsp, "AllowEncryptionOracle") is 2,
            IsRefusedByPolicy = hosts is not (null or "*") || passesOn is not (null or 1),
        };
    }

    private static ManagementBaseObject? First(string query)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\cimv2"), new ObjectQuery(query));
            return searcher.Get().Cast<ManagementBaseObject>().FirstOrDefault();
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static bool KeyExists(string key)
    {
        using var opened = Registry.LocalMachine.OpenSubKey(key);
        return opened is not null;
    }

    private static string? Value(string key, string name)
    {
        using var opened = Registry.LocalMachine.OpenSubKey(key);
        return opened?.GetValue(name) as string;
    }
}
