using System.Text.Json;

namespace LabManager.HyperV.Guest;

/// <summary>What "Enable OpenSSH" did (or failed to do) on one VM.</summary>
public sealed record OpenSshEnableResult
{
    public required string VmName { get; init; }
    public bool Success { get; init; }

    /// <summary>Changes made. Empty means the guest was already configured.</summary>
    public IReadOnlyList<string> Changes { get; init; } = [];

    /// <summary>The guest's ssh ed25519 host public key, read over PowerShell Direct, when available.</summary>
    public string? HostKey { get; init; }

    /// <summary>
    /// The guest's own IPv4 addresses (loopback and APIPA excluded), read over the same PowerShell
    /// Direct session as <see cref="HostKey"/>. Used to bind the pin to an address the guest owns.
    /// </summary>
    public IReadOnlyList<string> GuestAddresses { get; init; } = [];

    public GuestError? Error { get; init; }
    public IReadOnlyList<GuestOutputLine> Output { get; init; } = [];

    public string Summary => !Success
        ? $"{VmName}: failed - {Error}"
        : Changes.Count == 0
            ? $"{VmName}: already configured"
            : $"{VmName}: {string.Join("; ", Changes)}";
}

/// <summary>
/// The guest-side script that turns on OpenSSH Server, and the plumbing to run it.
/// Every step is guarded by a check so a second run changes nothing and reports so.
/// </summary>
public static class OpenSshEnabler
{
    public const string ResultMarker = "LABMANAGER-RESULT ";

    /// <summary>
    /// Runs inside the guest. <c>$Params.publicKey</c> (optional) is added to
    /// administrators_authorized_keys; <c>$Params.offlineSource</c> (optional, a path
    /// inside the guest) is used when the capability cannot be downloaded.
    /// </summary>
    public const string GuestScript = """
        $ErrorActionPreference = 'Stop'
        $changes = New-Object System.Collections.Generic.List[string]

        $sshd = Get-Service -Name sshd -ErrorAction SilentlyContinue
        if (-not $sshd) {
            $cap = Get-WindowsCapability -Online -Name 'OpenSSH.Server*' | Select-Object -First 1
            if (-not $cap) { throw 'This Windows build has no OpenSSH.Server capability.' }
            if ($cap.State -ne 'Installed') {
                try { Add-WindowsCapability -Online -Name $cap.Name | Out-Null }
                catch {
                    if ($Params -and $Params.offlineSource) { Add-WindowsCapability -Online -Name $cap.Name -Source $Params.offlineSource -LimitAccess | Out-Null }
                    else { throw }
                }
                $changes.Add('Installed OpenSSH Server')
            }
            $sshd = Get-Service -Name sshd
        }

        if ($sshd.StartType -ne 'Automatic') {
            Set-Service -Name sshd -StartupType Automatic
            $changes.Add('Set sshd to start automatically')
        }
        if ($sshd.Status -ne 'Running') {
            Start-Service -Name sshd
            $changes.Add('Started sshd')
        }

        $rules = @(Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP', 'LabManager-OpenSSH-TCP-22' -ErrorAction SilentlyContinue | Where-Object { $_.Enabled -eq 'True' })
        if ($rules.Count -eq 0) {
            if (Get-NetFirewallRule -Name 'LabManager-OpenSSH-TCP-22' -ErrorAction SilentlyContinue) { Enable-NetFirewallRule -Name 'LabManager-OpenSSH-TCP-22' }
            else { New-NetFirewallRule -Name 'LabManager-OpenSSH-TCP-22' -DisplayName 'OpenSSH Server (LabManager)' -Direction Inbound -Protocol TCP -LocalPort 22 -Action Allow -Profile Any | Out-Null }
            $changes.Add('Allowed TCP 22 in the firewall')
        }

        if ($Params -and $Params.publicKey) {
            $key = ([string]$Params.publicKey).Trim()
            $dir = Join-Path $env:ProgramData 'ssh'
            $file = Join-Path $dir 'administrators_authorized_keys'
            if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
            $existing = @()
            if (Test-Path -LiteralPath $file) { $existing = @(Get-Content -LiteralPath $file) }
            if ($existing -notcontains $key) {
                Add-Content -LiteralPath $file -Value $key -Encoding ascii
                $changes.Add('Added the LabManager public key')
            }
            & icacls.exe $file /inheritance:r /grant 'Administrators:F' /grant 'SYSTEM:F' | Out-Null
        }

        $hostKey = $null
        $hk = Join-Path $env:ProgramData 'ssh\ssh_host_ed25519_key.pub'
        for ($i = 0; $i -lt 10 -and -not (Test-Path -LiteralPath $hk); $i++) { Start-Sleep -Seconds 1 }
        if (Test-Path -LiteralPath $hk) { $hostKey = (Get-Content -LiteralPath $hk -TotalCount 1).Trim() }

        $addresses = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' } |
            ForEach-Object { [string]$_.IPAddress })

        Write-Output ('LABMANAGER-RESULT ' + (@{ changes = @($changes); hostKey = $hostKey; addresses = @($addresses) } | ConvertTo-Json -Compress))
        """;

    /// <summary>Enables OpenSSH on one VM through PowerShell Direct.</summary>
    public static async Task<OpenSshEnableResult> EnableAsync(
        GuestSession session,
        string vmName,
        GuestCredential credential,
        string? publicKey,
        string? offlineSource = null,
        Action<GuestOutputLine>? onLine = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["publicKey"] = string.IsNullOrWhiteSpace(publicKey) ? null : publicKey.Trim(),
            ["offlineSource"] = string.IsNullOrWhiteSpace(offlineSource) ? null : offlineSource,
        };

        var run = await session.RunScriptAsync(
            vmName, credential, GuestScript, parameters, onLine,
            TimeSpan.FromMinutes(20), cancellationToken);

        return ParseResult(vmName, run);
    }

    public static OpenSshEnableResult ParseResult(string vmName, GuestRunResult run)
    {
        if (!run.Success)
            return new OpenSshEnableResult { VmName = vmName, Error = run.Error, Output = run.Lines };

        var marker = run.Lines.LastOrDefault(l =>
            l.Kind == GuestOutputKind.Output && l.Text.StartsWith(ResultMarker, StringComparison.Ordinal));
        if (marker is null)
            return new OpenSshEnableResult
            {
                VmName = vmName,
                Output = run.Lines,
                Error = new GuestError(GuestErrorCode.ScriptFailed, "The guest script did not report a result."),
            };

        try
        {
            using var doc = JsonDocument.Parse(marker.Text[ResultMarker.Length..]);
            var changes = doc.RootElement.GetProperty("changes").EnumerateArray()
                .Select(e => e.GetString() ?? "").ToList();
            var hostKey = doc.RootElement.TryGetProperty("hostKey", out var hk) && hk.ValueKind == JsonValueKind.String
                ? hk.GetString() : null;
            var addresses = new List<string>();
            if (doc.RootElement.TryGetProperty("addresses", out var addr) && addr.ValueKind == JsonValueKind.Array)
                foreach (var e in addr.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String && SshAddress.Normalize(e.GetString()) is { } ip && !addresses.Contains(ip))
                        addresses.Add(ip);
            return new OpenSshEnableResult
            {
                VmName = vmName, Success = true, Changes = changes, HostKey = hostKey,
                GuestAddresses = addresses, Output = run.Lines,
            };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new OpenSshEnableResult
            {
                VmName = vmName,
                Output = run.Lines,
                Error = new GuestError(GuestErrorCode.ScriptFailed, $"Unreadable result from the guest: {ex.Message}"),
            };
        }
    }
}
