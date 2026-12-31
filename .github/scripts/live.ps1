<#
.SYNOPSIS
  Prepares the live checks on a machine of GitHub, and says what that machine can do.
.DESCRIPTION
  It changes the machine and prints its names and addresses, so it refuses to run on any other computer. GitHub throws
  the machine away after the job.
.EXAMPLE
  .github/scripts/live.ps1 -Describe
.EXAMPLE
  .github/scripts/live.ps1 -AddLab
#>
[CmdletBinding()]
param(
    # Prints what is there, and starts an empty machine to see whether that works.
    [Parameter(ParameterSetName = 'Describe', Mandatory)] [switch] $Describe,

    # Adds what the tests for a real host look for: AutomatedLab, and a lab with a machine that is turned off.
    [Parameter(ParameterSetName = 'AddLab', Mandatory)] [switch] $AddLab,

    # Prints what the tests wrote, which build.ps1 only shows for those that failed.
    [Parameter(ParameterSetName = 'ShowOutput', Mandatory)] [switch] $ShowOutput
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This script changes the computer it runs on. It only runs on a machine of GitHub.' }

Set-Location (Split-Path (Split-Path $PSScriptRoot))

<# One part that cannot be read does not hide the others. #>
function Show([string] $Title, [scriptblock] $Read) {
    Write-Host "::group::$Title"
    try { & $Read | Out-String -Width 220 | ForEach-Object { $_.Trim() } | Out-Host }
    catch { Write-Host "Not known: $($_.Exception.Message)" }
    Write-Host '::endgroup::'
}

function Start-EmptyMachine {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    New-VM -Name empty -Generation 2 -MemoryStartupBytes 1GB -NoVHD | Out-Null
    try {
        Start-VM -Name empty
        Start-Sleep -Seconds 5
        $machine = Get-VM -Name empty
        "$($machine.State) with $($machine.MemoryAssigned / 1MB) MB after $([int] $clock.Elapsed.TotalSeconds) s, status '$($machine.Status)'"
    }
    finally {
        Stop-VM -Name empty -TurnOff -Force -ErrorAction SilentlyContinue
        Remove-VM -Name empty -Force
    }
}

switch ($PSCmdlet.ParameterSetName) {
    'Describe' {
        $computer = Get-CimInstance Win32_ComputerSystem
        $windows = Get-CimInstance Win32_OperatingSystem

        Show 'Computer' {
            $windows | Format-List Caption, Version, @{ n = 'MemoryFreeGB'; e = { [math]::Round($_.FreePhysicalMemory / 1MB, 1) } }
            $computer | Format-List Manufacturer, Model, HypervisorPresent, NumberOfLogicalProcessors, PartOfDomain, @{ n = 'MemoryGB'; e = { [math]::Round($_.TotalPhysicalMemory / 1GB, 1) } }
            Get-CimInstance Win32_Processor | Format-List Name, VirtualizationFirmwareEnabled, VMMonitorModeExtensions, SecondLevelAddressTranslationExtensions
            bcdedit /enum '{current}' | Select-String hypervisor
        }
        Show 'Disks' { Get-Volume | Where-Object DriveLetter | Format-Table DriveLetter, FileSystemLabel, DriveType, @{ n = 'FreeGB'; e = { [math]::Round($_.SizeRemaining / 1GB, 1) } }, @{ n = 'SizeGB'; e = { [math]::Round($_.Size / 1GB, 1) } } }
        Show 'Windows features' { Get-WindowsFeature Hyper-V, Hyper-V-PowerShell, Containers, DHCP, RSAT-DHCP, DNS, RemoteAccess, Routing | Format-Table Name, InstallState }
        Show 'Services' { Get-Service vmms, vmcompute, hns, WinNat, SharedAccess, RemoteAccess, DHCPServer, Dnscache, TermService, docker -ErrorAction SilentlyContinue | Format-Table Name, Status, StartType }
        Show 'Sessions' { "Interactive: $([Environment]::UserInteractive)"; query session }

        Show 'Adapters' { Get-NetAdapter -IncludeHidden | Where-Object Status -NE 'Not Present' | Sort-Object ifIndex | Format-Table ifIndex, Name, InterfaceDescription, Status, LinkSpeed, HardwareInterface, Hidden, MacAddress }
        Show 'Addresses' { Get-NetIPAddress -AddressFamily IPv4 | Sort-Object ifIndex | Format-Table ifIndex, InterfaceAlias, IPAddress, PrefixLength, PrefixOrigin, AddressState }
        Show 'Routes' { Get-NetRoute -AddressFamily IPv4 | Sort-Object ifIndex, DestinationPrefix | Format-Table ifIndex, DestinationPrefix, NextHop, RouteMetric, InterfaceMetric, Protocol }
        Show 'DNS' {
            Get-DnsClientServerAddress -AddressFamily IPv4 | Format-Table InterfaceIndex, InterfaceAlias, ServerAddresses
            "Rules on this computer: $(@(Get-DnsClientNrptRule).Count)"
            "Rules from a policy: $(Test-Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig')"
        }
        Show 'Switches' {
            Get-VMSwitch | Format-Table Name, SwitchType, Id, NetAdapterInterfaceDescription, AllowManagementOS
            Get-VMNetworkAdapter -ManagementOS | Format-Table Name, SwitchName, MacAddress
        }
        Show 'NAT' {
            Get-NetNat | Format-Table Name, InternalIPInterfaceAddressPrefix, ExternalIPInterfaceAddressPrefix, Active
            Get-NetNatStaticMapping | Format-Table NatName, Protocol, ExternalIPAddress, ExternalPort, InternalIPAddress, InternalPort
        }
        Show 'Networks of containers and WSL' {
            Get-HnsNetwork | Format-Table Name, Type, ID, @{ n = 'Ranges'; e = { $_.Subnets.AddressPrefix -join ', ' } }
            docker network ls
        }
        Show 'How this machine is connected' {
            Get-NetTCPConnection -State Established | Where-Object { $_.RemoteAddress -notmatch '^(127\.|::1)' } |
                Select-Object @{ n = 'Process'; e = { (Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue).ProcessName } }, LocalAddress, RemoteAddress, RemotePort |
                Sort-Object Process | Format-Table
            $router = (Get-NetRoute -DestinationPrefix 0.0.0.0/0 | Sort-Object RouteMetric | Select-Object -First 1).NextHop
            "The router $router answers a ping: $(Test-Connection $router -Count 1 -TimeoutSeconds 2 -Quiet)"
            foreach ($server in (Get-DnsClientServerAddress -AddressFamily IPv4).ServerAddresses | Select-Object -Unique) {
                "The DNS server $server answers: $([bool](Resolve-DnsName github.com -Server $server -Type A -DnsOnly -QuickTimeout -ErrorAction SilentlyContinue))"
            }
        }

        $started = try { Start-EmptyMachine } catch { "failed: $($_.Exception.Message)" }
        $space = Get-Volume | Where-Object { $_.DriveLetter -and $_.DriveType -eq 'Fixed' } | ForEach-Object { "$($_.DriveLetter): $([int] ($_.SizeRemaining / 1GB)) GB" }
        Write-Host ("::notice::Hypervisor: $($computer.HypervisorPresent). Empty machine: $started. " +
            "$($computer.NumberOfLogicalProcessors) processors, $([int] ($windows.FreePhysicalMemory / 1MB)) of $([int] ($computer.TotalPhysicalMemory / 1GB)) GB memory free. " +
            "Free space: $($space -join ', ')")
    }

    'AddLab' {
        # In Windows PowerShell, as the app does: PowerShell 7 would install it where the app does not look.
        powershell.exe -NoProfile -Command "`$ProgressPreference = 'SilentlyContinue'; Install-Module AutomatedLab -Scope AllUsers -AllowClobber -SkipPublisherCheck -Force; (Get-Module AutomatedLab -ListAvailable).Version.ToString()"
        if ($LASTEXITCODE -ne 0) { throw "AutomatedLab could not be installed (code $LASTEXITCODE)." }

        # Once as everybody loads it, and once from the folders that the app allows.
        $load = "try { Import-Module AutomatedLab -ErrorAction Stop; 'It loads.' } catch { `"It does not load: `$_`"; `$_.InvocationInfo.PositionMessage; `$_.ScriptStackTrace }"
        Show 'Does AutomatedLab load' { powershell.exe -NoProfile -NonInteractive -Command $load }
        Show 'Does it load from the folders of the app' {
            powershell.exe -NoProfile -NonInteractive -Command "`$env:PSModulePath = `"`$PSHOME\Modules;`$env:ProgramFiles\WindowsPowerShell\Modules`"; $load"
        }

        # AutomatedLab reads the snippets of the user when it loads. The app must not stop because one of them is broken.
        New-Item "$HOME\automatedlab\snippets\AutomatedLab.Snippet.Broken.psd1" -Value 'not PowerShell data' -Force | Out-Null

        $store = New-Item (Join-Path $env:ProgramData 'AutomatedLab\Labs') -ItemType Directory -Force
        Copy-Item tests\LabManager.Core.Tests\Fixtures\lab2 $store -Recurse
        New-VMSwitch -Name externalswitch -SwitchType Internal | Out-Null
        New-VM -Name lab2-dc01 -Generation 2 -MemoryStartupBytes 1GB -NoVHD -SwitchName externalswitch | Format-Table Name, State, Generation

        # A network like the ones that the app makes: a switch with an address of this machine, and NAT.
        New-VMSwitch -Name lab-net -SwitchType Internal | Out-Null
        New-NetIPAddress -InterfaceAlias 'vEthernet (lab-net)' -IPAddress 192.168.64.1 -PrefixLength 24 | Format-Table InterfaceAlias, IPAddress
        New-NetNat -Name LabManager-NAT -InternalIPInterfaceAddressPrefix 192.168.64.0/24 | Format-Table Name, InternalIPInterfaceAddressPrefix
    }

    'ShowOutput' {
        foreach ($file in Get-ChildItem TestResults -Filter *.trx) {
            foreach ($test in ([xml] (Get-Content $file -Raw)).TestRun.Results.UnitTestResult | Where-Object { $_.Output.StdOut } | Sort-Object testName) {
                Write-Host "::group::$($test.outcome): $($test.testName)"
                Write-Host "$($test.Output.StdOut)".Trim()
                Write-Host '::endgroup::'
            }
        }
    }
}
