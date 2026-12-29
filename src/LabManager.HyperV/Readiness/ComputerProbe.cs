using System.Management;
using System.Security.Principal;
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

    /// <summary>The newest installed version of the AutomatedLab module, or null when there is none.</summary>
    public string? AutomatedLabVersion { get; init; }

    public string? AutomatedLabFolder { get; init; }
    public bool IsElevated { get; init; }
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
        var (labVersion, labFolder) = FindModule("AutomatedLab");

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
            HasHyperVModule = Directory.Exists(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules\Hyper-V")),
            HasConsole = File.Exists(Path.Combine(Environment.SystemDirectory, "vmconnect.exe")),
            HasSshClient = File.Exists(Guest.SshLauncher.SshPath),
            PowerShellVersion = Value(@"SOFTWARE\Microsoft\PowerShell\3\PowerShellEngine", "PowerShellVersion"),
            AutomatedLabVersion = labVersion,
            AutomatedLabFolder = labFolder,
            IsElevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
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

    /// <summary>Looks in the folder where Windows PowerShell finds modules for all users.</summary>
    private static (string? Version, string? Folder) FindModule(string name)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsPowerShell", "Modules", name);
        if (!Directory.Exists(root)) return (null, null);

        var newest = Directory.EnumerateDirectories(root)
            .Select(folder => (Folder: folder, Version: Version.TryParse(Path.GetFileName(folder), out var v) ? v : null))
            .Where(m => m.Version is not null)
            .OrderByDescending(m => m.Version)
            .FirstOrDefault();
        return (newest.Version?.ToString(), newest.Folder);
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
