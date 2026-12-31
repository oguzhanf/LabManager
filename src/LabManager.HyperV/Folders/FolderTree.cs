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
/// <param name="Who">The account, as a SID. Empty when that cannot be read.</param>
public sealed record ForeignItem(string Path, string Who, bool IsLink = false);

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
public sealed class FolderTree(LabFolderKind kind, string administrators = AclTrust.Administrators, string? own = null)
{
    /// <summary>Where the lab store keeps the labs.</summary>
    private const string Labs = @"Labs\";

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
    public void Protect(string path, IEnumerable<MachineDisk> disks, CancellationToken cancellationToken = default)
    {
        using var privileges = new FilePrivileges();
        using var root = FolderItem.Open(path, toChange: true);
        if (root.IsLink || !root.HasRights) throw new InvalidOperationException($"The rights of '{path}' cannot be set: it is a link, or its drive keeps none.");

        var here = DisksIn(root.Path, disks);
        var rights = _rules.Protect(root.Rights);
        root.Set(rights);
        CleanBelow(root.Path, rights, here, leavesOthersInLabs: _rules.Kind == LabFolderKind.Definitions, cancellationToken);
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

    /// <summary>Gives administrators one lab of somebody else, or what somebody else has in a lab.</summary>
    /// <param name="path">The folder of the lab.</param>
    public void TakeOver(string path, CancellationToken cancellationToken = default)
    {
        using var privileges = new FilePrivileges();
        using var store = FolderItem.Open(Path.GetDirectoryName(path)!, toChange: false);
        using var lab = FolderItem.Open(path, toChange: true);
        if (lab.IsLink || !IsBelow(lab.Path, store.Path)) throw new InvalidOperationException($"'{path}' is a link, so it stays as it is.");

        var now = lab.Rights;
        var next = _rules.Clean(now, store.Rights, isDirectory: true);
        if (next is not null) lab.Set(next);
        CleanBelow(lab.Path, next ?? now, DisksIn(lab.Path, []), leavesOthersInLabs: false, cancellationToken);
    }

    /// <summary>From the top down: nobody can add something to a folder any more when its content is looked at.</summary>
    private void CleanBelow(string root, RawSecurityDescriptor rootRights, ILookup<string, MachineDisk> disks, bool leavesOthersInLabs, CancellationToken cancellationToken)
    {
        var folders = new Stack<(string Path, RawSecurityDescriptor Rights)>([(root, rootRights)]);
        while (folders.TryPop(out var folder))
        {
            foreach (var found in Directory.GetFileSystemEntries(folder.Path))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // It is only looked at first, because an item of somebody else can refuse administrators.
                var staysWithOther = leavesOthersInLabs && Path.GetRelativePath(root, found).StartsWith(Labs, StringComparison.OrdinalIgnoreCase);
                if (staysWithOther && IsOfOther(found)) continue;

                FolderItem item;
                try { item = FolderItem.Open(found, toChange: true); }
                catch (Win32Exception ex) when (FolderItem.IsGone(ex)) { continue; }

                using (item)
                {
                    if (item.IsLink || !IsBelow(item.Path, root)) continue; // the check afterwards says so

                    var now = item.Rights;
                    if (staysWithOther && _rules.FindOtherOn(now, except: _own) is not null) continue;

                    var next = _rules.Clean(now, folder.Rights, item.IsDirectory, disks[item.Path].Select(d => (d.Id, d.IsOwn)));
                    if (next is not null) item.Set(next);
                    if (item.IsDirectory) folders.Push((item.Path, next ?? now));
                }
            }
        }
    }

    /// <summary>Whether something in a lab stays as it is. A link does as well.</summary>
    private bool IsOfOther(string path)
    {
        try
        {
            using var item = FolderItem.Open(path, toChange: false);
            return item.IsLink || _rules.FindOtherOn(item.Rights, except: _own) is not null;
        }
        catch (Win32Exception ex) { return !FolderItem.IsGone(ex); }
    }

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
            if (_rules.OthersWhoCanReplace(item.Rights, isDrive: Path.GetPathRoot(above) == above, isMissing).FirstOrDefault() is { } who)
            {
                return isMissing ? $"'{path}' does not exist, and can be created by {Accounts.Describe([who])}."
                    : $"'{above}' can be renamed by {Accounts.Describe([who])}, and another folder put in its place. Let only administrators change it.";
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
    private const uint ReadControl = 0x20000, WriteDac = 0x40000, WriteOwner = 0x80000, ReadAttributes = 0x80;
    private const uint ShareAll = 7, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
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
    public static FolderItem Open(string path, bool toChange)
    {
        var handle = CreateFileW(LongPath + path, ReadControl | ReadAttributes | (toChange ? WriteDac | WriteOwner : 0), ShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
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
