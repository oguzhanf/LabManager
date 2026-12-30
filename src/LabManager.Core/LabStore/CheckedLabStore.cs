using LabManager.Core.Models;

namespace LabManager.Core.LabStore;

/// <summary>
/// Every lab of this computer, and which of them other people can change. By default, every user may add a folder to
/// the lab store, so a definition can come from anyone.
///
/// A lab that passes the check is read from the same open files that were checked. Any other lab is read as it is, so it
/// stays visible, and has a <see cref="Lab.TrustProblem"/>. Look at that before a value of a lab goes into a change.
/// </summary>
public sealed class CheckedLabStore(string storePath, LabFileOpener opener) : ILabStore
{
    private readonly LabStoreReader _checked = new(storePath, opener);
    private readonly LabStoreReader _plain = new(storePath);

    public string StorePath => storePath;

    public IReadOnlyList<Lab> ReadAllLabs() =>
        _checked.ReadAllLabs().Select(lab => lab.TrustProblem is { } problem ? _plain.ReadLab(lab.DirectoryPath, problem) : lab).ToList();
}
