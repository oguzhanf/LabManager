using System.Security.AccessControl;
using System.Security.Principal;

namespace LabManager.Automation;

/// <summary>
/// The file operations that jobs need in the state folder.
///
/// <see cref="SecureStateFiles"/> is the only version the app uses. The interface is internal so that tests,
/// which are usually not elevated and so cannot create Administrators-owned files, can run the same job code
/// on an ordinary folder.
/// </summary>
internal interface IStateFiles
{
    /// <summary>Throws unless this process has verified the whole state folder (see <see cref="SecureStateRoot.RequireVetted"/>).</summary>
    void RequireVetted(string root);

    /// <summary>Throws unless the path is a real file or folder that only administrators can have put there.</summary>
    void AssertTrusted(string path);

    /// <summary>Creates a folder below the state folder, or takes an existing one after checking it.</summary>
    void PrepareDirectory(string root, string path);

    /// <summary>Creates a new file. Never opens an existing one.</summary>
    FileStream CreateNewFile(string path, FileShare share);
}

internal sealed class SecureStateFiles : IStateFiles
{
    private const string NeedsWindows = "Lab Manager jobs need Windows.";

    public void RequireVetted(string root) => SecureStateRoot.RequireVetted(root);

    public void AssertTrusted(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(NeedsWindows);
        SecureStateRoot.AssertTrusted(path);
    }

    public void PrepareDirectory(string root, string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(NeedsWindows);

        // The whole state root first: every folder below inherits from it.
        SecureStateRoot.Ensure(root, vetChildren: false); // the full walk ran at start-up (RequireVetted)

        var info = SecureStateRoot.CreateDirectory(path);

        // Before SetAccessControl: never adopt a link or a folder someone else owns.
        SecureStateRoot.AssertTrusted(path);

        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        var security = new DirectorySecurity();
        security.SetOwner(administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        foreach (var sid in new[] { administrators, system })
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));

        info.SetAccessControl(security);
    }

    public FileStream CreateNewFile(string path, FileShare share)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(NeedsWindows);
        return SecureStateRoot.CreateNewFile(path, share);
    }
}
