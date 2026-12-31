using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabManager.HyperV.Guest;

public enum GuestCopyMethod
{
    /// <summary>Copy-Item -ToSession over PowerShell Direct. Needs the credential; works for any size.</summary>
    PsSession,

    /// <summary>Copy-VMFile via the Guest Service Interface. No credential, needs that service enabled.</summary>
    CopyVMFile,
}

/// <summary>
/// The request handed to the host-side bootstrap on stdin.
///
/// The password lives only in this object and in the stdin pipe of a short-lived
/// powershell.exe: it is never put in arguments, a script, a log or ToString().
/// </summary>
internal sealed class GuestRequest
{
    [JsonPropertyName("op")] public string Op { get; init; } = "run";
    [JsonPropertyName("vmName")] public string VmName { get; init; } = "";
    [JsonPropertyName("userName")] public string UserName { get; init; } = "";
    [JsonPropertyName("password")] public string Password { get; init; } = "";
    [JsonPropertyName("script")] public string Script { get; init; } = "";
    [JsonPropertyName("parametersJson")] public string? ParametersJson { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
    [JsonPropertyName("destination")] public string? Destination { get; init; }
    [JsonPropertyName("method")] public string? Method { get; init; }

    public string ToStdinJson() => JsonSerializer.Serialize(this);

    public override string ToString() => $"GuestRequest({Op} on {VmName} as {UserName})";
}

/// <summary>Builds the host process for a guest operation. Pure, so it is unit tested.</summary>
internal static class GuestInvocation
{
    public static string DefaultPowerShell { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>
    /// Constant host-side program. It contains no user data; script, parameters and
    /// credential arrive on stdin as JSON and are never concatenated into code.
    /// Output is newline-delimited JSON: {t:out|err|fail|done, ...}.
    /// </summary>
    public const string Bootstrap = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::InputEncoding = New-Object System.Text.UTF8Encoding $false
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
        function Emit([hashtable]$o) { [Console]::Out.WriteLine(($o | ConvertTo-Json -Compress -Depth 4)); [Console]::Out.Flush() }
        function Fail([string]$code, [string]$msg) { Emit @{ t = 'fail'; code = $code; message = $msg }; exit 1 }
        try {
            # PowerShell can write the parameters of commands into its log, so no command gets the password.
            Add-Type -AssemblyName System.Web.Extensions
            $json = New-Object System.Web.Script.Serialization.JavaScriptSerializer
            $json.MaxJsonLength = [int]::MaxValue
            $req = $json.DeserializeObject([Console]::In.ReadToEnd())
            $found = @(Get-VM -Name ([WildcardPattern]::Escape($req.vmName)) -ErrorAction SilentlyContinue)
            if ($found.Count -eq 0) { Fail 'VmNotFound' ("No virtual machine named '" + $req.vmName + "' on this host.") }
            if ($found.Count -gt 1) { Fail 'VmAmbiguous' ("More than one virtual machine is named '" + $req.vmName + "'.") }
            $vm = $found[0]
            if ($vm.State -ne 'Running') { Fail 'VmNotRunning' ("'" + $vm.Name + "' is " + $vm.State + ", not Running.") }
            $secure = New-Object System.Security.SecureString
            foreach ($letter in $req.password.ToCharArray()) { $secure.AppendChar($letter) }
            $cred = New-Object System.Management.Automation.PSCredential($req.userName, $secure)
            if ($req.op -eq 'run') {
                $block = {
                    param($code, $json)
                    $Params = $null
                    if ($json) { $Params = $json | ConvertFrom-Json }
                    & ([scriptblock]::Create($code))
                }
                Invoke-Command -VMId $vm.Id -Credential $cred -ScriptBlock $block -ArgumentList $req.script, $req.parametersJson *>&1 | ForEach-Object {
                    if ($_ -is [System.Management.Automation.ErrorRecord]) { Emit @{ t = 'err'; s = [string]$_ } }
                    elseif ($_ -is [System.Management.Automation.InformationRecord] -or $_ -is [System.Management.Automation.WarningRecord] -or $_ -is [System.Management.Automation.VerboseRecord]) { Emit @{ t = 'out'; s = [string]$_ } }
                    else { foreach ($l in ($_ | Out-String -Stream)) { Emit @{ t = 'out'; s = $l } } }
                }
            }
            elseif ($req.op -eq 'copy' -and $req.method -eq 'CopyVMFile') {
                Copy-VMFile -VM $vm -SourcePath $req.source -DestinationPath $req.destination -FileSource Host -CreateFullPath -Force
                Emit @{ t = 'out'; s = ('Copied ' + $req.source + ' to ' + $req.destination) }
            }
            elseif ($req.op -eq 'copy') {
                $session = New-PSSession -VMId $vm.Id -Credential $cred
                try {
                    Invoke-Command -Session $session -ScriptBlock { param($d) New-Item -ItemType Directory -Force -Path (Split-Path -Parent $d) | Out-Null } -ArgumentList $req.destination
                    Copy-Item -Path $req.source -Destination $req.destination -ToSession $session -Force
                    Emit @{ t = 'out'; s = ('Copied ' + $req.source + ' to ' + $req.destination) }
                }
                finally { Remove-PSSession $session }
            }
            else { Fail 'HostError' 'Unknown operation.' }
            Emit @{ t = 'done' }
        }
        catch { Emit @{ t = 'fail'; code = ''; message = $_.Exception.Message }; exit 1 }
        """;

    public static GuestProcessSpec Build(string powerShellPath, GuestRequest request) =>
        new(
            powerShellPath,
            [
                "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Bootstrap)),
            ],
            request.ToStdinJson());
}

/// <summary>Turns the bootstrap's JSON lines and failure messages into structured results.</summary>
internal static class GuestOutput
{
    /// <summary>Failure raised by the bootstrap, or null for ordinary output.</summary>
    public static GuestError? ParseLine(string line, List<GuestOutputLine> lines, out bool done)
    {
        done = false;
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(line).RootElement;
        }
        catch (JsonException)
        {
            // Not protocol (stray host output); keep it so nothing is hidden.
            lines.Add(new GuestOutputLine(GuestOutputKind.Output, line));
            return null;
        }

        var type = root.TryGetProperty("t", out var t) ? t.GetString() : null;
        string Text(string name) => root.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";

        switch (type)
        {
            case "out": lines.Add(new GuestOutputLine(GuestOutputKind.Output, Text("s"))); return null;
            case "err": lines.Add(new GuestOutputLine(GuestOutputKind.Error, Text("s"))); return null;
            case "done": done = true; return null;
            case "fail": return Classify(Text("code"), Text("message"));
            default:
                lines.Add(new GuestOutputLine(GuestOutputKind.Output, line));
                return null;
        }
    }

    public static GuestError Classify(string code, string message)
    {
        if (Enum.TryParse<GuestErrorCode>(code, out var known) && code.Length > 0)
            return new GuestError(known, message);

        var lower = message.ToLowerInvariant();

        if (lower.Contains("credential is invalid") || lower.Contains("user name or password")
            || lower.Contains("logon failure") || lower.Contains("access is denied")
            || lower.Contains("0x8007052e"))
            return new GuestError(GuestErrorCode.BadCredential, message);

        if (lower.Contains("guest operating system") && lower.Contains("not")
            || lower.Contains("powershell direct") && lower.Contains("not supported")
            || lower.Contains("not a windows"))
            return new GuestError(GuestErrorCode.GuestNotWindows, message);

        if (lower.Contains("integration service") || lower.Contains("heartbeat")
            || lower.Contains("guest service interface")
            || lower.Contains("input vmid or vmname parameter is invalid")
            || lower.Contains("virtual machine is not ready"))
            return new GuestError(GuestErrorCode.IntegrationServicesOff, message);

        if (lower.Contains("is not recognized as the name of a cmdlet") || lower.Contains("hyper-v module"))
            return new GuestError(GuestErrorCode.HostError, message);

        return new GuestError(GuestErrorCode.ScriptFailed, message);
    }
}
