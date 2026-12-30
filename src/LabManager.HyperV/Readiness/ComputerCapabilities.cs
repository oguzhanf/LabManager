using LabManager.Core.Capabilities;
using LabManager.Core.Models;

namespace LabManager.HyperV.Readiness;

/// <summary>What Hyper-V answered when it was asked for its machines, or why it did not.</summary>
public sealed record HyperVAnswer(int Machines, int Switches, string? Error = null);

/// <summary>
/// Decides from what was found whether something works on this computer, and what to do when it does not.
/// Pure: every case can be tested without a computer that is in that state.
/// </summary>
public static class ComputerCapabilities
{
    /// <summary>Below these, a new Windows machine is unlikely to start or to be created.</summary>
    private const long LittleMemory = 4L << 30;
    private const long LittleDisk = 40L << 30;

    /// <param name="answer">Null when Hyper-V was not asked, because its service does not run.</param>
    public static CapabilityReport HyperV(ComputerFacts facts, HyperVAnswer? answer, HostSetup setup)
    {
        var evidence = new List<CapabilityEvidence>
        {
            new("Windows", facts.Windows.Length > 0 ? facts.Windows : "Not reported", Outcome(facts.EditionHasHyperV), "Win32_OperatingSystem"),
            new("Virtualization", facts.VirtualizationIsOn switch
            {
                true => "On",
                false => "Off in the firmware",
                _ => "Not reported",
            }, Outcome(facts.VirtualizationIsOn), "Win32_Processor"),
            new("Hyper-V service", facts.HyperVService switch
            {
                ServiceState.Running => "Running",
                ServiceState.Stopped => "Stopped",
                _ => "Not installed",
            }, facts.HyperVService == ServiceState.Running ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "Service vmms"),
        };

        if (facts.RestartIsPending)
            evidence.Add(new("Restart", "Windows is waiting for a restart", EvidenceOutcome.Warning, "Component Based Servicing"));

        if (answer is not null)
            evidence.Add(new("Machines and switches", answer.Error ?? $"{answer.Machines} and {answer.Switches}",
                answer.Error is null ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, @"WMI root\virtualization\v2"));

        CapabilityReport Report(ReadinessState state, string summary, SetupGoal? fix = null, string? manual = null) => new()
        {
            State = state,
            Summary = summary,
            Evidence = evidence,
            Fixes = fix is null ? [] : [setup.FixFor(fix)],
            ManualAction = manual,
        };

        return facts switch
        {
            { EditionHasHyperV: false } => Report(ReadinessState.Unsupported, "This edition of Windows does not include Hyper-V.",
                manual: "Use Windows Pro, Enterprise, Education or Windows Server."),

            { HyperVService: ServiceState.Missing, VirtualizationIsOn: false } => Report(ReadinessState.NeedsSetup,
                "Virtualization is turned off in the firmware.",
                manual: "Turn on Intel VT-x or AMD-V in the UEFI settings of this computer. After that, turn on Hyper-V here."),

            { HyperVService: ServiceState.Missing } => Report(ReadinessState.NeedsSetup, "Hyper-V is not turned on.", HostSetup.TurnOnHyperV,
                facts.RestartIsPending ? "If you have just turned it on, restart Windows and check again." : null),

            { HyperVService: ServiceState.Stopped } => Report(ReadinessState.NeedsSetup, "The Hyper-V service is stopped.", HostSetup.StartHyperV),

            _ when answer?.Error is not null => Report(ReadinessState.NeedsSetup, "Hyper-V runs, but Lab Manager cannot read it.",
                manual: "Run Lab Manager as administrator, with an account that may manage Hyper-V on this computer."),

            _ => Report(ReadinessState.Ready, $"Running, with {answer?.Machines ?? 0} machines."),
        };
    }

    public static CapabilityReport ChangeMachines(ComputerFacts facts, HostSetup setup)
    {
        var module = new CapabilityEvidence("Hyper-V module", facts.HasHyperVModule ? "Installed" : "Not installed",
            facts.HasHyperVModule ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "Windows PowerShell modules");

        return facts.HasHyperVModule
            ? CapabilityReport.Ready("Power, hardware, disks, adapters and checkpoints can be changed.", module)
            : CapabilityReport.NeedsSetup("The PowerShell module of Hyper-V is missing, so machines can only be viewed.", module)
                with { Fixes = [setup.FixFor(HostSetup.AddHyperVModule)] };
    }

    public static CapabilityReport Console(ComputerFacts facts, HostSetup setup)
    {
        var program = new CapabilityEvidence("Program", facts.HasConsole ? "Installed" : "Not installed",
            facts.HasConsole ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "vmconnect.exe");

        return facts.HasConsole
            ? CapabilityReport.Ready("The screen of a machine opens in its own window.", program)
            : CapabilityReport.NeedsSetup("The program that shows the screen of a machine is missing.", program)
                with { Fixes = [setup.FixFor(HostSetup.AddConsole)] };
    }

    /// <summary>Whether there is room for another machine, in memory and on the volume where new disks go.</summary>
    public static CapabilityReport Capacity(HyperVHostInfo host)
    {
        var folder = host.VirtualHardDiskPath.Length > 0 ? host.VirtualHardDiskPath : host.VirtualMachinePath;
        var volume = host.Volumes.FirstOrDefault(v =>
            v.Name.Length > 0 && folder.StartsWith(v.Name, StringComparison.OrdinalIgnoreCase));

        var littleMemory = host.AvailableMemoryBytes < LittleMemory;
        var littleDisk = volume is not null && volume.FreeBytes < LittleDisk;

        var evidence = new List<CapabilityEvidence>
        {
            new("Free memory", $"{Gb(host.AvailableMemoryBytes)} of {Gb(host.TotalMemoryBytes)}",
                littleMemory ? EvidenceOutcome.Warning : EvidenceOutcome.Pass, "Win32_OperatingSystem"),
            new("Folder for new disks", folder.Length > 0 ? folder : "Not reported", Source: "Hyper-V settings"),
        };
        evidence.AddRange(host.Volumes.Select(v => new CapabilityEvidence($"Free on {v.Name}", $"{Gb(v.FreeBytes)} of {Gb(v.TotalBytes)}",
            v == volume && littleDisk ? EvidenceOutcome.Warning : EvidenceOutcome.Info, "Win32_LogicalDisk")));

        var summary = (littleMemory, littleDisk) switch
        {
            (true, true) => $"Only {Gb(host.AvailableMemoryBytes)} of memory and {Gb(volume!.FreeBytes)} on {volume.Name} are free.",
            (true, false) => $"Only {Gb(host.AvailableMemoryBytes)} of memory is free. A new machine may not start.",
            (false, true) => $"Only {Gb(volume!.FreeBytes)} is free on {volume.Name}, where new disks go.",
            _ => $"{Gb(host.AvailableMemoryBytes)} of memory" + (volume is null ? " is free." : $" and {Gb(volume.FreeBytes)} on {volume.Name} are free."),
        };

        return new CapabilityReport
        {
            State = littleMemory || littleDisk ? ReadinessState.Limited : ReadinessState.Ready,
            Summary = summary,
            Evidence = evidence,
        };
    }

    /// <param name="newestVersion">The newest version that the source of modules has, or null when that is not known.</param>
    public static CapabilityReport AutomatedLab(ComputerFacts facts, string? newestVersion, HostSetup setup)
    {
        var (source, whyChoose) = setup.Modules;
        var from = whyChoose is null ? new CapabilityEvidence("Modules come from", source.Title, Source: source.Address)
            : new CapabilityEvidence("Modules come from", "Not chosen yet", EvidenceOutcome.Warning, "Settings");

        // Nothing is installed from a source that the user would not expect.
        CapabilityReport AskFirst(CapabilityReport report) => whyChoose is null ? report
            : report with { Fixes = [], ManualAction = $"{whyChoose} Choose where Lab Manager gets modules. Until then it installs none." };

        if (facts.AutomatedLabVersion is not { } installed)
        {
            var missing = new CapabilityEvidence("Module", "Not installed", EvidenceOutcome.Fail, "Windows PowerShell modules for all users");
            return AskFirst((facts.AutomatedLabInDocuments is { } copy
                ? CapabilityReport.NeedsSetup(
                    $"AutomatedLab {copy.Version} is only in your Documents folder. Lab Manager runs as administrator and does not use that copy, because every program you run can change it.",
                    missing, new CapabilityEvidence("Module in Documents", $"{copy.Version}, not used", EvidenceOutcome.Warning, copy.Folder), from)
                : CapabilityReport.NeedsSetup("AutomatedLab is not installed.", missing, from))
                with { Fixes = [setup.FixFor(HostSetup.InstallAutomatedLab)] });
        }

        var isOld = Version.TryParse(newestVersion, out var newest) && Version.TryParse(installed, out var current) && newest > current;
        CapabilityEvidence[] evidence =
        [
            new("Installed version", installed, EvidenceOutcome.Pass, facts.AutomatedLabFolder),
            new("Newest version", newestVersion ?? "Not known yet", isOld ? EvidenceOutcome.Warning : EvidenceOutcome.Info, source.Address),
            from,
            new("Windows PowerShell", facts.PowerShellVersion ?? "Not reported"),
        ];

        return AskFirst(!isOld ? CapabilityReport.Ready($"Version {installed}.", evidence)
            : CapabilityReport.Limited($"Version {installed} works. Version {newestVersion} is available{(whyChoose is null ? " and is installed when no job runs" : "")}.", evidence));
    }

    /// <summary>Whether AutomatedLab loads a lab on this computer. Without this setting it asks, and a job cannot answer.</summary>
    public static CapabilityReport LabRemoting(ComputerFacts facts, HostSetup setup)
    {
        var remoting = facts.Remoting;
        static CapabilityEvidence Fact(string label, bool isSet) => new(label, isSet ? "Yes" : "No", isSet ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "Windows registry");
        CapabilityEvidence[] evidence =
        [
            Fact("Connects to computers it cannot identify", remoting.TrustsEveryHost), Fact("Passes credentials on (CredSSP)", remoting.UsesCredSsp),
            Fact("Policies allow that", remoting.MaySendCredentials), Fact("Accepts computers without the fix for CVE-2018-0886", remoting.AcceptsUnpatched),
        ];

        return remoting.IsReady ? CapabilityReport.Ready("AutomatedLab can connect to the machines of a lab.", evidence)
            : remoting.IsRefusedByPolicy ? CapabilityReport.NeedsSetup("Group Policy does not let AutomatedLab connect to lab machines from this computer.", evidence)
                with { ManualAction = "Ask whoever manages this computer to allow CredSSP and every trusted host for the WinRM client." }
            : CapabilityReport.NeedsSetup("AutomatedLab cannot connect to lab machines from this computer yet, so no job can work on a lab.", evidence)
                with { Fixes = [setup.FixFor(HostSetup.AllowLabRemoting)] };
    }

    public static CapabilityReport Ssh(ComputerFacts facts, bool hasKey, HostSetup setup)
    {
        CapabilityEvidence[] evidence =
        [
            new("OpenSSH client", facts.HasSshClient ? "Installed" : "Not installed",
                facts.HasSshClient ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "ssh.exe"),
            new("Key of Lab Manager", hasKey ? "Created" : "Not created yet. It is created when OpenSSH is first turned on in a guest."),
        ];

        return facts.HasSshClient
            ? CapabilityReport.Ready(hasKey ? "Lab Manager can connect to guests that have its key." : "Turn on OpenSSH in a guest to connect to it.", evidence)
            : CapabilityReport.NeedsSetup("The OpenSSH client of Windows is missing.", evidence)
                with { Fixes = [setup.FixFor(HostSetup.AddSshClient)] };
    }

    /// <summary>The drive to create the lab sources folder on: the one with the most free space, or null when none has enough.</summary>
    public static string? DriveForLabSources(IEnumerable<HostVolume> volumes) =>
        volumes.Where(v => v.FreeBytes >= LittleDisk && v.Name.Length >= 1 && char.IsAsciiLetter(v.Name[0]))
            .OrderByDescending(v => v.FreeBytes)
            .Select(v => v.Name[..1].ToUpperInvariant())
            .FirstOrDefault();

    private static EvidenceOutcome Outcome(bool? found) => found switch
    {
        true => EvidenceOutcome.Pass,
        false => EvidenceOutcome.Fail,
        _ => EvidenceOutcome.Info,
    };

    private static string Gb(long bytes) =>
        bytes >= 1L << 40 ? $"{bytes / (double)(1L << 40):0.0} TB" : $"{bytes / (1L << 30)} GB";
}
