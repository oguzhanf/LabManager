using System.Text;

namespace LabManager.Hybrid.Tests;

/// <summary>What a link leaves behind, in settings and in logs.</summary>
internal sealed partial class TunnelWorld
{
    /// <summary>Windows keeps addresses and routes twice: active and saved.</summary>
    private const string ShowBoth = """
        function Show-Both($what, $read) {
            $found = foreach ($store in 'Active', 'Persistent') { & $read "$($store)Store" | ForEach-Object { New-Object psobject -Property @{ Text = $_; Store = $store } } }
            $found | Group-Object Text | Sort-Object Name | ForEach-Object { "$what $($_.Name): $(@($_.Group | ForEach-Object { $_.Store } | Select-Object -Unique) -join ' and ')" }
        }
        $own = '^(127|224|255)\.|/32$'; $automatic = '^(127|169\.254)\.'

        """;

    private const string ForwarderTraces = """
        if (Get-Command Get-DnsServerZone -ErrorAction SilentlyContinue) { Get-DnsServerZone | Where-Object { $_.ZoneType -eq 'Forwarder' } | ForEach-Object { "forwarder $($_.ZoneName)" } }

        """;

    private const string MachineTraces = ShowBoth + ForwarderTraces + """
        Show-Both address { param($store) Get-NetIPAddress -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -notmatch $automatic } | ForEach-Object { "$($_.IPAddress)/$($_.PrefixLength)" } }
        Show-Both route { param($store) Get-NetRoute -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue | Where-Object { $_.DestinationPrefix -notmatch $own } | ForEach-Object { "$($_.DestinationPrefix) through $($_.NextHop)" } }
        Get-DnsClientServerAddress -AddressFamily IPv4 | Where-Object { $_.ServerAddresses } | ForEach-Object { "dns servers $($_.ServerAddresses -join ', ')" }
        Get-WindowsFeature DirectAccess-VPN, Routing, RSAT-RemoteAccess-PowerShell | ForEach-Object { "feature $($_.Name): $($_.InstallState)" }
        $service = Get-Service RemoteAccess -ErrorAction SilentlyContinue
        if ($service) { "service RemoteAccess: $($service.Status), $($service.StartType)" }
        if (Get-Command Get-VpnS2SInterface -ErrorAction SilentlyContinue) {
            "site-to-site: $((Get-RemoteAccess).VpnS2SStatus)"
            Get-VpnS2SInterface -ErrorAction SilentlyContinue | ForEach-Object { "interface $($_.Name)" }
        }
        Get-ChildItem C:\Windows\System32\ras\*.pbk -ErrorAction SilentlyContinue | Select-String '^\[(.+)\]' | ForEach-Object { "phone book $($_.Matches[0].Groups[1].Value)" }
        foreach ($part in 'nat', 'dnsproxy') { netsh.exe routing ip $part dump | Where-Object { $_ -match '^\s*(add|set) ' } | ForEach-Object { "$part $("$_".Trim())" } }
        foreach ($store in @(), @('-user')) { certutil.exe @store -csp 'Microsoft Software Key Storage Provider' -key | Where-Object { $_ -match 'LabManager' } | ForEach-Object { "private key $("$_".Trim())" } }
        Get-ScheduledTask -TaskPath '\' -ErrorAction SilentlyContinue | ForEach-Object { "task $($_.TaskName)" }
        Get-ChildItem $env:TEMP\labmanager-* -ErrorAction SilentlyContinue | ForEach-Object { "file $($_.Name)" }
        """;

    private const string HostTraces = ShowBoth + """
        Show-Both address { param($store) Get-NetIPAddress -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceAlias -match '\((lab1|lab2|wan|inet)\)$' -and $_.IPAddress -notmatch $automatic } | ForEach-Object { "$($_.IPAddress)/$($_.PrefixLength) on $($_.InterfaceAlias)" } }
        Show-Both route { param($store) Get-NetRoute -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue | Where-Object { $_.NextHop -ne '0.0.0.0' } | ForEach-Object { "$($_.DestinationPrefix) through $($_.NextHop)" } }
        Get-NetNat | ForEach-Object { "nat $($_.InternalIPInterfaceAddressPrefix)" }
        Get-DnsClientNrptRule | ForEach-Object { "name rule $($_.Namespace -join ', ')" }
        Get-VMNetworkAdapter -VMName * | ForEach-Object { "adapter of $($_.VMName) on $($_.SwitchName)" } | Sort-Object
        """;

    /// <summary>Everything that a link changes, in lines that can be compared.</summary>
    public async Task<IReadOnlyList<string>> ReadTracesAsync()
    {
        var lines = new List<string>();
        foreach (var machine in _inventory.GetVirtualMachines().Select(m => m.Name).Where(n => n.StartsWith("lab")).Order())
            lines.AddRange((await LinesAsync(machine, MachineTraces)).Select(l => $"{machine} {l}"));
        lines.AddRange((await LinesAsync(AzureMachine, ForwarderTraces)).Select(l => $"{AzureMachine} {l}"));
        lines.AddRange((await AskHostAsync(HostTraces)).Select(l => $"this host {l}"));
        lines.AddRange(Directory.EnumerateFiles(Path.Combine(Folder, "state")).Select(f => $"state {Path.GetFileName(f)}"));
        foreach (var id in Arm.Ids.Order(StringComparer.OrdinalIgnoreCase))
        {
            lines.Add($"azure {string.Join('/', id.Split('/')[^2..])}");
            if (Arm[id]!["properties"]?["subnets"] is System.Text.Json.Nodes.JsonArray subnets) lines.AddRange(subnets.Select(s => $"azure subnet {s!["name"]}"));
        }
        return lines;
    }

    // ---- logs ----

    /// <summary>
    /// Copies the logs of a computer, and other files that Windows writes by itself. It knows nothing about what is looked for
    /// in them: it would be in the logs afterwards.
    /// </summary>
    private const string CopyLogs = """
        New-Item $folder -ItemType Directory -Force | Out-Null
        foreach ($log in @(Get-WinEvent -ListLog * -ErrorAction SilentlyContinue | Where-Object { $_.RecordCount -and "$($_.LogType)" -in 'Administrative', 'Operational' })) {
            wevtutil.exe export-log $log.LogName "$folder\$($log.LogName -replace '[\\/%]', '_').evtx" /overwrite:true | Out-Null
        }
        $start = (Get-Date).AddHours(-3)
        $places = @('C:\Transcripts', 'C:\Windows\System32\ras', 'C:\Windows\tracing', 'C:\Windows\Temp', $env:TEMP) + $more
        foreach ($file in Get-ChildItem $places -Recurse -File -Force -ErrorAction SilentlyContinue) {
            if ($file.LastWriteTime -gt $start -and $file.Length -lt 200MB) { Copy-Item -LiteralPath $file.FullName "$folder\$($file.FullName -replace '[:\\]', '_')" -ErrorAction SilentlyContinue }
        }
        """;

    /// <summary>The logs of the gateway machine, of another machine of the lab and of this host, each in a folder of its own.</summary>
    private async Task<IReadOnlyDictionary<string, string>> CollectLogsAsync()
    {
        var root = Path.Combine(Folder, "logs");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        var folders = new Dictionary<string, string>();

        foreach (var machine in (string[])[Router, Machine])
        {
            var said = await LinesAsync(machine, $"$folder = 'C:\\logs'; $more = 'C:\\Windows\\debug'\nRemove-Item $folder, C:\\logs.zip -Recurse -Force -ErrorAction SilentlyContinue\n{CopyLogs}\nCompress-Archive $folder C:\\logs.zip");
            if (said.Count > 0) Log($"  {machine}: {string.Join(" ", said)}");
            folders[machine] = Path.Combine(root, machine);
            await AskHostAsync($$"""
                $secure = New-Object Security.SecureString
                foreach ($letter in $env:LABMANAGER_TUNNEL_PASSWORD.ToCharArray()) { $secure.AppendChar($letter) }
                $session = New-PSSession -VMName {{machine}} -Credential (New-Object PSCredential 'Administrator', $secure)
                New-Item '{{root}}' -ItemType Directory -Force | Out-Null
                Copy-Item C:\logs.zip '{{root}}\{{machine}}.zip' -FromSession $session
                Remove-PSSession $session
                Expand-Archive '{{root}}\{{machine}}.zip' '{{folders[machine]}}'
                """);
        }

        folders["this host"] = Path.Combine(root, "host");
        await AskHostAsync($"$folder = '{folders["this host"]}'; $more = '{Folder}\\state', $env:LABMANAGER_TUNNEL_LOG\n{CopyLogs}\nexit 0");
        return folders;
    }

    /// <summary>
    /// No shared key and no password may be in what Windows writes down, although it logs every script, every parameter and
    /// every program here.
    /// </summary>
    public async Task AssertNoSecretInLogsAsync()
    {
        var folders = await CollectLogsAsync();
        var found = new List<string>();

        foreach (var (computer, folder) in folders)
        {
            var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => (Name: Path.GetRelativePath(folder, f), Content: File.ReadAllBytes(f))).ToList();
            List<string> FilesWith(string text)
            {
                byte[][] forms = [Encoding.Unicode.GetBytes(text), Encoding.UTF8.GetBytes(text)];
                return files.Where(f => forms.Any(form => f.Content.AsSpan().IndexOf(form) >= 0)).Select(f => f.Name).ToList();
            }

            // What has to be there, or the search would find nothing for another reason.
            var (scripts, parameters) = (FilesWith("LABMANAGER-RESULT"), FilesWith("ParameterBinding("));
            Log($"  {computer}: {files.Count} files, {files.Sum(f => (long)f.Content.Length) / 1048576} MB. Scripts are in {string.Join(", ", scripts.Take(3))}, parameters in {string.Join(", ", parameters.Take(3))}.");
            if (scripts.Count == 0 || parameters.Count == 0) found.Add($"{computer} has not logged what it should.");

            foreach (var key in Keys)
                if (FilesWith(key) is { Count: > 0 } withKey) found.Add($"{computer} has a shared key in {string.Join(", ", withKey)}.");
            if (FilesWith(_account.Password) is { Count: > 0 } withPassword) found.Add($"{computer} has the password of the machines in {string.Join(", ", withPassword)}.");
        }

        Log($"  Looked for {Keys.Count} keys and a password.");
        Assert.NotEmpty(Keys);
        Assert.True(found.Count == 0, string.Join("\n", found));
    }
}
