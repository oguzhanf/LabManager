using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using LabManager.HyperV.Folders;

namespace LabManager.App.Services;

/// <summary>
/// The folders of the sample labs. They are not read from this computer, and nothing changes them. Compiled instead of
/// Services/FolderBackend.cs.
/// </summary>
internal static class FolderBackend
{
    private const string Users = "S-1-5-32-545";

    public static string LabStore => @"C:\ProgramData\AutomatedLab";

    public static LabFolderService Folders { get; } = new(new Memory(), AppServices.Access, new Drives());

    /// <summary>
    /// Everything is protected, except that everybody can read the labs. That is how AutomatedLab creates them. And
    /// everybody can change one of them.
    /// </summary>
    public static FolderInspector Inspect { get; } = (path, kind, _) => new FolderReport(path, kind)
    {
        Exists = true, Owner = AclTrust.Administrators, Items = 40,
        SeenBy = kind == LabFolderKind.Definitions ? [Users] : [], Foreign = kind == LabFolderKind.Definitions ? [new(@"Labs\lab4\Lab.xml", Users)] : [],
    };

    public static string? FindProblemAbove(string machineFolder) => null;

    public static FolderPlans Plans { get; } = new(Backend.HyperVRunner, Backend.StateDirectory, Inspect, fingerprint: _ => "");

    public static void CreateLabStore() { }

    /// <summary>A choice lasts until the app closes.</summary>
    private sealed class Memory : ILabFolderStore
    {
        private LabFolderSettings _settings = new(Machines: @"D:\Hyper-V");

        public LabFolderSettings Load() => _settings;

        public void Save(LabFolderSettings settings) => _settings = settings;
    }

    private sealed class Drives : ILabFolderProbe
    {
        public IReadOnlyList<LabDrive> GetDrives() => [new("C:", 212L << 30), new("D:", 1340L << 30, HasSources: true)];

        public LabFolderSettings GetOwn() => new();
    }
}
