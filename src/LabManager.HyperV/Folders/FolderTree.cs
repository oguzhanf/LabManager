using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using Microsoft.Win32.SafeHandles;

namespace LabManager.HyperV.Folders;

/// <summary>Something in a folder that belongs to somebody else, gives somebody else rights, or leads somewhere else.</summary>
/// <param name="Path">From the folder on: "ISOs\server.iso".</param>
/// <param name="Who">The account, as a SID. Empty when that cannot be read, or when it is not about an account.</param>
/// <param name="OtherName">Where the same file is as well, outside of the folder: a hard link. Its rights count there too.</param>
public sealed record ForeignItem(string Path, string Who, bool IsLink = false, string? OtherName = null)
{
    /// <summary>A change of it would also be one in another place.</summary>
    public bool IsElsewhere => IsLink || OtherName is not null;
}

/// <summary>What was found about the rights of a folder and everything in it.</summary>
public sealed record FolderReport(string Path, LabFolderKind Kind)
{
    public bool Exists { get; init; }

    /// <summary>Why it can neither be used nor protected, as a sentence. Null when it can.</summary>
    public string? Obstacle { get; init; }

    /// <summary>The account it belongs to, as a SID.</summary>
    public string Owner { get; init; } = "";

    /// <summary>Who else can change what is in it, as SIDs.</summary>
    public IReadOnlyList<string> ChangedBy { get; init; } = [];

    /// <summary>Who else can read passwords or disks in it, or add a lab.</summary>
    public IReadOnlyList<string> SeenBy { get; init; } = [];

    public IReadOnlyList<ForeignItem> Foreign { get; init; } = [];

    /// <summary>How many files and folders are in it.</summary>
    public int Items { get; init; }

    public bool IsProtected => Exists && Obstacle is null && ChangedBy.Count == 0 && SeenBy.Count == 0 && Foreign.Count == 0;
}

/// <summary>A disk that a machine uses.</summary>
/// <param name="IsOwn">False for a disk that the disk of the machine is based on.</param>
public sealed record MachineDisk(Guid Id, string Name, string Path, bool IsOwn);

/// <summary>
/// Reads and sets the rights of a folder and everything in it. Each item is opened without following links, and is
/// judged and changed through that handle, so nobody can put something else in its place in between.
/// </summary>
/// <param name="administrators">Who may do everything, besides Windows. Another account only in tests.</param>
/// <param name="own">The account of the user. Another one only in tests.</param>
public sealed partial class FolderTree(LabFolderKind kind, string administrators = AclTrust.Administrators, string? own = null)
{
    /// <summary>Where the lab store keeps the labs.</summary>
    private const string Labs = "Labs";

    private readonly FolderRules _rules = new(kind, administrators);
    private readonly string _own = own ?? Accounts.Own;

    /// <summary>Creates a folder that has its rights from the first moment, with those above it that are missing. One that exists stays as it is.</summary>
    public void Create(string path)
    {
        if (Directory.Exists(path)) return;

        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(_rules.NewFolder);
        new DirectoryInfo(path).Create(security);
    }

    /// <summary>Reads the rights of a folder on this computer.</summary>
    public static FolderReport Inspect(string path, LabFolderKind kind, CancellationToken cancellationToken) => new FolderTree(kind).Inspect(path, cancellationToken);

    /// <summary>Only reads.</summary>
    public FolderReport Inspect(string path, CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path); // the definition of a lab can have "/" in it
        var report = new FolderReport(path, _rules.Kind)
        {
            Exists = Directory.Exists(path),

            // The lab store has a place of its own, below a folder of Windows.
            Obstacle = _rules.Kind != LabFolderKind.Definitions && FindProblemAbove(path) is { } problem ? $"'{path}' cannot be protected: {problem}" : null,
        };
        if (!report.Exists || report.Obstacle is not null) return report;

        using var root = FolderItem.Open(path, toChange: false);
        if (root.IsLink)
            return report with { Obstacle = $"'{path}' is a link to '{new DirectoryInfo(path).LinkTarget}'. {(_rules.Kind == LabFolderKind.Definitions ? "Replace it with" : "Choose")} the folder itself." };
        if (!root.HasRights) return report with { Obstacle = $"The drive of '{path}' keeps no rights for files, so everybody can change what is on it. Use a drive with NTFS." };

        var rights = root.Rights;
        var (changedBy, seenBy) = (_rules.OthersWhoCanChange(rights, isDirectory: true), _rules.OthersWhoCanLook(rights));
        var foreign = new List<ForeignItem>();
        var items = 0;

        // Not one call for each level: whoever may add a folder can make thousands of levels.
        var folders = new Stack<string>([root.Path]);
        while (folders.TryPop(out var folder))
        {
            string[] content;
            try { content = Directory.GetFileSystemEntries(folder); }
            catch (UnauthorizedAccessException) when (folder != root.Path)
            {
                var closed = Path.GetRelativePath(root.Path, folder);
                if (!foreign.Any(f => f.Path == closed)) foreign.Add(new(closed, ""));
                continue;
            }
            catch (DirectoryNotFoundException) when (folder != root.Path) { continue; } // gone since

            foreach (var found in content)
            {
                cancellationToken.ThrowIfCancellationRequested();
                items++;

                var name = Path.GetRelativePath(root.Path, found);
                FolderItem item;
                try { item = FolderItem.Open(found, toChange: false); }
                catch (Win32Exception ex) { if (!FolderItem.IsGone(ex)) foreign.Add(new(name, "")); continue; }

                using (item)
                {
                    if (item.IsLink) { foreign.Add(new(name, "", IsLink: true)); continue; }
                    if (_rules.Kind != LabFolderKind.Definitions && item.FindNameOutside(root.Path) is { } otherName) foreign.Add(new(name, "", OtherName: otherName));

                    // What everything in the folder has is said about the folder, not about each item. And of two people, the
                    // one who is not the user counts.
                    var now = item.Rights;
                    var who = _rules.FindOtherOn(now, except: _own) ?? _rules.FindOtherOn(now)
                        ?? (changedBy.Count == 0 ? _rules.OthersWhoCanChange(now, item.IsDirectory).FirstOrDefault() : null)
                        ?? (seenBy.Count == 0 ? _rules.OthersWhoCanLook(now).FirstOrDefault() : null);
                    if (who is not null) foreign.Add(new(name, who));
                    if (item.IsDirectory) folders.Push(item.Path);
                }
            }
        }

        return report with { Owner = rights.Owner?.Value ?? "", ChangedBy = changedBy, SeenBy = seenBy, Foreign = foreign, Items = items };
    }

    /// <summary>
    /// Lets only administrators and Windows change the folder and what is in it, and gives them what belongs to somebody
    /// else. In the lab store, labs of other people stay as they are: they would count as checked otherwise.
    /// </summary>
    /// <param name="disks">The disks of all machines. Each machine can open its own afterwards.</param>
    /// <exception cref="InvalidOperationException">Another program has something open that it could still change. That stays as it was.</exception>
    public void Protect(string path, IEnumerable<MachineDisk> disks, CancellationToken cancellationToken = default)
    {
        using var privileges = new FilePrivileges();
        using var root = FolderItem.Open(path, toChange: true);
        if (root.IsLink || !root.HasRights) throw new InvalidOperationException($"The rights of '{path}' cannot be set: it is a link, or its drive keeps none.");

        var here = DisksIn(root.Path, disks);
        var rights = _rules.Protect(root.Rights);
        var open = new List<string>();
        if (TakeControl(root, root.Rights, rights, open))
        {
            if (_rules.Kind == LabFolderKind.Definitions) ProtectStore(root.Path, rights, open, cancellationToken);
            else CleanBelow(root.Path, rights, here, open, cancellationToken);
        }

        if (open.Count == 0) return;
        throw new InvalidOperationException(
            $"Another program could still change this, because it has it open: {string.Join("; ", open.Take(3))}{(open.Count > 3 ? $"; and {open.Count - 3} more" : "")}. It is not protected, and no job uses it. " +
            $"Close that program, or restart this computer. Then protect '{path}' again.");
    }

    /// <summary>
    /// Sets the rights of an item. Windows checks rights when something is opened and not again. So a program of somebody
    /// else that has it open, and could change its rights, could give them back to him later. The item keeps its rights then,
    /// and nobody takes it for a protected one.
    /// </summary>
    /// <param name="open">Gets what is said about it.</param>
    private bool TakeControl(FolderItem item, RawSecurityDescriptor now, RawSecurityDescriptor? next, List<string> open)
    {
        if (next is null) return true;
        item.Set(next);
        if (_rules.OthersInControl(now).Count == 0 || OtherPrograms.Describe(item.FindUsers(), _rules.IsOther, couldChangeRights: true) is not { } programs) return true;

        item.Set(now);
        open.Add($"'{item.Path}' in {programs}");
        return false;
    }

    /// <summary>
    /// The disks that are in a folder, by the place where each really is. Hyper-V can know a disk by a path that leads
    /// through a link, and that path does not start with the one of the folder.
    /// </summary>
    internal static ILookup<string, MachineDisk> DisksIn(string folder, IEnumerable<MachineDisk> disks)
    {
        var real = FolderItem.FindRealPath(folder) ?? folder;
        return disks.Select(d => (Disk: d, Path: FolderItem.FindRealPath(d.Path)))
            .Where(d => d.Path is not null && IsBelow(d.Path, real)) // a machine can name a disk that is gone
            .ToLookup(d => d.Path!, d => d.Disk, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>From the top down: nobody can add something to a folder any more when its content is looked at.</summary>
    /// <param name="open">Gets what stays as it was, because another program has it open.</param>
    private void CleanBelow(string root, RawSecurityDescriptor rootRights, ILookup<string, MachineDisk> disks, List<string> open, CancellationToken cancellationToken)
    {
        var folders = new Stack<(string Path, RawSecurityDescriptor Rights)>([(root, rootRights)]);
        while (folders.TryPop(out var folder))
        {
            foreach (var found in Directory.GetFileSystemEntries(folder.Path))
            {
                cancellationToken.ThrowIfCancellationRequested();

                FolderItem item;
                try { item = FolderItem.Open(found, toChange: true); }
                catch (Win32Exception ex) when (FolderItem.IsGone(ex)) { continue; }

                using (item)
                {
                    // The check afterwards says so. What is changed here would change in the other place as well.
                    if (item.IsLink || !IsBelow(item.Path, root) || item.FindNameOutside(root) is not null) continue;

                    var now = item.Rights;
                    var next = _rules.Clean(now, folder.Rights, item.IsDirectory, disks[item.Path].Select(d => (d.Id, d.IsOwn)));

                    // Nobody can open it to write while this is open, and with the new rights nobody can afterwards.
                    using var alone = IsRunFromHere(item, root, disks) && _rules.OthersWhoCanChange(now, isDirectory: false).Count > 0 ? item.OpenWithoutWriters() : item;
                    if (alone is null)
                    {
                        open.Add($"'{item.Path}'{(OtherPrograms.Describe(item.FindUsers(), _rules.IsOther) is { } programs ? $" in {programs}" : "")}");
                        continue;
                    }

                    if (TakeControl(alone, now, next, open) && item.IsDirectory) folders.Push((item.Path, next ?? now));
                }
            }
        }
    }

    /// <summary>
    /// A file that is run or installed as it is: everything in LabSources, and the base images, which are directly in the
    /// folder for machines. The disk of a machine is open while it runs.
    /// </summary>
    private bool IsRunFromHere(FolderItem item, string root, ILookup<string, MachineDisk> disks) => !item.IsDirectory && _rules.Kind switch
    {
        LabFolderKind.Sources => true,
        LabFolderKind.Machines => Path.GetDirectoryName(item.Path) == root && !disks[item.Path].Any(d => d.IsOwn),
        _ => false,
    };

    /// <summary>
    /// Says which folder above this one is a link or can be renamed by somebody else, and what helps. The path would then
    /// lead to something else. Null when there is none.
    /// </summary>
    /// <param name="isMissing">The file or folder is not there, and nobody else may be able to create it.</param>
    public string? FindProblemAbove(string path, bool isMissing = false)
    {
        for (var above = Path.GetDirectoryName(path.TrimEnd('\\')); above is not null; above = Path.GetDirectoryName(above))
        {
            if (!Directory.Exists(above)) continue; // it is created together with the folder

            using var item = FolderItem.Open(above, toChange: false);
            if (item.IsLink) return $"'{above}' is a link to another place. Use the folder that it leads to.";

            var isDrive = Path.GetPathRoot(above) == above;
            if (_rules.OthersWhoCanReplace(item.Rights, isDrive, isMissing).FirstOrDefault() is { } who)
            {
                return isMissing ? $"'{path}' does not exist, and can be created by {Accounts.Describe([who])}."
                    : $"{(isDrive ? "What is on " : "")}'{above}' can be renamed by {Accounts.Describe([who])}, and another folder put in its place. Let only administrators change it.";
            }

            isMissing = false;
        }

        return null;
    }

    /// <summary>
    /// The first link in a folder, or the first item that somebody else can change, as a sentence. The folder itself counts
    /// as well. Null when there is none.
    /// </summary>
    /// <param name="path">A folder, or a single file.</param>
    /// <param name="isAlone">What is in the folder does not count.</param>
    public string? FindOpenItem(string path, bool isAlone = false)
    {
        var items = new Stack<string>([path]);
        while (items.TryPop(out var next))
        {
            try
            {
                using var item = FolderItem.Open(next, toChange: false);
                if (item.IsLink) return $"'{next}' is a link to another place.";
                if (_rules.OthersWhoCanChange(item.Rights, item.IsDirectory).FirstOrDefault() is { } who) return $"'{next}' can be changed by {Accounts.Describe([who])}.";
                foreach (var found in item.IsDirectory && !isAlone ? Directory.GetFileSystemEntries(next) : []) items.Push(found);
            }
            catch (Win32Exception ex) when (FolderItem.IsGone(ex)) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException) { return ex.Message; }
        }

        return null;
    }

    internal static bool IsBelow(string path, string folder) => path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One open file or folder. A link is opened itself, not what it leads to.</summary>
internal sealed class FolderItem : IDisposable
{
    private const uint ReadControl = 0x20000, WriteDac = 0x40000, WriteOwner = 0x80000, ReadAttributes = 0x80, ReadData = 0x1;
    private const uint ShareAll = 7, ShareWithoutWriters = 5, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const int InUse = 32, NoMoreItems = 38;
    private const uint Owner = 1, List = 4;
    private const uint AttributeDirectory = 0x10, AttributeReparsePoint = 0x400;

    /// <summary>Junctions and symbolic links have this bit. Files that Windows compresses or stores once do not.</summary>
    private const uint LeadsElsewhere = 0x20000000;

    private const uint PersistentAcls = 8;
    private const string LongPath = @"\\?\";

    private readonly SafeFileHandle _handle;

    /// <summary>Where it really is.</summary>
    public string Path { get; }

    public bool IsDirectory { get; }
    public bool IsLink { get; }

    private FolderItem(SafeFileHandle handle, string path)
    {
        _handle = handle;
        if (!GetFileInformationByHandleEx(handle, 9 /* FileAttributeTagInfo */, out var info, (uint)Marshal.SizeOf<AttributeTag>())) throw Failure(path);

        IsDirectory = (info.Attributes & AttributeDirectory) != 0;
        IsLink = (info.Attributes & AttributeReparsePoint) != 0 && (info.Tag & LeadsElsewhere) != 0;

        var real = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, real, (uint)real.Capacity, 0);
        if (length > real.Capacity)
        {
            real = new StringBuilder((int)length);
            length = GetFinalPathNameByHandleW(handle, real, (uint)real.Capacity, 0);
        }
        if (length == 0) throw Failure(path);

        var text = real.ToString();
        if (text.StartsWith(LongPath, StringComparison.Ordinal)) text = text[LongPath.Length..];
        Path = text.Length > 3 ? text.TrimEnd('\\') : text; // a drive keeps its "\"
    }

    /// <exception cref="Win32Exception">It cannot be opened.</exception>
    public static FolderItem Open(string path, bool toChange) => Open(path, toChange ? WriteDac | WriteOwner : 0, ShareAll);

    /// <summary>To copy its content.</summary>
    /// <exception cref="Win32Exception">It cannot be opened.</exception>
    public static FolderItem OpenToRead(string path) => Open(path, ReadData, ShareAll);

    /// <summary>
    /// The same file again, to change its rights, so that nobody can open it to write meanwhile. Null when somebody has it
    /// open to write already.
    /// </summary>
    public FolderItem? OpenWithoutWriters()
    {
        // Without reading, Windows would not compare this with what others do.
        try { return Open(Path, WriteDac | WriteOwner | ReadData, ShareWithoutWriters); }
        catch (Win32Exception ex) when (IsInUse(ex)) { return null; }
    }

    private static FolderItem Open(string path, uint access, uint share)
    {
        var handle = CreateFileW(LongPath + path, ReadControl | ReadAttributes | access, share, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        try
        {
            return handle.IsInvalid ? throw Failure(path) : new FolderItem(handle, path);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Whether an item could not be opened because it is not there any more.</summary>
    public static bool IsGone(Win32Exception problem) => problem.NativeErrorCode is 2 or 3; // no such file, no such path

    /// <summary>Whether an item could not be opened because another program has it open and lets nobody else do this.</summary>
    public static bool IsInUse(Win32Exception problem) => problem.NativeErrorCode == InUse;

    /// <summary>What is in the file. It has to be open to read, and is closed together with the stream.</summary>
    public Stream Content => new FileStream(_handle, FileAccess.Read);

    /// <summary>
    /// Another name of the same file, outside of a folder. A file with several names has its rights and its content only once.
    /// Null when there is none.
    /// </summary>
    /// <param name="folder">Where it really is.</param>
    public string? FindNameOutside(string folder)
    {
        if (IsDirectory || !GetFileInformationByHandle(_handle, out var info) || info.Names < 2) return null;

        var drive = System.IO.Path.GetPathRoot(Path)!.TrimEnd('\\');
        var name = new StringBuilder(LongestPath);
        var length = (uint)name.Capacity;
        var search = FindFirstFileNameW(LongPath + Path, 0, ref length, name);
        if (search == InvalidHandle) throw Failure(Path);
        try
        {
            do
            {
                // From the drive on: "\LabSources\Tools\x.exe".
                if (!FolderTree.IsBelow(drive + name, folder)) return drive + name;
                length = (uint)name.Capacity;
            }
            while (FindNextFileNameW(search, ref length, name));

            return Marshal.GetLastWin32Error() == NoMoreItems ? null : throw Failure(Path);
        }
        finally { FindClose(search); }
    }

    /// <summary>
    /// The processes that have it open, or a view of it in their memory. This one is among them. Restart Manager of Windows
    /// asks the same, but only for files. Empty when the drive does not tell.
    /// </summary>
    public IReadOnlyList<int> FindUsers()
    {
        for (var size = 1024; size <= 1 << 20; size *= 4)
        {
            // A count, and then the number of each process. All have the size of a pointer.
            var answer = new byte[size];
            var status = NtQueryInformationFile(_handle, out _, answer, (uint)size, 47 /* FileProcessIdsUsingFileInformation */);
            if (status == 0) return [.. Enumerable.Range(1, BitConverter.ToInt32(answer)).Select(i => (int)BitConverter.ToInt64(answer, i * sizeof(long)))];
            if (status != TooSmall) return [];
        }

        return [];
    }

    private const int LongestPath = 32767;
    private const nint InvalidHandle = -1;
    private const uint TooSmall = 0xC0000004;

    /// <summary>Where a file or folder really is, behind every link. Null when it is not there.</summary>
    public static string? FindRealPath(string path)
    {
        try
        {
            using var handle = CreateFileW(LongPath + System.IO.Path.GetFullPath(path), ReadAttributes, ShareAll, 0, OpenExisting, BackupSemantics, 0);
            return handle.IsInvalid ? null : new FolderItem(handle, path).Path;
        }
        catch (Win32Exception) { return null; }
    }

    /// <summary>False on a drive with FAT or exFAT.</summary>
    public bool HasRights => GetVolumeInformationByHandleW(_handle, 0, 0, 0, 0, out var flags, 0, 0) && (flags & PersistentAcls) != 0;

    /// <summary>Its owner and its list of rights, as they are now.</summary>
    public RawSecurityDescriptor Rights
    {
        get
        {
            GetKernelObjectSecurity(_handle, Owner | List, null, 0, out var length);
            var bytes = new byte[length];
            if (!GetKernelObjectSecurity(_handle, Owner | List, bytes, length, out _)) throw Failure(Path);
            return new RawSecurityDescriptor(bytes, 0);
        }
    }

    /// <summary>Changes the rights of this item and of nothing below it.</summary>
    public void Set(RawSecurityDescriptor rights)
    {
        // Windows refuses to name an owner such as SYSTEM, also when he owns the item already.
        var parts = Equals(rights.Owner, Rights.Owner) ? List : Owner | List;

        var bytes = new byte[rights.BinaryLength];
        rights.GetBinaryForm(bytes, 0);
        if (!SetKernelObjectSecurity(_handle, parts, bytes)) throw Failure(Path);
    }

    public void Dispose() => _handle.Dispose();

    private static Win32Exception Failure(string path)
    {
        var error = Marshal.GetLastWin32Error();
        return new Win32Exception(error, $"'{path}' cannot be opened: {new Win32Exception(error).Message}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { public uint Attributes; public uint Tag; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation { public uint Attributes; public long Created, Used, Changed; public uint Drive, SizeHigh, SizeLow, Names, IdHigh, IdLow; }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public nint Status, Information; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint NtQueryInformationFile(SafeFileHandle file, out IoStatus status, byte[] information, uint length, int kind);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstFileNameW(string path, uint flags, ref uint length, StringBuilder name);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFileNameW(nint search, ref uint length, StringBuilder name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint search);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out AttributeTag info, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, nint name, uint nameLength, nint serial, nint longest, out uint flags, nint system, uint systemLength);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint kind, byte[]? descriptor, uint length, out uint needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint kind, byte[] descriptor);
}
