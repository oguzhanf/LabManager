using System.Text;
using LabManager.Core.Capabilities;

namespace LabManager.Automation;

/// <summary>
/// Keeps the access levels in the secured state folder, where only an administrator can change them.
/// Reading refuses a folder or file that someone else could have written, so the policy fails closed.
/// </summary>
public sealed class SecureAccessLevelStore : IAccessLevelStore
{
    public const string FileName = "access-levels.json";

    private readonly string _root;
    private readonly string _path;
    private readonly IStateFiles _files;

    public SecureAccessLevelStore(string? stateDirectory = null) : this(stateDirectory, new SecureStateFiles()) { }

    internal SecureAccessLevelStore(string? stateDirectory, IStateFiles files)
    {
        _root = stateDirectory ?? WorkerHost.DefaultStateDirectory;
        _path = Path.Combine(_root, FileName);
        _files = files;
    }

    public IReadOnlyDictionary<CapabilityArea, AccessLevel>? Load()
    {
        // First, because it opens the folder with full access: without that, a file that exists but is not
        // readable would look like one that does not exist, and "nothing saved" restores the defaults.
        _files.AssertTrusted(_root);

        if (!File.Exists(_path)) return null;

        _files.AssertTrusted(_path);
        var text = File.ReadAllText(_path);

        // See SecureStateRoot.Ensure.
        if (text.Length == 0) throw new InvalidOperationException("Programs without administrator rights could change them, so they were set aside.");
        return AccessLevelJson.Parse(text);
    }

    public void Save(IReadOnlyDictionary<CapabilityArea, AccessLevel> levels)
    {
        _files.AssertTrusted(_root);

        // Written beside the old file and swapped in, so a crash never leaves half a file.
        var temporary = Path.Combine(_root, $"access-levels.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = _files.CreateNewFile(temporary, FileShare.None))
                stream.Write(new UTF8Encoding(false).GetBytes(AccessLevelJson.Serialize(levels)));

            File.Move(temporary, _path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception) { /* best effort */ }
            throw;
        }
    }
}
