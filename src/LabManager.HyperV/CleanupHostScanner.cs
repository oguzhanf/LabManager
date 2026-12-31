using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LabManager.Core.Cleanup;
using LabManager.Core.Models;
using LabManager.Core.PowerShell;

namespace LabManager.HyperV;

public sealed record HostCleanupData(
    IReadOnlyList<CleanupHostVm> Vms,
    IReadOnlySet<string> AttachedDisks,
    bool AttachedDisksComplete);

/// <summary>
/// Read-only scan of what cleanup needs and WMI inventory does not carry: each VM's
/// folder and disks, plus the parent chain of every differencing disk. Runs the
/// Hyper-V module in a short-lived Windows PowerShell; the script is fixed text with
/// no caller input in it.
/// </summary>
public static class CleanupHostScanner
{
    private const string Script = """
        $ErrorActionPreference = 'Stop'
        $attached = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        $complete = $true
        $vmList = @(Get-VM)
        $snapDisks = @()
        if ($vmList.Count -gt 0) {
            try { $snapDisks = @(Get-VMSnapshot -VM $vmList -ErrorAction Stop | ForEach-Object { $_.HardDrives | ForEach-Object { $_.Path } }) }
            catch { $complete = $false }
        }

        # Follow each disk's parent chain a level at a time, several disks in parallel (Get-VHD is slow).
        $pool = [runspacefactory]::CreateRunspacePool(1, 8)
        $pool.Open()
        $level = @(@($vmList | ForEach-Object { $_.HardDrives | ForEach-Object { $_.Path } }) + $snapDisks | Where-Object { $_ } | Select-Object -Unique)
        while ($level.Count -gt 0) {
            $jobs = @()
            foreach ($d in $level) {
                if (-not $attached.Add($d)) { continue }
                $ps = [powershell]::Create()
                $ps.RunspacePool = $pool
                [void]$ps.AddScript({
                    param($p)
                    try { [string](Get-VHD -Path $p -ErrorAction Stop).ParentPath }
                    catch { if (Test-Path -LiteralPath $p) { '__ERROR__' } else { '' } }
                }).AddArgument($d)
                $jobs += [pscustomobject]@{ Ps = $ps; Handle = $ps.BeginInvoke() }
            }
            $next = @()
            foreach ($j in $jobs) {
                $parent = [string]($j.Ps.EndInvoke($j.Handle) | Select-Object -First 1)
                $j.Ps.Dispose()
                if ($parent -eq '__ERROR__') { $complete = $false } elseif ($parent) { $next += $parent }
            }
            $level = @($next | Select-Object -Unique)
        }
        $pool.Close()

        $vms = foreach ($vm in $vmList) {
            [pscustomobject]@{
                id = $vm.Id.ToString(); name = $vm.Name; state = $vm.State.ToString(); path = $vm.Path
                disks = @($vm.HardDrives | ForEach-Object { $_.Path })
                nics = @($vm.NetworkAdapters | ForEach-Object { [pscustomobject]@{ name = $_.Name; mac = $_.MacAddress; switchName = $_.SwitchName } })
            }
        }
        [pscustomobject]@{ vms = @($vms); attached = @($attached); complete = $complete } | ConvertTo-Json -Depth 6 -Compress
        """;

    public static async Task<HostCleanupData> ScanAsync(CancellationToken cancellationToken = default)
    {
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");

        var info = new ProcessStartInfo(powershell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        ModuleFolders.Restrict(info);
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-OutputFormat"); // or errors are XML
        info.ArgumentList.Add("Text");
        info.ArgumentList.Add("-EncodedCommand");
        info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)));

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start PowerShell.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Hyper-V scan failed: {(await stderr).Trim()}");

        return Parse(await stdout);
    }

    internal static HostCleanupData Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var vms = Items(root, "vms").Select(v => new CleanupHostVm
        {
            Id = Str(v, "id"),
            Name = Str(v, "name"),
            State = Enum.TryParse<VmState>(Str(v, "state"), true, out var s) ? s : VmState.Unknown,
            Path = Str(v, "path"),
            DiskPaths = Items(v, "disks").Select(d => d.GetString() ?? "").Where(d => d.Length > 0).ToList(),
            NetworkAdapters = Items(v, "nics").Select(n => new HostNetworkAdapter
            {
                Name = Str(n, "name"),
                MacAddress = Str(n, "mac"),
                SwitchName = Str(n, "switchName"),
            }).ToList(),
        }).ToList();

        var attached = Items(root, "attached").Select(a => a.GetString() ?? "").Where(a => a.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var complete = !root.TryGetProperty("complete", out var c) || c.ValueKind != JsonValueKind.False;
        return new HostCleanupData(vms, attached, complete);
    }

    // ConvertTo-Json collapses one-element arrays to a bare value and empty ones to null.
    private static IEnumerable<JsonElement> Items(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var e)) return [];
        return e.ValueKind switch
        {
            JsonValueKind.Array => e.EnumerateArray().ToList(),
            JsonValueKind.Null or JsonValueKind.Undefined => [],
            _ => [e],
        };
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
}
