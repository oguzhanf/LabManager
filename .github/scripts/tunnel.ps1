<#
.SYNOPSIS
  Links a lab on a machine of GitHub with a Windows Server that plays the VPN gateway of Azure, and tests that link.
.DESCRIPTION
  It changes the machine, so it refuses to run on any other computer. GitHub throws the machine away after the job.

  Windows comes from Microsoft's evaluation center, in every run again. We may not pass it on, so neither the ISO nor a disk
  with Windows on it may get into a cache or an artifact.

  The networks, and who is in them:
    lab1   192.168.100.0/24  lab1-RT1 (.4) gets the tunnel, and lab1-M1 (.10) is another machine of the lab
    lab2   192.168.110.0/24  lab2-M1 (.10), a machine of a lab that joins the link later (only in the setup Router)
    wan    203.0.113.0/24    what is the internet for the tunnel: this computer (.1) and azgw (.100), the gateway of Azure
    azure  10.0.0.0/16       azgw (10.0.0.4) and azm1 (10.0.1.4), a machine in the virtual network
  This computer is between lab1 and wan. Its NAT lets everything of the lab come from 203.0.113.1.

  TunnelWorld.cs has the other half: Azure is simulated, and what a plan writes into it goes to azgw.
.EXAMPLE
  .github/scripts/tunnel.ps1 -Scenario Basic
#>
[CmdletBinding()]
param(
    # Basic: a gateway of the size Basic, and a lab that has no way out yet. Creates, uses and removes the link. Each side has
    #   a DNS server that asks the other one.
    # Lasting: the same link, over a restart, an outage and some minutes without traffic. The machine is set up like
    #   AutomatedLab's role Routing. It has no desktop, so AutomatedLab's NAT does not work there.
    # Repairs: the same link, broken in every way that the diagnosis knows.
    # Router: VpnGw1AZ, and a machine that is also the router of the lab, with AutomatedLab's NAT.
    [Parameter(Mandatory)] [ValidateSet('Basic', 'Lasting', 'Repairs', 'Router')] [string] $Scenario
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This script changes the computer it runs on. It only runs on a machine of GitHub.' }

Set-Location (Split-Path (Split-Path $PSScriptRoot))
$results = (New-Item results -ItemType Directory -Force).FullName
$work = (New-Item D:\live -ItemType Directory -Force).FullName # the drive with the most room

# Windows Server 2025, evaluation, English. Its first image has no desktop, and the second one has.
$windows = 'https://go.microsoft.com/fwlink/?linkid=2293312&clcid=0x409&culture=en-us&country=us'
$iso = "$work\windows.iso"

$password = "Aa1-$(New-Guid)"
Write-Host "::add-mask::$password"
$account = [pscredential]::new('Administrator', (ConvertTo-SecureString $password -AsPlainText -Force))

# The networks of each machine, with its address there. The second address is its default gateway.
$machines = [ordered]@{
    'lab1-RT1' = @{ lab1 = '192.168.100.4/24' }
    'lab1-M1'  = @{ lab1 = '192.168.100.10/24' }
    'azgw'     = @{ wan = '203.0.113.100/24'; azure = '10.0.0.4/16' }
    'azm1'     = @{ azure = '10.0.1.4/16 10.0.0.4' }
}
if ($Scenario -eq 'Router') {
    $machines['lab1-RT1'].inet = '192.168.200.4/24 192.168.200.1'
    $machines['lab1-M1'].lab1 += ' 192.168.100.4'
    $machines['lab2-M1'] = @{ lab2 = '192.168.110.10/24' }
}

$clock = [Diagnostics.Stopwatch]::StartNew()

<# Runs one part, and says how long it took. #>
function Part([string] $What, [scriptblock] $Do) {
    $before = $clock.Elapsed.TotalSeconds
    & $Do
    Write-Host ('{0:mm\:ss}  {1}: {2:n0} s' -f $clock.Elapsed, $What, ($clock.Elapsed.TotalSeconds - $before))
}

function Wait-Until([string] $What, [int] $Minutes, [scriptblock] $Condition) {
    $deadline = (Get-Date).AddMinutes($Minutes)
    while (-not (& $Condition)) {
        if ((Get-Date) -gt $deadline) { throw "$What did not happen within $Minutes minutes." }
        Start-Sleep -Seconds 2
    }
}

<# A disk on which Windows is ready to start for the first time. #>
function New-WindowsDisk([string] $Path, [int] $Image = 1) {
    $media = (Mount-DiskImage $iso -PassThru | Get-Volume).DriveLetter
    $disk = New-VHD -Path $Path -SizeBytes 40GB -Dynamic | Mount-VHD -Passthru | Initialize-Disk -PartitionStyle GPT -PassThru
    try {
        $disk | New-Partition -Size 260MB -DriveLetter S | Format-Volume -FileSystem FAT32 -Force | Out-Null
        $disk | New-Partition -UseMaximumSize -DriveLetter W | Format-Volume -FileSystem NTFS -Force | Out-Null

        $output = dism.exe /Apply-Image "/ImageFile:${media}:\sources\install.wim" "/Index:$Image" /ApplyDir:W:\
        if ($LASTEXITCODE -ne 0) { throw "Windows could not be put on the disk: $($output | Select-Object -Last 5)" }
        $output = bcdboot.exe W:\Windows /s S: /f UEFI
        if ($LASTEXITCODE -ne 0) { throw "The disk could not be made ready to start (code $LASTEXITCODE): $($output -join "`n")" }

        New-Item W:\Windows\Panther -ItemType Directory -Force | Out-Null
        Set-Content W:\Windows\Panther\unattend.xml @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend">
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <OOBE><HideEULAPage>true</HideEULAPage><SkipMachineOOBE>true</SkipMachineOOBE><SkipUserOOBE>true</SkipUserOOBE></OOBE>
      <UserAccounts><AdministratorPassword><Value>$password</Value><PlainText>true</PlainText></AdministratorPassword></UserAccounts>
    </component>
  </settings>
</unattend>
"@
        Get-Partition -DriveLetter S | Set-Partition -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
    }
    finally {
        Dismount-VHD $Path
        Dismount-DiskImage $iso | Out-Null
    }
}

<# Runs something in a machine, over the way that needs no network. #>
function Invoke-Guest([string] $Machine, [scriptblock] $Do, [object[]] $With) { Invoke-Command -VMName $Machine -Credential $account -ScriptBlock $Do -ArgumentList $With }

<# An attempt that meets a machine in the middle of its first start can hang for ten minutes, so there is a new one every 20 seconds. #>
function Wait-Guest([string] $Machine) {
    Wait-Until "An answer of $Machine" 15 {
        $attempt = Invoke-Command -VMName $Machine -Credential $account -ScriptBlock { $true } -AsJob
        [bool]($attempt | Wait-Job -Timeout 20 | Receive-Job -ErrorAction SilentlyContinue)
    }
}

function Get-StartOf([string] $Machine) { Invoke-Guest $Machine { (Get-CimInstance Win32_OperatingSystem).LastBootUpTime } }

<#
Restarts machines, and waits until they take commands again. Windows goes on with an installation after the restart, and undoes it
when a session begins or ends at the wrong moment. So nobody asks them for some minutes: Hyper-V knows when they have started.
#>
function Restart-Guest([string[]] $Machines) {
    $startOf = { param($Name) (Get-Date) - (Get-VM $Name).Uptime }
    $before = @{}
    foreach ($name in $Machines) {
        $before[$name] = & $startOf $name
        Invoke-Guest $name { shutdown.exe /r /t 1 }
    }
    foreach ($name in $Machines) {
        Wait-Until "The restart of $name" 15 { (& $startOf $name) -gt $before[$name].AddSeconds(5) -and (Get-VM $name).Uptime.TotalSeconds -gt 150 }
        Wait-Guest $name
    }
}

<# What the screen of a machine shows, for when it does not answer. PowerShell 7 does not have the commands for this. #>
function Save-Screen([string] $Machine) {
    powershell.exe -NoProfile -Command {
        param($Machine, $File)
        try {
            $space = 'root\virtualization\v2'
            $id = (Get-WmiObject -Namespace $space -Class Msvm_ComputerSystem -Filter "ElementName='$Machine'").Name
            $settings = Get-WmiObject -Namespace $space -Class Msvm_VirtualSystemSettingData -Filter "InstanceID='Microsoft:$id'"
            $answer = (Get-WmiObject -Namespace $space -Class Msvm_VirtualSystemManagementService).GetVirtualSystemThumbnailImage($settings.__PATH, 1024, 768)

            Add-Type -AssemblyName System.Drawing
            $picture = New-Object Drawing.Bitmap 1024, 768, ([Drawing.Imaging.PixelFormat]::Format16bppRgb565)
            $data = $picture.LockBits((New-Object Drawing.Rectangle 0, 0, 1024, 768), 'WriteOnly', $picture.PixelFormat)
            [Runtime.InteropServices.Marshal]::Copy([byte[]] $answer.ImageData, 0, $data.Scan0, $answer.ImageData.Count)
            $picture.UnlockBits($data)
            $picture.Save($File)
        }
        catch { "No picture of ${Machine}: $_" }
    } -args $Machine, (Join-Path $results "$Machine.png") | Out-Host
}

<# What Windows says about the roles that are installed, for when an installation does not end. #>
$showInstallation = {
    "clock $((Get-Date).ToUniversalTime().ToString('HH:mm:ss')), started $((Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('HH:mm:ss'))"
    Get-WindowsFeature | Where-Object { $_.InstallState -notin 'Available', 'Removed' } | Group-Object InstallState | ForEach-Object { "$($_.Name): $($_.Group.Name -join ', ')" }
    Get-WinEvent -FilterHashtable @{ LogName = 'Setup' } -MaxEvents 60 -ErrorAction SilentlyContinue | Sort-Object TimeCreated |
        ForEach-Object { "setup $($_.TimeCreated.ToUniversalTime().ToString('HH:mm:ss')) $($_.Id): $("$($_.Message)" -replace '\s+', ' ')" }
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; Id = 12, 13, 41, 1074, 6008 } -MaxEvents 30 -ErrorAction SilentlyContinue | Sort-Object TimeCreated |
        ForEach-Object { "system $($_.TimeCreated.ToUniversalTime().ToString('HH:mm:ss')) $($_.Id): $("$($_.Message)" -replace '\s+', ' ')" }
    Select-String C:\Windows\Logs\CBS\CBS.log -Pattern 'Startup:|roll(ing)?.?back|HRESULT = 0x8|Reboot(ing)? |TrustedInstaller' | Select-Object -Last 60 | ForEach-Object { "cbs $($_.Line)" }
}

<# Gives each adapter of a machine its address. Windows only knows them by their MAC address. #>
function Set-Addresses([string] $Machine) {
    $wanted = @{}
    foreach ($adapter in Get-VMNetworkAdapter -VMName $Machine) { $wanted[$adapter.MacAddress] = $machines[$Machine][$adapter.SwitchName] }
    Invoke-Guest $Machine {
        param($Wanted)
        foreach ($adapter in Get-NetAdapter) {
            $address, $length, $router = $Wanted[$adapter.MacAddress -replace '-'] -split '[/ ]'
            New-NetIPAddress -InterfaceIndex $adapter.ifIndex -IPAddress $address -PrefixLength $length | Out-Null
            if ($router) { New-NetRoute -InterfaceIndex $adapter.ifIndex -DestinationPrefix 0.0.0.0/0 -NextHop $router | Out-Null }
        }
        # Only for the tests: they ping, and send a file.
        Set-NetFirewallRule -Name FPS-ICMP4-ERQ-In -Enabled True -Profile Any
        New-NetFirewallRule -DisplayName 'Live check' -Direction Inbound -Protocol TCP -LocalPort 5001 -Action Allow | Out-Null
    } $wanted
}

<# Lets Windows log everything it can about PowerShell and programs. The shared key must not be in it all the same. #>
$logEverything = {
    $policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\PowerShell'
    $values = @(
        @("$policy\ScriptBlockLogging", 'EnableScriptBlockLogging', 1), @("$policy\ScriptBlockLogging", 'EnableScriptBlockInvocationLogging', 1),
        @("$policy\ModuleLogging", 'EnableModuleLogging', 1), @("$policy\ModuleLogging\ModuleNames", '*', '*'),
        @("$policy\Transcription", 'EnableTranscripting', 1), @("$policy\Transcription", 'EnableInvocationHeader', 1), @("$policy\Transcription", 'OutputDirectory', 'C:\Transcripts'),
        @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System\Audit', 'ProcessCreationIncludeCmdLine_Enabled', 1)
    )
    foreach ($value in $values) {
        if (-not (Test-Path $value[0])) { New-Item $value[0] -Force | Out-Null }
        Set-ItemProperty -LiteralPath $value[0] -Name $value[1] -Value $value[2]
    }
    auditpol.exe /set '/subcategory:{0CCE922B-69AE-11D9-BED3-505054503030}' /success:enable | Out-Null
    wevtutil.exe set-log Microsoft-Windows-PowerShell/Operational /maxsize:209715200
}

<# Azure's gateway: a VPN server, and an answer to the question which public address somebody has. #>
$becomeAzure = {
    # Everything gets in, only its own address in the virtual network does not answer pings.
    Set-NetFirewallProfile -All -Enabled True -DefaultInboundAction Allow
    New-NetFirewallRule -DisplayName 'No answer to pings' -Direction Inbound -Protocol ICMPv4 -LocalAddress 10.0.0.4 -Action Block | Out-Null
    # Routing and Remote Access also listens on port 443, for another kind of VPN. The address service needs that port.
    netsh.exe http add iplisten ipaddress=127.0.0.1 | Out-Null
    Import-Module RemoteAccess
    Install-RemoteAccess -VpnType VpnS2S | Out-Null
    Set-Service RemoteAccess -StartupType Automatic
    if ((Get-Service RemoteAccess).Status -ne 'Running') { Start-Service RemoteAccess }

    Set-Content C:\address.ps1 @'
        $certificate = New-SelfSignedCertificate -DnsName api.ipify.org -CertStoreLocation Cert:\LocalMachine\My
        $listener = New-Object Net.Sockets.TcpListener ([Net.IPAddress]'203.0.113.100', 443)
        while (-not $listener.Server.IsBound) { try { $listener.Start() } catch { Start-Sleep -Seconds 1 } }
        while ($true) {
            $client = $listener.AcceptTcpClient()
            try {
                $client.ReceiveTimeout = 5000
                $tls = New-Object Net.Security.SslStream $client.GetStream()
                $tls.AuthenticateAsServer($certificate, $false, [Security.Authentication.SslProtocols]::Tls12, $false)
                $reader = New-Object IO.StreamReader $tls
                while ($reader.ReadLine()) { }
                $address = $client.Client.RemoteEndPoint.Address.ToString()
                $answer = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Length: $($address.Length)`r`nConnection: close`r`n`r`n$address")
                $tls.Write($answer, 0, $answer.Length)
                $tls.Flush()
            }
            catch { }
            finally { $client.Close() }
        }
'@
    $action = New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\address.ps1'
    Register-ScheduledTask -TaskName address -Action $action -Trigger (New-ScheduledTaskTrigger -AtStartup) -User SYSTEM -RunLevel Highest | Out-Null
    Start-ScheduledTask -TaskName address
    'azgw is ready'
}

<# What AutomatedLab 5.61.0 does for the role Routing, in Install-LabRouting: NAT on the adapter to the outside. #>
$becomeRouter = {
    param($Outside)
    Set-Service -Name RemoteAccess -StartupType Automatic
    Start-Service -Name RemoteAccess
    $externalAdapter = Get-CimInstance -Class Win32_NetworkAdapter -Filter ('MACAddress = "{0}"' -f $Outside) | Select-Object -ExpandProperty NetConnectionID
    netsh.exe routing ip nat install
    netsh.exe routing ip nat add interface $externalAdapter
    netsh.exe routing ip nat set interface $externalAdapter mode=full
    netsh.exe ras set conf confstate = enabled
    netsh.exe routing ip dnsproxy install
    Restart-Service -Name RemoteAccess
}

try {
    $download = Start-Process curl.exe -ArgumentList '--fail', '--location', '--retry', '3', '--silent', '--show-error', '--output', $iso, "`"$windows`"" -NoNewWindow -PassThru
    Part 'Build of the tests' {
        .github/scripts/build.ps1 -Build tests/LabManager.Hybrid.Tests | Out-Host
        if ($LASTEXITCODE) { throw 'The tests do not compile.' }
        dotnet build-server shutdown | Out-Null # the machines need the memory
    }
    Part 'Rest of the download' {
        $download.WaitForExit()
        if ($download.ExitCode -ne 0) { throw "Windows could not be downloaded (code $($download.ExitCode))." }
    }
    Part 'Disk with Windows' { New-WindowsDisk "$work\base.vhdx" }

    if ($Scenario -eq 'Repairs') {
        # Temporary: finds out whether one session does harm that stays while Windows finishes the installation of a role.
        $wanted = @{ Name = 'DirectAccess-VPN', 'Routing', 'RSAT-RemoteAccess-PowerShell' }
        $probes = 1..6 | ForEach-Object { "probe-$_" }
        function Say([string] $Text) { Write-Host ('{0:mm\:ss}  {1}  {2}' -f $clock.Elapsed, (Get-Date).ToUniversalTime().ToString('HH:mm:ss'), $Text) }
        function State([string] $Name) { try { Invoke-Guest $Name { param($Wanted) (Get-WindowsFeature $Wanted | ForEach-Object { "$($_.Name) $($_.InstallState)" }) -join ', ' } (, $wanted.Name) } catch { "no answer: $("$_".Split("`n")[0])" } }
        # A session that meets a machine in the middle of its start can hang for ten minutes.
        function Ask([string] $Name, [scriptblock] $Do) {
            $said = Invoke-Command -VMName $Name -Credential $account -ScriptBlock $Do -AsJob | Wait-Job -Timeout 20 | Receive-Job -ErrorAction SilentlyContinue
            if ($null -eq $said) { 'no answer' } else { "[$said]" }
        }
        # The time after the restart from which on somebody asks. With "stays", one session waits in the machine.
        $kinds = [ordered]@{ 'left alone' = 999; 'one session that stays, at once' = 0; 'one session that stays, at once, too' = 0; 'one session that stays, after 60 s' = 60; 'one session that stays, after 30 s' = 30; 'sessions that come and go' = 0 }
        $stay = {
            'connected,'
            $clock = [Diagnostics.Stopwatch]::StartNew()
            while ($clock.Elapsed.TotalSeconds -lt 240 -and (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\PackagesPending')) { Start-Sleep -Milliseconds 500 }
            "ready after $([int]$clock.Elapsed.TotalSeconds) s"
        }

        foreach ($round in 0..2) {
            Say "==== round $round"
            foreach ($name in $probes) {
                if ($round) { Stop-VM $name -TurnOff -Force; Remove-VM $name -Force; Remove-Item "$work\$name.vhdx" }
                New-VHD -Path "$work\$name.vhdx" -ParentPath "$work\base.vhdx" -Differencing | Out-Null
                New-VM -Name $name -Generation 2 -MemoryStartupBytes 1.5GB -VHDPath "$work\$name.vhdx" | Out-Null
                Set-VM -Name $name -ProcessorCount 2 -StaticMemory -AutomaticCheckpointsEnabled $false
            }
            Start-VM -Name $probes
            foreach ($name in $probes) { Wait-Guest $name }
            Say 'all answer'
            $jobs = foreach ($name in $probes) { Invoke-Command -VMName $name -Credential $account -AsJob -ArgumentList $wanted { param($Wanted) "$((Install-WindowsFeature @Wanted -WarningAction SilentlyContinue).ExitCode)" } }
            foreach ($job in $jobs) { Say "$($job.Location): $($job | Receive-Job -Wait)" }
            foreach ($name in $probes) { Invoke-Guest $name { shutdown.exe /r /t 1 } }
            Say 'all restart'

            $kindOf = @{}; foreach ($i in 0..5) { $kindOf[$probes[$i]] = @($kinds.Keys)[($i + $round) % 6] }
            $start = $clock.Elapsed; $said = @{}; $count = @{}; $session = @{}; $since = @{}
            while (($clock.Elapsed - $start).TotalSeconds -lt 270) {
                foreach ($name in $probes) {
                    $kind = $kindOf[$name]
                    if (($clock.Elapsed - $start).TotalSeconds -lt $kinds[$kind]) { continue }
                    if ($kind -match 'stays') {
                        $now = if ($session[$name]) { "$($session[$name] | Receive-Job -Keep -ErrorAction SilentlyContinue)" }
                        # It can meet the machine while it stops or starts. Then it ends, or never connects.
                        if (-not $session[$name] -or ($now -notmatch 'ready' -and $session[$name].State -ne 'Running') -or
                            ($now -notmatch 'connected' -and ($clock.Elapsed - $since[$name]).TotalSeconds -gt 20)) {
                            $session[$name] = Invoke-Command -VMName $name -Credential $account -ScriptBlock $stay -AsJob; $since[$name] = $clock.Elapsed; $count[$name]++
                        }
                    }
                    else { $now = Ask $name { 1 }; $count[$name]++ }
                    if ($now -ne $said[$name]) { Say "$name, ${kind}: $now"; $said[$name] = $now }
                }
                Start-Sleep -Milliseconds 500
            }
            $lost = @()
            foreach ($name in $probes) {
                $state = State $name
                if ($state -notmatch 'Routing Installed') { $lost += $name }
                Say "RESULT round ${round}: $(if ($state -match 'Routing Installed') { 'kept' } else { 'LOST' }), $($kindOf[$name]) ($name, $($count[$name]) times, started $((Get-StartOf $name).ToUniversalTime().ToString('HH:mm:ss')))"
            }
        }
        exit 1
    }
    if ($Scenario -eq 'Router') { Part 'Disk with Windows and its desktop' { New-WindowsDisk "$work\desktop.vhdx" -Image 2 } }

    Part 'Networks and machines' {
        foreach ($name in 'lab1', 'lab2', 'wan', 'inet') { New-VMSwitch -Name $name -SwitchType Internal | Out-Null }
        New-VMSwitch -Name azure -SwitchType Private | Out-Null
        New-NetIPAddress -InterfaceAlias 'vEthernet (wan)' -IPAddress 203.0.113.1 -PrefixLength 24 | Out-Null
        if ($Scenario -eq 'Router') {
            New-NetIPAddress -InterfaceAlias 'vEthernet (inet)' -IPAddress 192.168.200.1 -PrefixLength 24 | Out-Null
            New-NetNat -Name inet -InternalIPInterfaceAddressPrefix 192.168.200.0/24 | Out-Null
        }

        foreach ($name in $machines.Keys) {
            # Windows without a desktop does not have the commands for NAT that AutomatedLab uses.
            $parent = if ($Scenario -eq 'Router' -and $name -eq 'lab1-RT1') { 'desktop' } else { 'base' }
            New-VHD -Path "$work\$name.vhdx" -ParentPath "$work\$parent.vhdx" -Differencing | Out-Null
            # This computer has 13 GB for all of them.
            New-VM -Name $name -Generation 2 -MemoryStartupBytes $(if ($name -in 'lab1-RT1', 'azgw') { 2GB } else { 1.5GB }) -VHDPath "$work\$name.vhdx" | Out-Null
            Set-VM -Name $name -ProcessorCount 2 -StaticMemory -AutomaticCheckpointsEnabled $false
            Get-VMNetworkAdapter -VMName $name | Remove-VMNetworkAdapter
            foreach ($network in $machines[$name].Keys) { Add-VMNetworkAdapter -VMName $name -SwitchName $network }
        }
    }
    Part 'First start of all machines' {
        $free = { '{0:n1} GB' -f ((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB) }
        Write-Host "Free memory: $(& $free)"
        Start-VM -Name @($machines.Keys)
        foreach ($name in $machines.Keys) { Wait-Guest $name; Write-Host ('{0:mm\:ss}  {1} answers. Free memory: {2}' -f $clock.Elapsed, $name, (& $free)) }
    }
    Part 'Setup of the machines' {
        foreach ($name in $machines.Keys) { Set-Addresses $name }
        foreach ($name in 'lab1-RT1', 'lab1-M1') { Invoke-Guest $name $logEverything }
        & $logEverything

        # For the log of this run: both ends say why they refuse each other.
        foreach ($name in 'lab1-RT1', 'azgw') {
            Invoke-Guest $name { foreach ($phase in 'Main', 'Quick', 'Extended') { auditpol.exe /set "/subcategory:IPsec $phase Mode" /success:enable /failure:enable | Out-Null } }
        }
    }
    Part 'Routing and Remote Access' {
        $features = @{ 'azgw' = @{ Name = 'DirectAccess-VPN', 'Routing', 'RSAT-RemoteAccess-PowerShell' } }
        # The same restarts as in Install-LabRouting, and the same features without the tools for other roles.
        if ($Scenario -in 'Router', 'Lasting') { $features['lab1-RT1'] = @{ Name = 'Routing', 'RSAT-RemoteAccess'; IncludeAllSubFeature = $true } }
        $zones = if ($Scenario -eq 'Basic') { @{ 'lab1-M1' = 'lab1.contoso.com', '192.168.100.10'; 'azm1' = 'azure.contoso.com', '10.0.1.4' } } else { @{} }
        foreach ($name in $zones.Keys) { $features[$name] = @{ Name = 'DNS', 'RSAT-DNS-Server' } }
        $jobs = foreach ($name in $features.Keys) {
            Invoke-Command -VMName $name -Credential $account -AsJob -ArgumentList $features[$name] { param($Wanted) "Needs a restart: $((Install-WindowsFeature @Wanted).RestartNeeded)" }
        }
        $jobs | Receive-Job -Wait -AutoRemoveJob | Out-Host
        Restart-Guest $features.Keys
        foreach ($name in $features.Keys) {
            Wait-Until "The end of the installation in $name" 10 {
                try {
                    Invoke-Guest $name {
                        param($Wanted)
                        $all = @(Get-WindowsFeature)
                        [bool]$all -and -not ($all | Where-Object { $_.InstallState -eq 'InstallPending' -or ($_.Name -in $Wanted -and $_.InstallState -ne 'Installed') })
                    } (, $features[$name].Name)
                }
                catch { }
            }
        }

        foreach ($name in $zones.Keys) {
            Wait-Until "An answer of the DNS server $name" 5 { try { Invoke-Guest $name { [bool](Get-DnsServerZone -ErrorAction Stop) } } catch { } }
            Invoke-Guest $name {
                param($Zone, $Address)
                Add-DnsServerPrimaryZone -Name $Zone -ZoneFile "$Zone.dns"
                Add-DnsServerResourceRecordA -ZoneName $Zone -Name server -IPv4Address $Address
            } $zones[$name]
        }

        Invoke-Guest azgw $becomeAzure | Out-Host
        Wait-Until 'An answer of the address service' 2 {
            "$(curl.exe --silent --insecure --max-time 5 --resolve api.ipify.org:443:203.0.113.100 https://api.ipify.org/)" -eq '203.0.113.1'
        }
        if ($features['lab1-RT1']) {
            $outside = (Get-VMNetworkAdapter -VMName lab1-RT1 | Sort-Object { $_.SwitchName -ne 'inet' } | Select-Object -First 1).MacAddress -replace '(..)(?!$)', '$1:'
            Invoke-Guest lab1-RT1 $becomeRouter $outside | Out-Host
            Restart-Guest lab1-RT1
        }
        if ($Scenario -eq 'Router') {
            $nat = @(Invoke-Guest lab1-RT1 { netsh.exe routing ip nat dump } | Where-Object { $_ -match 'interface .*mode=full' })
            if (-not $nat) { throw 'The router has no NAT.' }
            Write-Host "The NAT of the router: $($nat.Trim() -join '; ')"
        }
    }

    # The console of the tests is only there at the end. So they also write into a file, and this shows it as it grows.
    $env:LABMANAGER_TUNNEL = $Scenario
    $env:LABMANAGER_TUNNEL_PASSWORD = $password
    $env:LABMANAGER_TUNNEL_LOG = (New-Item "$results\tunnel.log" -Force).FullName
    $follow = Start-ThreadJob -StreamingHost $Host { Get-Content $env:LABMANAGER_TUNNEL_LOG -Wait | ForEach-Object { Write-Host $_ } }
    .github/scripts/build.ps1 -Tests Hybrid -Named TunnelLiveTests
    $code = $LASTEXITCODE
    Start-Sleep -Seconds 2
    Stop-Job $follow
    exit $code
}
catch {
    $machines.Keys | ForEach-Object { Save-Screen $_ }
    Get-VM | Format-Table Name, State, Status, Heartbeat, Uptime, MemoryAssigned | Out-Host
    Write-Host $_.ScriptStackTrace
    Write-Host "::error::$("$_".Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A'))"
    exit 1
}
