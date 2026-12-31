using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using LabManager.App.Features;
using LabManager.App.SampleData;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.PowerShell;
using LabManager.Core.Storage;
using LabManager.HyperV;
using LabManager.HyperV.Folders;
using LabManager.HyperV.Guest;
using LabManager.HyperV.Readiness;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace LabManager.App.Services;

/// <summary>
/// The backend of a build with -p:SampleData=true: made-up labs, nothing real behind them, and every change
/// refused. Compiled instead of Services/Backend.cs.
///
/// Command line: <c>--page LabDetail --param lab1 --theme dark --size 1500x960</c>. With <c>--background</c> and a
/// process id the window cannot be seen: tools/sample-screenshots.ps1 uses that.
/// </summary>
internal static class Backend
{
    public static bool IsSample => true;

    /// <summary>What every change says instead of doing something.</summary>
    public const string Refusal = "This build shows sample data, so nothing was started or changed.";

    /// <summary>
    /// A path without a user name in it, because pages show it and screenshots are published. Emptied at every start.
    /// With <c>--instance</c> it is a folder of its own, so that sample builds of several checkouts can run at the
    /// same time.
    /// </summary>
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments),
        "LabManager.Sample" + (Argument("--instance") is { } name && name.All(char.IsAsciiLetterOrDigit) ? $"-{name}" : ""));

    public static string StateDirectory { get; } = Path.Combine(Root, "State");

    public static string UserDirectory { get; } = Path.Combine(Root, "User");

    public static IUserFiles UserFiles { get; } = new PlainFiles();

    public static string LogDirectory => UserDirectory;

    /// <summary>Beside the app, as usual.</summary>
    public static string? BrowserDirectory => null;

    public static IAccessLevelStore AccessLevels { get; } = new MemoryLevels();

    /// <summary>In a folder that does not exist, so nothing on this machine is watched or opened.</summary>
    public static ILabStore LabStore { get; } = new SampleLabs(@"C:\Labs\Definitions");

    public static IHyperVInventory HyperVInventory { get; } = new SampleHyperV();

    public static IHyperVProcessRunner HyperVRunner { get; } = new SampleHyperVRunner();

    public static IModuleSourceStore ModuleSourceStore { get; } = new MemoryModuleSource();

    /// <summary>With "Settings:no-gallery" as the page, Settings shows what it says when the user has to choose first.</summary>
    public static RegisteredSources ReadRegisteredSources() =>
        new(Argument("--param") == "no-gallery", [new ModuleSource("Contoso", "https://modules.contoso.com/nuget/powershell")]);

    public static ModuleInstaller Modules { get; } = CreateModuleInstaller();

    public static ModuleInstaller CreateModuleInstaller(string? folder = null) => new(new SampleModules(), folder ?? Path.Combine(Root, "Modules"));

    public static IComputerProbe Computer { get; } = new SampleComputer();

    public static GuestAccessService CreateGuestAccess(Func<string, GuestOrigin?> originOf, IAccessPolicy access) =>
        SampleGuests.Create(originOf, access);

    public static Task<CleanupInventory> LoadCleanupInventoryAsync(CancellationToken cancellationToken) =>
        Task.FromResult(SampleCleanup.Load());

    public static HttpMessageHandler CreateAssistantHandler() => new SampleAssistant();

    public static Func<string, object?>? WorkerAnswers { get; } = SampleWorker.Answer;

    public static (string Tag, object? Parameter)? StartPage =>
        Argument("--page") is { } tag ? (tag, Argument("--param")) : null;

    public static ApplicationTheme? Theme => Argument("--theme")?.ToLowerInvariant() switch
    {
        "dark" => ApplicationTheme.Dark,
        "light" => ApplicationTheme.Light,
        _ => null,
    };

    public static IReadOnlyList<FeatureModule> ExtraFeatures { get; } = [new GalleryFeature()];

    public static void Open(Window window)
    {
        if (Argument("--background") is { } caller) OpenInBackground(window, int.Parse(caller));
        else window.Activate();

        if (Argument("--size")?.Split('x') is [var width, var height])
        {
            // Asked from Windows: the page of a window that was not activated does not know its scale yet.
            var scale = GetDpiForWindow(WindowNative.GetWindowHandle(window)) / 96.0;
            window.AppWindow.ResizeClient(new((int)(int.Parse(width) * scale), (int)(int.Parse(height) * scale)));
        }

        SampleScreenshots.Watch(window);
    }

    /// <summary>
    /// For pictures: whoever works on this computer is not interrupted. The window never becomes the active one, is
    /// not in the taskbar, and is so far away that it stays out of sight when the displays change.
    /// </summary>
    /// <param name="caller">The process that wants the pictures. The app ends with it, because nobody can see this window and close it.</param>
    private static void OpenInBackground(Window window, int caller)
    {
        _ = EndWithAsync(Process.GetProcessById(caller));

        const int extendedStyle = -20, toolWindow = 0x80, noActivate = 0x0800_0000;
        var handle = WindowNative.GetWindowHandle(window);

        // Not AppWindow.IsShownInSwitchers, which fails where no Explorer runs.
        SetWindowLongPtr(handle, extendedStyle, GetWindowLongPtr(handle, extendedStyle) | toolWindow | noActivate);

        // A dialog takes the focus when it opens, and with it its window. A window that is disabled refuses.
        EnableWindow(handle, false);

        window.AppWindow.Move(new(-30_000, -30_000));
        window.AppWindow.Show(activateWindow: false);
    }

    private static async Task EndWithAsync(Process caller)
    {
        await caller.WaitForExitAsync().ConfigureAwait(false);
        Environment.Exit(0);
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(nint window, bool isEnabled);

    public static SecureStateRoot.EnsureResult PrepareState()
    {
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        Directory.CreateDirectory(UserDirectory);
        SampleJobs.Write(Path.Combine(StateDirectory, "Jobs"));
        SampleWorker.WriteIsoCache();
        SampleCleanup.WriteFiles();
        SampleAssistant.WriteFiles();
        SampleModules.WriteFolders(Path.Combine(Root, "Modules"));

        return new SecureStateRoot.EnsureResult(StateDirectory, quarantinedPath: null);
    }

    public static void RequireReady() => throw new InvalidOperationException(Refusal);

    public static void RequireRealMachine() => throw new InvalidOperationException(Refusal);

    /// <summary>Where the sample files are. Files with sizes and dates that pages check are created here.</summary>
    public static string PathOf(params string[] parts) => Path.Combine([Root, .. parts]);

    private static string? Argument(string name)
    {
        var args = Environment.GetCommandLineArgs();
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    private sealed class PlainFiles : IUserFiles
    {
        public string PathOf(string name) => Path.Combine(UserDirectory, name);

        public IReadOnlyList<string> List(string folder) => [.. Directory.EnumerateFiles(PathOf(folder)).Select(path => Path.GetFileName(path))];

        public byte[]? Read(string name) => File.Exists(PathOf(name)) ? File.ReadAllBytes(PathOf(name)) : null;

        public void Write(string name, byte[] content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf(name))!);
            File.WriteAllBytes(PathOf(name), content);
        }

        public void Delete(string name) => File.Delete(PathOf(name));
    }

    private sealed class MemoryModuleSource : IModuleSourceStore
    {
        private ModuleSource? _source;

        public ModuleSource? Load() => _source;

        public void Save(ModuleSource source) => _source = source;
    }

    /// <summary>
    /// Levels last until the app closes. Everything starts at Manage, so every button can be seen, except what
    /// <c>--levels Azure=View,Cleanup=Off</c> says.
    /// </summary>
    private sealed class MemoryLevels : IAccessLevelStore
    {
        private IReadOnlyDictionary<CapabilityArea, AccessLevel> _levels =
            AreaCatalog.All.ToDictionary(a => a.Area, a => Asked(a.Area));

        private static AccessLevel Asked(CapabilityArea area) => (Argument("--levels") ?? "").Split(',')
            .Select(part => part.Split('='))
            .Where(part => part.Length == 2 && part[0].Equals(area.ToString(), StringComparison.OrdinalIgnoreCase))
            .Select(part => Enum.Parse<AccessLevel>(part[1], ignoreCase: true))
            .LastOrDefault(AccessLevel.Manage);

        public IReadOnlyDictionary<CapabilityArea, AccessLevel> Load() => _levels;

        public void Save(IReadOnlyDictionary<CapabilityArea, AccessLevel> levels) => _levels = levels;
    }
}

/// <summary>The machines behind the sample labs, described once and shown both as defined and as running.</summary>
internal static class SampleWorld
{
    private const long Gb = 1L << 30;

    /// <param name="State">Null for a machine that is defined but not on the host.</param>
    /// <param name="LiveIp">The address the guest reports, when it differs from the planned one.</param>
    public sealed record Machine(
        string Name, string Lab, string Domain, string Network, string Ip, string Os, int Cpus, int MemoryGb,
        VmState? State, string[] Roles, string? LiveIp = null)
    {
        public string Id { get; } = GuidFor(Name);
        public string AdapterId { get; } = GuidFor(Name + "-nic");
    }

    public const string Server = "Windows Server 2022 Datacenter (Desktop Experience)";
    public const string Client = "Windows 11 Enterprise";
    public const string Linux = "Ubuntu 24.04 LTS";

    public static IReadOnlyList<Machine> Machines { get; } =
    [
        new("lab1-DC1", "lab1", "contoso.com", "lab1", "192.168.100.10", Server, 2, 4, VmState.Running, ["RootDC"]),
        new("lab1-CA1", "lab1", "contoso.com", "lab1", "192.168.100.20", Server, 2, 4, VmState.Running, ["CaRoot"]),
        new("lab1-SQL1", "lab1", "contoso.com", "lab1", "192.168.100.30", Server, 4, 16, VmState.Running, ["SQLServer2022"]),
        new("lab1-WEB1", "lab1", "contoso.com", "lab1", "192.168.100.40", Server, 2, 4, VmState.Running, ["WebServer"], "192.168.100.87"),
        new("lab1-RT1", "lab1", "contoso.com", "lab1", "192.168.100.4", Server, 2, 4, VmState.Running, ["Routing"]),
        new("lab1-CL1", "lab1", "contoso.com", "lab1", "192.168.100.50", Client, 2, 4, VmState.Off, []),

        new("lab2-DC1", "lab2", "fabrikam.com", "lab2", "192.168.110.10", Server, 2, 4, VmState.Running, ["RootDC"]),
        new("lab2-DC2", "lab2", "fabrikam.com", "lab2", "192.168.110.11", Server, 2, 4, VmState.Saved, ["DC"]),
        new("lab2-FS1", "lab2", "fabrikam.com", "lab2", "192.168.110.20", Server, 2, 8, VmState.Off, ["FileServer"]),
        new("lab2-CL1", "lab2", "fabrikam.com", "lab2", "192.168.110.50", Client, 2, 4, null, []),

        new("lab3-DC1", "lab3", "adatum.com", "lab3", "192.168.120.10", Server, 2, 4, null, ["RootDC"]),
        new("lab3-HV1", "lab3", "adatum.com", "lab3", "192.168.120.20", Server, 8, 32, null, ["HyperV"]),

        new("lab4-DC1", "lab4", "tailwind.com", "lab4", "192.168.130.10", Server, 2, 4, VmState.Off, ["RootDC"]),

        new("router1", "", "", "External", "", Linux, 1, 1, VmState.Running, [], "192.168.1.60"),
        new("build-agent", "", "", "Default Switch", "", Linux, 4, 8, VmState.Off, []),
    ];

    public static IReadOnlyList<HostVirtualSwitch> Switches { get; } = new[]
    {
        (Name: "lab1", Type: SwitchType.Internal), (Name: "lab2", Type: SwitchType.Internal),
        (Name: "lab4", Type: SwitchType.Private),
        (Name: "External", Type: SwitchType.External), (Name: "Default Switch", Type: SwitchType.Internal),
        (Name: "isolated", Type: SwitchType.Private),
    }.Select(s => new HostVirtualSwitch
    {
        Id = GuidFor("switch-" + s.Name),
        Name = s.Name,
        SwitchType = s.Type,
        NetAdapterDescription = s.Type == SwitchType.External ? "Contoso 10 Gigabit Ethernet Adapter" : "",
        ConnectedAdapterCount = Machines.Count(m => m.State is not null && m.Network == s.Name),
        ManagementOsAdapterCount = s.Type == SwitchType.Private ? 0 : 1,
    }).ToList();

    public static HyperVHostInfo Host { get; } = new()
    {
        ComputerName = "HOST1",
        LogicalProcessorCount = 32,
        TotalMemoryBytes = 128 * Gb,
        AvailableMemoryBytes = 61 * Gb,
        VirtualHardDiskPath = @"D:\Hyper-V\Virtual Hard Disks",
        VirtualMachinePath = @"D:\Hyper-V",
        Volumes =
        [
            new HostVolume { Name = "C:", Label = "System", FreeBytes = 212 * Gb, TotalBytes = 476 * Gb },
            new HostVolume { Name = "D:", Label = "Labs", FreeBytes = 1340 * Gb, TotalBytes = 3725 * Gb },
        ],
    };

    public static HostVirtualMachine ToHost(Machine m) => new()
    {
        Id = m.Id,
        Name = m.Name,
        State = m.State!.Value,
        Uptime = m.State == VmState.Running ? TimeSpan.FromHours(52.4) : TimeSpan.Zero,
        ProcessorCount = m.Cpus,
        MemoryStartupBytes = m.MemoryGb * Gb,
        DynamicMemoryEnabled = m.MemoryGb > 4,
        MemoryMinimumBytes = Gb,
        MemoryMaximumBytes = m.MemoryGb * 2 * Gb,
        Generation = 2,
        GuestOperatingSystem = m.State == VmState.Running ? m.Os : "",
        NetworkAdapters =
        [
            new HostNetworkAdapter
            {
                Id = $@"Microsoft:{m.Id}\{m.AdapterId}",
                Name = "Network Adapter",
                MacAddress = "00155D0A0B" + m.Id[..2],
                SwitchId = GuidFor("switch-" + m.Network),
                SwitchName = m.Network,
            },
        ],
    };

    public static IReadOnlyList<string> AddressesOf(Machine m) =>
        m.State == VmState.Running && (m.LiveIp ?? m.Ip) is { Length: > 0 } ip ? [ip, "fe80::215:5dff:fe0a:b01"] : [];

    /// <summary>The same id for the same name in every run.</summary>
    public static string GuidFor(string name) =>
        new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name))).ToString("D").ToUpperInvariant();
}

internal sealed class SampleLabs(string storePath) : ILabStore
{
    public string StorePath => storePath;

    public IReadOnlyList<Lab> ReadAllLabs() =>
    [
        Define("lab1", "192.168.100.0/24"),
        Define("lab2", "192.168.110.0/24"),
        Define("lab3", "192.168.120.0/24"),
        Define("lab4", "192.168.130.0/24", switchType: "Private", trustProblem: $"Lab.xml: {OpenToEverybody}"),
        Define("lab1-backup", "192.168.100.0/24", copyOf: "lab1"),
        DefineInAzure(),
    ];

    /// <summary>What the real check says about a file that every user of the computer can change.</summary>
    private static string? OpenToEverybody { get; } = AclTrust.Evaluate(
        AclTrust.Administrators, [new AceInfo("S-1-5-32-545", Allow: true, Rights: 0x2)], nameOf: sid => Accounts.Describe([sid]));

    /// <summary>The definition of the lab that <see cref="SampleAzure"/> has.</summary>
    private Lab DefineInAzure()
    {
        const string name = "azlab1";

        LabMachine Machine(string machine, string size, string address, string system, params string[] roles) => new()
        {
            Name = $"{name}-{machine}",
            Platform = LabPlatform.Azure,
            DomainName = "tailspin.com",
            IsDomainJoined = true,
            InstallationUserName = "Administrator",
            InstallationPassword = "sample-only",
            OperatingSystem = new OperatingSystemInfo { OperatingSystemName = system },
            AzureProperties = new Dictionary<string, string> { ["RoleSize"] = size },
            Roles = roles.Select(r => new MachineRole { Name = r }).ToList(),
            NetworkAdapters = [new LabNetworkAdapter { SwitchName = name, Ipv4Address = address, Ipv4PrefixLength = 24, Ipv4DnsServers = ["10.20.1.10"] }],
        };

        return new Lab
        {
            Name = name,
            DirectoryPath = Path.Combine(StorePath, name),
            DefaultVirtualizationEngine = "Azure",
            LabManagerId = SampleAzure.LabId,
            Azure = new AzureLabSettings
            {
                SubscriptionId = InMemoryArm.Subscription, SubscriptionName = "Contoso labs", TenantId = InMemoryArm.Tenant,
                Location = SampleAzure.Region, ResourceGroup = name, ResourceGroups = [new AzureLabResourceGroup(name, SampleAzure.Region, name)],
            },
            Networks = [new VirtualNetworkDefinition { Name = name, HostType = "Azure", Platform = LabPlatform.Azure, AddressSpace = "10.20.0.0/16",
                Subnets = ["10.20.1.0/24", "10.20.2.0/24"], AzureSubnets = [new("servers", "10.20.1.0/24"), new("clients", "10.20.2.0/24")] }],
            Machines =
            [
                Machine("DC1", "Standard_D2s_v5", "10.20.1.10", SampleWorld.Server, "RootDC"),
                Machine("WEB1", "Standard_B2ms", "10.20.1.20", SampleWorld.Server, "WebServer"),
                Machine("CL1", "Standard_D2s_v5", "10.20.2.10", SampleWorld.Client),
            ],
        };
    }

    private Lab Define(string name, string subnet, string? copyOf = null, string switchType = "Internal", string? trustProblem = null)
    {
        var original = copyOf ?? name;

        return new Lab
        {
            Name = name,
            DirectoryPath = Path.Combine(StorePath, name),
            TrustProblem = trustProblem,
            VmPath = @"D:\Hyper-V",
            DefaultVirtualizationEngine = "HyperV",
            Networks =
            [
                new VirtualNetworkDefinition
                {
                    Name = original, SwitchType = switchType, HostType = "HyperV", Subnets = [subnet], AddressSpace = subnet,
                },
            ],
            Machines = SampleWorld.Machines.Where(m => m.Lab == original).Select(m => new LabMachine
            {
                Name = m.Name,
                DomainName = m.Domain,
                IsDomainJoined = true,
                ProcessorCount = m.Cpus,
                MemoryBytes = (long)m.MemoryGb << 30,
                VmGeneration = 2,
                InstallationUserName = "Administrator",
                InstallationPassword = "sample-only",
                OperatingSystem = new OperatingSystemInfo { OperatingSystemName = m.Os },
                Roles = m.Roles.Select(r => new MachineRole { Name = r }).ToList(),
                NetworkAdapters =
                [
                    new LabNetworkAdapter
                    {
                        SwitchName = m.Network,
                        SwitchType = switchType,
                        Ipv4Address = m.Ip,
                        Ipv4PrefixLength = 24,
                        Ipv4DnsServers = [m.Ip[..(m.Ip.LastIndexOf('.') + 1)] + "10"],
                    },
                ],
            }).ToList(),
        };
    }
}

internal sealed class SampleHyperV : IHyperVInventory
{
    private static IEnumerable<SampleWorld.Machine> OnHost => SampleWorld.Machines.Where(m => m.State is not null);

    public IReadOnlyList<HostVirtualMachine> GetVirtualMachines() => OnHost.Select(SampleWorld.ToHost).ToList();

    public IReadOnlyList<HostVirtualSwitch> GetVirtualSwitches() => SampleWorld.Switches;

    public HyperVHostInfo GetHostInfo() => SampleWorld.Host;

    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetGuestIpAddresses() =>
        OnHost.ToDictionary(m => m.Id, SampleWorld.AddressesOf);

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> GetGuestIpAddressesByAdapter() =>
        OnHost.ToDictionary(m => m.Id, m => (IReadOnlyDictionary<string, IReadOnlyList<string>>)
            new Dictionary<string, IReadOnlyList<string>> { [m.AdapterId] = SampleWorld.AddressesOf(m) });
}

/// <summary>Answers the reading operations of <see cref="HyperVOperations"/> and refuses the rest.</summary>
internal sealed class SampleHyperVRunner : IHyperVProcessRunner
{
    /// <summary>What the real scripts put before their result line.</summary>
    private const string ResultMarker = "@@LM@@";

    public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken)
    {
        object? data = invocation.Operation switch
        {
            "GetVmDetails" => Details(invocation),

            // The check of something that can be set up, such as "capability:openssh-client". Nothing is there yet.
            var id when id.Contains(':') => new { applied = false, detail = "Not installed." },
            _ => null,
        };

        var json = JsonSerializer.Serialize(data is null
            ? (object)new { ok = false, error = Backend.Refusal }
            : new { ok = true, data });

        return Task.FromResult(new HyperVProcessOutput(0, ResultMarker + json, "", TimedOut: false));
    }

    private static VmDetails? Details(HyperVInvocation invocation)
    {
        var machine = SampleWorld.Machines.FirstOrDefault(m =>
            m.State is not null && invocation.ParametersJson.Contains(m.Id, StringComparison.OrdinalIgnoreCase));
        if (machine is null) return null;

        var vm = SampleWorld.ToHost(machine);
        return new VmDetails
        {
            Id = vm.Id,
            Name = vm.Name,
            State = vm.State.ToString(),
            Generation = vm.Generation,
            ProcessorCount = vm.ProcessorCount,
            DynamicMemory = vm.DynamicMemoryEnabled,
            MemoryStartupBytes = vm.MemoryStartupBytes,
            MemoryMinimumBytes = vm.MemoryMinimumBytes,
            MemoryMaximumBytes = vm.MemoryMaximumBytes,
            AutomaticStartAction = "StartIfRunning",
            AutomaticStopAction = "Save",
            Firmware = new FirmwareInfo
            {
                Generation = 2,
                SecureBootEnabled = true,
                SecureBootTemplate = "MicrosoftWindows",
                BootOrder =
                [
                    new BootEntry { Key = "disk", Description = "Hard drive" },
                    new BootEntry { Key = "nic", Description = "Network adapter" },
                ],
            },
            Checkpoints =
            [
                new CheckpointInfo
                {
                    Id = SampleWorld.GuidFor(vm.Name + "-cp"),
                    Name = "Before updates",
                    Created = DateTime.Now.AddDays(-6).ToString("s", CultureInfo.InvariantCulture),
                    Type = "Standard",
                },
            ],
            Disks =
            [
                new DiskInfo
                {
                    Path = $@"D:\Hyper-V\Virtual Hard Disks\{vm.Name}\{vm.Name}.vhdx",
                    SizeBytes = 60L << 30,
                    FileSizeBytes = 14L << 30,
                    VhdType = "Differencing",
                    VhdFormat = "VHDX",
                    ControllerType = "SCSI",
                    AttachedDirectly = true,
                    ParentPath = @"D:\Hyper-V\BASE_WindowsServer2022.vhdx",
                },
            ],
            IntegrationServices = new[] { "Guest Service Interface", "Heartbeat", "Key-Value Pair Exchange", "Shutdown", "Time Synchronization", "VSS" }
                .Select((name, i) => new IntegrationServiceInfo { Name = name, Enabled = i > 0, Status = i > 0 ? "OK" : "" })
                .ToList(),
        };
    }
}
