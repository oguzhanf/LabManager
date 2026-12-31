using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LabManager.Core.Folders;
using LabManager.HyperV.Folders;
using Microsoft.Win32.SafeHandles;

namespace LabManager.HyperV.Guest;

/// <summary>
/// The LabManager ed25519 key pair under %ProgramData%\LabManager\ssh, readable only by
/// Administrators and SYSTEM. Created on demand by an explicit user action.
/// </summary>
public sealed class SshKeyStore(
    string? directory = null,
    Func<string, CancellationToken, Task<(int ExitCode, string Stderr)>>? keyGenerator = null)
{
    // Runs ssh-keygen for the given private key path. Replaceable so tests need no OpenSSH.
    private readonly Func<string, CancellationToken, Task<(int ExitCode, string Stderr)>> _keyGenerator =
        keyGenerator ?? DefaultKeyGeneratorAsync;

    public string Directory { get; } = directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LabManager", "ssh");

    public string PrivateKeyPath => Path.Combine(Directory, "labmanager_ed25519");
    public string PublicKeyPath => PrivateKeyPath + ".pub";
    public string KnownHostsPath => Path.Combine(Directory, "known_hosts");
    public string PinsPath => Path.Combine(Directory, "host_pins.json");

    // Only the default location sits under %ProgramData%\LabManager; a custom directory (tests) has no state root to vouch for.
    private readonly bool _enforceStateRoot = directory is null;

    public bool HasKey => File.Exists(PrivateKeyPath) && File.Exists(PublicKeyPath);

    /// <summary>
    /// Makes sure the key directory exists and is locked down, and that any existing key
    /// files are too. Resets a loose ACL; refuses (throws) when it cannot be trusted.
    /// </summary>
    public void VerifyStorage()
    {
        EnsureDirectorySecure();
        foreach (var file in new[] { PrivateKeyPath, PublicKeyPath, KnownHostsPath, PinsPath })
            if (File.Exists(file)) EnsureFileSecure(file);

        // ssh adds the key of a new host to this file. One that it makes itself could belong to the user, and then all of his
        // programs could change it.
        if (!File.Exists(KnownHostsPath)) KeyAcl.WriteAllText(KnownHostsPath, "");
    }

    /// <summary>
    /// The pins say which computer is the right one. Whoever could change them may have done so, also a program that the user
    /// runs without administrator rights. The app sets them aside at its start (DecisiveSettings in the Automation project),
    /// and again when it finds that the user has looked into the folder.
    /// </summary>
    private void RefuseChangedPins()
    {
        foreach (var path in new[] { PinsPath, KnownHostsPath }.Where(File.Exists))
        {
            using var file = KeyFile.Open(path, forWrite: false);
            var rights = new RawSecurityDescriptor(file.GetAccessControl().GetSecurityDescriptorBinaryForm(), 0);
            if (new FolderRules(LabFolderKind.Definitions).OthersWhoCanChange(rights, isDirectory: false).FirstOrDefault() is { } who)
                throw new InvalidOperationException(
                    $"The pinned SSH host keys are not used, because {Accounts.Describe([who])} could change '{path}'. " +
                    "Start Lab Manager again, which sets them aside. Then turn on OpenSSH in the machine again, or confirm its key when you connect.");
        }
    }

    private void EnsureDirectorySecure()
    {
        // First: a file loses the rights that it has from its folder when those are fixed.
        RefuseChangedPins();

        var parent = Path.GetDirectoryName(Directory.TrimEnd('\\', '/'));
        if (!string.IsNullOrEmpty(parent))
        {
            if (_enforceStateRoot) SecureStateRootCheck.Ensure(parent);
            else System.IO.Directory.CreateDirectory(parent);
        }

        var info = new DirectoryInfo(Directory);
        if (!info.Exists) info.Create(KeyAcl.NewDirectorySecurity());
        // Always verify afterwards: someone may have created it between the check and the create.
        info.Refresh();
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"'{Directory}' is a link; refusing to store ssh keys there.");

        if (KeyAcl.Evaluate(info.GetAccessControl()) is null) return;
        try { info.SetAccessControl(KeyAcl.NewDirectorySecurity()); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            throw new InvalidOperationException($"'{Directory}' is not locked down and could not be fixed: {ex.Message}");
        }
        if (KeyAcl.Evaluate(info.GetAccessControl()) is { } problem)
            throw new InvalidOperationException($"'{Directory}' is not locked down: {problem}");
    }

    private static void EnsureFileSecure(string path)
    {
        // Everything goes through a handle opened without following links, so a link or a hard link is refused
        // and an ACL change can never land on a file that is shared with another path.
        using (var probe = KeyFile.Open(path, forWrite: false))
        {
            var security = probe.GetAccessControl();
            if (KeyAcl.Evaluate(security) is null) return;
            // A file owned by someone else may have been planted: never trust its content and never take it over.
            if (!KeyAcl.IsTrustedOwner(security))
                throw new InvalidOperationException(
                    $"'{path}' is not owned by Administrators or SYSTEM, so LabManager will not use or take over it. " +
                    "Delete it (and the matching key file) yourself, then generate the key again.");
        }
        try
        {
            using var fix = KeyFile.Open(path, forWrite: true);
            fix.SetAccessControl(KeyAcl.NewFileSecurity());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException($"'{path}' is not locked down and could not be fixed: {ex.Message}");
        }
        using var check = KeyFile.Open(path, forWrite: false);
        if (KeyAcl.Evaluate(check.GetAccessControl()) is { } problem)
            throw new InvalidOperationException($"'{path}' is not locked down: {problem}");
    }

    /// <summary>
    /// Returns the public key, generating the pair first when none exists. Existing key files are only verified,
    /// never re-owned: when they are not trustworthy the user must delete them and generate again.
    /// </summary>
    public async Task<string> EnsureKeyAsync(CancellationToken cancellationToken = default)
    {
        EnsureDirectorySecure();
        var hasPrivate = File.Exists(PrivateKeyPath);
        var hasPublic = File.Exists(PublicKeyPath);
        if (!hasPrivate && !hasPublic)
            await GenerateAsync(cancellationToken);
        else if (!hasPrivate || !hasPublic)
            throw new InvalidOperationException(
                $"Only one of the ssh key files exists in '{Directory}'. Delete the remaining file yourself, then generate the key again.");

        VerifyStorage();
        return (await File.ReadAllTextAsync(PublicKeyPath, cancellationToken)).Trim();
    }

    /// <summary>
    /// Generates into a fresh admin-only temporary directory, verifies and locks down the outputs through
    /// handles, then moves them into place without ever replacing or adopting an existing file.
    /// </summary>
    private async Task GenerateAsync(CancellationToken cancellationToken)
    {
        var temp = Path.Combine(Directory, ".keygen-" + Guid.NewGuid().ToString("N"));
        var tempInfo = new DirectoryInfo(temp);
        tempInfo.Create(KeyAcl.NewDirectorySecurity());
        try
        {
            tempInfo.Refresh();
            if (tempInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) || KeyAcl.Evaluate(tempInfo.GetAccessControl()) is not null)
                throw new InvalidOperationException($"'{temp}' could not be created locked down; refusing to generate a key there.");

            var tempPrivate = Path.Combine(temp, Path.GetFileName(PrivateKeyPath));
            var tempPublic = tempPrivate + ".pub";
            var keygen = await _keyGenerator(tempPrivate, cancellationToken);
            if (keygen.ExitCode != 0)
                throw new InvalidOperationException($"ssh-keygen failed (exit {keygen.ExitCode}): {keygen.Stderr.Trim()}");

            // ssh-keygen's files carry the user's own SID as owner: set owner and ACL through the verified handle.
            foreach (var file in new[] { tempPrivate, tempPublic })
            {
                using var handle = KeyFile.Open(file, forWrite: true);
                handle.SetAccessControl(KeyAcl.NewFileSecurity());
                if (KeyAcl.Evaluate(handle.GetAccessControl()) is { } problem)
                    throw new InvalidOperationException($"'{file}' could not be locked down: {problem}");
            }

            try { File.Move(tempPrivate, PrivateKeyPath, overwrite: false); }
            catch (IOException ex)
            {
                throw new InvalidOperationException($"'{PrivateKeyPath}' appeared while generating the key; not replacing it. Delete it yourself and try again. ({ex.Message})");
            }
            try { File.Move(tempPublic, PublicKeyPath, overwrite: false); }
            catch (IOException ex)
            {
                try { File.Delete(PrivateKeyPath); } catch (IOException) { }
                throw new InvalidOperationException($"'{PublicKeyPath}' appeared while generating the key; not replacing it. Delete it yourself and try again. ({ex.Message})");
            }
        }
        finally
        {
            try { System.IO.Directory.Delete(temp, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<(int ExitCode, string Stderr)> DefaultKeyGeneratorAsync(string privateKeyPath, CancellationToken ct)
    {
        var r = await RunAsync(SshLauncher.KeygenPath,
            ["-q", "-t", "ed25519", "-N", "", "-C", "labmanager", "-f", privateKeyPath], ct);
        return (r.ExitCode, r.Stderr);
    }

    /// <summary>True when known_hosts holds a (plain, non-revoked) entry for exactly this address.</summary>
    public bool HasPinnedHostKey(string normalizedAddress)
    {
        if (!File.Exists(KnownHostsPath)) return false;
        return File.ReadLines(KnownHostsPath).Any(l => KnownHostsAddress(l) == normalizedAddress);
    }

    private static string? KnownHostsAddress(string line)
    {
        var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return f.Length >= 2 && !f[0].StartsWith('@') && !f[0].StartsWith('#') && !f[0].Contains(',') ? f[0] : null;
    }

    /// <summary>The stored pins, empty when none. Verifies the storage first.</summary>
    public HostKeyPinSet LoadPins()
    {
        EnsureDirectorySecure();
        if (!File.Exists(PinsPath)) return HostKeyPinSet.Empty;
        EnsureFileSecure(PinsPath);
        return HostKeyPinSet.Parse(File.ReadAllText(PinsPath));
    }

    /// <summary>
    /// Records the guest's host key (read from the guest over PowerShell Direct) for one VM at one address and
    /// regenerates the ssh known_hosts entries from the pins. Throws <see cref="HostKeyPinException"/> when the
    /// guest did not report the address or another VM holds it, and ArgumentException on a malformed key.
    /// </summary>
    public void PinHostKey(
        Guid vmId, IEnumerable<string> guestReportedAddresses, string connectAddress, string hostPublicKey)
    {
        var before = LoadPins();
        SavePins(before, before.With(vmId, guestReportedAddresses, connectAddress, hostPublicKey, DateTimeOffset.UtcNow));
    }

    /// <summary>Removes a VM's pin and its known_hosts entries. True when a pin existed.</summary>
    public bool ForgetPin(Guid vmId)
    {
        var before = LoadPins();
        if (!before.HasPin(vmId)) return false;
        SavePins(before, before.Without(vmId));
        return true;
    }

    /// <summary>Null when the VM may connect to this address; otherwise why not. See <see cref="HostKeyPinSet.CheckConnect"/>.</summary>
    public string? CheckPinForConnect(Guid vmId, string address) => LoadPins().CheckConnect(vmId, address);

    public bool HasPin(Guid vmId) => LoadPins().HasPin(vmId);

    private void SavePins(HostKeyPinSet before, HostKeyPinSet after)
    {
        KeyAcl.WriteAllText(PinsPath, after.ToJson());
        EnsureFileSecure(PinsPath);

        // known_hosts keeps unrelated entries (e.g. trust-on-first-use ones) but every pinned address is regenerated.
        var managed = before.AllAddresses.Concat(after.AllAddresses).ToHashSet();
        if (File.Exists(KnownHostsPath)) EnsureFileSecure(KnownHostsPath);
        var lines = File.Exists(KnownHostsPath)
            ? File.ReadAllLines(KnownHostsPath).Where(l => KnownHostsAddress(l) is not { } a || !managed.Contains(a)).ToList()
            : [];
        lines.AddRange(after.KnownHostsLines());
        KeyAcl.WriteAllText(KnownHostsPath, lines.Count == 0 ? "" : string.Join(Environment.NewLine, lines) + Environment.NewLine);
        EnsureFileSecure(KnownHostsPath);
    }

    private static async Task<GuestProcessResult> RunAsync(
        string file, IReadOnlyList<string> args, CancellationToken ct) =>
        await GuestProcess.RunAsync(new GuestProcessSpec(file, args), null, TimeSpan.FromSeconds(30), ct);
}

/// <summary>Builds the ssh.exe invocations for interactive and one-shot use. Pure.</summary>
public static class SshLauncher
{
    public static string SshPath { get; } = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
    public static string KeygenPath { get; } = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");

    /// <summary>Strips a DOMAIN\ prefix: OpenSSH on Windows accepts the bare account name.</summary>
    public static string SshUserName(string userName)
    {
        var slash = userName.LastIndexOf('\\');
        return slash >= 0 ? userName[(slash + 1)..] : userName;
    }

    /// <summary>Thrown when no host key is pinned for the address and the caller did not accept a new one.</summary>
    public sealed class HostKeyNotPinnedException(string address) : InvalidOperationException(
        $"No host key is pinned for {address}. Enable OpenSSH from LabManager to pin it, or confirm trusting the key on first connection.")
    {
        public string Address { get; } = address;
    }

    private static List<string> CommonArguments(SshKeyStore keys, bool batch, string address, bool acceptNewHostKey)
    {
        var pinned = keys.HasPinnedHostKey(address);
        if (!pinned && !acceptNewHostKey) throw new HostKeyNotPinnedException(address);

        // No settings of the user or the computer: they can name programs that ssh runs, and host keys that count beside the
        // pinned one. An agent would be asked for a signature, although the key is here.
        var args = new List<string>
        {
            "-F", "none",
            "-i", keys.PrivateKeyPath,
            "-o", "IdentitiesOnly=yes",
            "-o", "IdentityAgent=none",
            "-o", $"UserKnownHostsFile={keys.KnownHostsPath}",
            "-o", $"GlobalKnownHostsFile={keys.KnownHostsPath}",
            "-o", "HashKnownHosts=no",
            "-o", pinned ? "StrictHostKeyChecking=yes" : "StrictHostKeyChecking=accept-new",
        };
        if (batch) args.AddRange(["-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]);
        return args;
    }

    private static string Destination(string address, string userName, out string ip)
    {
        ip = SshAddress.Normalize(address) ?? throw new ArgumentException($"'{address}' is not a valid IP address.", nameof(address));
        var user = SshUserName(userName);
        if (!SshAddress.IsValidUser(user)) throw new ArgumentException("The ssh user name contains unsupported characters.", nameof(userName));
        return $"{user}@{ip}";
    }

    /// <summary>
    /// ssh in a console window of its own. Throws <see cref="ArgumentException"/> for a bad address or user and
    /// <see cref="HostKeyNotPinnedException"/> for an unpinned host.
    ///
    /// Not in Windows Terminal: it would run as administrator too, with a program and settings in the profile that every
    /// program of the user can change. Windows also opens it for a program that is started alone, but not for one that is
    /// started by conhost.exe.
    /// </summary>
    public static ProcessStartInfo BuildInteractive(SshKeyStore keys, string address, string userName, bool acceptNewHostKey = false)
    {
        var destination = Destination(address, userName, out var ip);
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "conhost.exe")) { UseShellExecute = false };

        foreach (var argument in (string[])["--", SshPath, .. CommonArguments(keys, batch: false, ip, acceptNewHostKey), "--", destination])
            info.ArgumentList.Add(argument);
        return info;
    }

    /// <summary>One-shot, non-interactive: BatchMode so it never waits on a prompt.</summary>
    internal static GuestProcessSpec BuildRunCommand(
        SshKeyStore keys, string address, string userName, string command, bool acceptNewHostKey = false)
    {
        var destination = Destination(address, userName, out var ip);
        var args = CommonArguments(keys, batch: true, ip, acceptNewHostKey);
        args.Add("--");
        args.Add(destination);
        args.Add(command);
        return new GuestProcessSpec(SshPath, args);
    }

    /// <summary>Runs a command on a Linux guest over ssh, streaming output.</summary>
    public static async Task<GuestRunResult> RunCommandAsync(
        SshKeyStore keys, string address, string userName, string command,
        Action<GuestOutputLine>? onLine = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default,
        bool acceptNewHostKey = false)
    {
        var lines = new List<GuestOutputLine>();
        var gate = new object();
        void Add(GuestOutputLine l) { lock (gate) { lines.Add(l); onLine?.Invoke(l); } }

        GuestProcessResult result;
        try
        {
            result = await GuestProcess.RunAsync(
                BuildRunCommand(keys, address, userName, command, acceptNewHostKey),
                l => Add(new GuestOutputLine(GuestOutputKind.Output, l)),
                timeout ?? GuestSession.DefaultTimeout, cancellationToken);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            return GuestRunResult.Failure(GuestErrorCode.HostError, $"Could not start ssh.exe: {ex.Message}");
        }

        lock (gate)
        {
            foreach (var l in result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                lines.Add(new GuestOutputLine(GuestOutputKind.Error, l));

            GuestError? error = result.Cancelled ? new(GuestErrorCode.Cancelled, "Cancelled.")
                : result.TimedOut ? new(GuestErrorCode.Timeout, "The command timed out.")
                : result.ExitCode != 0 ? new(GuestErrorCode.ScriptFailed, $"ssh exited with code {result.ExitCode}.")
                : null;
            return new GuestRunResult { Lines = lines.ToList(), Error = error };
        }
    }
}

/// <summary>Validation of the guest-controlled parts of an ssh command line. Pure.</summary>
public static class SshAddress
{
    private static readonly Regex UserPattern = new(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,31}$", RegexOptions.CultureInvariant);

    public static bool IsValidUser(string user) => UserPattern.IsMatch(user);

    /// <summary>The normalised IPv4/IPv6 text, or null when the input is not a plain IP address.</summary>
    public static string? Normalize(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Contains('%')) return null;
        if (!IPAddress.TryParse(address.Trim(), out var ip)) return null;
        if (ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) return null;
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.None) || ip.Equals(IPAddress.IPv6Any)) return null;
        return ip.ToString();
    }
}

/// <summary>Opens a regular, single-link file by handle without following links. Windows only.</summary>
internal static class KeyFile
{
    private const uint ReadControl = 0x20000, WriteDac = 0x40000, WriteOwner = 0x80000, ReadAttributes = 0x80;
    private const uint ShareReadWrite = 3, OpenExisting = 3, OpenReparsePoint = 0x00200000;

    /// <summary>
    /// The returned stream owns a handle opened with FILE_FLAG_OPEN_REPARSE_POINT (and no delete sharing). Throws when the
    /// entry is a directory, a reparse point or has more than one hard link. Use GetAccessControl/SetAccessControl on it.
    /// </summary>
    public static FileStream Open(string path, bool forWrite)
    {
        var access = ReadControl | ReadAttributes | (forWrite ? WriteDac | WriteOwner : 0);
        var handle = CreateFileW(path, access, ShareReadWrite, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Cannot open '{path}': {new Win32Exception(error).Message}");
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception();
            var attributes = (FileAttributes)info.FileAttributes;
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory))
                throw new InvalidOperationException($"'{path}' is a link or a directory; refusing to trust it.");
            if (info.NumberOfLinks != 1)
                throw new InvalidOperationException($"'{path}' has {info.NumberOfLinks} hard links; remove the extra links and the file, then generate the key again.");
            return new FileStream(handle, FileAccess.Read, 1, false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);
}

/// <summary>Decides whether a key directory or key file is safe to trust. Pure over the security descriptor.</summary>
internal static class KeyAcl
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    public static bool IsTrusted(SecurityIdentifier sid) => sid == Administrators || sid == LocalSystem;

    public static bool IsTrustedOwner(FileSystemSecurity security) =>
        security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && IsTrusted(owner);

    /// <summary>Null when acceptable; otherwise a description of the first problem found.</summary>
    public static string? Evaluate(FileSystemSecurity security)
    {
        if (!IsTrustedOwner(security)) return "owner is not Administrators or SYSTEM";
        if (!security.AreAccessRulesProtected) return "permissions are inherited from the parent";
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !IsTrusted((SecurityIdentifier)rule.IdentityReference))
                return $"access is granted to {rule.IdentityReference.Value}";
        return null;
    }

    private static void Apply(FileSystemSecurity s, InheritanceFlags inheritance)
    {
        s.SetOwner(Administrators);
        s.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { Administrators, LocalSystem })
            s.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
    }

    public static DirectorySecurity NewDirectorySecurity()
    {
        var s = new DirectorySecurity();
        Apply(s, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        return s;
    }

    /// <summary>
    /// Writes a file that is owned by Administrators from the moment it exists. An existing file (already
    /// verified by the caller) is overwritten in place, which keeps its owner.
    /// </summary>
    public static void WriteAllText(string path, string text)
    {
        using var stream = File.Exists(path)
            ? new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.None)
            : new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.WriteData | FileSystemRights.AppendData,
                FileShare.None, 4096, FileOptions.None, NewFileSecurity());
        stream.Write(new System.Text.UTF8Encoding(false).GetBytes(text));
    }

    public static FileSecurity NewFileSecurity()
    {
        var s = new FileSecurity();
        Apply(s, InheritanceFlags.None);
        return s;
    }
}
