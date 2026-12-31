using System.Security;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using Microsoft.Win32;

namespace LabManager.HyperV.Folders;

/// <summary>What this computer has for the folders of labs.</summary>
public interface ILabFolderProbe
{
    /// <summary>The drives that can hold labs.</summary>
    IReadOnlyList<LabDrive> GetDrives();

    /// <summary>
    /// The folders that somebody set in AutomatedLab itself. Other programs can change these settings, so they are only
    /// offered to the user.
    /// </summary>
    LabFolderSettings GetOwn();
}

public sealed class LabFolderProbe : ILabFolderProbe
{
    /// <summary>Where AutomatedLab keeps its settings, for one user and for all.</summary>
    private const string Settings = @"SOFTWARE\Microsoft\WindowsPowerShell\PSFramework\Config\Default";

    /// <summary>Not those that can be taken out, and not those that keep no rights for files.</summary>
    public IReadOnlyList<LabDrive> GetDrives()
    {
        var found = new List<LabDrive>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive is not { DriveType: DriveType.Fixed, IsReady: true, DriveFormat: "NTFS" or "ReFS" }) continue;
                found.Add(new LabDrive(drive.Name[..2], drive.AvailableFreeSpace,
                    Directory.Exists(drive.Name + LabFolderFinder.SourcesName), Directory.Exists(drive.Name + LabFolderFinder.MachinesName)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* taken away, or locked */ }
        }

        return found;
    }

    public LabFolderSettings GetOwn() => new(ReadOwn("AutomatedLab.LabSourcesLocation"), ReadOwn("AutomatedLab.VmPath"));

    private static string? ReadOwn(string name)
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = root.OpenSubKey(Settings);
                if (LabFolderSettings.ParseOwn(key?.GetValue(name) as string) is { } folder) return folder;
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { /* like one that is not set */ }
        }

        return null;
    }
}

/// <summary>The folders that labs are built from and in: those that the user chose, or else what Lab Manager finds.</summary>
/// <param name="administrators">Another account only in tests.</param>
public sealed class LabFolderService(ILabFolderStore store, IAccessPolicy access, ILabFolderProbe computer, string administrators = AclTrust.Administrators)
{
    private readonly Lock _saving = new();
    /// <summary>What the user chose. Nothing for a folder that Lab Manager finds.</summary>
    public LabFolderSettings Chosen => store.Load();

    /// <summary>What is set in AutomatedLab itself.</summary>
    public LabFolderSettings Own => computer.GetOwn();

    /// <summary>What labs use now. A folder for lab sources that was found is remembered.</summary>
    public LabFolders Current
    {
        get
        {
            var settings = store.Load();
            var folders = LabFolderFinder.Find(settings, computer.GetDrives());
            if (settings.Sources is null && folders.Sources is { } found && found != settings.FoundSources) Remember(found);
            return folders;
        }
    }

    private void Remember(string sources)
    {
        try
        {
            lock (_saving) store.Save(store.Load() with { FoundSources = sources });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next one tries again */ }
    }

    /// <exception cref="InvalidOperationException">The access level does not allow it, or a folder cannot be used.</exception>
    public void Save(LabFolderSettings wanted)
    {
        access.RequireManage(CapabilityArea.Labs, "Choosing the folders for labs");
        if (FindProblem(wanted) is { } problem) throw new InvalidOperationException(problem);
        lock (_saving) store.Save(wanted with { Sources = CleanupRoots.Normalize(wanted.Sources), Machines = CleanupRoots.Normalize(wanted.Machines) });
    }

    /// <summary>
    /// Why a choice cannot be used, or null. Rights that a folder has now are no reason, because a plan can protect it. But
    /// nothing protects a folder when somebody else can put another one in its place.
    /// </summary>
    public string? FindProblem(LabFolderSettings wanted)
    {
        var drives = computer.GetDrives();
        foreach (var (folder, kind) in new[] { (wanted.Sources, LabFolderKind.Sources), (wanted.Machines, LabFolderKind.Machines) })
        {
            if (folder is null) continue;
            if (LabFolderFinder.FindProblem(folder) is { } problem) return problem;
            if (!drives.Any(d => folder.StartsWith(d.Name + "\\", StringComparison.OrdinalIgnoreCase)))
                return $"The drive of '{folder}' cannot hold labs. Use a drive that is built into this computer and has NTFS or ReFS, because only these keep rights for files.";
            if (new FolderTree(kind, administrators).FindProblemAbove(folder) is { } above) return $"'{folder}' cannot be protected: {above} Or choose a folder directly on a drive.";
        }

        return LabFolderFinder.FindOverlap(LabFolderFinder.Find(wanted, drives));
    }
}
