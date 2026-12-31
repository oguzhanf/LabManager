using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using LabManager.Core.Cleanup;

namespace LabManager.Core.Folders;

/// <summary>What a folder of the labs is for. That decides who may do what in it.</summary>
public enum LabFolderKind
{
    /// <summary>The lab store of AutomatedLab. Definitions name scripts that run on this computer, and hold passwords.</summary>
    Definitions,

    /// <summary>LabSources: the ISOs, and programs and scripts that AutomatedLab runs on this computer.</summary>
    Sources,

    /// <summary>The base images and the disks of the machines.</summary>
    Machines,
}

/// <summary>
/// Who may do what in a folder of the labs. AutomatedLab runs as administrator and uses what is in it, so nobody else
/// may change it. The jobs check the same before they start, in folders.ps1.
///
/// Pure: it judges and works out rights, and somebody else reads and sets them.
/// </summary>
/// <param name="administrators">Who may do everything, besides Windows. Another account only in tests.</param>
[SupportedOSPlatform("windows")]
public sealed class FolderRules(LabFolderKind kind, string administrators = AclTrust.Administrators)
{
    public const string Everyone = "S-1-1-0";

    /// <summary>Hyper-V gives every machine an account, and this is the group of all of them.</summary>
    public const string AllMachines = "S-1-5-83-0";

    private const string HyperVAdministrators = "S-1-5-32-578";

    private const int FullControl = 0x1F01FF;
    private const int ReadOnly = 0x120089;
    private const int ReadAndRun = 0x1200A9;
    private const int ReadAndWrite = 0x12019F;

    // An entry that is only passed on can hold one of these instead of the single rights.
    private const int All = 0x10000000;
    private const int AllRun = 0x20000000;
    private const int AllWrite = 0x40000000;
    private const int AllRead = unchecked((int)0x80000000);

    // New files and folders, and attributes. Whoever has only these cannot change what is there.
    private const int Add = 0x2 | 0x4 | 0x10 | 0x100;
    private const int Change = Add | 0x40 | 0x10000 | 0x40000 | 0x80000 | All | AllWrite;
    private const int Read = 0x1 | All | AllRead;

    public LabFolderKind Kind => kind;

    /// <summary>
    /// The rights of a new folder, as SDDL. Every machine may read the files directly in the folder for machines: these are
    /// the base images. Its own disks are in folders below, and Hyper-V gives each machine access to its own. A machine that
    /// runs writes the files of a checkpoint itself, so every machine may add something, and may do everything with what it
    /// has added. Hyper-V's own folder for disks has the same rights.
    /// </summary>
    public string NewFolder =>
        $"O:{administrators}G:{administrators}D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;{administrators})" + kind switch
        {
            LabFolderKind.Sources => "(A;OICI;0x1200a9;;;BU)",
            LabFolderKind.Machines => $"(A;OINPIO;0x1200a9;;;{AllMachines})(A;CI;0x12008f;;;{AllMachines})(A;OICIIO;GA;;;CO)",
            _ => "",
        };

    /// <summary>The rights of a new file, as SDDL. It takes none from its folder, so it has them from the first moment.</summary>
    public string NewFile => $"O:{administrators}G:{administrators}D:P(A;;FA;;;SY)(A;;FA;;;{administrators})";

    /// <summary>
    /// Who can change an item, besides administrators and Windows. The owner counts, because he can give himself every right.
    /// By default everybody may add something to the lab store. That changes no lab, so it does not count here.
    /// </summary>
    public IReadOnlyList<string> OthersWhoCanChange(RawSecurityDescriptor item, bool isDirectory)
    {
        var owner = item.Owner?.Value ?? Everyone;
        var others = OthersWith(item, kind == LabFolderKind.Definitions && isDirectory ? Change & ~Add : Change);
        return IsOther(owner) ? [owner, .. others.Where(o => o != owner)] : others;
    }

    /// <summary>
    /// Who else can give himself every right on an item: its owner, and whoever may change its rights. When he has it open, he
    /// can do that also after he has lost the right.
    /// </summary>
    public IReadOnlyList<string> OthersInControl(RawSecurityDescriptor item)
    {
        var owner = item.Owner?.Value ?? Everyone;
        var others = OthersWith(item, 0x40000 | 0x80000 | All);
        return IsOther(owner) ? [owner, .. others.Where(o => o != owner)] : others;
    }

    /// <summary>
    /// Who else can read an item with passwords or disks in it, or add something to the lab store. LabSources holds no secret.
    /// </summary>
    public IReadOnlyList<string> OthersWhoCanLook(RawSecurityDescriptor item) => kind switch
    {
        LabFolderKind.Sources => [],
        LabFolderKind.Definitions => OthersWith(item, Read | Add),
        _ => OthersWith(item, Read),
    };

    /// <summary>
    /// Who an item in the folder belongs to, or who has rights of his own on it that the folder does not give him. Null when
    /// that is nobody else.
    /// </summary>
    /// <param name="except">An account that does not count.</param>
    public string? FindOtherOn(RawSecurityDescriptor item, string? except = null) =>
        item.Owner?.Value is { } owner && IsOther(owner) && owner != except ? owner
            : Entries(item).Where(e => !e.IsInherited && LetsOtherIn(e)).Select(e => e.SecurityIdentifier.Value).FirstOrDefault(sid => sid != except);

    /// <summary>
    /// An entry that gives somebody else more than he may have. In LabSources reading is fine: Hyper-V gives a machine such an
    /// entry on each ISO that it uses.
    /// </summary>
    private bool LetsOtherIn(CommonAce entry) =>
        entry.AceQualifier == AceQualifier.AccessAllowed && IsOther(entry.SecurityIdentifier.Value)
        && (entry.AccessMask & (kind == LabFolderKind.Sources ? Change : Change | Read)) != 0;

    /// <summary>Who else can rename a folder above a lab folder, and then put another one in its place.</summary>
    /// <param name="isDrive">A drive cannot be renamed, but what is directly on it can.</param>
    /// <param name="isMissing">What should be in the folder is not there, so whoever may add something can create it.</param>
    public IReadOnlyList<string> OthersWhoCanReplace(RawSecurityDescriptor above, bool isDrive, bool isMissing = false)
    {
        var owner = above.Owner?.Value ?? Everyone;
        var others = OthersWith(above, 0x40 | 0x40000 | 0x80000 | All | (isDrive ? 0 : 0x10000 | AllWrite) | (isMissing ? 0x2 | 0x4 | AllWrite : 0));
        return IsOther(owner) ? [owner, .. others.Where(o => o != owner)] : others;
    }

    private IReadOnlyList<string> OthersWith(RawSecurityDescriptor item, int rights) =>
        item.DiscretionaryAcl is null ? [Everyone] // no list means that everybody may do everything
            : [.. Entries(item).Where(e => e.AceQualifier == AceQualifier.AccessAllowed && (e.AccessMask & rights) != 0)
                .Select(e => e.SecurityIdentifier.Value).Where(IsOther).Distinct()];

    /// <summary>Whether an account, as a SID, is somebody besides administrators and Windows.</summary>
    public bool IsOther(string sid) =>
        sid != administrators && sid is not (AclTrust.System or AclTrust.Administrators or AclTrust.TrustedInstaller)
        && !IsOwnerOfNewItem(sid) && !IsSandbox(sid) && !IsOfHyperV(sid);

    /// <summary>It stands for whoever makes a new item, and he is checked himself.</summary>
    private static bool IsOwnerOfNewItem(string sid) => sid.StartsWith("S-1-3-", StringComparison.Ordinal);

    /// <summary>An app in a sandbox also needs the rights of its user, so an entry for it lets nobody else in.</summary>
    private static bool IsSandbox(string sid) => sid.StartsWith("S-1-15-", StringComparison.Ordinal);

    private bool IsOfHyperV(string sid) =>
        kind == LabFolderKind.Machines && (sid.StartsWith("S-1-5-83-", StringComparison.Ordinal) || sid == HyperVAdministrators);

    /// <summary>The folder itself once it is protected. What Hyper-V has set on a folder with machines stays.</summary>
    public RawSecurityDescriptor Protect(RawSecurityDescriptor now)
    {
        var result = new RawSecurityDescriptor(NewFolder);
        if (kind != LabFolderKind.Machines) return result;

        foreach (var entry in Entries(now).Where(e => e.SecurityIdentifier.Value is var sid && (IsOfHyperV(sid) || IsSandbox(sid))))
        {
            var kept = With(entry, entry.AceFlags & ~AceFlags.Inherited);
            if (!Entries(result).Any(kept.Equals)) result.DiscretionaryAcl!.InsertAce(result.DiscretionaryAcl.Count, kept);
        }

        return result;
    }

    /// <summary>
    /// An item in the folder, as it has to be: it belongs to administrators, nobody else has more rights on it than he may
    /// have, and it gets the rest from the folder. Null when it is like that already.
    /// </summary>
    /// <param name="folder">The rights of the folder it is in.</param>
    /// <param name="machines">
    /// The machines that use this item as their disk, or as one that their disk is based on. Each can open it afterwards, no
    /// matter how it could until now: through a right that everybody had, or one from the folder that the disk was in before.
    /// </param>
    public RawSecurityDescriptor? Clean(
        RawSecurityDescriptor now, RawSecurityDescriptor folder, bool isDirectory, IEnumerable<(Guid Machine, bool IsOwn)>? machines = null)
    {
        // Entries that refuse something go as well. One against administrators would keep them out for good.
        var own = Entries(now).Where(e => !e.IsInherited && e.AceQualifier == AceQualifier.AccessAllowed && !LetsOtherIn(e)).ToList();

        // An item can take nothing from the folder. Then it needs entries of its own for Windows and administrators. A base
        // image always takes them, because one of them lets every machine read it.
        var wasAlone = now.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected);
        var staysAlone = wasAlone && kind != LabFolderKind.Machines && HasFullControl(own, AclTrust.System) && HasFullControl(own, administrators);

        var owner = now.Owner is { } current && !IsOther(current.Value) ? current : new SecurityIdentifier(administrators);
        var list = new RawAcl(GenericAcl.AclRevision, own.Count);
        foreach (var entry in staysAlone ? own : [.. own, .. PassOn(folder, isDirectory, owner)]) list.InsertAce(list.Count, entry);

        var isClean = owner == now.Owner && staysAlone == wasAlone && now.DiscretionaryAcl is { } before && Bytes(before).SequenceEqual(Bytes(list));

        var result = isClean ? null : new RawSecurityDescriptor(Flags(staysAlone), owner, now.Group, null, list);
        foreach (var (machine, isOwn) in machines ?? []) result = Grant(result ?? now, machine, isOwn) ?? result;
        return result;
    }

    private static bool HasFullControl(IEnumerable<CommonAce> entries, string sid) => entries.Any(e =>
        e.AceQualifier == AceQualifier.AccessAllowed && e.SecurityIdentifier.Value == sid && (e.AccessMask & FullControl) == FullControl
        && !e.AceFlags.HasFlag(AceFlags.InheritOnly));

    /// <summary>What an item gets from its folder, by the rules of Windows.</summary>
    /// <param name="owner">Who the item belongs to.</param>
    private IEnumerable<CommonAce> PassOn(RawSecurityDescriptor folder, bool toDirectory, SecurityIdentifier owner)
    {
        foreach (var entry in Entries(folder))
        {
            var (files, folders) = (entry.AceFlags & AceFlags.ObjectInherit, entry.AceFlags & AceFlags.ContainerInherit);
            var goesOn = !entry.AceFlags.HasFlag(AceFlags.NoPropagateInherit);

            if (IsOwnerOfNewItem(entry.SecurityIdentifier.Value))
            {
                // It becomes one for the owner. Administrators and Windows have every right already, so only machines need it.
                if ((toDirectory ? folders : files) != 0 && IsOfHyperV(owner.Value)) yield return With(entry, AceFlags.Inherited, owner);
                if (toDirectory && goesOn && (files | folders) != 0) yield return With(entry, AceFlags.Inherited | files | folders | AceFlags.InheritOnly);
            }
            else if (!toDirectory)
            {
                if (files != 0) yield return With(entry, AceFlags.Inherited);
            }
            else if (folders != 0) yield return With(entry, AceFlags.Inherited | (goesOn ? files | folders : 0));
            else if (files != 0 && goesOn) yield return With(entry, AceFlags.Inherited | files | AceFlags.InheritOnly);
        }
    }

    /// <summary>
    /// A disk with an entry for one machine. Null when the machine has the rights it needs. Hyper-V sets this entry when a
    /// disk is attached, and Microsoft's advice for a machine that is refused its disk is to add it again.
    /// </summary>
    /// <param name="isOwn">The disk of this machine. False for one that its disk is based on, which it only reads.</param>
    public static RawSecurityDescriptor? Grant(RawSecurityDescriptor disk, Guid machine, bool isOwn)
    {
        if (disk.DiscretionaryAcl is null) return null; // everybody may do everything

        var account = AccountOf(machine);
        var needed = isOwn ? ReadAndWrite : ReadOnly;
        var has = Entries(disk)
            .Where(e => e.AceQualifier == AceQualifier.AccessAllowed && !e.AceFlags.HasFlag(AceFlags.InheritOnly) && e.SecurityIdentifier.Value is var sid && (sid == account || sid == AllMachines))
            .Aggregate(0, (rights, e) => rights | e.AccessMask);
        if ((has & needed) == needed) return null;

        // Entries of its own come before those that the folder passes on.
        var list = new RawAcl(Bytes(disk.DiscretionaryAcl), 0);
        list.InsertAce(Entries(disk).Count(e => !e.IsInherited),
            new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, isOwn ? FullControl : ReadAndRun, new SecurityIdentifier(account), false, null));
        return new RawSecurityDescriptor(Flags(disk.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected)), disk.Owner, disk.Group, null, list);
    }

    /// <summary>The account that Hyper-V gives a machine: "NT VIRTUAL MACHINE\id".</summary>
    public static string AccountOf(Guid machine)
    {
        var id = machine.ToByteArray();
        return $"S-1-5-83-1-{string.Join('-', Enumerable.Range(0, 4).Select(i => BitConverter.ToUInt32(id, i * 4)))}";
    }

    private static ControlFlags Flags(bool standsAlone) => ControlFlags.DiscretionaryAclPresent | (standsAlone
        ? ControlFlags.DiscretionaryAclProtected
        : ControlFlags.DiscretionaryAclAutoInherited | ControlFlags.DiscretionaryAclAutoInheritRequired);

    private static CommonAce With(CommonAce entry, AceFlags flags, SecurityIdentifier? who = null) => new(flags, entry.AceQualifier,
        flags.HasFlag(AceFlags.InheritOnly) ? entry.AccessMask : Single(entry.AccessMask), who ?? entry.SecurityIdentifier, entry.IsCallback, entry.GetOpaque());

    /// <summary>The single rights. Windows only looks at these when it checks an entry.</summary>
    private static int Single(int rights) => (rights & 0x0FFFFFFF)
        | ((rights & All) != 0 ? FullControl : 0) | ((rights & AllRead) != 0 ? ReadOnly : 0)
        | ((rights & AllWrite) != 0 ? 0x120116 : 0) | ((rights & AllRun) != 0 ? 0x1200A0 : 0);

    private static IEnumerable<CommonAce> Entries(RawSecurityDescriptor item) => item.DiscretionaryAcl?.OfType<CommonAce>() ?? [];

    private static byte[] Bytes(RawAcl list)
    {
        var bytes = new byte[list.BinaryLength];
        list.GetBinaryForm(bytes, 0);
        return bytes;
    }
}
