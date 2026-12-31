using LabManager.Core.PowerShell;

namespace LabManager.Automation;

/// <summary>
/// The folder for temporary files of the app and of everything it starts. Windows PowerShell compiles code there and runs
/// it, and AutomatedLab unpacks its downloads there. The usual folder can be changed by every program of the user.
/// </summary>
public static class TemporaryFolder
{
    /// <summary>No job takes that long.</summary>
    private static readonly TimeSpan Kept = TimeSpan.FromDays(7);

    /// <summary>Creates the folder below the state folder, and deletes what earlier jobs have left in it.</summary>
    /// <exception cref="InvalidOperationException">Somebody else could have put it there.</exception>
    public static string Prepare(string stateDirectory) => Prepare(stateDirectory, new SecureStateFiles());

    internal static string Prepare(string stateDirectory, IStateFiles files)
    {
        var folder = Path.Combine(stateDirectory, CleanProfile.FolderName, CleanProfile.TemporaryFolderName);

        if (Directory.Exists(folder)) files.AssertTrusted(folder);
        else
        {
            files.PrepareDirectory(stateDirectory, Path.GetDirectoryName(folder)!);
            files.PrepareDirectory(stateDirectory, folder);
        }

        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos().Where(e => e.LastWriteTimeUtc < DateTime.UtcNow - Kept))
        {
            try
            {
                if (entry is DirectoryInfo directory) directory.Delete(recursive: true);
                else entry.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use. The next start tries again.
            }
        }

        return folder;
    }
}
