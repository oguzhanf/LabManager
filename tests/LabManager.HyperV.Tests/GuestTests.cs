using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LabManager.Core.Folders;
using LabManager.Core.Models;
using LabManager.Core.Storage;
using LabManager.HyperV.Guest;

namespace LabManager.HyperV.Tests;

// None of these touch a VM. The only host processes started are powershell.exe running trivial local scripts (stdin echo,
// syntax parse) and cmdkey.exe, for entries in the Credential Manager that only a test has and that are deleted again.
public class GuestInvocationTests
{
    private const string Secret = "S3cr3t!\"'`$(calc)";

    private static GuestRequest Request(string script = "Get-Date") => new()
    {
        Op = "run",
        VmName = "vm \"one\"",
        UserName = @"LAB\Administrator",
        Password = Secret,
        Script = script,
        ParametersJson = "{\"a\":1}",
    };

    [Fact]
    public void Command_line_holds_only_the_constant_bootstrap()
    {
        var spec = GuestInvocation.Build(@"C:\ps\powershell.exe", Request("Write-Host 'topsecretscript'"));

        var all = string.Join(' ', spec.Arguments);
        Assert.DoesNotContain("S3cr3t", all);
        Assert.DoesNotContain("topsecretscript", all);
        Assert.DoesNotContain("vm", all.Replace("-EncodedCommand", ""), StringComparison.Ordinal);

        var encoded = spec.Arguments[spec.Arguments.ToList().IndexOf("-EncodedCommand") + 1];
        Assert.Equal(GuestInvocation.Bootstrap, Encoding.Unicode.GetString(Convert.FromBase64String(encoded)));
    }

    [Fact]
    public void Script_parameters_and_credential_travel_as_json_on_stdin()
    {
        var script = "Write-Output \"it's $(1+1)\"\r\n'multi' # ünïcode";
        var spec = GuestInvocation.Build("powershell.exe", Request(script));

        using var doc = JsonDocument.Parse(spec.Stdin!);
        var root = doc.RootElement;
        Assert.Equal(script, root.GetProperty("script").GetString());
        Assert.Equal(Secret, root.GetProperty("password").GetString());
        Assert.Equal(@"LAB\Administrator", root.GetProperty("userName").GetString());
        Assert.Equal("vm \"one\"", root.GetProperty("vmName").GetString());
        Assert.Equal("{\"a\":1}", root.GetProperty("parametersJson").GetString());
    }

    [Fact]
    public void Bootstrap_never_interpolates_request_fields_into_code()
    {
        // Request values are only ever read as properties of $req, never spliced into strings that are executed.
        Assert.DoesNotContain("Invoke-Expression", GuestInvocation.Bootstrap);
        Assert.DoesNotContain("iex ", GuestInvocation.Bootstrap);
        Assert.Contains("ConvertTo-SecureString -String $req.password -AsPlainText -Force", GuestInvocation.Bootstrap);
        Assert.Contains("[scriptblock]::Create($code)", GuestInvocation.Bootstrap);
    }

    [Fact]
    public void Request_and_credential_do_not_print_the_password()
    {
        Assert.DoesNotContain("S3cr3t", Request().ToString());
        Assert.DoesNotContain("S3cr3t", new GuestCredential("u", "S3cr3t").ToString());
    }

    [Fact]
    public void Output_lines_parse_into_output_error_and_done()
    {
        var lines = new List<GuestOutputLine>();
        Assert.Null(GuestOutput.ParseLine("{\"t\":\"out\",\"s\":\"hello\"}", lines, out var done));
        Assert.False(done);
        Assert.Null(GuestOutput.ParseLine("{\"t\":\"err\",\"s\":\"oops\"}", lines, out _));
        Assert.Null(GuestOutput.ParseLine("stray text", lines, out _));
        Assert.Null(GuestOutput.ParseLine("{\"t\":\"done\"}", lines, out done));
        Assert.True(done);

        Assert.Equal(
            [new GuestOutputLine(GuestOutputKind.Output, "hello"),
             new GuestOutputLine(GuestOutputKind.Error, "oops"),
             new GuestOutputLine(GuestOutputKind.Output, "stray text")],
            lines);
    }

    [Theory]
    [InlineData("VmNotRunning", "x", GuestErrorCode.VmNotRunning)]
    [InlineData("VmNotFound", "x", GuestErrorCode.VmNotFound)]
    [InlineData("", "The credential is invalid.", GuestErrorCode.BadCredential)]
    [InlineData("", "The user name or password is incorrect.", GuestErrorCode.BadCredential)]
    [InlineData("", "Heartbeat integration service is not enabled", GuestErrorCode.IntegrationServicesOff)]
    [InlineData("", "Something else broke", GuestErrorCode.ScriptFailed)]
    public void Failures_are_classified(string code, string message, GuestErrorCode expected)
    {
        Assert.Equal(expected, GuestOutput.Classify(code, message).Code);
    }

    [Fact]
    public void Failure_line_becomes_a_structured_error()
    {
        var error = GuestOutput.ParseLine(
            "{\"t\":\"fail\",\"code\":\"VmNotRunning\",\"message\":\"'a' is Off, not Running.\"}", [], out _);
        Assert.Equal(GuestErrorCode.VmNotRunning, error!.Code);
    }

    [Fact]
    public async Task Stdin_json_reaches_a_host_process_intact_and_unicode_survives()
    {
        const string echo = "[Console]::InputEncoding = New-Object System.Text.UTF8Encoding $false; " +
                            "[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false; " +
                            "[Console]::Out.WriteLine(([Console]::In.ReadToEnd() | ConvertFrom-Json).script)";
        var request = Request("Write-Output 'ünï ☃'");
        var output = new List<string>();

        var result = await GuestProcess.RunAsync(
            new GuestProcessSpec(GuestInvocation.DefaultPowerShell,
                ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                 Convert.ToBase64String(Encoding.Unicode.GetBytes(echo))],
                request.ToStdinJson()),
            output.Add, TimeSpan.FromSeconds(60), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Write-Output 'ünï ☃'", Assert.Single(output));
    }

    [Fact]
    public async Task Real_bootstrap_reports_a_missing_vm_as_a_structured_error()
    {
        // Runs the real bootstrap against a VM name that cannot exist. The only Hyper-V call is a
        // read-only Get-VM; it stops at the not-found check, before any credential is used.
        var lines = new List<string>();
        var result = await new GuestSession().RunScriptAsync(
            "labman-test-no-such-vm-" + Guid.NewGuid().ToString("N"),
            new GuestCredential("nobody", "nothing"), "Get-Date", null, l => lines.Add(l.Text),
            TimeSpan.FromSeconds(90));

        Assert.False(result.Success);
        Assert.Equal(GuestErrorCode.VmNotFound, result.Error!.Code);
        Assert.Empty(lines);
    }

    [Fact]
    public async Task Timeout_and_cancellation_are_reported()
    {
        var sleeper = new GuestProcessSpec(GuestInvocation.DefaultPowerShell,
            ["-NoLogo", "-NoProfile", "-Command", "Start-Sleep -Seconds 60"]);

        var timedOut = await GuestProcess.RunAsync(sleeper, null, TimeSpan.FromMilliseconds(500), CancellationToken.None);
        Assert.True(timedOut.TimedOut);

        using var cts = new CancellationTokenSource(500);
        var cancelled = await GuestProcess.RunAsync(sleeper, null, TimeSpan.FromSeconds(60), cts.Token);
        Assert.True(cancelled.Cancelled);
    }

    [Theory]
    [InlineData("bootstrap")]
    [InlineData("openssh")]
    [InlineData("collect")]
    public async Task Embedded_powershell_scripts_parse_without_errors(string which)
    {
        var script = which switch
        {
            "bootstrap" => GuestInvocation.Bootstrap,
            "openssh" => OpenSshEnabler.GuestScript,
            _ => GuestPrerequisites.CollectScript,
        };

        const string parse =
            "[Console]::InputEncoding = New-Object System.Text.UTF8Encoding $false; " +
            "$t = [Console]::In.ReadToEnd(); $e = $null; $tk = $null; " +
            "[void][System.Management.Automation.Language.Parser]::ParseInput($t, [ref]$tk, [ref]$e); " +
            "$e | ForEach-Object { $_.Message }; 'PARSED'";
        var output = new List<string>();

        var result = await GuestProcess.RunAsync(
            new GuestProcessSpec(GuestInvocation.DefaultPowerShell,
                ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                 Convert.ToBase64String(Encoding.Unicode.GetBytes(parse))],
                script),
            output.Add, TimeSpan.FromSeconds(60), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["PARSED"], output);
    }
}

public class GuestPrerequisiteTests
{
    private static GuestPrerequisiteData Healthy(string os = "Windows Server 2022 Datacenter") => new()
    {
        Found = true, State = "Running", HeartbeatEnabled = true, HeartbeatStatus = "OK",
        GuestServiceInterfaceEnabled = true, OsName = os, IpAddresses = ["fe80::1", "10.0.0.5"],
    };

    [Fact]
    public void Healthy_windows_guest_is_ready()
    {
        var r = GuestPrerequisites.Evaluate(Healthy());
        Assert.True(r.PowerShellDirectReady);
        Assert.True(r.GuestServiceInterfaceReady);
        Assert.Equal(GuestOsFamily.Windows, r.OsFamily);
        Assert.Equal("10.0.0.5", r.PrimaryIpv4);
        Assert.Null(r.Blocker);
    }

    [Theory]
    [InlineData(false, false, "Running", true, "OK", "Windows", GuestErrorCode.VmNotFound)]
    [InlineData(true, true, "Running", true, "OK", "Windows", GuestErrorCode.VmAmbiguous)]
    [InlineData(true, false, "Off", true, "OK", "Windows", GuestErrorCode.VmNotRunning)]
    [InlineData(true, false, "Running", false, "OK", "Windows", GuestErrorCode.IntegrationServicesOff)]
    [InlineData(true, false, "Running", true, "Lost Communication", "Windows", GuestErrorCode.IntegrationServicesOff)]
    [InlineData(true, false, "Running", true, "OK", "Ubuntu 24.04", GuestErrorCode.GuestNotWindows)]
    public void Blockers_are_reported(bool found, bool ambiguous, string state, bool hbEnabled, string hb,
        string os, GuestErrorCode expected)
    {
        var data = Healthy(os) with
        {
            Found = found, Ambiguous = ambiguous, State = state, HeartbeatEnabled = hbEnabled, HeartbeatStatus = hb,
        };

        var r = GuestPrerequisites.Evaluate(data);

        Assert.False(r.PowerShellDirectReady);
        Assert.Equal(expected, r.Blocker!.Code);
    }

    [Fact]
    public void Unknown_os_is_allowed_and_guest_service_flag_is_independent()
    {
        var r = GuestPrerequisites.Evaluate(Healthy("") with { GuestServiceInterfaceEnabled = false });
        Assert.True(r.PowerShellDirectReady);
        Assert.False(r.GuestServiceInterfaceReady);
        Assert.Equal(GuestOsFamily.Unknown, r.OsFamily);
    }

    [Fact]
    public void Facts_deserialize_from_the_collector_output()
    {
        const string json = "{\"found\":true,\"ambiguous\":false,\"state\":\"Running\",\"heartbeatEnabled\":true," +
            "\"heartbeatStatus\":\"OK\",\"guestServiceEnabled\":false,\"osName\":\"Windows 11 Enterprise\",\"ipAddresses\":[\"10.1.1.2\"]}";
        var data = JsonSerializer.Deserialize<GuestPrerequisiteData>(json)!;
        Assert.True(GuestPrerequisites.Evaluate(data).PowerShellDirectReady);
    }
}

public class OpenSshEnablerTests
{
    [Fact]
    public void Script_guards_every_change_so_a_second_run_is_a_no_op()
    {
        var s = OpenSshEnabler.GuestScript;
        // Each mutation sits behind a state check.
        Assert.Contains("if (-not $sshd)", s);
        Assert.Contains("$cap.State -ne 'Installed'", s);
        Assert.Contains("$sshd.StartType -ne 'Automatic'", s);
        Assert.Contains("$sshd.Status -ne 'Running'", s);
        Assert.Contains("Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP'", s);
        Assert.Contains("$existing -notcontains $key", s);
        // And the pieces the feature promises.
        Assert.Contains("Add-WindowsCapability", s);
        Assert.Contains("-LimitAccess", s);
        Assert.Contains("-LocalPort 22", s);
        Assert.Contains("administrators_authorized_keys", s);
        Assert.Contains("/inheritance:r", s);
        // The key is read from $Params, never embedded in the script text.
        Assert.Contains("$Params.publicKey", s);
    }

    private static GuestRunResult Run(params string[] lines) =>
        new() { Lines = lines.Select(l => new GuestOutputLine(GuestOutputKind.Output, l)).ToList() };

    [Fact]
    public void Result_marker_lists_what_changed()
    {
        var r = OpenSshEnabler.ParseResult("vm1", Run("noise",
            "LABMANAGER-RESULT {\"changes\":[\"Installed OpenSSH Server\",\"Started sshd\"]}"));
        Assert.True(r.Success);
        Assert.Equal(["Installed OpenSSH Server", "Started sshd"], r.Changes);
    }

    [Fact]
    public void Empty_changes_means_already_configured()
    {
        var r = OpenSshEnabler.ParseResult("vm1", Run("LABMANAGER-RESULT {\"changes\":[]}"));
        Assert.True(r.Success);
        Assert.Empty(r.Changes);
        Assert.Contains("already configured", r.Summary);
    }

    [Fact]
    public void Missing_marker_or_run_failure_is_a_failure()
    {
        Assert.False(OpenSshEnabler.ParseResult("vm1", Run("nothing")).Success);

        var failed = OpenSshEnabler.ParseResult("vm1", GuestRunResult.Failure(GuestErrorCode.BadCredential, "no"));
        Assert.Equal(GuestErrorCode.BadCredential, failed.Error!.Code);
    }
}

public class SshTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "labman-ssh-" + Guid.NewGuid().ToString("N"));

    public SshTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // known_hosts is written directly: pinning through the store would try to take ownership of the temp dir.
    private SshKeyStore Keys(string pinned = "10.0.0.9")
    {
        var keys = new SshKeyStore(_dir);
        File.WriteAllText(keys.KnownHostsPath, $"{pinned} ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIabc\n");
        return keys;
    }

    [Fact]
    public void Run_command_uses_batch_mode_pinned_host_key_and_the_key_without_a_shell()
    {
        var keys = Keys();
        var spec = SshLauncher.BuildRunCommand(keys, "10.0.0.9", @"LAB\root", "uname -a; echo \"x y\"");

        Assert.Contains("BatchMode=yes", spec.Arguments);
        Assert.Contains("StrictHostKeyChecking=yes", spec.Arguments);
        Assert.DoesNotContain("StrictHostKeyChecking=accept-new", spec.Arguments);
        Assert.Contains($"UserKnownHostsFile={keys.KnownHostsPath}", spec.Arguments);
        Assert.Contains(keys.PrivateKeyPath, spec.Arguments);
        Assert.Equal("--", spec.Arguments[^3]);
        Assert.Equal("root@10.0.0.9", spec.Arguments[^2]);
        Assert.Equal("uname -a; echo \"x y\"", spec.Arguments[^1]);
    }

    [Fact]
    public void Unpinned_host_needs_explicit_acceptance()
    {
        var keys = Keys(pinned: "10.0.0.8");
        Assert.Throws<SshLauncher.HostKeyNotPinnedException>(() =>
            SshLauncher.BuildRunCommand(keys, "10.0.0.9", "root", "id"));

        var spec = SshLauncher.BuildRunCommand(keys, "10.0.0.9", "root", "id", acceptNewHostKey: true);
        Assert.Contains("StrictHostKeyChecking=accept-new", spec.Arguments);
    }

    /// <summary>Started alone, or through the shell, ssh could end up in a terminal with a program and settings of the user.</summary>
    [Fact]
    public void Interactive_session_has_the_console_window_of_windows_and_no_batch_mode()
    {
        var start = SshLauncher.BuildInteractive(Keys(), "10.0.0.9", "admin");

        Assert.Equal(Path.Combine(Environment.SystemDirectory, "conhost.exe"), start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.Equal(["--", SshLauncher.SshPath, "-F", "none"], start.ArgumentList.Take(4));
        Assert.DoesNotContain("BatchMode=yes", start.ArgumentList);
        Assert.Equal(["--", "admin@10.0.0.9"], start.ArgumentList.TakeLast(2));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int which);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetStdHandle(int which, nint handle);

    /// <summary>
    /// Only on GitHub, because a window opens. A script takes the place of ssh and writes down what it gets. A test has
    /// pipes as standard handles, like an app that was started by a script.
    /// </summary>
    [Fact]
    public async Task The_console_window_passes_all_arguments_on()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;

        var script = Path.Combine(_dir, "ssh.cmd");
        File.WriteAllText(script, "@>\"%~dp0arguments.txt\" echo %*");
        var start = SshLauncher.BuildInteractive(Keys(), "10.0.0.9", "admin");
        start.ArgumentList[start.ArgumentList.IndexOf(SshLauncher.SshPath)] = script;

        int[] standard = [-10, -11, -12];
        var handles = standard.Select(GetStdHandle).ToList();
        LabManager.Core.Security.ProcessEnvironment.DropStandardHandles();
        try
        {
            using var window = System.Diagnostics.Process.Start(start)!;
            await window.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        }
        finally
        {
            foreach (var (which, handle) in standard.Zip(handles)) SetStdHandle(which, handle);
        }

        Assert.Equal(string.Join(' ', start.ArgumentList.Skip(2)), File.ReadAllText(Path.Combine(_dir, "arguments.txt")).Trim());
    }

    /// <summary>Asks ssh itself: its defaults do not show in the arguments.</summary>
    [Fact]
    public async Task Ssh_knows_only_the_settings_and_host_keys_of_the_app()
    {
        if (!File.Exists(SshLauncher.SshPath)) return;

        var keys = Keys();
        var spec = SshLauncher.BuildRunCommand(keys, "10.0.0.9", "root", "id");
        Assert.Equal(["-F", "none"], spec.Arguments.Take(2));

        var settings = new List<string>();
        var result = await GuestProcess.RunAsync(spec with { Arguments = ["-G", .. spec.Arguments] }, settings.Add, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.True(result.ExitCode == 0, result.Stderr);
        foreach (var name in new[] { "userknownhostsfile", "globalknownhostsfile" })
            Assert.Equal($"{name} {keys.KnownHostsPath}", Assert.Single(settings, s => s.StartsWith(name + " ", StringComparison.Ordinal)));
        Assert.Contains("identityagent none", settings);
    }

    [Theory]
    [InlineData("10.0.0.9;new-tab")]
    [InlineData("10.0.0.9 & calc")]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("10.0.0.9\nfoo")]
    [InlineData("\"10.0.0.9\"")]
    [InlineData("fe80::1%12")]
    [InlineData("host.example")]
    [InlineData("")]
    public void Hostile_addresses_are_rejected(string address)
    {
        var keys = Keys();
        Assert.Throws<ArgumentException>(() => SshLauncher.BuildInteractive(keys, address, "admin"));
        Assert.Throws<ArgumentException>(() => SshLauncher.BuildRunCommand(keys, address, "admin", "id"));
    }

    [Theory]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("a;b")]
    [InlineData("a&b")]
    [InlineData("a\"b")]
    [InlineData("a\nb")]
    [InlineData("a b")]
    [InlineData("a@b")]
    [InlineData("")]
    public void Hostile_user_names_are_rejected(string user)
    {
        var keys = Keys();
        Assert.Throws<ArgumentException>(() => SshLauncher.BuildInteractive(keys, "10.0.0.9", user));
        Assert.Throws<ArgumentException>(() => SshLauncher.BuildRunCommand(keys, "10.0.0.9", user, "id"));
    }

    [Fact]
    public void Addresses_are_normalised_before_use()
    {
        var keys = Keys(pinned: "10.0.0.9");
        // "010.0.0.9"-style or padded input must resolve to the canonical text, which then matches the pin.
        Assert.Equal("10.0.0.9", SshAddress.Normalize(" 10.0.0.9 "));
        Assert.Equal("2001:db8::1", SshAddress.Normalize("2001:0db8:0:0:0:0:0:1"));
        Assert.Null(SshAddress.Normalize("fe80::1%eth0"));
        Assert.Null(SshAddress.Normalize("0.0.0.0"));
        Assert.Equal("admin@10.0.0.9", SshLauncher.BuildRunCommand(keys, " 10.0.0.9 ", "admin", "id").Arguments[^2]);
    }

    [Fact]
    public void Pinned_host_lookup_ignores_revoked_hashed_and_wildcard_entries()
    {
        var keys = new SshKeyStore(_dir);
        File.WriteAllText(keys.KnownHostsPath,
            "@revoked 10.0.0.1 ssh-ed25519 AAAA\n|1|abc|def ssh-ed25519 AAAA\n10.0.0.2,10.0.0.3 ssh-ed25519 AAAA\n10.0.0.4 ssh-ed25519 AAAA\n");
        Assert.False(keys.HasPinnedHostKey("10.0.0.1"));
        Assert.False(keys.HasPinnedHostKey("10.0.0.2"));
        Assert.True(keys.HasPinnedHostKey("10.0.0.4"));
    }

    [Fact]
    public void Pinning_rejects_malformed_host_keys()
    {
        var keys = new SshKeyStore(_dir);
        string[] addr = ["10.0.0.9"];
        Assert.Throws<ArgumentException>(() => keys.PinHostKey(VmA, addr, "10.0.0.9", "ssh-ed25519 AAAA; rm -rf"));
        Assert.Throws<ArgumentException>(() => keys.PinHostKey(VmA, addr, "10.0.0.9", "ssh-rsa AAAA"));
        Assert.Throws<ArgumentException>(() => keys.PinHostKey(VmA, addr, "not-an-ip", "ssh-ed25519 AAAA"));
    }

    // Key generation hardening (needs an elevated token to own files as Administrators; otherwise a no-op) -----

    private static bool Elevated() =>
        new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existing, IntPtr reserved);

    private string SecureKeyDir()
    {
        var dir = Path.Combine(_dir, "keys-" + Guid.NewGuid().ToString("N"));
        new DirectoryInfo(dir).Create(KeyAcl.NewDirectorySecurity());
        return dir;
    }

    private static int generated;

    private static Task<(int ExitCode, string Stderr)> FakeKeygen(string path, CancellationToken _)
    {
        Interlocked.Increment(ref generated);
        File.WriteAllText(path, "PRIVATE");
        File.WriteAllText(path + ".pub", "ssh-ed25519 AAAAfake labmanager");
        return Task.FromResult((0, ""));
    }

    private static void OwnByCurrentUser(string file)
    {
        var s = new FileInfo(file).GetAccessControl();
        s.SetOwner(System.Security.Principal.WindowsIdentity.GetCurrent().User!);
        new FileInfo(file).SetAccessControl(s);
    }

    [Fact]
    public async Task Generated_key_is_admin_owned_single_link_and_the_temp_dir_is_gone()
    {
        if (!Elevated()) return;
        var dir = SecureKeyDir();
        var keys = new SshKeyStore(dir, FakeKeygen);

        Assert.StartsWith("ssh-ed25519", await keys.EnsureKeyAsync());

        foreach (var f in new[] { keys.PrivateKeyPath, keys.PublicKeyPath })
        {
            Assert.Null(KeyAcl.Evaluate(new FileInfo(f).GetAccessControl()));
            using var h = KeyFile.Open(f, forWrite: false); // throws for links / hard links
        }
        Assert.Empty(Directory.GetDirectories(dir));
    }

    [Fact]
    public async Task Planted_key_owned_by_someone_else_is_refused_and_not_re_owned()
    {
        if (!Elevated()) return;
        var dir = SecureKeyDir();
        var keys = new SshKeyStore(dir, FakeKeygen);
        KeyAcl.WriteAllText(keys.PrivateKeyPath, "PLANTED");
        KeyAcl.WriteAllText(keys.PublicKeyPath, "ssh-ed25519 AAAAplanted x");
        OwnByCurrentUser(keys.PrivateKeyPath);
        var before = generated;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => keys.EnsureKeyAsync());

        Assert.Contains("not owned by", ex.Message);
        Assert.False(KeyAcl.IsTrustedOwner(new FileInfo(keys.PrivateKeyPath).GetAccessControl()));
        Assert.Equal("PLANTED", File.ReadAllText(keys.PrivateKeyPath));
        Assert.Equal(before, generated);
    }

    [Fact]
    public async Task Hard_linked_key_is_refused()
    {
        if (!Elevated()) return;
        var dir = SecureKeyDir();
        var keys = new SshKeyStore(dir, FakeKeygen);
        KeyAcl.WriteAllText(keys.PrivateKeyPath, "PRIVATE");
        KeyAcl.WriteAllText(keys.PublicKeyPath, "ssh-ed25519 AAAAx x");
        Assert.True(CreateHardLinkW(Path.Combine(_dir, "alias-" + Guid.NewGuid().ToString("N")), keys.PrivateKeyPath, IntPtr.Zero));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => keys.EnsureKeyAsync());
        Assert.Contains("hard links", ex.Message);
    }

    [Fact]
    public async Task A_lone_existing_key_file_is_never_adopted()
    {
        if (!Elevated()) return;
        var dir = SecureKeyDir();
        var keys = new SshKeyStore(dir, FakeKeygen);
        KeyAcl.WriteAllText(keys.PublicKeyPath, "ssh-ed25519 AAAAx x");

        await Assert.ThrowsAsync<InvalidOperationException>(() => keys.EnsureKeyAsync());
        Assert.False(File.Exists(keys.PrivateKeyPath));
    }

    // The files with the pins decide whom ssh believes ------------------------------------

    private static void OpenToCurrentUser(string file)
    {
        var rights = new FileInfo(file).GetAccessControl();
        rights.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
        new FileInfo(file).SetAccessControl(rights);
    }

    [Theory]
    [InlineData("host_pins.json")]
    [InlineData("known_hosts")]
    public void Pins_that_other_programs_of_the_user_could_change_are_not_used(string name)
    {
        if (!Elevated()) return;
        var keys = new SshKeyStore(SecureKeyDir());
        keys.PinHostKey(VmA, ["10.0.0.5"], "10.0.0.5", KeyA);
        Assert.True(keys.HasPin(VmA));

        OpenToCurrentUser(Path.Combine(keys.Directory, name));

        foreach (var use in new Action[] { () => keys.HasPin(VmA), keys.VerifyStorage, () => keys.PinHostKey(VmB, ["10.0.0.6"], "10.0.0.6", KeyB) })
            Assert.StartsWith($"The pinned SSH host keys are not used, because programs that you run without administrator rights could change '{Path.Combine(keys.Directory, name)}'.",
                Assert.Throws<InvalidOperationException>(use).Message);
    }

    /// <summary>The Automation project has the names of the files a second time, because it does not know this one.</summary>
    [Fact]
    public async Task The_start_of_the_app_sets_the_files_with_the_pins_aside_and_keeps_the_key()
    {
        if (!Elevated()) return;
        var root = Path.Combine(_dir, "state");
        LabManager.Automation.SecureStateRoot.Ensure(root);
        var keys = new SshKeyStore(Path.Combine(root, "ssh"), FakeKeygen);
        await keys.EnsureKeyAsync();
        keys.PinHostKey(VmA, ["10.0.0.5"], "10.0.0.5", KeyA);
        OpenToCurrentUser(keys.KnownHostsPath);

        var result = LabManager.Automation.SecureStateRoot.Ensure(root);

        Assert.Equal([keys.PinsPath, keys.KnownHostsPath], result.QuarantinedChildren.Order());
        Assert.True(keys.HasKey);
        keys.VerifyStorage();
        Assert.False(keys.HasPin(VmA));
    }

    /// <summary>A file that ssh makes itself could belong to the user.</summary>
    [Fact]
    public void The_file_for_new_host_keys_is_there_before_ssh_needs_it()
    {
        if (!Elevated()) return;
        var keys = new SshKeyStore(SecureKeyDir());

        keys.VerifyStorage();

        Assert.Null(KeyAcl.Evaluate(new FileInfo(keys.KnownHostsPath).GetAccessControl()));
        Assert.False(keys.HasPinnedHostKey("10.0.0.5"));
    }

    // Host key pins per VM identity (pure) ------------------------------------------------

    private static readonly Guid VmA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid VmB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string KeyA = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIaaa";
    private const string KeyB = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIbbb";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-02T10:00:00Z");

    [Fact]
    public void Cross_vm_address_claim_is_refused_and_leaves_the_victim_pin_alone()
    {
        var pins = HostKeyPinSet.Empty.With(VmA, ["10.0.0.5"], "10.0.0.5", KeyA, Now);
        // VM B reports (via KVP and its own script) that it owns A's address.
        var ex = Assert.Throws<HostKeyPinException>(() => pins.With(VmB, ["10.0.0.5"], "10.0.0.5", KeyB, Now));
        Assert.Contains("different VM", ex.Message);
        Assert.Equal(KeyA, pins.Pins[VmA].Key);
        Assert.False(pins.HasPin(VmB));
    }

    [Fact]
    public void Address_not_reported_by_the_guest_itself_is_not_pinned()
    {
        // KVP said 10.0.0.5, but the guest's own addresses do not include it.
        Assert.Throws<HostKeyPinException>(() =>
            HostKeyPinSet.Empty.With(VmA, ["10.0.0.7"], "10.0.0.5", KeyA, Now));
        Assert.Throws<HostKeyPinException>(() => HostKeyPinSet.Empty.With(VmA, [], "10.0.0.5", KeyA, Now));
    }

    [Fact]
    public void Re_enabling_the_same_vm_updates_its_own_pin()
    {
        var pins = HostKeyPinSet.Empty.With(VmA, ["10.0.0.5"], "10.0.0.5", KeyA, Now);
        pins = pins.With(VmA, ["10.0.0.6"], "10.0.0.6", KeyB, Now.AddHours(1));
        Assert.Equal(["10.0.0.6"], pins.Pins[VmA].Addresses);
        Assert.Equal(KeyB, pins.Pins[VmA].Key);
        Assert.Single(pins.Pins);
        // The freed address can now go to another VM.
        Assert.NotNull(pins.With(VmB, ["10.0.0.5"], "10.0.0.5", KeyA, Now));
        Assert.Equal("10.0.0.6 " + KeyB, Assert.Single(pins.KnownHostsLines()));
    }

    [Fact]
    public void Connect_with_mismatched_vm_or_address_is_refused()
    {
        var pins = HostKeyPinSet.Empty.With(VmA, ["10.0.0.5"], "10.0.0.5", KeyA, Now);
        Assert.Null(pins.CheckConnect(VmA, "10.0.0.5"));
        Assert.NotNull(pins.CheckConnect(VmB, "10.0.0.5"));   // another VM at A's address
        Assert.NotNull(pins.CheckConnect(VmA, "10.0.0.6"));   // A at an address it is not pinned for
        Assert.Null(pins.CheckConnect(VmB, "10.0.0.6"));      // unpinned VM: left to the caller's trust-on-first-use decision
        Assert.Throws<ArgumentException>(() => pins.CheckConnect(VmA, "a;b"));
    }

    [Fact]
    public void Forgetting_a_pin_frees_its_address()
    {
        var pins = HostKeyPinSet.Empty.With(VmA, ["10.0.0.5"], "10.0.0.5", KeyA, Now).Without(VmA);
        Assert.False(pins.HasPin(VmA));
        Assert.Null(pins.CheckConnect(VmB, "10.0.0.5"));
    }

    [Theory]
    [InlineData("ssh-ed25519 AAAA\n bad")]
    [InlineData("ssh-ed25519 AAAA\nssh-ed25519 BBBB")]
    [InlineData("ssh-ed25519 AA;AA")]
    [InlineData("ssh-ed25519 ")]
    [InlineData("ssh-rsa AAAA")]
    [InlineData("@cert-authority * ssh-ed25519 AAAA")]
    [InlineData("")]
    public void Hostile_key_strings_are_rejected(string key)
    {
        Assert.Throws<ArgumentException>(() => HostKeyPinSet.Empty.With(VmA, ["10.0.0.5"], "10.0.0.5", key, Now));
    }

    [Fact]
    public void Pin_file_round_trips_and_a_tampered_file_is_untrusted()
    {
        var pins = HostKeyPinSet.Empty.With(VmA, ["10.0.0.5"], "10.0.0.5", KeyA, Now);
        var back = HostKeyPinSet.Parse(pins.ToJson());
        Assert.Equal(KeyA, back.Pins[VmA].Key);

        var evil = pins.ToJson().Replace(KeyA, "ssh-ed25519 AAAA\\nother 10.0.0.1 ssh-ed25519 BBBB");
        Assert.Throws<InvalidOperationException>(() => HostKeyPinSet.Parse(evil));
        Assert.Throws<InvalidOperationException>(() => HostKeyPinSet.Parse("not json"));
        Assert.Throws<InvalidOperationException>(() =>
            HostKeyPinSet.Parse("{\"pins\":{\"" + VmA + "\":{\"addresses\":[\"fe80::1%2\"],\"key\":\"" + KeyA + "\",\"pinnedAt\":\"2026-12-02T10:00:00Z\"}}}"));
    }

    [Fact]
    public void Enable_result_carries_normalised_guest_addresses_only()
    {
        var run = new GuestRunResult { Lines = [new GuestOutputLine(GuestOutputKind.Output,
            "LABMANAGER-RESULT {\"changes\":[],\"hostKey\":\"" + KeyA + "\",\"addresses\":[\"10.0.0.5\",\"bad;addr\",\"10.0.0.5\",\"fe80::1%3\"]}")] };
        var r = OpenSshEnabler.ParseResult("vm1", run);
        Assert.Equal(["10.0.0.5"], r.GuestAddresses);
        Assert.Contains("Get-NetIPAddress", OpenSshEnabler.GuestScript);
    }

    // State root (%ProgramData%\LabManager) evaluation, in memory -------------------------

    [Fact]
    public void State_root_with_locked_down_security_is_ok()
    {
        Assert.Equal(StateRootVerdict.Ok, SecureStateRootCheck.Evaluate(KeyAcl.NewDirectorySecurity(), false).Verdict);
    }

    [Fact]
    public void State_root_with_foreign_owner_or_link_is_refused_not_repaired()
    {
        var owner = KeyAcl.NewDirectorySecurity();
        owner.SetOwner(Users);
        Assert.Equal(StateRootVerdict.Refuse, SecureStateRootCheck.Evaluate(owner, false).Verdict);
        Assert.Equal(StateRootVerdict.Refuse, SecureStateRootCheck.Evaluate(KeyAcl.NewDirectorySecurity(), true).Verdict);
    }

    [Fact]
    public void State_root_that_others_can_change_is_refused_not_repaired()
    {
        var open = KeyAcl.NewDirectorySecurity();
        open.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));

        var (verdict, problem) = SecureStateRootCheck.Evaluate(open, false);

        Assert.Equal(StateRootVerdict.Refuse, verdict);
        Assert.Contains("every user of this computer can change", problem);
    }

    [Fact]
    public void State_root_with_trusted_owner_but_loose_acl_needs_a_fix()
    {
        var extra = KeyAcl.NewDirectorySecurity();
        extra.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Read, AccessControlType.Allow));
        Assert.Equal(StateRootVerdict.NeedsFix, SecureStateRootCheck.Evaluate(extra, false).Verdict);

        // Explorer gives one to an administrator who looks into the folder.
        var ofAdministrator = KeyAcl.NewDirectorySecurity();
        ofAdministrator.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(AdministratorAccounts.ReadMembers().First()), FileSystemRights.FullControl, AccessControlType.Allow));
        Assert.Equal(StateRootVerdict.NeedsFix, SecureStateRootCheck.Evaluate(ofAdministrator, false).Verdict);

        var inherited = new DirectorySecurity();
        inherited.SetOwner(Admins);
        inherited.AddAccessRule(new FileSystemAccessRule(Admins, FileSystemRights.FullControl, AccessControlType.Allow));
        Assert.Equal(StateRootVerdict.NeedsFix, SecureStateRootCheck.Evaluate(inherited, false).Verdict);
    }

    // Key directory ACL evaluation (pure, in-memory) -----------------------------------

    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    [Fact]
    public void Generated_directory_and_file_security_pass_evaluation()
    {
        Assert.Null(KeyAcl.Evaluate(KeyAcl.NewDirectorySecurity()));
        Assert.Null(KeyAcl.Evaluate(KeyAcl.NewFileSecurity()));
    }

    [Fact]
    public void Evaluation_rejects_extra_principals_untrusted_owner_and_inheritance()
    {
        var extra = KeyAcl.NewDirectorySecurity();
        extra.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Read, AccessControlType.Allow));
        Assert.Contains("S-1-5-32-545", KeyAcl.Evaluate(extra));

        var owner = KeyAcl.NewDirectorySecurity();
        owner.SetOwner(Users);
        Assert.Contains("owner", KeyAcl.Evaluate(owner));

        var inherited = new DirectorySecurity();
        inherited.SetOwner(Admins);
        inherited.AddAccessRule(new FileSystemAccessRule(Admins, FileSystemRights.FullControl, AccessControlType.Allow));
        Assert.Contains("inherited", KeyAcl.Evaluate(inherited));

        var deny = KeyAcl.NewFileSecurity();
        deny.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Write, AccessControlType.Deny));
        Assert.Null(KeyAcl.Evaluate(deny));
    }

    [Fact]
    public void A_default_temp_directory_is_not_considered_locked_down()
    {
        Assert.NotNull(KeyAcl.Evaluate(new DirectoryInfo(_dir).GetAccessControl()));
    }
}

internal sealed class MemoryFiles : IUserFiles
{
    public Dictionary<string, byte[]> All { get; } = [];

    public string PathOf(string name) => name;
    public IReadOnlyList<string> List(string folder) => [.. All.Keys];
    public byte[]? Read(string name) => All.GetValueOrDefault(name);
    public void Write(string name, byte[] content) => All[name] = content;
    public void Delete(string name) => All.Remove(name);
}

public class GuestCredentialStoreTests
{
    private readonly MemoryFiles _files = new();

    /// <summary>A new one each time, as after a restart.</summary>
    private GuestCredentialStore Store => new(new UserFileVault(_files));

    [Fact]
    public void Save_read_and_delete_round_trip()
    {
        Assert.Null(Store.Read(GuestCredentialScope.Vm, "vm1"));
        Store.Save(GuestCredentialScope.Vm, "vm1", new GuestCredential(@"LAB\Admin", "pässw0rd \"quoted\""));

        var read = Store.Read(GuestCredentialScope.Vm, "VM1");
        Assert.Equal(@"LAB\Admin", read!.UserName);
        Assert.Equal("pässw0rd \"quoted\"", read.Password);
        Assert.Null(Store.Read(GuestCredentialScope.Lab, "vm1"));

        Store.Save(GuestCredentialScope.Vm, "vm1", new GuestCredential("u2", "p2"));
        Assert.Equal("p2", Store.Read(GuestCredentialScope.Vm, "vm1")!.Password);

        Assert.True(Store.Delete(GuestCredentialScope.Vm, "vm1"));
        Assert.False(Store.Delete(GuestCredentialScope.Vm, "vm1"));
        Assert.Null(Store.Read(GuestCredentialScope.Vm, "vm1"));
    }

    [Fact]
    public void The_file_is_encrypted_and_a_damaged_one_has_no_accounts()
    {
        Store.Save(GuestCredentialScope.Default, null, new GuestCredential("Administrator", "Somepass1"));

        var content = _files.All[UserFileVault.FileName];
        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
            Assert.DoesNotContain("Somepass1", encoding.GetString(content));

        content[^1] ^= 1;
        Assert.Null(Store.Read(GuestCredentialScope.Default));
        Store.Save(GuestCredentialScope.Default, null, new GuestCredential("Administrator", "Somepass2"));
        Assert.Equal("Somepass2", Store.Read(GuestCredentialScope.Default)!.Password);
    }

    [Fact]
    public void Accounts_in_the_Credential_Manager_are_moved_once_and_later_ones_only_deleted()
    {
        // Not the prefix of the app, so that nothing here touches an account that somebody has saved.
        var prefix = $"LabManagerTEST:{Guid.NewGuid():N}:";
        var old = new OldCredentials(prefix);

        static void AddOutside(string target, string user, string password)
        {
            using var cmdkey = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmdkey.exe"),
                [$"/generic:{target}", $"/user:{user}", $"/pass:{password}"]) { CreateNoWindow = true })!;
            cmdkey.WaitForExit();
            Assert.Equal(0, cmdkey.ExitCode);
        }

        try
        {
            AddOutside(prefix + "vm:vm1", @"LAB\Admin", "first");
            AddOutside(prefix + "default", "Administrator", "second");

            Assert.Equal(2, new UserFileVault(_files).TakeOver(old));
            Assert.Equal(new GuestCredential(@"LAB\Admin", "first"), Store.Read(GuestCredentialScope.Vm, "vm1"));
            Assert.Equal(new GuestCredential("Administrator", "second"), Store.Read(GuestCredentialScope.Default));
            Assert.Empty(old.ReadAll());

            AddOutside(prefix + "vm:vm1", "Somebody", "planted");
            AddOutside(prefix + "vm:vm2", "Somebody", "planted");

            Assert.Equal(0, new UserFileVault(_files).TakeOver(old));
            Assert.Equal("first", Store.Read(GuestCredentialScope.Vm, "vm1")!.Password);
            Assert.Null(Store.Read(GuestCredentialScope.Vm, "vm2"));
            Assert.Empty(old.ReadAll());
        }
        finally
        {
            foreach (var name in old.ReadAll().Keys) old.Delete(name);
        }
    }

    [Fact]
    public void Nothing_to_take_over_counts_as_taken_over()
    {
        Assert.Equal(0, new UserFileVault(_files).TakeOver(new OldCredentials($"LabManagerTEST:{Guid.NewGuid():N}:")));
        Assert.True(_files.All.ContainsKey(UserFileVault.FileName));
    }

    [Fact]
    public void Resolve_prefers_vm_then_lab_then_default()
    {
        Assert.Null(Store.Resolve("vm1", "lab1"));

        Store.Save(GuestCredentialScope.Default, null, new GuestCredential("d", "d"));
        Assert.Equal(GuestCredentialScope.Default, Store.Resolve("vm1", "lab1")!.Scope);

        Store.Save(GuestCredentialScope.Lab, "lab1", new GuestCredential("l", "l"));
        Assert.Equal(GuestCredentialScope.Lab, Store.Resolve("vm1", "lab1")!.Scope);
        Assert.Equal(GuestCredentialScope.Default, Store.Resolve("vm1", null)!.Scope);

        Store.Save(GuestCredentialScope.Vm, "vm1", new GuestCredential("v", "v"));
        var match = Store.Resolve("vm1", "lab1")!;
        Assert.Equal(GuestCredentialScope.Vm, match.Scope);
        Assert.Equal("v", match.Credential.UserName);
    }

    [Fact]
    public void A_lab_that_others_can_change_neither_gives_nor_gets_a_credential()
    {
        static Lab Define(string name, string? trustProblem = null) => new()
        {
            Name = name, DirectoryPath = name, TrustProblem = trustProblem,
            Machines = [new LabMachine { Name = "vm1", InstallationUserName = "Administrator", InstallationPassword = "Somepass1" }],
        };
        var foreign = Define("a", "Lab.xml: it is owned by S-1-5-21-1-2-3-1001");

        Assert.Null(GuestCredentialStore.LabOf([foreign], "vm1"));
        Assert.Equal("lab1", GuestCredentialStore.LabOf([foreign, Define("lab1")], "VM1"));

        Assert.Contains("because somebody besides administrators can change it", Assert.Throws<InvalidOperationException>(() => Store.ImportLabCredential(foreign)).Message);
        Assert.Null(Store.Read(GuestCredentialScope.Lab, "a"));
    }

    [Fact]
    public void Importing_a_lab_credential_stores_it_under_the_lab()
    {
        var lab = new Lab
        {
            Name = "lab1",
            DirectoryPath = @"C:\x",
            Machines =
            [
                new LabMachine { Name = "m0" },
                new LabMachine { Name = "m1", InstallationUserName = "Administrator", InstallationPassword = "Somepass1" },
            ],
        };

        Store.ImportLabCredential(lab);

        Assert.Equal("Somepass1", Store.Read(GuestCredentialScope.Lab, "lab1")!.Password);
        Assert.Throws<InvalidOperationException>(() => Store.ImportLabCredential(new Lab { Name = "empty", DirectoryPath = @"C:\y" }));
    }
}
