using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LabManager.Core.Cleanup;

/// <summary>
/// Deletes files and folders through open handles so a link swapped in after a path
/// check cannot redirect the delete.
///
/// Each object is opened without following links (FILE_FLAG_OPEN_REPARSE_POINT).
/// The opened object must not itself be a link, and its final resolved path (which
/// accounts for links in any ancestor) must lie strictly below the root. The delete
/// is then issued on that same handle, so it acts on exactly the object that was
/// verified. Folders are emptied the same way, entry by entry; a link anywhere
/// inside aborts the delete and is never followed.
/// </summary>
public static class SafeDelete
{
    private const uint Delete = 0x00010000;
    private const uint FileReadAttributes = 0x80;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint AttrDirectory = 0x10;
    private const uint AttrReparsePoint = 0x400;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorInvalidParameter = 87;

    /// <returns>False when the file was already gone.</returns>
    public static bool DeleteFile(string path, string root) => DeleteObject(path, root, mustBeDirectory: false, recursive: false);

    /// <returns>False when the folder was already gone.</returns>
    public static bool DeleteTree(string path, string root) => DeleteObject(path, root, mustBeDirectory: true, recursive: true);

    private static bool DeleteObject(string path, string root, bool mustBeDirectory, bool recursive)
    {
        var canonicalRoot = CanonicalRoot(root);
        return DeleteCore(path, canonicalRoot, mustBeDirectory, recursive);
    }

    private static bool DeleteCore(string path, string canonicalRoot, bool? mustBeDirectory, bool recursive)
    {
        using var handle = Open(path, write: true, out var error);
        if (handle is null)
        {
            if (error is ErrorFileNotFound or ErrorPathNotFound) return false;
            throw new IOException($"Cannot open '{path}' for deletion.", new Win32Exception(error));
        }

        var isDirectory = Verify(handle, path, canonicalRoot, out var finalPath);

        if (mustBeDirectory == true && !isDirectory) throw new IOException($"'{path}' is not a folder.");
        if (mustBeDirectory == false && isDirectory) throw new IOException($"'{path}' is a folder, not a file.");

        if (isDirectory)
        {
            if (!recursive) throw new IOException($"'{path}' is a folder.");
            foreach (var child in Directory.EnumerateFileSystemEntries(finalPath).ToList())
                DeleteCore(Path.Combine(finalPath, Path.GetFileName(child)), canonicalRoot, mustBeDirectory: null, recursive: true);
        }

        MarkForDeletion(handle, path);
        return true;
    }

    /// <summary>Throws unless the handle is a non-link object strictly under the root.</summary>
    private static bool Verify(SafeFileHandle handle, string path, string canonicalRoot, out string finalPath)
    {
        if (!GetFileInformationByHandleEx(handle, 9 /* FileAttributeTagInfo */, out var info, (uint)Marshal.SizeOf<AttributeTagInfo>()))
            throw new IOException($"Cannot inspect '{path}'.", new Win32Exception());

        if ((info.FileAttributes & AttrReparsePoint) != 0)
            throw new IOException($"Refused: '{path}' is a link.");

        finalPath = FinalPath(handle, path);
        if (!(finalPath.Length > canonicalRoot.Length
              && finalPath.StartsWith(canonicalRoot + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"Refused: '{path}' resolves to '{finalPath}', outside the allowed folder.");

        return (info.FileAttributes & AttrDirectory) != 0;
    }

    private static string CanonicalRoot(string root)
    {
        using var handle = Open(root, write: false, out var error, followLinks: true)
            ?? throw new IOException($"Cannot open the allowed folder '{root}'.", new Win32Exception(error));
        return FinalPath(handle, root).TrimEnd('\\');
    }

    private static SafeFileHandle? Open(string path, bool write, out int error, bool followLinks = false)
    {
        var flags = BackupSemantics | (followLinks ? 0 : OpenReparsePoint);
        var handle = CreateFileW(path, FileReadAttributes | (write ? Delete : 0), ShareAll, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return null;
        }

        error = 0;
        return handle;
    }

    private static string FinalPath(SafeFileHandle handle, string path)
    {
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length > buffer.Capacity)
        {
            buffer = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }

        if (length == 0) throw new IOException($"Cannot resolve '{path}'.", new Win32Exception());

        var result = buffer.ToString();
        if (result.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            throw new IOException($"Refused: '{path}' resolves to a network path.");
        if (result.StartsWith(@"\\?\", StringComparison.Ordinal)) result = result[4..];
        return result.TrimEnd('\\');
    }

    private static void MarkForDeletion(SafeFileHandle handle, string path)
    {
        // POSIX semantics: the name disappears at once, even if another handle is open.
        var ex = new DispositionInfoEx { Flags = 0x1 | 0x2 | 0x10 };
        if (SetFileInformationByHandle(handle, 21 /* FileDispositionInfoEx */, ref ex, (uint)Marshal.SizeOf<DispositionInfoEx>()))
            return;

        var exError = Marshal.GetLastWin32Error();
        if (exError == ErrorInvalidParameter || exError == 1 /* ERROR_INVALID_FUNCTION */)
        {
            var legacy = new DispositionInfo { DeleteFile = 1 };
            if (SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */, ref legacy, (uint)Marshal.SizeOf<DispositionInfo>()))
                return;
        }

        throw new IOException($"Cannot delete '{path}'.", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint FileAttributes; public uint ReparseTag; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispositionInfoEx { public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispositionInfo { public byte DeleteFile; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder buffer, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTagInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref DispositionInfoEx info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref DispositionInfo info, uint size);
}
