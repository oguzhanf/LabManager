using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using LabManager.Core.LabStore;

namespace LabManager.HyperV.Folders;

/// <summary>
/// The folder where AutomatedLab keeps the labs, and files of its own. It writes there as administrator as soon as it is
/// loaded, and a link would lead it to other files. The jobs check the same, in Assert-LabStore of folders.ps1.
/// </summary>
/// <param name="administrators">Another account only in tests.</param>
public sealed class LabStoreFolder(string path, string administrators = AclTrust.Administrators)
{
    private const string Labs = "Labs", Assets = "Assets", Stores = "Stores";

    /// <summary>AutomatedLab creates these while it is loaded, when they are missing.</summary>
    private static readonly string[] ProductKeys = ["ProductKeys.xml", "ProductKeysCustom.xml"];

    private readonly FolderTree _tree = new(LabFolderKind.Definitions, administrators);

    /// <summary>The one that all users of this computer share.</summary>
    public static LabStoreFolder OfThisComputer { get; } = new(Path.GetDirectoryName(LabStoreReader.DefaultStorePath)!);

    /// <summary>Creates what is missing. Each folder has its rights from the first moment, and one that exists stays as it is.</summary>
    public void Create()
    {
        foreach (var name in (string[])[Labs, Assets, Stores]) _tree.Create(Path.Combine(path, name));
    }

    /// <summary>Has to be called right before AutomatedLab is loaded.</summary>
    /// <exception cref="InvalidOperationException">Somebody else can change where AutomatedLab writes.</exception>
    public void Prepare()
    {
        Create();
        if (FindProblems().FirstOrDefault(p => p is not null) is { } problem)
            throw new InvalidOperationException($"{problem} AutomatedLab writes there as administrator, so it was not loaded. Open Capabilities, 'Lab definitions', to see what can be done.");
    }

    /// <summary>Labs of other people are no problem here: nothing uses them.</summary>
    private IEnumerable<string?> FindProblems()
    {
        yield return _tree.FindOpenItem(path, isAlone: true);
        yield return _tree.FindOpenItem(Path.Combine(path, Labs), isAlone: true);

        foreach (var item in Directory.GetFileSystemEntries(path))
        {
            if (!Path.GetFileName(item).Equals(Labs, StringComparison.OrdinalIgnoreCase)) yield return _tree.FindOpenItem(item);
        }

        // By default everybody may add something to the folder, and could create a missing file first.
        foreach (var file in ProductKeys.Select(name => Path.Combine(path, Assets, name))) yield return _tree.FindProblemAbove(file, isMissing: !File.Exists(file));
    }
}