# Temporary: collects what Windows does, for the fixes. The next commit uses the answers and removes this file.
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This script changes the computer it runs on.' }
$env:WSL_UTF8 = 1
$clock = [Diagnostics.Stopwatch]::StartNew()
$net1 = 'vEthernet (net1)'

function Now { '{0,5:0.0} s' -f $clock.Elapsed.TotalSeconds }
function Show([string] $title, [scriptblock] $what) {
    Write-Host "##[group]$(Now) $title"
    try { & $what 2>&1 | Out-String -Width 260 | ForEach-Object { $_.Trim() } | Out-Host } catch { Write-Host "FAILED: $_ $($_.ScriptStackTrace)" }
    Write-Host '##[endgroup]'
}
<# Runs a script in the Linux system. A file, because the quotes would not survive the command line. #>
function Linux([string] $script) {
    [IO.File]::WriteAllText('D:\linux.sh', $script.Replace("`r`n", "`n"))
    wsl.exe -d linux -u root sh /mnt/d/linux.sh
}

Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Runtime.InteropServices;
public static class Arp {
    [DllImport("iphlpapi.dll")] static extern int SendARP(uint destination, uint source, byte[] mac, ref int length);
    [DllImport("iphlpapi.dll")] static extern int ResolveIpNetEntry2(byte[] row, IntPtr source);
    [DllImport("iphlpapi.dll")] static extern int GetIpNetEntry2(byte[] row);
    static byte[] Row(string address, int index) {
        var row = new byte[88];
        row[0] = 2; // AF_INET
        IPAddress.Parse(address).GetAddressBytes().CopyTo(row, 4);
        BitConverter.GetBytes(index).CopyTo(row, 28);
        return row;
    }
    static string Describe(int code, byte[] row) {
        return "code " + code + ", MAC " + BitConverter.ToString(row, 40, 6) + ", length " + BitConverter.ToInt32(row, 72) + ", state " + BitConverter.ToInt32(row, 76) + ", flags " + row[80];
    }
    public static string Send(string address) {
        var mac = new byte[8]; var length = 8;
        var code = SendARP(BitConverter.ToUInt32(IPAddress.Parse(address).GetAddressBytes(), 0), 0, mac, ref length);
        return "code " + code + ", MAC " + BitConverter.ToString(mac, 0, 6);
    }
    public static string Resolve(string address, int index) { var row = Row(address, index); return Describe(ResolveIpNetEntry2(row, IntPtr.Zero), row); }
    public static string Get(string address, int index) { var row = Row(address, index); return Describe(GetIpNetEntry2(row), row); }
}
'@

$list = {
    Get-NetNat | ForEach-Object { "NAT $($_.Name) $($_.InternalIPInterfaceAddressPrefix), active $($_.Active)" }
    Get-NetNatStaticMapping | ForEach-Object { "   mapping of $($_.NatName), port $($_.ExternalPort), active $($_.Active)" }
}
Show 'The NAT service is stopped, and started again' {
    New-NetNat -Name one -InternalIPInterfaceAddressPrefix 192.168.150.0/24 | Out-Null
    Add-NetNatStaticMapping -NatName one -Protocol TCP -ExternalIPAddress 0.0.0.0 -ExternalPort 8080 -InternalIPAddress 192.168.150.10 -InternalPort 80 | Out-Null
    & $list
    '- stopped'; Stop-Service WinNat -Force; & $list; "service: $((Get-Service WinNat).Status)"
    '- started'; Start-Service WinNat; & $list
    foreach ($n in @(Get-NetNat)) { Remove-NetNat -InputObject $n -Confirm:$false }
    foreach ($m in @(Get-NetNatStaticMapping)) { Remove-NetNatStaticMapping -InputObject $m -Confirm:$false }
}

Show 'A Linux system with the network that WSL makes' {
    $base = 'https://dl-cdn.alpinelinux.org/alpine/latest-stable/releases/x86_64'
    curl.exe -sSfo D:\releases.yaml "$base/latest-releases.yaml"
    $name = Select-String D:\releases.yaml -Pattern 'file: (alpine-minirootfs-\S+\.tar\.gz)' | ForEach-Object { $_.Matches[0].Groups[1].Value } | Select-Object -First 1
    curl.exe -sSfo D:\alpine.tar.gz "$base/$name"
    wsl.exe --import linux D:\linux D:\alpine.tar.gz --version 2
    Linux 'apk add --no-cache freerdp xvfb xvfb-run 2>&1 | tail -n 1'
}
$web = 'wget -T 5 -qO- http://example.com > /dev/null && echo "   it reaches the internet" || echo "   it does NOT reach the internet"'
Show 'WSL next to a NAT network' {
    New-VMSwitch -Name net1 -SwitchType Internal | Out-Null
    Start-Sleep -Seconds 2
    New-NetIPAddress -InterfaceAlias $net1 -IPAddress 192.168.150.1 -PrefixLength 24 | Out-Null
    'WSL alone'; Linux $web
    New-NetNat -Name LabManager-NAT -InternalIPInterfaceAddressPrefix 192.168.150.0/24 | Out-Null
    'WSL next to the NAT network'; Linux $web
}
Show 'The same system behind the NAT network, on net1' {
    "[wsl2]`nnetworkingMode=bridged`nvmSwitch=net1`ndhcp=false`nvmIdleTimeout=-1`n" | Set-Content "$env:USERPROFILE\.wslconfig" -Encoding ascii
    wsl.exe --shutdown
    $dns = (Get-DnsClientServerAddress -AddressFamily IPv4 | Where-Object { $_.ServerAddresses } | Select-Object -First 1).ServerAddresses[0]
    Linux "ip addr add 192.168.150.4/24 dev eth0; ip link set eth0 up; ip route add default via 192.168.150.1; rm -f /etc/resolv.conf; echo nameserver $dns > /etc/resolv.conf; sleep 1; $web"
    '- the NAT network is deleted'
    foreach ($n in @(Get-NetNat)) { Remove-NetNat -InputObject $n -Confirm:$false }
    Linux $web
}
$keep = Start-Process wsl.exe -ArgumentList '-d linux -u root sleep 3600' -PassThru -WindowStyle Hidden

# ---- a remote session that is cut ----

Add-Type -AssemblyName System.Web
$password = [Web.Security.Membership]::GeneratePassword(20, 0) + 'aA1'
Write-Host "::add-mask::$password"
New-LocalUser -Name lab -Password (ConvertTo-SecureString $password -AsPlainText -Force) | Out-Null
foreach ($group in 'Administrators', 'Remote Desktop Users') { Add-LocalGroupMember -Group $group -Member lab }
Set-ItemProperty 'HKLM:\System\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 0
Enable-NetFirewallRule -DisplayGroup 'Remote Desktop'
New-NetNeighbor -InterfaceAlias $net1 -IPAddress 192.168.150.6 -LinkLayerAddress '02-00-00-00-00-06' -State Permanent | Out-Null
[IO.File]::WriteAllText('D:\rdp.sh', "exec xvfb-run -a xfreerdp3 /v:192.168.150.1 /u:lab /p:'" + $password.Replace("'", "'\''") + "' /cert:ignore /size:1024x768 > /tmp/rdp.log 2>&1")

function Get-LabSession {
    $line = query.exe session 2>$null | Where-Object { $_ -match '\blab\b' } | Select-Object -First 1
    if ($line -match '\blab\s+(\d+)\s+(\S+)') { [pscustomobject]@{ Id = [int] $Matches[1]; State = $Matches[2] } }
}
function Connect-Lab {
    $script:client = Start-Process wsl.exe -ArgumentList '-d linux -u root sh /mnt/d/rdp.sh' -PassThru -WindowStyle Hidden
    foreach ($i in 1..40) {
        Start-Sleep -Seconds 2
        $s = Get-LabSession
        if ($s.State -eq 'Active' -and (Get-Process explorer -ErrorAction SilentlyContinue | Where-Object SessionId -EQ $s.Id)) { break }
    }
    "$(Now) session: $($s.Id) $($s.State)"
}
function Watch-Lab([int] $seconds, [scriptblock] $until = { $false }) {
    $watch = [Diagnostics.Stopwatch]::StartNew(); $last = ''
    while ($watch.Elapsed.TotalSeconds -lt $seconds) {
        $s = Get-LabSession
        $tcp = (Get-NetTCPConnection -LocalPort 3389 -ErrorAction SilentlyContinue | Where-Object RemoteAddress -Like '192.168.150.*' | ForEach-Object { $_.State }) -join ', '
        if ("$($s.State)/$tcp" -ne $last) { '{0,6:0.0} s: session {1}; connection: {2}' -f $watch.Elapsed.TotalSeconds, $s.State, $(if ($tcp) { $tcp } else { 'none' }); $last = "$($s.State)/$tcp" }
        if (& $until $s) { break }
        Start-Sleep -Milliseconds 300
    }
}
function Test-Cut([string] $title) {
    Show $title {
        'The way to the other computer leads nowhere:'
        New-NetRoute -InterfaceAlias $net1 -DestinationPrefix 192.168.150.4/32 -NextHop 192.168.150.6 | Out-Null
        Watch-Lab 150 { param($s) $s.State -and $s.State -ne 'Active' }
        'Back again:'
        Remove-NetRoute -DestinationPrefix 192.168.150.4/32 -Confirm:$false
        Watch-Lab 40 { param($s) $s.State -eq 'Active' }
        Linux 'tail -n 4 /tmp/rdp.log | cut -c 1-200'
    }
}
Show 'Sign in' { Connect-Lab; Start-Sleep -Seconds 25; query.exe session; Linux 'tail -n 3 /tmp/rdp.log | cut -c 1-200' }
Test-Cut 'Cut while nothing happens on the screen'
Show 'Sign in again, with a window that prints the time all the time' {
    if ($client) { Stop-Process -Id $client.Id -ErrorAction SilentlyContinue }; Linux 'pkill -f xfreerdp3; sleep 2'
    Watch-Lab 20 { param($s) $s.State -ne 'Active' }
    Connect-Lab
    $action = New-ScheduledTaskAction -Execute cmd.exe -Argument '/k for /l %i in (1,0,2) do @(echo %time% & ping -n 2 127.0.0.1 >nul)'
    Register-ScheduledTask -TaskName busy -Action $action -Principal (New-ScheduledTaskPrincipal -UserId lab -LogonType Interactive -RunLevel Highest) | Out-Null
    Start-ScheduledTask -TaskName busy; Start-Sleep -Seconds 10
    "programs in the session: $((Get-Process cmd -ErrorAction SilentlyContinue | Where-Object SessionId -EQ (Get-LabSession).Id).Count)"
}
Test-Cut 'Cut while a window prints the time'
Show 'The user closes the client' {
    if ((Get-LabSession).State -ne 'Active') { if ($client) { Stop-Process -Id $client.Id -ErrorAction SilentlyContinue }; Linux 'pkill -f xfreerdp3; sleep 1'; Connect-Lab }
    Linux 'pkill -f xfreerdp3'; Watch-Lab 30 { param($s) $s.State -ne 'Active' }
}
# ---- name rules and Group Policy ----

$rules = {
    Clear-DnsClientCache
    Get-DnsClientNrptRule | ForEach-Object { "   on this computer: $($_.Namespace -join ',') to $($_.NameServers -join ',')" }
    Get-DnsClientNrptPolicy -Effective | ForEach-Object { "   in force: $($_.Namespace) to $($_.NameServers -join ',')" }
    "   key of the policy: $(Test-Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig')"
}
<# What the editor of Group Policy writes: https://learn.microsoft.com/previous-versions/windows/desktop/policy/registry-policy-file-format #>
function Set-LocalPolicy([object[]] $values, [int] $version) {
    $folder = New-Item "$env:SystemRoot\System32\GroupPolicy\Machine" -ItemType Directory -Force
    $bytes = New-Object Collections.Generic.List[byte]
    $bytes.AddRange([byte[]] (0x50, 0x52, 0x65, 0x67, 1, 0, 0, 0))
    $text = { param($s) , [Text.Encoding]::Unicode.GetBytes($s) }
    foreach ($v in $values) {
        $data = if ($v.Type -eq 4) { [BitConverter]::GetBytes([int] $v.Data) } elseif ($v.Type -eq 7) { & $text "$($v.Data)`0`0" } else { & $text "$($v.Data)`0" }
        foreach ($part in (& $text '['), (& $text "$($v.Key)`0"), (& $text ';'), (& $text "$($v.Name)`0"), (& $text ';'), [BitConverter]::GetBytes([int] $v.Type), (& $text ';'), [BitConverter]::GetBytes([int] $data.Length), (& $text ';'), $data, (& $text ']')) { $bytes.AddRange([byte[]] $part) }
    }
    [IO.File]::WriteAllBytes("$folder\Registry.pol", $bytes.ToArray())
    "[General]`r`ngPCMachineExtensionNames=[{35378EAC-683F-11D2-A89A-00C04FBBCFA2}{D02B1F72-3407-48AE-BA88-E8213C6761F1}]`r`nVersion=$version`r`n" | Set-Content "$env:SystemRoot\System32\GroupPolicy\gpt.ini" -Encoding ascii
    gpupdate.exe /target:computer /force
}
Show 'An empty key of a policy, and another policy that changes' {
    Add-DnsClientNrptRule -Namespace '.local.contoso.com' -NameServers 192.168.150.1
    New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig' -Force | Out-Null
    Set-LocalPolicy -version 1 -values @(@{ Key = 'SOFTWARE\Policies\Contoso'; Name = 'Test'; Type = 4; Data = 1 })
    foreach ($i in 1..3) { Now; & $rules; Start-Sleep -Seconds 4 }
}
if ($keep) { Stop-Process -Id $keep.Id -ErrorAction SilentlyContinue }
exit 0