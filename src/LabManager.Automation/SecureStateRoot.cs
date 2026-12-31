using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using LabManager.Core.Folders;
using LabManager.Core.PowerShell;
using Microsoft.Win32.SafeHandles;

namespace LabManager.Automation;

/// <summary>
/// Secures %ProgramData%\LabManager as a whole.
///
/// Default ProgramData permissions let an ordinary user pre-create a folder there
/// and own it. Such a user could swap Jobs, Requests or Scripts underneath an
/// elevated process, reading request secrets or planting files the worker runs. So
/// the root must be owned by Administrators or SYSTEM, must not be a reparse point,
/// and carries a protected DACL (SYSTEM and Administrators only) that every
/// subfolder inherits. The owner alone says too little: a folder that an administrator
/// made at the root of a drive can be changed, and moved here, by every user.
///
/// An earlier version created the folder without hardening, so planted children may
/// already exist. After the root is locked, every child is inspected by handle without
/// following links: links, hard-linked files and entries that anyone else owns or can change are moved
/// into a quarantine folder (never followed or deleted); the rest (including entries an older
/// version left owned by the current user) get owner Administrators and a protected SYSTEM + Administrators DACL.
/// Another administrator of this computer counts like the user himself, see <see cref="AdministratorAccounts"/>.
/// Only for settings that decide what may run neither of them is an exception, see <see cref="DecisiveSettings"/>.
///
/// The HyperV project has its own SecureStateRootCheck for the ssh-key folder, which also
/// validates the DACL; it cannot reference this assembly, so keep the two in step.
/// </summary>
public static class SecureStateRoot
{
    public const string AdministratorsSid = "S-1-5-32-544";
    public const string SystemSid = "S-1-5-18";

    public enum Verdict
    {
        /// <summary>Does not exist yet: create it with the secure ACL.</summary>
        Missing,

        /// <summary>Owned by Administrators or SYSTEM and a real directory.</summary>
        Trusted,

        /// <summary>Owned by someone else: content may have been planted.</summary>
        UntrustedOwner,

        /// <summary>The owner is right, but others can change what is in it: the same.</summary>
        OpenToOthers,

        /// <summary>A junction or symlink: the real directory is somewhere else.</summary>
        ReparsePoint,
    }

    /// <param name="Path">The secured root.</param>
    /// <param name="QuarantinedPath">Where an untrusted root directory was moved, or null.</param>
    /// <param name="QuarantinedChildren">Entries inside the root that were links, hard-linked, or that others own or can
    /// change, and were moved to <paramref name="ChildQuarantinePath"/>. Empty when none.</param>
    /// <param name="ChildQuarantinePath">The <c>LabManager.untrusted-...</c> folder next to the root, or null.</param>
    public sealed record EnsureResult(
        string Path, string? QuarantinedPath,
        IReadOnlyList<string> QuarantinedChildren, string? ChildQuarantinePath)
    {
        public EnsureResult(string path, string? quarantinedPath) : this(path, quarantinedPath, [], null) { }

        /// <summary>The settings that are gone from their place. They were moved alone, or together with a folder.</summary>
        public IReadOnlyList<SettingFile> LostSettings { get; init; } = [];

        /// <summary>Which settings the user has to make again, and why. Null when it is none.</summary>
        public string? SettingsMessage()
        {
            var names = LostSettings.Select(s => s.What).Distinct().ToList();
            return names.Count == 0 ? null
                : $"Programs without administrator rights could change {(names.Count == 1 ? names[0] : $"{string.Join(", ", names[..^1])} and {names[^1]}")}. " +
                  "Lab Manager does not use what was saved there any more, so please choose again.";
        }

        /// <summary>Warning text for the quarantined children, or null when nothing was moved.</summary>
        public string? ChildQuarantineMessage()
        {
            if (QuarantinedChildren.Count == 0 || ChildQuarantinePath is null) return null;

            var others = QuarantinedChildren.Except(LostSettings.Select(s => s.Path), StringComparer.OrdinalIgnoreCase).Count();
            var rest = others == 0
                ? $"The old files were moved to {ChildQuarantinePath}. You can delete that folder."
                : $"{others} {(others == 1 ? "entry" : "entries")} in {Path} " +
                  $"{(others == 1 ? "was" : "were")} a link, hard-linked, or open to changes by someone else, " +
                  $"so {(others == 1 ? "it was" : "they were")} moved to {ChildQuarantinePath}. " +
                  "Inspect the folder, then delete it.";
            return SettingsMessage() is { } settings ? $"{settings} {rest}" : rest;
        }
    }

    /// <summary>What the walk learned about one entry, by handle, without following links.</summary>
    public sealed class EntryInfo(
        string path, bool isDirectory, bool isReparsePoint, int linkCount, string? ownerSid, SafeFileHandle? handle, IReadOnlyList<string>? changedBy = null)
        : IDisposable
    {
        public string Path { get; } = path;
        public bool IsDirectory { get; } = isDirectory;
        public bool IsReparsePoint { get; } = isReparsePoint;
        public int LinkCount { get; } = linkCount;
        public string? OwnerSid { get; } = ownerSid;

        /// <summary>Who can change it besides Administrators and Windows, as SIDs.</summary>
        public IReadOnlyList<string> ChangedBy { get; } = changedBy ?? [];

        internal SafeFileHandle? Handle { get; } = handle;

        public void Dispose() => Handle?.Dispose();
    }

    /// <summary>
    /// Pure decision for one entry below the root: keep it only when it is not a link, is not
    /// a hard-linked file (its ACL would change the file elsewhere), is owned by
    /// Administrators or SYSTEM, and nobody else can change it.
    ///
    /// Everything this app creates is owned by Administrators from the moment it exists (see
    /// <see cref="CreateNewFile"/>), because an object owned by the user's own SID could be
    /// re-secured by a non-elevated process of the same user. <paramref name="administrators"/>
    /// exists only for the check at the start: an entry that an older version created, or that one of them
    /// has given himself rights on, is kept so that <see cref="SecureChildren"/> secures it. Run-time checks must pass null.
    /// </summary>
    /// <param name="administrators">The user himself and the other administrators, as SIDs.</param>
    public static bool ShouldKeepChild(
        bool isReparsePoint, string? ownerSid, IReadOnlyCollection<string>? administrators = null, int linkCount = 1, IReadOnlyList<string>? changedBy = null)
    {
        administrators ??= [];
        return linkCount <= 1
            && (Evaluate(exists: true, isReparsePoint, ownerSid) == Verdict.Trusted
                || (!isReparsePoint && ownerSid is not null && administrators.Contains(ownerSid)))
            && (changedBy ?? []).All(administrators.Contains);
    }

    /// <summary>
    /// Who can change an entry besides Administrators and Windows, as SIDs, its owner included. The rules of the lab store
    /// fit here: by default everybody may add something to a folder in %ProgramData%, which changes nothing that is there.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> OthersWhoCanChange(RawSecurityDescriptor rights, bool isDirectory) =>
        new FolderRules(LabFolderKind.Definitions).OthersWhoCanChange(rights, isDirectory);

    /// <summary>Pure decision, so it can be tested without touching a file system.</summary>
    /// <param name="isOpen">Others can change what is in it.</param>
    public static Verdict Evaluate(bool exists, bool isReparsePoint, string? ownerSid, bool isOpen = false)
    {
        if (!exists) return Verdict.Missing;
        if (isReparsePoint) return Verdict.ReparsePoint;

        return ownerSid is not (AdministratorsSid or SystemSid) ? Verdict.UntrustedOwner
            : isOpen ? Verdict.OpenToOthers
            : Verdict.Trusted;
    }

    public static string DefaultRoot => WorkerHost.DefaultStateDirectory;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Vetted =
        new(StringComparer.OrdinalIgnoreCase);

    private static string Key(string root) => System.IO.Path.GetFullPath(root).TrimEnd('\\');

    /// <summary>True once <see cref="Ensure"/> has completed the full check (children vetted) for this root in this process.</summary>
    public static bool IsVetted(string root) => Vetted.ContainsKey(Key(root));

    /// <summary>
    /// Throws until the full start-up check has succeeded for this root. Job and worker start-up call
    /// this, so a failed or skipped start-up check can never fail open.
    /// </summary>
    public static void RequireVetted(string root)
    {
        if (!IsVetted(root))
            throw new InvalidOperationException(
                $"The state folder '{root}' has not been verified as secure in this session, so jobs and the worker are disabled.");
    }

    /// <summary>
    /// Makes the root safe to use. An untrusted existing directory is not adopted:
    /// it is moved to a new <c>LabManager.untrusted-...</c> folder beside it and a
    /// fresh directory is created. For a trusted root the DACL is locked first, then the
    /// children are vetted. Throws if a trustworthy root cannot be obtained.
    /// </summary>
    public static EnsureResult Ensure(string? root = null, bool vetChildren = true)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Lab Manager needs Windows.");

        root = System.IO.Path.GetFullPath(root ?? DefaultRoot).TrimEnd('\\');

        var verdict = Inspect(root);
        string? quarantined = null;
        IReadOnlyList<string> quarantinedChildren = [];
        string? childQuarantine = null;

        // Before anything is moved, and before the root is locked: its children lose the rights then that they have from it.
        var settings = vetChildren ? DecisiveSettings.FindIn(root) : [];
        List<string> open = [.. DecisiveSettings.FindOpen(settings, CouldOthersChange)];
        var profile = vetChildren && verdict == Verdict.Trusted ? DecisiveSettings.FindOpenProfile(root, CouldOthersChange) : null;
        if (profile is not null) open.Add(profile);

        if (verdict is Verdict.UntrustedOwner or Verdict.OpenToOthers or Verdict.ReparsePoint)
        {
            quarantined = NewQuarantineName(root);

            // Moves the directory (or the link itself), never what a link points at.
            Directory.Move(root, quarantined);
            verdict = Verdict.Missing;
        }

        if (verdict == Verdict.Missing)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(root)!);
            new DirectoryInfo(root).Create(BuildSecurity(setOwner: true));
        }
        else
        {
            // Lock the root first, so nothing new can be planted while the children are vetted.
            new DirectoryInfo(root).SetAccessControl(BuildSecurity(setOwner: false));
            if (Inspect(root) != Verdict.Trusted)
                throw new InvalidOperationException($"'{root}' could not be secured: it is not owned by Administrators or SYSTEM.");

            if (vetChildren) quarantinedChildren = SecureChildren(
                root, InspectNative, SecureNative, AdministratorAccounts.Read(), CreateQuarantineFolder, out childQuarantine, open);
        }

        // Someone may have raced us between the checks: never trust without re-checking.
        if (Inspect(root) != Verdict.Trusted)
            throw new InvalidOperationException(
                $"'{root}' could not be secured: it is not owned by Administrators or SYSTEM.");

        // The next process of PowerShell needs its folders, also when the app is already running.
        if (profile is not null) foreach (var folder in WorkProfile.FoldersIn(profile)) CreateDirectory(folder);

        // Without this file the defaults would count. An empty one says that the user has to choose the levels again.
        var lost = settings.Where(s => !System.IO.Path.Exists(s.Path)).ToList();
        var levels = System.IO.Path.Combine(root, SecureAccessLevelStore.FileName);
        if (lost.Any(s => s.Path.Equals(levels, StringComparison.OrdinalIgnoreCase))) CreateNewFile(levels).Dispose();

        if (vetChildren) Vetted[Key(root)] = true;

        return new EnsureResult(root, quarantined, quarantinedChildren, childQuarantine) { LostSettings = lost };
    }

    /// <summary>Whether anybody besides Administrators and Windows owns a file or can change it, also the user himself.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool CouldOthersChange(string path)
    {
        using var info = InspectNative(path);
        return info is null ? System.IO.Path.Exists(path)
            : !ShouldKeepChild(info.IsReparsePoint, info.OwnerSid, linkCount: info.LinkCount, changedBy: info.ChangedBy);
    }

    /// <summary>The owner SID of a file or directory, or null when it cannot be read.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static string? OwnerSid(FileSystemInfo entry)
    {
        try
        {
            var owner = entry is DirectoryInfo d
                ? d.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))
                : ((FileInfo)entry).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            return (owner as SecurityIdentifier)?.Value;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return null; // unreadable owner is never trusted
        }
    }

    /// <summary>
    /// Throws unless <paramref name="path"/> is a real file or directory (not a link, not a
    /// hard-linked file) owned by Administrators or SYSTEM that nobody else can change. Call
    /// before changing the ACL of, or writing into, a state subfolder.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static void AssertTrusted(string path)
    {
        if (IsTrusted(path, out var canTakeBack) || (canTakeBack && TakeBack(path))) return;

        throw new InvalidOperationException(
            $"Refusing to use '{path}': it is a link, is hard-linked, is not owned by Administrators or SYSTEM, or others can change it.");
    }

    /// <param name="canTakeBack">All that is wrong with it is a right of the user himself, or of another administrator.</param>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsTrusted(string path, out bool canTakeBack)
    {
        using var info = InspectNative(path)
            ?? throw new InvalidOperationException($"Refusing to use '{path}': it cannot be opened or does not exist.");

        var isReal = ShouldKeepChild(info.IsReparsePoint, info.OwnerSid, linkCount: info.LinkCount);
        canTakeBack = isReal && info.ChangedBy.Count > 0 && !info.ChangedBy.Except(AdministratorAccounts.Read()).Any();
        return isReal && info.ChangedBy.Count == 0;
    }

    private static readonly object TakingBack = new();

    /// <summary>
    /// Raised when something was moved out of the state folder while the app runs, on the thread that needed the folder. At
    /// the start of the app, only the result of <see cref="Ensure"/> says so.
    /// </summary>
    public static event Action<EnsureResult>? MovedWhileRunning;

    /// <summary>
    /// Takes the rights of an administrator himself away again, in the whole state folder and as at start-up. Explorer
    /// gives him full control of everything in it when he looks into the folder and chooses Continue. Without this,
    /// nothing that needs the folder would work until the next start.
    /// </summary>
    /// <returns>False when it is not in a state folder that this process has checked, or somebody else can change that one.</returns>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool TakeBack(string path)
    {
        var full = System.IO.Path.GetFullPath(path).TrimEnd('\\') + "\\";
        if (Vetted.Keys.FirstOrDefault(r => full.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) is not { } root) return false;

        lock (TakingBack)
        {
            if (IsTrusted(path, out var canTakeBack)) return true; // another thread was faster
            if (!canTakeBack || Inspect(root) != Verdict.Trusted) return false;

            var result = Ensure(root);
            if (result.ChildQuarantineMessage() is { } message)
            {
                MovedWhileRunning?.Invoke(result);
                if (!System.IO.Path.Exists(path)) throw new InvalidOperationException(message);
            }
            return IsTrusted(path, out _);
        }
    }

    /// <summary>
    /// Creates a state folder owned by Administrators with the protected SYSTEM + Administrators DACL,
    /// atomically (nothing owned by the creating user ever exists). No-op when it exists.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static DirectoryInfo CreateDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists) info.Create(BuildSecurity(setOwner: true));
        return info;
    }

    /// <summary>
    /// Creates a new state file (never opens an existing one) owned by Administrators with the protected
    /// SYSTEM + Administrators DACL, set at creation so no moment exists when the user owns it.
    /// Needs an elevated token: a filtered token cannot assign Administrators as owner.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static FileStream CreateNewFile(string path, FileShare share = FileShare.None)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        var security = new FileSecurity();
        security.SetOwner(administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { administrators, system })
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));

        return new FileInfo(path).Create(
            FileMode.CreateNew, FileSystemRights.WriteData | FileSystemRights.AppendData, share, 4096, FileOptions.None, security);
    }

    /// <summary>
    /// Walks the root without following links. Each entry is inspected through a handle opened
    /// without following reparse points; a kept entry is secured through that same handle, so a
    /// hard-linked alias can never change the ACL of a file elsewhere (those are quarantined).
    /// An entry that fails <see cref="ShouldKeepChild"/> is moved (never deleted, never followed)
    /// into a quarantine folder next to the root, which is created only when first needed.
    /// Returns the original paths that were moved. An entry that one of <paramref name="administrators"/> owns or has
    /// rights on is given to Administrators by <paramref name="secure"/> rather than moved.
    /// </summary>
    /// <param name="toMove">Files that are moved in any case.</param>
    public static IReadOnlyList<string> SecureChildren(
        string root,
        Func<string, EntryInfo?> inspect,
        Action<EntryInfo> secure,
        IReadOnlyCollection<string>? administrators,
        Func<string, string> createQuarantine,
        out string? quarantinePath,
        IReadOnlyCollection<string>? toMove = null)
    {
        var moved = new List<string>();
        string? quarantine = null;

        void Visit(string dir)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(dir).ToList())
            {
                var info = inspect(path);
                if (info is null && !System.IO.Path.Exists(path)) continue; // gone since: files come and go while the app runs

                if (info is not null && toMove?.Contains(path, StringComparer.OrdinalIgnoreCase) != true
                    && ShouldKeepChild(info.IsReparsePoint, info.OwnerSid, administrators, info.LinkCount, info.ChangedBy))
                {
                    try
                    {
                        secure(info);

                        // Jobs can be working with these files, and the app never reads one again.
                        if (info.IsDirectory && System.IO.Path.GetRelativePath(root, path) != TemporaryFolder.FolderName) Visit(path);
                    }
                    finally
                    {
                        info.Dispose();
                    }

                    continue;
                }

                // Release the handle first: a move needs the entry not to be held open.
                var isDirectory = info?.IsDirectory ?? Directory.Exists(path);
                info?.Dispose();

                quarantine ??= createQuarantine(root);
                var relative = System.IO.Path.GetRelativePath(root, path)
                    .Replace(System.IO.Path.DirectorySeparatorChar, '_');
                var target = System.IO.Path.Combine(quarantine, relative);

                // Moves the entry itself. For a link this moves the link, not its target.
                try
                {
                    if (isDirectory) Directory.Move(path, target);
                    else File.Move(path, target);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException(
                        $"Another program could change '{path}', and it cannot be set aside while something in it is open. Wait until all jobs have ended, then start Lab Manager again. ({ex.Message})", ex);
                }

                moved.Add(path);
            }
        }

        Visit(root);
        quarantinePath = quarantine;
        return moved;
    }

    private static string NewQuarantineName(string root) =>
        $"{root}.untrusted-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";

    /// <summary>
    /// Creates the quarantine folder atomically with an Administrators/SYSTEM-only protected DACL.
    /// Fails when the name exists, and verifies by handle that what was created is a real folder.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string CreateQuarantineFolder(string root)
    {
        var path = NewQuarantineName(root);
        if (Directory.Exists(path) || File.Exists(path))
            throw new IOException($"Quarantine path '{path}' already exists.");

        new DirectoryInfo(path).Create(BuildSecurity(setOwner: true));

        using var info = InspectNative(path)
            ?? throw new IOException($"Could not open the quarantine folder '{path}'.");
        if (!info.IsDirectory || info.IsReparsePoint || info.OwnerSid != AdministratorsSid)
            throw new InvalidOperationException($"The quarantine folder '{path}' is not a trusted folder.");

        return path;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Verdict Inspect(string root)
    {
        var info = new DirectoryInfo(root);
        if (!info.Exists) return Verdict.Missing;

        var reparse = info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        var rights = new RawSecurityDescriptor(info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access).GetSecurityDescriptorBinaryForm(), 0);

        // This has to be known before the root is locked: then its children lose the rights that they had from it. A right
        // of an administrator himself is taken away and no reason to start again, as for the children.
        var others = OthersWhoCanChange(rights, isDirectory: true);
        return Evaluate(exists: true, reparse, rights.Owner?.Value, isOpen: others.Count > 0 && others.Except(AdministratorAccounts.Read()).Any());
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static DirectorySecurity BuildSecurity(bool setOwner)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        var security = new DirectorySecurity();
        if (setOwner) security.SetOwner(administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        foreach (var sid in new[] { administrators, system })
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));

        return security;
    }

    // ---- handle-based inspection and securing (never follows a link) ----

    private const uint ReadControl = 0x00020000, WriteDac = 0x00040000, WriteOwner = 0x00080000, ReadAttributes = 0x80;
    private const uint ShareRead = 1, ShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const uint OwnerInfo = 1, DaclInfo = 4, ProtectedDacl = 0x80000000;
    private const int SeFileObject = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(
        SafeFileHandle handle, int type, uint info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("advapi32.dll")]
    private static extern uint SetSecurityInfo(
        SafeFileHandle handle, int type, uint info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorOwner(IntPtr descriptor, out IntPtr owner, out bool defaulted);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorDacl(IntPtr descriptor, out bool present, out IntPtr dacl, out bool defaulted);

    /// <summary>Opens without following a reparse point. Null when it cannot be opened.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static EntryInfo? InspectNative(string path)
    {
        // No FILE_SHARE_DELETE: while we hold it nobody can rename or delete the entry.
        var handle = CreateFileW(path, ReadControl | WriteDac | WriteOwner | ReadAttributes, ShareRead | ShareWrite,
            IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception();

            var attributes = (FileAttributes)info.FileAttributes;
            var isDirectory = attributes.HasFlag(FileAttributes.Directory);

            // Without its rights, an entry has no owner here, and is not trusted.
            RawSecurityDescriptor? rights = null;
            if (GetSecurityInfo(handle, SeFileObject, OwnerInfo | DaclInfo, out _, out _, out _, out _, out var descriptor) == 0)
            {
                try
                {
                    var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
                    Marshal.Copy(descriptor, bytes, 0, bytes.Length);
                    rights = new RawSecurityDescriptor(bytes, 0);
                }
                finally { LocalFree(descriptor); }
            }

            return new EntryInfo(path, isDirectory, attributes.HasFlag(FileAttributes.ReparsePoint), (int)info.NumberOfLinks,
                rights?.Owner?.Value, handle, rights is null ? null : OthersWhoCanChange(rights, isDirectory));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Owner Administrators and a protected SYSTEM + Administrators DACL, set through the open handle.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SecureNative(EntryInfo entry)
    {
        var bytes = BuildSecurity(setOwner: true).GetSecurityDescriptorBinaryForm();
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var descriptor = pinned.AddrOfPinnedObject();
            if (!GetSecurityDescriptorOwner(descriptor, out var owner, out _)) throw new Win32Exception();
            if (!GetSecurityDescriptorDacl(descriptor, out var present, out var dacl, out _) || !present)
                throw new Win32Exception();

            var error = SetSecurityInfo(entry.Handle!, SeFileObject, OwnerInfo | DaclInfo | ProtectedDacl,
                owner, IntPtr.Zero, dacl, IntPtr.Zero);
            if (error != 0) throw new Win32Exception((int)error);
        }
        finally
        {
            pinned.Free();
        }
    }
}
