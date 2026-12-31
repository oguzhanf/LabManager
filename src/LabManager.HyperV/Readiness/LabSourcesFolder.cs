using LabManager.Core.PowerShell;
using LabManager.HyperV.Folders;

namespace LabManager.HyperV.Readiness;

/// <summary>
/// Creates the folder for lab sources with what the repository of AutomatedLab has in it. New-LabSourcesFolder does the same,
/// but with connections that also trust what only the user trusts.
/// </summary>
internal static class LabSourcesFolder
{
    public const string Address = "https://github.com/AutomatedLab/AutomatedLab/archive/refs/heads/master.zip";

    /// <summary>
    /// AutomatedLab runs programs from this folder as administrator. So it has its rights before anything is in it, and a name
    /// that nobody can know. It gets its own name when it is complete, and that fails when somebody has made such a folder in
    /// the meantime.
    /// </summary>
    /// <param name="folder">"D:\LabSources"</param>
    /// <exception cref="InvalidOperationException">There is such a folder now.</exception>
    public static async Task CreateAsync(ModuleInstaller downloads, FolderTree rights, string folder, Action<string, double?>? onProgress, CancellationToken cancellationToken)
    {
        onProgress?.Invoke("Downloading the lab sources", 0.05);
        var archive = await downloads.DownloadAsync(Address, cancellationToken);

        onProgress?.Invoke("Unpacking the lab sources", 0.7);
        var unfinished = $"{folder}.{Guid.NewGuid():N}";
        rights.Create(unfinished);
        try
        {
            ZipContent.Unpack(archive, unfinished, PlaceOf);
            if (!Directory.EnumerateFileSystemEntries(unfinished).Any()) throw new InvalidDataException($"What came from {Address} has no lab sources in it.");

            await ZipContent.PutInPlaceAsync(unfinished, folder);
        }
        catch
        {
            await ZipContent.DeleteAsync(unfinished);
            if (Directory.Exists(folder))
                throw new InvalidOperationException($"Somebody else has made '{folder}' in the meantime, so nothing was put in it. Look at it, and delete it or choose another folder in Settings. Then try again.");
            throw;
        }
    }

    /// <summary>"AutomatedLab-master/LabSources/Tools/x.ps1" becomes "Tools/x.ps1".</summary>
    private static string? PlaceOf(string name) => name.Split('/', 3) is [_, "LabSources", var place] ? place : null;
}
