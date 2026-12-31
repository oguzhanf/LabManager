using LabManager.Core.PowerShell;

namespace LabManager.Automation;

/// <summary>Creates the folder for <see cref="WorkProfile"/>.</summary>
public static class WorkProfileFolder
{
    /// <summary>Creates what is missing of it below the state folder, and checks what is there.</summary>
    /// <returns>The folder, for <see cref="WorkProfile.Use"/>.</returns>
    /// <exception cref="InvalidOperationException">Somebody else could have put it there.</exception>
    public static string Prepare(string stateDirectory) => Prepare(stateDirectory, new SecureStateFiles());

    internal static string Prepare(string stateDirectory, IStateFiles files)
    {
        var folder = Path.Combine(stateDirectory, WorkProfile.FolderName);
        foreach (var path in WorkProfile.FoldersIn(folder)) files.PrepareDirectory(stateDirectory, path);
        return folder;
    }
}
