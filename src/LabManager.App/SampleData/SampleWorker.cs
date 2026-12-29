using LabManager.Core.Builder;

namespace LabManager.App.Services;

/// <summary>What the AutomatedLab worker would answer in a sample-data build.</summary>
internal static class SampleWorker
{
    private const string LabSources = @"D:\LabSources";

    private static readonly (string File, double Gb, (string Name, string Edition, string Version)[] Editions)[] Isos =
    [
        ("windows-server-2022.iso", 5.3,
        [
            ("Windows Server 2022 Standard", "ServerStandardCore", "10.0.20348.2322"),
            (SampleWorld.Server, "ServerDatacenter", "10.0.20348.2322"),
        ]),
        ("windows-11-enterprise.iso", 6.1, [(SampleWorld.Client, "Enterprise", "10.0.26100.1742")]),
        ("ubuntu-24.04-server.iso", 2.6, [(SampleWorld.Linux, "Server", "24.04")]),
        ("sql-server-2022.iso", 1.3, []),
    ];

    /// <summary>The files exist, with one byte each: the catalogue drops ISOs that are gone or empty.</summary>
    private static string PathOf(string file) => Backend.PathOf("LabSources", "ISOs", file);

    public static object? Answer(string command) => command switch
    {
        "GetModuleInfo" => new
        {
            installedVersion = "5.61.0", galleryVersion = "5.61.0", updateAvailable = false, labSourcesPath = LabSources,
        },
        "CheckAutomatedLabUpdate" => new { installedVersion = "5.61.0", galleryVersion = "5.61.0", updateAvailable = false },
        "GetAvailableOperatingSystems" => Editions(),
        "GetLabSources" => new
        {
            path = LabSources,
            exists = true,
            isos = Isos.Select(i => new IsoEntry { Name = i.File, Path = PathOf(i.File), SizeBytes = (long)(i.Gb * (1L << 30)) }),
            customRoles = new[] { "DevTools", "MonitoringAgent" },
            postInstallActivities = new[] { "PrepareRootDomain", "DownloadPrerequisites" },
            softwarePackages = new[] { "NotepadPlusPlus.exe", "7zip.msi" },
            tools = new[] { "SysInternals" },
            vmPath = @"D:\Hyper-V",
            drives = new[]
            {
                new DriveEntry { Name = "C:", FreeBytes = 212L << 30, TotalBytes = 476L << 30 },
                new DriveEntry { Name = "D:", FreeBytes = 1340L << 30, TotalBytes = 3725L << 30, Holds = ["LabSources", "VM path"] },
            },
        },
        _ => throw new InvalidOperationException($"The sample data has no answer for '{command}'."),
    };

    public static void WriteIsoCache()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf("x"))!);
        foreach (var iso in Isos) File.WriteAllBytes(PathOf(iso.File), [0]);

        new IsoCatalog().Save(Editions(), Isos.Select(i => PathOf(i.File)));
    }

    private static List<OperatingSystemEntry> Editions() =>
        Isos.SelectMany(iso => iso.Editions.Select((e, i) => new OperatingSystemEntry
        {
            OperatingSystemName = e.Name,
            Edition = e.Edition,
            Version = e.Version,
            Architecture = "x64",
            Installation = e.Edition.StartsWith("Server", StringComparison.Ordinal) ? "Server" : "Client",
            IsoPath = PathOf(iso.File),
            ImageIndex = i + 1,
        })).ToList();
}
