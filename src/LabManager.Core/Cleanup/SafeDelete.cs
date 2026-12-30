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
/// inside aborts the delete and is never followed. The root must be a real folder too.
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
    private const uint LeadsElsewhere = 0x20000000;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorInvalidParameter = 87;

    /// <returns>False when the file was already gone.</returns>
    public static bool DeleteFile(string path, string root) => DeleteObject(path, root, mustBeDirectory: false, recursive: false);

    /// <returns>False when the folder was already gone.</returns>
    public static bool DeleteTree(string path, string root) => DeleteObject(path, root, mustBeDirectory: true, recursive: true);

    /// <summary>
    /// Deletes a file that the user has confirmed by its full path, wherever it is. It has to be at that path: when a
    /// folder in the path is a link, the file is in a place that nobody has confirmed.
    /// </summary>
    /// <returns>False when the file was already gone.</returns>
    /// <exception cref="IOException">There is a link in the path, or the file is in use.</exception>
    public static bool DeleteConfirmedFile(string path)
    {
        using var handle = Open(path, write: true, out var error);
        if (handle is null) return error is ErrorFileNotFound or ErrorPathNotFound ? false : throw CannotOpen(path, error);

        RequireReal(handle, path, out var isDirectory);
        if (isDirectory) throw new IOException($"'{path}' is a folder, not a file.");
        MarkForDeletion(handle, path);
        return true;
    }

    private static bool DeleteObject(string path, string root, bool mustBeDirectory, bool recursive) =>
        DeleteCore(path, RequireRealFolder(root), mustBeDirectory, recursive);

    /// <summary>
    /// The path of a folder with the long names of everything in it. Neither the folder nor one above it may be a link:
    /// whoever made the link decides where it leads, and nobody has confirmed that place.
    /// </summary>
    /// <exception cref="IOException">There is a link in the path, or the folder cannot be opened.</exception>
    public static string RequireRealFolder(string folder)
    {
        using var handle = Open(folder, write: false, out var error) ?? throw CannotOpen(folder, error);
        return RequireReal(handle, folder, out _);
    }

    /// <summary>Throws when an open file or folder is a link, or was reached through one.</summary>
    private static string RequireReal(SafeFileHandle handle, string path, out bool isDirectory)
    {
        if (IsLink(handle, path, out isDirectory)) throw new IOException($"Refused: '{path}' is a link.");

        var real = FinalPath(handle, path);
        return real.Equals(LongName(path), StringComparison.OrdinalIgnoreCase) ? real
            : throw new IOException($"Refused: '{path}' is really '{real}', because a folder above it is a link.");
    }

    private static IOException CannotOpen(string path, int error) => new($"Cannot open '{path}': {new Win32Exception(error).Message}");

    private static bool DeleteCore(string path, string canonicalRoot, bool? mustBeDirectory, bool recursive)
    {
        using var handle = Open(path, write: true, out var error);
        if (handle is null)
        {
            if (error is ErrorFileNotFound or ErrorPathNotFound) return false;
            throw CannotOpen(path, error);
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
        if (IsLink(handle, path, out var isDirectory)) throw new IOException($"Refused: '{path}' is a link.");

        finalPath = FinalPath(handle, path);
        if (!(finalPath.Length > canonicalRoot.Length
              && finalPath.StartsWith(canonicalRoot + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"Refused: '{path}' resolves to '{finalPath}', outside the allowed folder.");

        return isDirectory;
    }

    private static bool IsLink(SafeFileHandle handle, string path, out bool isDirectory)
    {
        if (!GetFileInformationByHandleEx(handle, 9 /* FileAttributeTagInfo */, out var info, (uint)Marshal.SizeOf<AttributeTagInfo>()))
            throw new IOException($"Cannot inspect '{path}'.", new Win32Exception());

        // Windows gives the same attribute to files that it compresses or stores only once. These lead nowhere else.
        isDirectory = (info.FileAttributes & AttrDirectory) != 0;
        return (info.FileAttributes & AttrReparsePoint) != 0 && (info.ReparseTag & LeadsElsewhere) != 0;
    }

    private static SafeFileHandle? Open(string path, bool write, out int error)
    {
        var handle = CreateFileW(path, FileReadAttributes | (write ? Delete : 0), ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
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
        if (result.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) result = @"\\" + result[8..];
        else if (result.StartsWith(@"\\?\", StringComparison.Ordinal)) result = result[4..];
        return result.TrimEnd('\\');
    }

    /// <summary>"C:\PROGRA~1" becomes "C:\Program Files". Links stay as they are.</summary>
    private static string LongName(string path)
    {
        var buffer = new StringBuilder(1024);
        var length = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
        if (length > buffer.Capacity)
        {
            buffer = new StringBuilder((int)length);
            length = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
        }

        return length == 0 ? throw new IOException($"Cannot resolve '{path}'.", new Win32Exception()) : buffer.ToString().TrimEnd('\\');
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string path, StringBuilder buffer, uint length);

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
