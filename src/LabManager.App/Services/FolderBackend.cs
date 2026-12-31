using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.Core.LabStore;
using LabManager.HyperV.Folders;

namespace LabManager.App.Services;

/// <summary>
/// The folders that labs are built from and in, with the rights they have on this computer. A build with -p:SampleData=true
/// compiles SampleData/FolderBackend.cs instead. Keep the members of the two in step.
/// </summary>
internal static class FolderBackend
{
    /// <summary>Where AutomatedLab keeps everything about its labs. They are in "Labs" in it.</summary>
    public static string LabStore { get; } = Path.GetDirectoryName(LabStoreReader.DefaultStorePath)!;

    public static LabFolderService Folders { get; } = new(new LabFolderStore(Backend.StateDirectory), AppServices.Access, new LabFolderProbe());

    /// <summary>Reads who can change a folder and what is in it.</summary>
    public static FolderInspector Inspect { get; } = FolderTree.Inspect;

    /// <summary>Says why machines cannot go to a folder because of those above it. Null when they can.</summary>
    public static string? FindProblemAbove(string machineFolder) => new FolderTree(LabFolderKind.Machines).FindProblemAbove(machineFolder);

    public static FolderPlans Plans { get; } = new(Backend.HyperVRunner, Backend.StateDirectory, Inspect);

    /// <summary>
    /// Creates the folder for lab definitions when there is none. Every user may create it, and whoever does decides what is
    /// in it. One that exists stays as it is: Capabilities shows what is wrong with it.
    /// </summary>
    public static void CreateLabStore()
    {
        if (!AppServices.Access.CanManage(CapabilityArea.Labs)) return;

        try { new FolderTree(LabFolderKind.Definitions).Create(LabStoreReader.DefaultStorePath); }
        catch (Exception ex) { App.Log($"The folder for lab definitions was not created: {ex}"); } // the first job tries again
    }
}
