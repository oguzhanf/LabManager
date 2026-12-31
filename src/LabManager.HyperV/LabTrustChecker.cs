using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using LabManager.Core.LabStore;
using LabManager.HyperV.Folders;
using Microsoft.Win32.SafeHandles;

namespace LabManager.HyperV;

/// <summary>
/// Reads real permissions and applies <see cref="AclTrust"/> to a lab folder and its files.
/// Everything is decided on handles: the lab folder is opened without following links,
/// verified, and each file is then opened relative to that folder handle, so the path cannot
/// be redirected between the check and the read. The folder with all labs is checked as well.
/// </summary>
public static class LabTrustChecker
{
    private static readonly FolderRules StoreRules = new(LabFolderKind.Definitions);
    /// <summary>A reader gate bound to a lab store root. See <see cref="OpenTrusted"/>.</summary>
    public static LabFileOpener CreateOpener(string storeRoot) => path => OpenTrusted(path, storeRoot);

    /// <returns>Null when the lab folder is trusted, else the reason.</returns>
    /// <remarks>
    /// The folder may grant others add-only rights (ProgramData default). That is tolerated only
    /// because every file the lab reader consumes is checked individually through its own handle.
    /// </remarks>
    public static string? CheckFolder(string labDirectory, string storeRoot) => CheckFolder(labDirectory, storeRoot, checkAcl: true);

    internal static string? CheckFolder(string labDirectory, string storeRoot, bool checkAcl)
    {
        using var dir = OpenVerifiedDirectory(labDirectory, storeRoot, checkAcl, out var problem);
        return problem;
    }

    /// <summary>
    /// Opens <paramref name="path"/> once, relative to its verified lab folder: read-only, others
    /// may read or delete it but not change it, reparse points not followed, single hard link, owner
    /// and DACL checked on the opened handle. Returns the stream to parse.
    /// </summary>
    public static TrustedOpen OpenTrusted(string path, string storeRoot) => OpenTrusted(path, storeRoot, checkAcl: true);

    /// <param name="checkAcl">False only in tests: skips owner/DACL so structural checks can run on temp folders.</param>
    internal static TrustedOpen OpenTrusted(string path, string storeRoot, bool checkAcl)
    {
        var leaf = Path.GetFileName(path);
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(leaf) || string.IsNullOrEmpty(directory))
            return TrustedOpen.Untrusted("has an invalid path");

        using var dir = OpenVerifiedDirectory(directory, storeRoot, checkAcl, out var folderProblem);
        if (dir is null) return TrustedOpen.Untrusted(folderProblem!);

        var handle = OpenRelative(dir, leaf, out var status);

        // While AutomatedLab writes a file, nobody else can open it. That is over in a moment.
        for (var attempt = 1; status == StatusSharingViolation && attempt < 20; attempt++)
        {
            Thread.Sleep(50);
            handle = OpenRelative(dir, leaf, out status);
        }

        if (handle is null)
            return status is StatusObjectNameNotFound or StatusObjectPathNotFound
                ? TrustedOpen.Missing
                : TrustedOpen.Untrusted($"could not be opened (NTSTATUS 0x{status:X8})");

        FileStream? stream = null;
        var transferred = false;
        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                return TrustedOpen.Untrusted($"could not be inspected ({new Win32Exception().Message})");
            if ((info.FileAttributes & AttributeReparsePoint) != 0)
                return TrustedOpen.Untrusted("is a link (reparse point), not a regular file");
            if ((info.FileAttributes & AttributeDirectory) != 0)
                return TrustedOpen.Untrusted("is a folder, not a file");
            if (info.NumberOfLinks > 1)
                return TrustedOpen.Untrusted("has more than one hard link, so it may be shared with a file elsewhere");

            var problem = checkAcl ? Evaluate(ReadSecurity(handle), isDirectory: false) : null;
            if (problem is not null) return TrustedOpen.Untrusted(problem);

            stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
            transferred = true;
            return new TrustedOpen(stream);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or Win32Exception)
        {
            return TrustedOpen.Untrusted($"permissions could not be read ({ex.Message})");
        }
        finally
        {
            if (!transferred) handle.Dispose();
        }
    }

    /// <summary>
    /// Opens the lab folder without following links and returns its handle when it is a real folder,
    /// a direct child of the real store root, and trusted. Null with a reason otherwise.
    /// The handle denies others delete/rename while held.
    /// </summary>
    private static SafeFileHandle? OpenVerifiedDirectory(string labDirectory, string storeRoot, bool checkAcl, out string? problem)
    {
        var handle = OpenDirectory(labDirectory);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            problem = $"folder: could not be opened ({new Win32Exception(error).Message})";
            return null;
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                problem = $"folder: could not be inspected ({new Win32Exception().Message})";
            else if ((info.FileAttributes & AttributeReparsePoint) != 0)
                problem = "folder: is a link (reparse point), not a real folder";
            else if ((info.FileAttributes & AttributeDirectory) == 0)
                problem = "folder: is not a folder";
            else if (FindStoreProblem(storeRoot, checkAcl, out var store) is { } storeProblem)
                problem = $"folder: {storeProblem}";
            else if (!string.Equals(Path.GetDirectoryName(FinalPath(handle)), store, StringComparison.OrdinalIgnoreCase))
                problem = "folder: is not directly inside the lab store";
            else
            {
                var reason = checkAcl ? Evaluate(ReadSecurity(handle), isDirectory: true) : null;
                problem = reason is null ? null : $"folder: {reason}";
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or Win32Exception)
        {
            problem = $"folder: permissions could not be read ({ex.Message})";
        }

        if (problem is null) return handle;
        handle.Dispose();
        return null;
    }

    /// <summary>
    /// The folder with all labs, and the one it is in. Whoever can change these can put another folder in the place of a
    /// lab, or a link in the place of all. What only other programs of the same user can change does not count, as in the
    /// jobs: Capabilities shows it.
    /// </summary>
    /// <param name="real">Where the folder is.</param>
    private static string? FindStoreProblem(string storeRoot, bool checkAcl, out string real)
    {
        real = "";
        try { real = SafeDelete.RequireRealFolder(storeRoot.TrimEnd('\\')); }
        catch (IOException ex) { return $"the lab store cannot be used ({ex.Message})"; }

        if (!checkAcl) return null;
        foreach (var folder in new[] { Path.GetDirectoryName(real)!, real })
        {
            using var handle = OpenDirectory(folder);
            if (handle.IsInvalid) return $"'{folder}' could not be opened ({new Win32Exception().Message})";
            if (StoreRules.OthersWhoCanChange(ReadSecurity(handle), isDirectory: true).FirstOrDefault(o => o != Accounts.Own) is { } who)
                return $"'{folder}' can be changed by {Accounts.Describe([who])}";
        }

        return null;
    }

    private static SafeFileHandle OpenDirectory(string path) => CreateFileW(
        path.TrimEnd('\\'), GenericRead, ShareReadWrite, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) throw new IOException("final path unavailable");
        var path = buffer.ToString();
        return path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static SafeFileHandle? OpenRelative(SafeFileHandle dir, string leaf, out uint status)
    {
        var nameBuffer = Marshal.StringToHGlobalUni(leaf);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            Marshal.StructureToPtr(new UnicodeString
            {
                Length = (ushort)(leaf.Length * 2),
                MaximumLength = (ushort)(leaf.Length * 2),
                Buffer = nameBuffer,
            }, unicode, false);

            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = dir.DangerousGetHandle(),
                ObjectName = unicode,
                Attributes = ObjCaseInsensitive,
            };

            status = NtCreateFile(out var handle, GenericRead | Synchronize, ref attributes, out _, IntPtr.Zero,
                0, ShareRead | ShareDelete, FileOpen,
                FileOpenReparsePoint | FileNonDirectoryFile | FileSynchronousIoNonAlert, IntPtr.Zero, 0);
            if (status != 0) { handle?.Dispose(); return null; }
            return handle;
        }
        finally
        {
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    private static RawSecurityDescriptor ReadSecurity(SafeFileHandle handle)
    {
        const uint OwnerAndDacl = 0x1 | 0x4;
        GetKernelObjectSecurity(handle, OwnerAndDacl, null, 0, out var needed);
        var buffer = new byte[needed];
        if (!GetKernelObjectSecurity(handle, OwnerAndDacl, buffer, needed, out _))
            throw new Win32Exception();
        return new RawSecurityDescriptor(buffer, 0);
    }

    private static string? Evaluate(RawSecurityDescriptor descriptor, bool isDirectory)
    {
        // A missing DACL grants everyone full access; the entry list would just look empty.
        if (descriptor.DiscretionaryAcl is null) return "it has no access list, so everyone can write to it";

        var aces = descriptor.DiscretionaryAcl.OfType<CommonAce>().Select(a => new AceInfo(
            a.SecurityIdentifier.Value,
            a.AceQualifier == AceQualifier.AccessAllowed,
            (uint)a.AccessMask,
            (a.AceFlags & AceFlags.InheritOnly) != 0));

        return AclTrust.Evaluate(descriptor.Owner?.Value, aces, isDirectory, sid => Accounts.Describe([sid]));
    }

    private const uint GenericRead = 0x80000000;
    private const uint Synchronize = 0x00100000;
    private const uint ShareRead = 1;
    private const uint ShareReadWrite = 3;
    private const uint ShareDelete = 4;
    private const uint OpenExisting = 3;
    private const uint FileOpen = 1;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileOpenReparsePoint = 0x00200000;
    private const uint FileNonDirectoryFile = 0x40;
    private const uint FileSynchronousIoNonAlert = 0x20;
    private const uint ObjCaseInsensitive = 0x40;
    private const uint AttributeDirectory = 0x10;
    private const uint AttributeReparsePoint = 0x400;
    private const uint StatusObjectNameNotFound = 0xC0000034;
    private const uint StatusObjectPathNotFound = 0xC000003A;
    private const uint StatusSharingViolation = 0xC0000043;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low, High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status, Information; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, int length, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(
        SafeFileHandle handle, uint information, byte[]? descriptor, uint length, out uint needed);

    [DllImport("ntdll.dll")]
    private static extern uint NtCreateFile(
        out SafeFileHandle? file, uint access, ref ObjectAttributes attributes, out IoStatusBlock ioStatus,
        IntPtr allocationSize, uint fileAttributes, uint share, uint disposition, uint options,
        IntPtr extendedAttributes, uint extendedAttributesLength);
}
