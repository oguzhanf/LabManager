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

# ---- adapters of the host and their switch ----

Show 'Two switches, and adapters with the same name' {
    New-VMSwitch -Name net1 -SwitchType Internal | Out-Null
    New-VMSwitch -Name net2 -SwitchType Internal | Out-Null
    Add-VMNetworkAdapter -ManagementOS -SwitchName net1 -Name same
    Add-VMNetworkAdapter -ManagementOS -SwitchName net2 -Name same
    Start-Sleep -Seconds 4
    Get-VMNetworkAdapter -ManagementOS | Format-Table Name, SwitchName, MacAddress, DeviceId, AdapterId
}
$ns = 'root/virtualization/v2'
Show 'What connects them in WMI' {
    foreach ($class in 'Msvm_InternalEthernetPort', 'Msvm_EthernetSwitchPort', 'Msvm_LANEndpoint', 'Msvm_ActiveConnection', 'Msvm_EthernetDeviceSAPImplementation', 'Msvm_DeviceSAPImplementation') {
        $one = [Diagnostics.Stopwatch]::StartNew()
        $rows = @(Get-CimInstance -Namespace $ns -ClassName $class -ErrorAction SilentlyContinue)
        "== ${class}: $($rows.Count) rows, $($one.ElapsedMilliseconds) ms"
        foreach ($row in $rows) {
            $text = foreach ($p in 'ElementName', 'Name', 'DeviceID', 'SystemName', 'SystemCreationClassName', 'Antecedent', 'Dependent') { if ($row.$p) { "$p=$($row.$p)" -replace '\s+', ' ' } }
            '   ' + ($text -join ' | ')
        }
    }
}
Show 'The way from an adapter to its switch' {
    foreach ($port in Get-CimInstance -Namespace $ns -ClassName Msvm_InternalEthernetPort) {
        "$($port.ElementName) $($port.DeviceID)"
        foreach ($own in Get-CimAssociatedInstance -InputObject $port -Association Msvm_EthernetDeviceSAPImplementation) {
            "   endpoint $($own.ElementName) $($own.Name) of $($own.SystemName)"
            foreach ($other in Get-CimAssociatedInstance -InputObject $own -Association Msvm_ActiveConnection) {
                "      connected with $($other.ElementName) $($other.Name) of $($other.SystemName)"
                foreach ($switchPort in Get-CimAssociatedInstance -InputObject $other -Association Msvm_EthernetDeviceSAPImplementation) { "         port $($switchPort.ElementName) $($switchPort.Name) of switch $($switchPort.SystemName)" }
            }
        }
    }
}

# ---- port mappings ----

$list = { Get-NetNat | ForEach-Object { "NAT $($_.Name) $($_.InternalIPInterfaceAddressPrefix)" }; Get-NetNatStaticMapping | ForEach-Object { "   mapping $($_.StaticMappingID) of $($_.NatName), port $($_.ExternalPort), active $($_.Active), id $($_.CimInstanceProperties['InstanceID'].Value)" } }
Show 'Delete only the mapping of one NAT network' {
    foreach ($name in 'one', 'two') {
        New-NetNat -Name $name -InternalIPInterfaceAddressPrefix 192.168.150.0/24 | Out-Null
        Add-NetNatStaticMapping -NatName $name -Protocol TCP -ExternalIPAddress 0.0.0.0 -ExternalPort 8080 -InternalIPAddress 192.168.150.10 -InternalPort 80 | Out-Null
        Get-NetNat -Name $name | Remove-NetNat -Confirm:$false
    }
    & $list
    '- delete the one of "one"'
    foreach ($m in @(Get-NetNatStaticMapping | Where-Object { $_.NatName -eq 'one' })) { Remove-NetNatStaticMapping -InputObject $m -Confirm:$false }
    & $list
    '- make "one" again with the same port'
    New-NetNat -Name one -InternalIPInterfaceAddressPrefix 192.168.150.0/24 | Out-Null
    Add-NetNatStaticMapping -NatName one -Protocol TCP -ExternalIPAddress 0.0.0.0 -ExternalPort 8080 -InternalIPAddress 192.168.150.10 -InternalPort 80 | Out-Null
    & $list
    foreach ($m in @(Get-NetNatStaticMapping)) { Remove-NetNatStaticMapping -InputObject $m -Confirm:$false }
    foreach ($n in @(Get-NetNat)) { Remove-NetNat -InputObject $n -Confirm:$false }
    '- all deleted'; & $list
}

# ---- a Linux system as another computer ----

Show 'WSL' { wsl.exe --version; wsl.exe --status; wsl.exe --list --verbose }
Show 'Get Alpine' {
    $base = 'https://dl-cdn.alpinelinux.org/alpine/latest-stable/releases/x86_64'
    curl.exe -sSfo D:\releases.yaml "$base/latest-releases.yaml"
    $name = Select-String D:\releases.yaml -Pattern 'file: (alpine-minirootfs-\S+\.tar\.gz)' | ForEach-Object { $_.Matches[0].Groups[1].Value } | Select-Object -First 1
    $hash = Select-String D:\releases.yaml -Pattern "file: $([regex]::Escape($name))" -Context 0, 6 | ForEach-Object { $_.Context.PostContext } | Select-String 'sha256: (\S+)' | ForEach-Object { $_.Matches[0].Groups[1].Value }
    curl.exe -sSfo D:\alpine.tar.gz "$base/$name"
    "$name, $((Get-Item D:\alpine.tar.gz).Length) bytes, hash fits: $((Get-FileHash D:\alpine.tar.gz).Hash -eq $hash)"
    wsl.exe --import linux D:\linux D:\alpine.tar.gz --version 2
    wsl.exe --list --verbose
}
Show 'Start it with the network that WSL makes' { Linux 'uname -r; ip -4 addr; ip route; cat /etc/resolv.conf; wget -qO- http://example.com | head -c 120; echo; apk add --no-cache freerdp xvfb xvfb-run tcpdump 2>&1 | tail -n 3; ls /usr/bin | grep -i -E "freerdp|xvfb"' }
Show 'The networks of the host with WSL' {
    Get-HnsNetwork | Format-Table Name, Type, Flags, ID, SwitchGuid, @{ n = 'Ranges'; e = { $_.Subnets.AddressPrefix -join ', ' } }
    Get-VMSwitch | Format-Table Name, Id, SwitchType
    Get-VMNetworkAdapter -ManagementOS | Format-Table Name, SwitchName, MacAddress, AdapterId
    Get-NetAdapter | Format-Table ifIndex, Name, InterfaceDescription, Status
    Get-NetIPAddress -AddressFamily IPv4 | Format-Table InterfaceAlias, IPAddress, PrefixLength, PrefixOrigin
    & $list
    Get-Service SharedAccess, WinNat, hns | Format-Table Name, Status
}
Show 'Attach it to net1' {
    New-NetIPAddress -InterfaceAlias $net1 -IPAddress 192.168.150.1 -PrefixLength 24 | Out-Null
    "[wsl2]`nnetworkingMode=bridged`nvmSwitch=net1`ndhcp=false`nvmIdleTimeout=-1`n" | Set-Content "$env:USERPROFILE\.wslconfig" -Encoding ascii
    wsl.exe --shutdown
    Linux 'ip addr add 192.168.150.4/24 dev eth0; ip link set eth0 up; sleep 1; ip -4 addr; cat /proc/sys/net/ipv4/ip_forward; ping -c 2 192.168.150.1'
    ping.exe -n 2 192.168.150.4
}
$keep = Start-Process wsl.exe -ArgumentList '-d linux -u root sleep 3600' -PassThru -WindowStyle Hidden

# ---- which router Windows uses ----

$index = (Get-NetAdapter -Name $net1).ifIndex
Show 'Ask for addresses: .4 is there, .5 is not, .6 is a fixed entry that leads nowhere' {
    New-NetNeighbor -InterfaceAlias $net1 -IPAddress 192.168.150.6 -LinkLayerAddress '02-00-00-00-00-06' -State Permanent | Out-Null
    foreach ($a in 4, 5, 6) {
        $one = [Diagnostics.Stopwatch]::StartNew(); $r = [Arp]::Get("192.168.150.$a", $index); ".$a in the table: $r"
        $one.Restart(); $r = [Arp]::Resolve("192.168.150.$a", $index); ".$a resolved: $r, $($one.ElapsedMilliseconds) ms"
        $one.Restart(); $r = [Arp]::Send("192.168.150.$a"); ".$a SendARP: $r, $($one.ElapsedMilliseconds) ms"
        ".$a afterwards: $([Arp]::Get("192.168.150.$a", $index))"
    }
    $router = Get-NetRoute -DestinationPrefix 0.0.0.0/0 | Select-Object -First 1
    "The router of this machine: $([Arp]::Resolve($router.NextHop, $router.ifIndex))"
    Get-NetNeighbor -InterfaceIndex $index -AddressFamily IPv4 | Where-Object { $_.IPAddress -like '192.168.150.*' } | Format-Table IPAddress, LinkLayerAddress, State
}

$server = [Net.Dns]::GetHostAddresses('example.com') | Where-Object AddressFamily -EQ InterNetwork | Select-Object -First 1 | ForEach-Object { "$_" }
function Test-Server {
    $client = New-Object Net.Sockets.TcpClient; $one = [Diagnostics.Stopwatch]::StartNew()
    try { $ok = $client.ConnectAsync($server, 443).Wait(2500) } catch { $ok = $false } finally { $client.Dispose() }
    $way = Find-NetRoute -RemoteIPAddress $server -ErrorAction SilentlyContinue | Where-Object { $_.NextHop } | Select-Object -First 1
    $hops = Get-NetNeighbor -InterfaceIndex $index -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -match '\.150\.[456]$' } | ForEach-Object { ".$($_.IPAddress.Split('.')[3]) $($_.State)" }
    "$(Now) the server answers: $ok after $($one.ElapsedMilliseconds) ms; way: $($way.NextHop) on $($way.InterfaceAlias); neighbours: $($hops -join ', ')"
}
Show "The server $server without a route" { Test-Server }
Show 'A route to it through .5, where nobody is' {
    New-NetRoute -InterfaceAlias $net1 -DestinationPrefix "$server/32" -NextHop 192.168.150.5 | Out-Null
    1..6 | ForEach-Object { Test-Server; Start-Sleep -Seconds 2 }
}
Show 'Now a machine with the address .5 starts. It does not pass anything on' {
    Linux 'ip addr add 192.168.150.5/24 dev eth0; ip -4 addr show eth0 | grep inet'
    1..45 | ForEach-Object { Test-Server; Start-Sleep -Seconds 2 }
}
Show 'The route is deleted' { Remove-NetRoute -DestinationPrefix "$server/32" -Confirm:$false; Test-Server }
Show 'A route through .4, which is there from the start' {
    New-NetRoute -InterfaceAlias $net1 -DestinationPrefix "$server/32" -NextHop 192.168.150.4 | Out-Null
    1..5 | ForEach-Object { Test-Server; Start-Sleep -Seconds 2 }
    Remove-NetRoute -DestinationPrefix "$server/32" -Confirm:$false; Test-Server
}

# ---- an address that is taken ----

Show 'Give this host the address of the other computer' {
    Get-NetIPInterface -InterfaceAlias $net1 -AddressFamily IPv4 | Format-List DadTransmits, DadRetransmitTime, Dhcp
    New-NetIPAddress -InterfaceAlias $net1 -IPAddress 192.168.150.4 -PrefixLength 24 | Out-Null
    1..14 | ForEach-Object { "$(Now) $((Get-NetIPAddress -InterfaceAlias $net1 -IPAddress 192.168.150.4 -ErrorAction SilentlyContinue).AddressState -join ', ')"; Start-Sleep -Milliseconds 500 }
    Remove-NetIPAddress -InterfaceAlias $net1 -IPAddress 192.168.150.4 -Confirm:$false
}

# ---- a remote session that is cut ----

Add-Type -AssemblyName System.Web
$password = [Web.Security.Membership]::GeneratePassword(20, 0) + 'aA1'
Write-Host "::add-mask::$password"
Show 'Sign in through Remote Desktop from the other computer' {
    New-LocalUser -Name lab -Password (ConvertTo-SecureString $password -AsPlainText -Force) | Out-Null
    foreach ($group in 'Administrators', 'Remote Desktop Users') { Add-LocalGroupMember -Group $group -Member lab }
    Set-ItemProperty 'HKLM:\System\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 0
    Enable-NetFirewallRule -DisplayGroup 'Remote Desktop'
    $quoted = "'" + $password.Replace("'", "'\''") + "'"
    Linux "client=`$(ls /usr/bin/xfreerdp* | head -n 1); echo `$client; nohup xvfb-run -a `$client /v:192.168.150.1 /u:lab /p:$quoted /cert:ignore /size:1024x768 > /tmp/rdp.log 2>&1 & sleep 20; tail -n 15 /tmp/rdp.log"
    foreach ($i in 1..25) {
        $id = query.exe session 2>$null | Select-String '\blab\b' | ForEach-Object { if ("$_" -match '\s(\d+)\s') { [int] $Matches[1] } }
        if ($id -and (Get-Process explorer -ErrorAction SilentlyContinue | Where-Object SessionId -EQ $id)) { break }
        Start-Sleep -Seconds 2
    }
    "$(Now) session $id"; query.exe session
}
Show 'Cut it: the way to the other computer leads nowhere. How long does Windows call the session active?' {
    Start-Sleep -Seconds 20
    New-NetRoute -InterfaceAlias $net1 -DestinationPrefix 192.168.150.4/32 -NextHop 192.168.150.6 | Out-Null
    $cut = [Diagnostics.Stopwatch]::StartNew(); $last = ''
    while ($cut.Elapsed.TotalSeconds -lt 200) {
        $line = (query.exe session 2>$null | Select-String '\blab\b|^\s+\d+\s+Disc' | ForEach-Object { "$_".Trim() -replace '\s+', ' ' }) -join '; '
        $tcp = (Get-NetTCPConnection -LocalPort 3389 -ErrorAction SilentlyContinue | Where-Object RemoteAddress -Like '192.168.150.*' | ForEach-Object { $_.State }) -join ', '
        if ("$line/$tcp" -ne $last) { '{0,6:0.0} s after the cut: {1}; connection: {2}' -f $cut.Elapsed.TotalSeconds, $line, $tcp; $last = "$line/$tcp" }
        Start-Sleep -Milliseconds 500
    }
    Remove-NetRoute -DestinationPrefix 192.168.150.4/32 -Confirm:$false
    Linux 'tail -n 8 /tmp/rdp.log; pkill -f freerdp'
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
Show 'A name rule of this computer, then one of Group Policy' {
    Add-DnsClientNrptRule -Namespace '.local.contoso.com' -NameServers 192.168.150.1; & $rules
    $key = 'SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig\{0F1E2D3C-0000-0000-0000-000000000001}'
    Set-LocalPolicy -version 1 -values @(
        @{ Key = $key; Name = 'Version'; Type = 4; Data = 2 }, @{ Key = $key; Name = 'Name'; Type = 7; Data = '.policy.contoso.com' },
        @{ Key = $key; Name = 'GenericDNSServers'; Type = 1; Data = '192.168.150.2' }, @{ Key = $key; Name = 'ConfigOptions'; Type = 4; Data = 8 })
    foreach ($i in 1..4) { Now; & $rules; Start-Sleep -Seconds 5 }
}
Show 'The policy is taken away again' {
    Set-LocalPolicy -version 2 -values @()
    foreach ($i in 1..3) { Now; & $rules; Start-Sleep -Seconds 5 }
    Get-ChildItem 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient' -Recurse -ErrorAction SilentlyContinue | ForEach-Object Name
}
if ($keep) { Stop-Process -Id $keep.Id -ErrorAction SilentlyContinue }
exit 0
