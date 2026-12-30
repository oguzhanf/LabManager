using LabManager.Core.Models;

namespace LabManager.Core.LabStore;

/// <summary>
/// Every lab of this computer, and which of them other people can change.
///
/// A lab that passes the check is read from the same open files that were checked. Any other lab stays visible, with a
/// <see cref="Lab.TrustProblem"/> and without a <see cref="LabMachine.FriendlyName"/> for its machines.
/// <see cref="TrustedDefinition"/> keeps it from being used.
/// </summary>
public sealed class CheckedLabStore(string storePath, LabFileOpener opener) : ILabStore
{
    private readonly LabStoreReader _checked = new(storePath, opener);
    private readonly LabStoreReader _plain = new(storePath);

    public string StorePath => storePath;

    public IReadOnlyList<Lab> ReadAllLabs() =>
        _checked.ReadAllLabs().Select(lab => lab.TrustProblem is { } problem ? _plain.ReadLab(lab.DirectoryPath, problem) : lab).ToList();
}
