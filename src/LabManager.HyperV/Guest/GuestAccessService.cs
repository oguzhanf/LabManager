using System.Diagnostics;
using LabManager.Core.Capabilities;

namespace LabManager.HyperV.Guest;

/// <summary>
/// The one entry point for guest access, used by the Guest page and bound by the
/// in-app assistant as the tools <c>guest_run(vmName, script)</c> and
/// <c>guest_enable_ssh(vmNames[])</c>.
///
/// Both operations change guest state. The caller is responsible for showing the user
/// exactly what will run and getting an explicit confirmation before calling them.
/// Results are structured and never contain credentials.
///
/// Checking a guest needs View on Guest access. Everything that enters a guest, or changes what the host trusts
/// about it, needs Manage. A refusal is reported like any other failure.
/// </summary>
public sealed class GuestAccessService(
    GuestCredentialStore credentials,
    Func<string, string?> labOfVm,
    IAccessPolicy access,
    GuestSession? session = null,
    GuestPrerequisites? prerequisites = null,
    SshKeyStore? keys = null)
{
    private readonly GuestSession _session = session ?? new GuestSession();
    private readonly GuestPrerequisites _prerequisites = prerequisites ?? new GuestPrerequisites();

    public GuestCredentialStore Credentials { get; } = credentials;
    public SshKeyStore Keys { get; } = keys ?? new SshKeyStore();

    public Task<GuestReadiness> CheckAsync(string vmName, CancellationToken cancellationToken = default)
    {
        access.RequireView(CapabilityArea.Guests, "Checking a guest");
        return _prerequisites.CheckAsync(vmName, cancellationToken);
    }

    private GuestError? Refusal(string operation) =>
        access.WhyNot(CapabilityArea.Guests, AccessLevel.Manage, operation) is { } message
            ? new GuestError(GuestErrorCode.AccessDenied, message)
            : null;

    /// <summary>The credential that would be used for this VM, and where it came from.</summary>
    public GuestCredentialMatch? ResolveCredential(string vmName) =>
        Credentials.Resolve(vmName, labOfVm(vmName));

    /// <summary>
    /// Runs a script in the guest: PowerShell Direct for Windows, ssh for Linux
    /// (where <paramref name="script"/> is the shell command line).
    /// Tool: <c>guest_run(vmName, script)</c>.
    /// </summary>
    public async Task<GuestRunResult> RunAsync(
        string vmName, string script,
        Action<GuestOutputLine>? onLine = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        bool acceptNewHostKey = false)
    {
        if (Refusal("Running a script in a guest") is { } refusal) return new GuestRunResult { Error = refusal };

        var credential = ResolveCredential(vmName);
        if (credential is null) return NoCredential(vmName);

        var readiness = await CheckAsync(vmName, cancellationToken);

        if (readiness.OsFamily == GuestOsFamily.Linux && readiness.Blocker?.Code == GuestErrorCode.GuestNotWindows)
        {
            if (readiness.PrimaryIpv4 is null)
                return GuestRunResult.Failure(GuestErrorCode.NoGuestAddress, "The Linux guest reports no IPv4 address.");
            if (!Keys.HasKey)
                return GuestRunResult.Failure(GuestErrorCode.HostError,
                    "No LabManager ssh key exists yet. Create one with Enable OpenSSH or from the Guest page.");

            try
            {
                Keys.VerifyStorage();
                if (CheckPin(readiness, readiness.PrimaryIpv4, acceptNewHostKey) is { } refused)
                    return GuestRunResult.Failure(GuestErrorCode.HostError, refused);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                return GuestRunResult.Failure(GuestErrorCode.HostError, ex.Message);
            }

            return await SshLauncher.RunCommandAsync(Keys, readiness.PrimaryIpv4, credential.Credential.UserName,
                script, onLine, timeout, cancellationToken, acceptNewHostKey);
        }

        if (readiness.Blocker is not null) return new GuestRunResult { Error = readiness.Blocker };

        return await _session.RunScriptAsync(vmName, credential.Credential, script, null, onLine, timeout, cancellationToken);
    }

    /// <summary>
    /// Enables OpenSSH on each VM in turn (never in parallel) and returns one result per
    /// VM, in order. Installs the LabManager public key, creating the key pair first when
    /// needed. Tool: <c>guest_enable_ssh(vmNames[])</c>.
    /// </summary>
    public async Task<IReadOnlyList<OpenSshEnableResult>> EnableSshAsync(
        IReadOnlyList<string> vmNames,
        bool installKey = true,
        string? offlineSource = null,
        Action<string, GuestOutputLine>? onLine = null,
        CancellationToken cancellationToken = default)
    {
        if (Refusal("Turning on OpenSSH in a guest") is { } refusal)
            return vmNames.Select(name => new OpenSshEnableResult { VmName = name, Error = refusal }).ToList();

        string? publicKey = null;
        GuestError? keyError = null;
        if (installKey)
        {
            try { publicKey = await Keys.EnsureKeyAsync(cancellationToken); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                keyError = new GuestError(GuestErrorCode.HostError, $"Could not prepare the ssh key: {ex.Message}");
            }
        }

        var results = new List<OpenSshEnableResult>();
        foreach (var vmName in vmNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await EnableOneAsync(vmName, publicKey, keyError, offlineSource, onLine, cancellationToken));
        }

        return results;
    }

    private async Task<OpenSshEnableResult> EnableOneAsync(
        string vmName, string? publicKey, GuestError? keyError, string? offlineSource,
        Action<string, GuestOutputLine>? onLine, CancellationToken ct)
    {
        OpenSshEnableResult Fail(GuestError e) => new() { VmName = vmName, Error = e };

        if (keyError is not null) return Fail(keyError);

        var credential = ResolveCredential(vmName);
        if (credential is null) return Fail(NoCredential(vmName).Error!);

        var readiness = await CheckAsync(vmName, ct);
        if (readiness.Blocker is not null) return Fail(readiness.Blocker);

        var result = await OpenSshEnabler.EnableAsync(_session, vmName, credential.Credential, publicKey, offlineSource,
            line => onLine?.Invoke(vmName, line), ct);

        // Pin the host key read from the guest itself, so later ssh runs can use StrictHostKeyChecking=yes.
        // The pin is bound to the VM's GUID and to an address the guest itself reported (not only the KVP one).
        if (result.Success && result.HostKey is not null && readiness.PrimaryIpv4 is { } address)
        {
            try
            {
                if (readiness.VmId is not { } vmId) throw new InvalidOperationException("The VM identity is unknown.");
                Keys.PinHostKey(vmId, result.GuestAddresses, address, result.HostKey);
                result = result with { Changes = [.. result.Changes, $"Pinned the ssh host key for {address}"] };
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            {
                result = result with { Changes = [.. result.Changes, $"Could not pin the ssh host key: {ex.Message}"] };
            }
        }

        return result;
    }

    /// <summary>Copies a host file into the guest. Over a PowerShell Direct session unless told otherwise.</summary>
    public async Task<GuestRunResult> PushFileAsync(
        string vmName, string hostSourcePath, string guestDestinationPath,
        GuestCopyMethod method = GuestCopyMethod.PsSession,
        Action<GuestOutputLine>? onLine = null,
        CancellationToken cancellationToken = default)
    {
        if (Refusal("Copying a file into a guest") is { } refusal) return new GuestRunResult { Error = refusal };

        GuestCredential? credential = null;
        if (method == GuestCopyMethod.PsSession)
        {
            var match = ResolveCredential(vmName);
            if (match is null) return NoCredential(vmName);
            credential = match.Credential;
        }

        var readiness = await CheckAsync(vmName, cancellationToken);
        if (readiness.Blocker is not null) return new GuestRunResult { Error = readiness.Blocker };
        if (method == GuestCopyMethod.CopyVMFile && !readiness.GuestServiceInterfaceReady)
            return GuestRunResult.Failure(GuestErrorCode.IntegrationServicesOff,
                "The Guest Service Interface integration service is not enabled for this VM.");

        return await _session.PushFileAsync(vmName, credential, hostSourcePath, guestDestinationPath, method,
            onLine, null, cancellationToken);
    }

    /// <summary>
    /// Opens an interactive ssh session in a new terminal. Returns an error message, or null on success.
    /// Throws <see cref="SshLauncher.HostKeyNotPinnedException"/> when no host key is pinned and
    /// <paramref name="acceptNewHostKey"/> is false; the caller should ask the user and retry.
    /// </summary>
    public async Task<string?> OpenSshTerminalAsync(
        string vmName, bool acceptNewHostKey = false, CancellationToken cancellationToken = default)
    {
        if (Refusal("Opening a session in a guest") is { } refusal) return refusal.Message;

        var credential = ResolveCredential(vmName);
        if (credential is null) return NoCredential(vmName).Error!.Message;
        if (!Keys.HasKey) return "No LabManager ssh key exists yet. Run Enable OpenSSH first.";

        var readiness = await CheckAsync(vmName, cancellationToken);
        // GuestNotWindows only rules out PowerShell Direct; ssh is exactly what a Linux guest needs.
        if (readiness.Blocker is { Code: not GuestErrorCode.GuestNotWindows } blocker) return blocker.Message;
        var address = readiness.PrimaryIpv4;
        if (address is null) return "The guest reports no IPv4 address.";

        try
        {
            Keys.VerifyStorage();
            if (CheckPin(readiness, address, acceptNewHostKey) is { } refused) return refused;
            Process.Start(SshLauncher.BuildInteractive(
                Keys, address, credential.Credential.UserName, vmName, FindWindowsTerminal(), acceptNewHostKey));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            || ex is InvalidOperationException and not SshLauncher.HostKeyNotPinnedException)
        {
            return ex.Message;
        }
        return null;
    }

    /// <summary>
    /// The connect-time pin check: the VM's GUID must have a pin that includes the address, and no other VM may hold it.
    /// Returns a refusal message, or null. A VM with no pin throws <see cref="SshLauncher.HostKeyNotPinnedException"/>
    /// unless the user accepted a new key.
    /// </summary>
    private string? CheckPin(GuestReadiness readiness, string address, bool acceptNewHostKey)
    {
        if (readiness.VmId is not { } vmId) return "The VM identity is unknown, so its ssh host key pin cannot be checked.";
        var ip = SshAddress.Normalize(address) ?? throw new ArgumentException($"'{address}' is not a valid IP address.");
        if (Keys.CheckPinForConnect(vmId, ip) is { } refused) return refused;
        if (!acceptNewHostKey && !Keys.HasPin(vmId)) throw new SshLauncher.HostKeyNotPinnedException(ip);
        return null;
    }

    /// <summary>Forgets the ssh host key pin of a VM (an explicit user action). Returns a message for the user.</summary>
    public async Task<string> ForgetPinAsync(string vmName, CancellationToken cancellationToken = default)
    {
        if (Refusal("Forgetting a host key") is { } refusal) return refusal.Message;

        var readiness = await CheckAsync(vmName, cancellationToken);
        if (readiness.VmId is not { } vmId) return readiness.Blocker?.Message ?? "The VM identity is unknown.";
        return Keys.ForgetPin(vmId) ? "The ssh host key pin was forgotten." : "This VM has no ssh host key pin.";
    }

    /// <summary>Opens the vmconnect console for a VM.</summary>
    public static void OpenConsole(string vmName) =>
        Process.Start(new ProcessStartInfo("vmconnect.exe") { ArgumentList = { "localhost", vmName }, UseShellExecute = false });

    private static string? FindWindowsTerminal()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        return File.Exists(path) ? path : null;
    }

    private static GuestRunResult NoCredential(string vmName) => GuestRunResult.Failure(
        GuestErrorCode.NoCredential,
        $"No guest credential is stored for '{vmName}', its lab, or as the default.");
}
