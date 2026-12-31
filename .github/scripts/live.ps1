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
.EXAMPLE
  .github/scripts/live.ps1 -AddComputer
.EXAMPLE
  .github/scripts/live.ps1 -GuardConnection
.EXAMPLE
  .github/scripts/live.ps1 -AddAutomatedLab
.EXAMPLE
  .github/scripts/live.ps1 -AddStateOf 1509e1f3af3af268cb54fb0720d47eb0911ddb03
#>
[CmdletBinding()]
param(
    # Prints what is there, and starts an empty machine to see whether that works.
    [Parameter(ParameterSetName = 'Describe', Mandatory)] [switch] $Describe,

    # Adds what the tests for a real host look for: AutomatedLab, and a lab with a machine that is turned off.
    [Parameter(ParameterSetName = 'AddLab', Mandatory)] [switch] $AddLab,

    # Adds another computer for the tests of networks: a small Linux system in WSL. The tests put it on a switch, and it
    # can sign in to this computer through Remote Desktop.
    [Parameter(ParameterSetName = 'AddComputer', Mandatory)] [switch] $AddComputer,

    # Starts a guard for the tests that take the connection away. It puts the connection back after four minutes, which is
    # longer than the app takes to undo a change. Whatever happens, GitHub gets its machine back.
    [Parameter(ParameterSetName = 'GuardConnection', Mandatory)] [switch] $GuardConnection,

    # The guard itself. It writes down what it sees and does.
    [Parameter(ParameterSetName = 'Guard', Mandatory)] [switch] $Guard,

    # Adds only AutomatedLab, for tests that make a lab themselves.
    [Parameter(ParameterSetName = 'AddAutomatedLab', Mandatory)] [switch] $AddAutomatedLab,

    # Builds an older version, and lets it use its state folder. Its worker and a job go on afterwards.
    [Parameter(ParameterSetName = 'AddStateOf', Mandatory)] [string] $AddStateOf,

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

<# In Windows PowerShell, as the app does: PowerShell 7 would install it where the app does not look. #>
function Install-AutomatedLab {
    powershell.exe -NoProfile -Command "`$ProgressPreference = 'SilentlyContinue'; Install-Module AutomatedLab -Scope AllUsers -AllowClobber -SkipPublisherCheck -Force; (Get-Module AutomatedLab -ListAvailable).Version.ToString()"
    if ($LASTEXITCODE -ne 0) { throw "AutomatedLab could not be installed (code $LASTEXITCODE)." }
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
            $global:LASTEXITCODE = 0   # Docker does not run on every one of these machines, and that is no error here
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

    'AddAutomatedLab' {
        Install-AutomatedLab

        # A test looks for passwords in the log of PSFramework. Version 1.15.479 cannot write one in Windows PowerShell, this can.
        $version = '1.13.426'
        powershell.exe -NoProfile -Command "`$ProgressPreference = 'SilentlyContinue'; Install-Module PSFramework -RequiredVersion $version -Scope AllUsers -AllowClobber -SkipPublisherCheck -Force"
        if ($LASTEXITCODE -ne 0) { throw "PSFramework $version could not be installed (code $LASTEXITCODE)." }
        Get-ChildItem "$env:ProgramFiles\WindowsPowerShell\Modules\PSFramework" -Directory | Where-Object Name -NE $version | Remove-Item -Recurse -Force
    }

    'AddLab' {
        Install-AutomatedLab

        # There is no LabSources, as on every new computer. The app has to load AutomatedLab all the same.

        # AutomatedLab reads the snippets of the user when it loads. The app must not stop because one of them is broken.
        New-Item "$HOME\automatedlab\snippets\AutomatedLab.Snippet.Broken.psd1" -Value 'not PowerShell data' -Force | Out-Null

        $store = New-Item (Join-Path $env:ProgramData 'AutomatedLab\Labs') -ItemType Directory -Force
        Copy-Item tests\LabManager.Core.Tests\Fixtures\lab2 $store -Recurse
        New-VMSwitch -Name externalswitch -SwitchType Internal | Out-Null
        New-VM -Name lab2-dc01 -Generation 2 -MemoryStartupBytes 1GB -NoVHD -SwitchName externalswitch | Format-Table Name, State, Generation
    }

    'AddComputer' {
        $files = (New-Item D:\OtherComputer -ItemType Directory -Force).FullName
        $source = 'https://dl-cdn.alpinelinux.org/alpine/latest-stable/releases/x86_64'

        $releases = (Invoke-RestMethod "$source/latest-releases.yaml") -split '(?m)^-'
        $release = $releases | Where-Object { $_ -match 'flavor: alpine-minirootfs' } | Select-Object -First 1
        $name = [regex]::Match($release, 'file: (\S+)').Groups[1].Value
        Invoke-WebRequest "$source/$name" -OutFile "$files\$name"
        if ((Get-FileHash "$files\$name").Hash -ne [regex]::Match($release, 'sha256: (\S+)').Groups[1].Value) { throw "$name is not the file that Alpine published." }

        $env:WSL_UTF8 = 1
        wsl.exe --import linux "$files\disk" "$files\$name" --version 2
        if ($LASTEXITCODE -ne 0) { throw "The Linux system could not be added (code $LASTEXITCODE)." }

        # As long as it has the network that WSL makes, it reaches the internet.
        wsl.exe -d linux -u root apk add --quiet --no-cache freerdp xvfb xvfb-run
        if ($LASTEXITCODE -ne 0) { throw "The Remote Desktop client could not be added (code $LASTEXITCODE)." }

        $password = [Security.Cryptography.RandomNumberGenerator]::GetString('abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789', 24) + 'aA1!'
        Write-Host "::add-mask::$password"
        [IO.File]::WriteAllText("$files\sign-in.sh", "exec xvfb-run -a xfreerdp3 /v:192.168.150.1 /u:lab /p:'$password' /cert:ignore > /tmp/sign-in.log 2>&1`n")

        # In Windows PowerShell, because this module does not load everywhere in PowerShell 7.
        powershell.exe -NoProfile -Command {
            param($password)
            $ErrorActionPreference = 'Stop'
            New-LocalUser -Name lab -Password (ConvertTo-SecureString $password -AsPlainText -Force) | Out-Null
            foreach ($group in 'Administrators', 'Remote Desktop Users') { Add-LocalGroupMember -Group $group -Member lab }
        } -args $password
        if ($LASTEXITCODE -ne 0) { throw "The user could not be added (code $LASTEXITCODE)." }

        Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 0
        New-NetFirewallRule -DisplayName 'Remote Desktop from the other computer' -Direction Inbound -Protocol TCP -LocalPort 3389 -RemoteAddress 192.168.150.0/24 -Action Allow | Out-Null
    }

    'GuardConnection' {
        # As a task of Windows, so it does not depend on the job.
        $command = "`$env:GITHUB_ACTIONS = 'true'; & '$PSCommandPath' -Guard *> D:\guard.log"
        $action = New-ScheduledTaskAction -Execute (Get-Process -Id $PID).Path -Argument "-NoProfile -Command `"$command`""
        Register-ScheduledTask -TaskName guard -Action $action -User SYSTEM -RunLevel Highest | Start-ScheduledTask
        Start-Sleep -Seconds 15
        Get-Content D:\guard.log
    }

    'Guard' {
        $ErrorActionPreference = 'Continue'
        $route = Get-NetRoute -DestinationPrefix 0.0.0.0/0 | Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1
        $server = (Get-DnsClientServerAddress -InterfaceIndex $route.ifIndex -AddressFamily IPv4).ServerAddresses[0]
        $silent = [Diagnostics.Stopwatch]::new()
        $repairs = 0
        "$(Get-Date -Format T) The guard asks $server, through '$($route.InterfaceAlias)'."

        while ($true) {
            $answers = [bool] (Resolve-DnsName github.com -Server $server -Type A -DnsOnly -QuickTimeout -ErrorAction SilentlyContinue)
            if ($answers -and $silent.IsRunning) { "$(Get-Date -Format T) It answers again, after $([int] $silent.Elapsed.TotalSeconds) s."; $silent.Reset(); $repairs = 0; $isShown = $false }
            if (-not $answers -and -not $silent.IsRunning) { "$(Get-Date -Format T) It does not answer."; $silent.Start() }

            if ($silent.Elapsed.TotalSeconds -gt 20 -and -not $isShown) {
                $isShown = $true
                Get-NetAdapter -IncludeHidden | Where-Object Status -NE 'Not Present' | ForEach-Object { "  $($_.ifIndex) $($_.Name): $($_.InterfaceDescription), $($_.Status)" }
                Get-NetIPAddress -AddressFamily IPv4 | ForEach-Object { "  $($_.IPAddress)/$($_.PrefixLength) on $($_.InterfaceAlias), $($_.AddressState)" }
                Get-NetRoute -AddressFamily IPv4 | Where-Object NextHop -NE 0.0.0.0 | ForEach-Object { "  $($_.DestinationPrefix) through $($_.NextHop) on $($_.InterfaceAlias), metric $($_.RouteMetric)" }
                Get-VMSwitch | ForEach-Object { "  switch $($_.Name): $($_.SwitchType) $($_.NetAdapterInterfaceDescription)" }
                Get-NetNat | ForEach-Object { "  NAT $($_.Name): $($_.InternalIPInterfaceAddressPrefix), active $($_.Active)" }
                Get-Service WinNat, SharedAccess, hns, vmms, Dnscache, Dhcp, DHCPServer -ErrorAction SilentlyContinue | ForEach-Object { "  $($_.Name) is $($_.Status)" }
            }

            if ($silent.Elapsed.TotalSeconds -gt 240) {
                $repairs++
                "$(Get-Date -Format T) The guard puts the connection back, attempt $repairs."
                if ($repairs -gt 1) {
                    Get-NetNat | Remove-NetNat -Confirm:$false
                    Get-VMSwitch | Where-Object Name -Like 'net*' | Remove-VMSwitch -Force
                    Restart-NetAdapter -Name $route.InterfaceAlias
                }
                Get-VMSwitch -SwitchType External | Remove-VMSwitch -Force
                $set = Get-NetIPAddress -InterfaceAlias $route.InterfaceAlias -AddressFamily IPv4 -PolicyStore PersistentStore -ErrorAction SilentlyContinue
                foreach ($address in @($set)) { Remove-NetIPAddress -InputObject $address -Confirm:$false }
                Set-NetIPInterface -InterfaceAlias $route.InterfaceAlias -AddressFamily IPv4 -Dhcp Enabled
                ipconfig.exe /renew $route.InterfaceAlias
                $silent.Restart()
            }
            Start-Sleep -Seconds 3
        }
    }

    'AddStateOf' {
        # That version does not load AutomatedLab without this folder.
        New-Item D:\LabSources -ItemType Directory -Force | Out-Null

        $old = Join-Path $env:RUNNER_TEMP 'older'
        git fetch --quiet --depth 1 origin $AddStateOf
        git worktree add --quiet --detach $old $AddStateOf
        foreach ($project in 'Automation', 'HyperV') {
            dotnet publish "$old\src\LabManager.$project" --output "$old\out" -v quiet -clp:NoSummary
            if ($LASTEXITCODE -ne 0) { throw "LabManager.$project of $AddStateOf could not be built (code $LASTEXITCODE)." }
        }

        # The same calls as in its app. PowerShell would turn $null into an empty text.
        Set-Content "$old\use.ps1" @"
            `$ErrorActionPreference = 'Stop'
            Add-Type -Path '$old\out\LabManager.Automation.dll', '$old\out\LabManager.HyperV.dll'
            `$default = [NullString]::Value
            `$null = [LabManager.Automation.SecureStateRoot]::Ensure(`$default, `$true)
            `$worker = [LabManager.Automation.WorkerHost]::new(`$default, '$old\out\Worker\worker.ps1')
            `$jobs = [LabManager.Automation.JobHost]::new(`$worker, `$null)
            foreach (`$script in "'works'", 'Start-Sleep -Seconds 1800') {
                `$parameters = [Collections.Generic.Dictionary[string, object]]::new()
                `$parameters['description'] = 'Live check'
                `$parameters['script'] = [string] `$script
                `$id = `$jobs.StartJobAsync('RunScript', `$parameters, [Threading.CancellationToken]::None, `$null).GetAwaiter().GetResult()
                while (`$script -eq "'works'" -and `$jobs.GetSnapshot(`$id).IsRunning) { Start-Sleep -Milliseconds 200 }
            }
            `$null = `$worker.EnsureWorker()

            # Any key serves as the one of a machine.
            `$keys = [LabManager.HyperV.Guest.SshKeyStore]::new(`$default, `$null)
            `$key = `$keys.EnsureKeyAsync([Threading.CancellationToken]::None).GetAwaiter().GetResult()
            `$keys.PinHostKey([guid]::NewGuid(), [string[]] '192.168.100.10', '192.168.100.10', (`$key -split ' ')[0..1] -join ' ')
"@

        # What a step starts ends with the step. So Windows starts it, and it ends before the new version starts.
        $program = "`"$PSHOME\pwsh.exe`" -NoProfile -Command `"`$problem = 'none'; try { & '$old\use.ps1' } catch { `$problem = `$_ }; Set-Content '$old\problem.txt' `$problem`""
        $started = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $program }
        for ($i = 0; $i -lt 180 -and -not (Test-Path "$old\problem.txt"); $i++) { Start-Sleep -Seconds 1 }
        $problem = Get-Content "$old\problem.txt" -Raw -ErrorAction SilentlyContinue
        if ("$problem".Trim() -ne 'none') { throw "Version $AddStateOf did not work (code $($started.ReturnValue)): $problem" }
        icacls "$env:ProgramData\LabManager" /t
    }

    'ShowOutput' {
        if (Test-Path D:\guard.log) { Show 'What the guard of the connection saw' { Get-Content D:\guard.log } }

        foreach ($file in Get-ChildItem TestResults -Filter *.trx -ErrorAction Ignore) { # none when an earlier step failed
            foreach ($test in ([xml] (Get-Content $file -Raw)).TestRun.Results.UnitTestResult | Where-Object { $_.Output.StdOut } | Sort-Object testName) {
                Write-Host "::group::$($test.outcome): $($test.testName)"
                Write-Host "From $(Get-Date $test.startTime -Format T) to $(Get-Date $test.endTime -Format T)"
                Write-Host "$($test.Output.StdOut)".Trim()
                Write-Host '::endgroup::'
            }
        }
    }
}
