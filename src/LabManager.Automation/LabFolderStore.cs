using System.Text;
using LabManager.Core.Folders;

namespace LabManager.Automation;

/// <summary>
/// Keeps the folders that the user chose for labs in the secured state folder, like the access levels: AutomatedLab runs
/// programs from there as administrator, so only an administrator may choose them.
/// </summary>
public sealed class LabFolderStore : ILabFolderStore
{
    public const string FileName = "lab-folders.json";

    private readonly SecureStateFile _file;

    public LabFolderStore(string? stateDirectory = null) : this(stateDirectory, new SecureStateFiles()) { }

    internal LabFolderStore(string? stateDirectory, IStateFiles files) => _file = new SecureStateFile(FileName, stateDirectory, files);

    /// <returns>No folder at all when nothing is saved.</returns>
    /// <exception cref="InvalidOperationException">Somebody else could have written the file, or it is not complete.</exception>
    public LabFolderSettings Load()
    {
        if (_file.Read() is not { } content) return new LabFolderSettings();

        try { return LabFolderSettings.Parse(Encoding.UTF8.GetString(content)); }
        catch (FormatException ex) { throw new InvalidOperationException($"{ex.Message} Choose the folders again in Settings.", ex); }
    }

    public void Save(LabFolderSettings settings) => _file.Write(new UTF8Encoding(false).GetBytes(settings.ToJson()));
}
