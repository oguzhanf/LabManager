using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabManager.HyperV.Guest;

/// <summary>Facts read from the host about a VM. Recorded data in, decision out.</summary>
public sealed record GuestPrerequisiteData
{
    [JsonPropertyName("found")] public bool Found { get; init; }
    [JsonPropertyName("ambiguous")] public bool Ambiguous { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = "";

    /// <summary>Seconds since it started or restarted, or null when that is not known.</summary>
    [JsonPropertyName("uptime")] public double? Uptime { get; init; }
    [JsonPropertyName("heartbeatEnabled")] public bool HeartbeatEnabled { get; init; }

    /// <summary>Heartbeat PrimaryStatusDescription: "OK" when the guest is up and reporting.</summary>
    [JsonPropertyName("heartbeatStatus")] public string HeartbeatStatus { get; init; } = "";
    [JsonPropertyName("guestServiceEnabled")] public bool GuestServiceInterfaceEnabled { get; init; }

    /// <summary>OSName from the guest's KVP intrinsic data, e.g. "Windows Server 2022 Datacenter".</summary>
    [JsonPropertyName("osName")] public string OsName { get; init; } = "";
    [JsonPropertyName("ipAddresses")] public string[] IpAddresses { get; init; } = [];

    /// <summary>The Hyper-V VM GUID: the stable identity host key pins are bound to.</summary>
    [JsonPropertyName("vmId")] public string VmId { get; init; } = "";
}

/// <summary>The verdict on whether a VM can be reached, and how.</summary>
public sealed record GuestReadiness
{
    public GuestOsFamily OsFamily { get; init; }
    public string OsName { get; init; } = "";

    /// <summary>PowerShell Direct can be tried: running, Windows (or unknown), heartbeat OK.</summary>
    public bool PowerShellDirectReady { get; init; }

    /// <summary>Copy-VMFile can be used.</summary>
    public bool GuestServiceInterfaceReady { get; init; }

    public GuestError? Blocker { get; init; }

    /// <summary>The VM's GUID, when the host read it.</summary>
    public Guid? VmId { get; init; }
    public IReadOnlyList<string> IpAddresses { get; init; } = [];
    public string? PrimaryIpv4 => IpAddresses.FirstOrDefault(a => !a.Contains(':'));

    /// <summary>One-line status for lists.</summary>
    public string Summary => Blocker is null
        ? $"Ready ({(OsFamily == GuestOsFamily.Unknown ? "OS not reported" : OsFamily.ToString())})"
        : $"{Blocker.Code}: {Blocker.Message}";
}

/// <summary>Finds out whether a guest can be reached. Only reads.</summary>
public interface IGuestChecker
{
    Task<GuestReadiness> CheckAsync(string vmName, CancellationToken cancellationToken = default);
}

/// <summary>Read-only prerequisite checks for guest access.</summary>
public sealed class GuestPrerequisites(string? powerShellPath = null) : IGuestChecker
{
    /// <summary>
    /// For so long after its start, no session begins in a machine. Windows goes on with an installation then, such as that of a
    /// role, and opens the registry of every account. A session loads and unloads the one of its own account. When that happens
    /// at the wrong moment, Windows undoes the installation and restarts once more.
    /// </summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(2);

    private readonly string _powerShell = powerShellPath ?? GuestInvocation.DefaultPowerShell;

    /// <summary>Pure evaluation of recorded data.</summary>
    public static GuestReadiness Evaluate(GuestPrerequisiteData d)
    {
        var family = OsFamilyFrom(d.OsName);
        var common = new GuestReadiness
        {
            OsFamily = family,
            OsName = d.OsName,
            IpAddresses = d.IpAddresses,
            VmId = Guid.TryParse(d.VmId, out var id) && id != Guid.Empty ? id : null,
        };

        GuestReadiness Blocked(GuestErrorCode code, string message) =>
            common with { Blocker = new GuestError(code, message) };

        if (!d.Found) return Blocked(GuestErrorCode.VmNotFound, "No such virtual machine on this host.");
        if (d.Ambiguous) return Blocked(GuestErrorCode.VmAmbiguous, "More than one virtual machine has this name.");
        if (!string.Equals(d.State, "Running", StringComparison.OrdinalIgnoreCase))
            return Blocked(GuestErrorCode.VmNotRunning, $"The VM is {(d.State.Length == 0 ? "not running" : d.State)}.");
        if (!d.HeartbeatEnabled)
            return Blocked(GuestErrorCode.IntegrationServicesOff, "The Heartbeat integration service is disabled.");
        if (!string.Equals(d.HeartbeatStatus, "OK", StringComparison.OrdinalIgnoreCase))
            return Blocked(GuestErrorCode.IntegrationServicesOff,
                $"The guest is not reporting a heartbeat ({(d.HeartbeatStatus.Length == 0 ? "no status" : d.HeartbeatStatus)}).");
        if (family == GuestOsFamily.Linux)
            return Blocked(GuestErrorCode.GuestNotWindows, "PowerShell Direct needs a Windows guest; use ssh.");
        if (d.Uptime < Quiet.TotalSeconds)
            return Blocked(GuestErrorCode.JustStarted, "It has just started. Windows may be finishing an installation, and a session could make it undo that. Try again in two minutes.");

        return common with
        {
            PowerShellDirectReady = true,
            GuestServiceInterfaceReady = d.GuestServiceInterfaceEnabled,
        };
    }

    /// <summary>
    /// Linux when the OS name is present and not Windows; Unknown when the guest reports nothing.
    /// A Linux guest keeps working for ssh even though PowerShell Direct is blocked.
    /// </summary>
    public static GuestOsFamily OsFamilyFrom(string? osName)
    {
        if (string.IsNullOrWhiteSpace(osName)) return GuestOsFamily.Unknown;
        return osName.Contains("Windows", StringComparison.OrdinalIgnoreCase)
            ? GuestOsFamily.Windows
            : GuestOsFamily.Linux;
    }

    internal const string CollectScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::InputEncoding = New-Object System.Text.UTF8Encoding $false
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
        $name = [Console]::In.ReadToEnd().Trim()
        $found = @(Get-VM -Name ([WildcardPattern]::Escape($name)) -ErrorAction SilentlyContinue)
        $o = [ordered]@{ found = ($found.Count -ge 1); ambiguous = ($found.Count -gt 1); state = ''; uptime = $null; heartbeatEnabled = $false; heartbeatStatus = ''; guestServiceEnabled = $false; osName = ''; ipAddresses = @(); vmId = '' }
        if ($found.Count -eq 1) {
            $vm = $found[0]
            $o.state = [string]$vm.State
            $o.uptime = $vm.Uptime.TotalSeconds
            $o.vmId = [string]$vm.Id
            $hb = Get-VMIntegrationService -VM $vm -Name 'Heartbeat' -ErrorAction SilentlyContinue
            if ($hb) { $o.heartbeatEnabled = [bool]$hb.Enabled; $o.heartbeatStatus = [string]$hb.PrimaryStatusDescription }
            $gs = Get-VMIntegrationService -VM $vm -Name 'Guest Service Interface' -ErrorAction SilentlyContinue
            if ($gs) { $o.guestServiceEnabled = [bool]$gs.Enabled }
            $o.ipAddresses = @(Get-VMNetworkAdapter -VM $vm | ForEach-Object { $_.IPAddresses } | Where-Object { $_ })
            $cs = Get-CimInstance -Namespace 'root\virtualization\v2' -ClassName Msvm_ComputerSystem -Filter ("Name='" + $vm.Id + "'")
            $kvp = Get-CimAssociatedInstance -InputObject $cs -ResultClassName Msvm_KvpExchangeComponent
            foreach ($item in $kvp.GuestIntrinsicExchangeItems) {
                $x = [xml]$item
                $n = $x.SelectSingleNode("/INSTANCE/PROPERTY[@NAME='Name']/VALUE").InnerText
                if ($n -eq 'OSName') { $o.osName = $x.SelectSingleNode("/INSTANCE/PROPERTY[@NAME='Data']/VALUE").InnerText }
            }
        }
        [Console]::Out.WriteLine(($o | ConvertTo-Json -Compress))
        """;

    /// <summary>Reads the facts for one VM (read-only Hyper-V queries) and evaluates them.</summary>
    public async Task<GuestReadiness> CheckAsync(string vmName, CancellationToken cancellationToken = default)
    {
        var spec = new GuestProcessSpec(
            _powerShell,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
             "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(CollectScript))],
            vmName);

        var output = new StringBuilder();
        GuestProcessResult result;
        try
        {
            result = await GuestProcess.RunAsync(spec, l => { lock (output) output.AppendLine(l); },
                TimeSpan.FromSeconds(60), cancellationToken);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new GuestReadiness { Blocker = new GuestError(GuestErrorCode.HostError, ex.Message) };
        }

        if (result.Cancelled) return new GuestReadiness { Blocker = new GuestError(GuestErrorCode.Cancelled, "Cancelled.") };

        try
        {
            string json;
            lock (output) json = output.ToString().Trim();
            var data = JsonSerializer.Deserialize<GuestPrerequisiteData>(json)
                ?? throw new JsonException("empty");
            return Evaluate(data);
        }
        catch (JsonException)
        {
            var detail = string.IsNullOrWhiteSpace(result.Stderr) ? "no usable output" : result.Stderr.Trim();
            return new GuestReadiness { Blocker = new GuestError(GuestErrorCode.HostError, $"Could not read VM facts: {detail}") };
        }
    }
}
