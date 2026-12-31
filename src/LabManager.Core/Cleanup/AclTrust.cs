namespace LabManager.Core.Cleanup;

/// <summary>One access-control entry, reduced to what the trust decision needs.</summary>
/// <param name="Sid">The principal's SID in string form.</param>
/// <param name="Allow">True for an allow entry. Deny entries are ignored (the decision is conservative).</param>
/// <param name="Rights">FileSystemRights bit mask.</param>
/// <param name="InheritOnly">True when the entry only applies to children, not to this object.</param>
public sealed record AceInfo(string Sid, bool Allow, long Rights, bool InheritOnly = false);

/// <summary>
/// Decides whether a file or folder can be trusted as written by an administrator:
/// owned by Administrators, SYSTEM or TrustedInstaller, and writable by no one else.
/// Pure so it can be tested without touching real permissions.
/// </summary>
public static class AclTrust
{
    public const string System = "S-1-5-18";
    public const string Administrators = "S-1-5-32-544";
    public const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    private static readonly HashSet<string> TrustedOwners =
        new(StringComparer.OrdinalIgnoreCase) { System, Administrators, TrustedInstaller };

    // Principals allowed to hold write access. TrustedInstaller may, Users never may.
    private static readonly HashSet<string> TrustedWriters =
        new(StringComparer.OrdinalIgnoreCase) { System, Administrators, TrustedInstaller };

    private const long WriteMask =
        0x2          // WriteData / CreateFiles
        | 0x4        // AppendData / CreateDirectories
        | 0x10       // WriteExtendedAttributes
        | 0x40       // DeleteSubdirectoriesAndFiles
        | 0x100      // WriteAttributes
        | 0x10000    // Delete
        | 0x40000    // ChangePermissions
        | 0x80000    // TakeOwnership
        | 0x10000000 // GenericAll
        | 0x40000000; // GenericWrite

    // On a folder, adding new entries and touching attributes does not let anyone
    // change or replace what is already in it. ProgramData grants Users exactly this
    // by default, so it is tolerated there. Deleting entries, changing permissions
    // or taking ownership is not.
    private const long FolderTolerated = 0x2 | 0x4 | 0x10 | 0x100;

    /// <param name="nameOf">Names an account for people. Without it, the reason has the SID.</param>
    /// <returns>Null when trusted, otherwise the reason it is not.</returns>
    public static string? Evaluate(string? ownerSid, IEnumerable<AceInfo> aces, bool isFolder = false, Func<string, string>? nameOf = null)
    {
        nameOf ??= sid => sid;
        var mask = isFolder ? WriteMask & ~FolderTolerated : WriteMask;

        if (string.IsNullOrEmpty(ownerSid)) return "its owner could not be determined";
        if (!TrustedOwners.Contains(ownerSid)) return $"it is owned by {nameOf(ownerSid)}, not Administrators or SYSTEM";

        foreach (var ace in aces)
        {
            if (!ace.Allow || ace.InheritOnly) continue;
            if ((ace.Rights & mask) == 0) continue;
            if (!TrustedWriters.Contains(ace.Sid)) return $"{nameOf(ace.Sid)} has write access to it";
        }

        return null;
    }
}
