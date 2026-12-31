using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;

namespace LabManager.Core.LabStore;

/// <summary>
/// Deletes a lab's definition folder and nothing else: no VMs, no disks, no switches.
///
/// This is the safe cleanup for a backup copy of a lab. AutomatedLab's own removal
/// would delete the VMs, and a backup copy references the same VMs as the original.
/// Because it deletes a directory tree, the target is checked to be strictly inside
/// the lab store root before anything is removed, and each item is deleted through an
/// open handle: a folder in it that becomes a link meanwhile stops the deletion.
/// </summary>
public static class LabDefinitionDeleter
{
    /// <summary>
    /// True when <paramref name="directory"/> is a descendant of <paramref name="storeRoot"/>
    /// after full path resolution. The root itself is not accepted, nor is a sibling that
    /// merely shares a name prefix (C:\Labs2 is not inside C:\Labs).
    /// </summary>
    public static bool IsInsideStore(string directory, string storeRoot)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(storeRoot)) return false;

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storeRoot)) + Path.DirectorySeparatorChar;
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;

        return target.Length > root.Length
            && target.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Deletes the folder. Throws <see cref="InvalidOperationException"/> when the folder
    /// is outside the store, is a link (a junction could point anywhere) or belongs to a lab
    /// in Azure, and <see cref="DirectoryNotFoundException"/> when it does not exist.
    /// </summary>
    /// <exception cref="AccessDeniedException">Labs is not at Manage.</exception>
    public static void Delete(string labDirectory, string storeRoot, IAccessPolicy access)
    {
        access.RequireManage(CapabilityArea.Labs, "Deleting a lab definition");

        if (!IsInsideStore(labDirectory, storeRoot))
            throw new InvalidOperationException(
                $"'{labDirectory}' is not inside the lab store '{storeRoot}', so it was not deleted.");

        var full = Path.GetFullPath(labDirectory);

        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"The lab folder '{full}' does not exist.");

        if (new DirectoryInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException(
                $"'{full}' is a link rather than a folder, so it was not deleted.");

        if (AzureDefinitionCheck.Find(full) is { } reason) throw new InvalidOperationException(reason);

        SafeDelete.DeleteTree(full, storeRoot);
    }
}
