using LabManager.Core.Storage;

namespace LabManager.Automation;

/// <summary>
/// Keeps the files of a user in the secured state folder, where each administrator of the computer has a folder. The app
/// believes what they say: which server the assistant talks to, or from which ISO a system is installed. In the profile,
/// every program of the user could change that.
/// </summary>
public sealed class SecureUserFiles : IUserFiles
{
    /// <summary>Which server the assistant asks, and the addresses that this server may name.</summary>
    public const string AssistantSettings = "assistant-settings.json", AssistantPin = "assistant-endpoint-pin.json";

    private const string FolderName = "Users";
    private const long LongestOldFile = 20 << 20;

    private readonly string _root;
    private readonly string _user;
    private readonly string _folder;
    private readonly IStateFiles _files;

    /// <param name="user">The SID of the user.</param>
    public SecureUserFiles(string stateDirectory, string user) : this(stateDirectory, user, new SecureStateFiles()) { }

    internal SecureUserFiles(string stateDirectory, string user, IStateFiles files)
    {
        _root = stateDirectory;
        _user = user;
        _folder = Path.Combine(stateDirectory, FolderName, user);
        _files = files;
    }

    public string PathOf(string name) => Path.Combine(_folder, name);

    public IReadOnlyList<string> List(string folder) => Directory.Exists(PathOf(folder))
        ? Directory.EnumerateFiles(PathOf(folder)).Select(path => Path.GetFileName(path)).ToList()
        : [];

    public byte[]? Read(string name)
    {
        // The state folder first: without access to it, a file that exists looks like one that does not.
        _files.AssertTrusted(_root);
        return Directory.Exists(Path.GetDirectoryName(PathOf(name))) ? Open(name).Read() : null;
    }

    public void Write(string name, byte[] content)
    {
        var folder = Path.GetDirectoryName(PathOf(name))!;
        if (!Directory.Exists(folder)) _files.PrepareDirectory(_root, folder);
        Open(name).Write(content);
    }

    public void Delete(string name)
    {
        if (File.Exists(PathOf(name))) Open(name).Delete();
    }

    /// <summary>
    /// Copies what an earlier version kept in the profile of the user. That happens once, before this user has anything here:
    /// later nothing from the profile counts, because every program of the user can write there. The old files stay, because
    /// a link could lead a deletion to other files.
    /// </summary>
    /// <param name="folder">The old folder, or null when no earlier version was on this computer.</param>
    /// <param name="names">What to look for in it. The last part can have a wildcard: "Assistant\*.json".</param>
    /// <returns>How many files were copied.</returns>
    public int TakeOver(string? folder, params string[] names)
    {
        if (Directory.Exists(_folder)) return 0;

        // Under another name until it is complete, or a crash in between would lose the rest.
        var unfinished = new SecureUserFiles(_root, _user + ".new", _files);
        if (Directory.Exists(unfinished._folder)) Directory.Delete(unfinished._folder, recursive: true);
        _files.PrepareDirectory(_root, unfinished._folder);

        var copied = 0;
        foreach (var name in folder is null ? [] : names.SelectMany(wanted => Find(folder, wanted)))
        {
            try
            {
                unfinished.Write(name, File.ReadAllBytes(Path.Combine(folder!, name)));
                copied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The settings in it have to be made again.
            }
        }

        Directory.Move(unfinished._folder, _folder);
        return copied;
    }

    /// <summary>Real files of a size that such a file can have. Links could lead anywhere.</summary>
    private static List<string> Find(string root, string name)
    {
        static bool IsReal(FileSystemInfo entry) => entry.Exists && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

        var folder = new DirectoryInfo(Path.Combine(root, Path.GetDirectoryName(name)!));
        if (!IsReal(new DirectoryInfo(root)) || !IsReal(folder)) return [];

        return folder.EnumerateFiles(Path.GetFileName(name)).Where(file => IsReal(file) && file.Length <= LongestOldFile)
            .Select(file => Path.GetRelativePath(root, file.FullName)).ToList();
    }

    private SecureStateFile Open(string name) => new(Path.GetFileName(name), Path.GetDirectoryName(PathOf(name)), _files);
}
