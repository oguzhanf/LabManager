namespace LabManager.Core.Storage;

/// <summary>
/// Small files that belong to one user: settings, conversations and caches. A name can have a folder in front:
/// "Assistant\1.json".
/// </summary>
public interface IUserFiles
{
    /// <summary>Where the file is, or would be.</summary>
    string PathOf(string name);

    /// <summary>The names of the files in a folder, without the folder.</summary>
    IReadOnlyList<string> List(string folder);

    /// <returns>The content, or null when there is no such file.</returns>
    /// <exception cref="InvalidOperationException">Somebody else could have changed it.</exception>
    byte[]? Read(string name);

    /// <summary>Replaces the file as a whole.</summary>
    void Write(string name, byte[] content);

    void Delete(string name);
}
