using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using LabManager.Core.Cleanup;

namespace LabManager.Core.Folders;

/// <summary>
/// The administrators of this computer. Each can do everything here once he agrees to it, but his programs run without that
/// until then. So a right of his own on a file of the app is taken away, and is no sign that somebody else was there.
/// </summary>
[SupportedOSPlatform("windows")]
public static class AdministratorAccounts
{
    /// <summary>The user himself, and the members of the group, as SIDs.</summary>
    public static IReadOnlyCollection<string> Read()
    {
        using var user = WindowsIdentity.GetCurrent();
        return user.User is { } own ? [own.Value, .. ReadMembers()] : ReadMembers();
    }

    /// <summary>
    /// What is in the group of administrators itself. An account that belongs to it through another group is left out: only
    /// its domain knows that for certain. Empty when Windows does not answer.
    /// </summary>
    public static IReadOnlyCollection<string> ReadMembers()
    {
        nint buffer = 0;
        try
        {
            // The name of the group depends on the language of Windows.
            var group = new SecurityIdentifier(AclTrust.Administrators).Translate(typeof(NTAccount)).Value;
            if (NetLocalGroupGetMembers(null, group[(group.IndexOf('\\') + 1)..], 0, out buffer, Everything, out var count, out _, 0) != 0) return [];

            return [.. Enumerable.Range(0, (int)count).Select(i => new SecurityIdentifier(Marshal.ReadIntPtr(buffer, i * nint.Size)).Value)];
        }
        catch (SystemException) { return []; } // Windows does not know the name
        finally { if (buffer != 0) NetApiBufferFree(buffer); }
    }

    private const uint Everything = uint.MaxValue;

    [DllImport("netapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint NetLocalGroupGetMembers(string? server, string group, uint level, out nint buffer, uint preferredLength, out uint read, out uint total, nint resume);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern uint NetApiBufferFree(nint buffer);
}
