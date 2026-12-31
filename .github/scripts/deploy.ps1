<#
.SYNOPSIS
  Deploys a real lab with Windows in its machines on a machine of GitHub, the way a user does it: in the window of the app.
.DESCRIPTION
  It changes the machine, so it refuses to run on any other computer. GitHub throws the machine away after the job.

  Windows comes from Microsoft's evaluation center, in every run again. We may not pass it on, so neither the ISO nor a disk
  with Windows on it may get into a cache or an artifact. Only what is in the folder 'results' is kept: pictures of the
  screen, and the log of every job.

  A part that fails does not stop the parts after it, unless they cannot work without it.
.EXAMPLE
  .github/scripts/deploy.ps1 -Scenario Domain
#>
[CmdletBinding()]
param(
    # Domain: a domain controller and a member server, and all that can be done with a lab that runs.
    # OldIso: one server from an ISO that is older than the boot files that an updated Windows looks for.
    # Roles: one server with roles that AutomatedLab installs in the background, without a word when that fails.
    [Parameter(Mandatory)] [ValidateSet('Domain', 'OldIso', 'Roles')] [string] $Scenario
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This script changes the computer it runs on. It only runs on a machine of GitHub.' }

Set-Location (Split-Path (Split-Path $PSScriptRoot))
. tools/app-window.ps1
Add-Type -AssemblyName System.Drawing.Common

# Windows Server, evaluation, English.
$server2025 = 'https://go.microsoft.com/fwlink/?linkid=2293312&clcid=0x409&culture=en-us&country=us'
$server2022 = 'https://go.microsoft.com/fwlink/p/?LinkID=2195280&clcid=0x409&culture=en-us&country=US' # of March 2022
$windows = @{ Domain = $server2025; OldIso = $server2022; Roles = $server2025 }[$Scenario]

$results = (New-Item results -ItemType Directory -Force).FullName
$download = 'D:\download' # the drive with the most room
$jobFolder = "$env:ProgramData\LabManager\Jobs"
$password = "Aa1-$(New-Guid)"
Write-Host "::add-mask::$password"
# A machine in a domain does not know a name without the domain.
$account = [pscredential]::new(($Scenario -eq 'Domain' ? 'lab1.local\Administrator' : 'Administrator'), (ConvertTo-SecureString $password -AsPlainText -Force))

$clock = [Diagnostics.Stopwatch]::StartNew()
$report = [Collections.Generic.List[string]]::new()
$failed = [Collections.Generic.List[string]]::new()
$pictures = 0
$roots = (Get-ChildItem Cert:\LocalMachine\Root).Count
$seenJobs = [Collections.Generic.HashSet[string]]::new()

# ---- Parts ----

<# Runs one part, and says how it went. #>
function Step([string] $What, [scriptblock] $Do, [switch] $IsNeeded) {
    Write-Host "::group::$What"
    $started = $clock.Elapsed.TotalSeconds
    $problem = $null
    try { & $Do | Out-Host }
    catch {
        $problem = $_.Exception.Message
        Write-Host "$($_.Exception.GetType().Name): $problem"
        Write-Host $_.ScriptStackTrace
        Save-Desktop "failed-$What"
        if ($window) { try { Get-Contents | Set-Content (Join-Path $results ('{0:00}-window.txt' -f $pictures)) } catch { Write-Host "The window cannot be read: $_" } }
    }
    $now = (Get-ChildItem Cert:\LocalMachine\Root).Count
    if ($now -ne $roots) { Write-Host "Root certificates that this computer trusts: $roots before, $now now"; $script:roots = $now }
    Write-Host '::endgroup::'

    $line = '{0}: {1}, {2:n0} s' -f $What, ($problem ? 'FAILED' : 'works'), ($clock.Elapsed.TotalSeconds - $started)
    Write-Host ('{0:hh\:mm\:ss}  {1}' -f $clock.Elapsed, $line)
    $report.Add($line)
    if ($problem) {
        $failed.Add("${What}: $problem")
        if ($IsNeeded) { throw 'The rest cannot work without this.' }
    }
}

function Wait-Until([string] $What, [int] $Minutes, [scriptblock] $Condition) {
    $deadline = (Get-Date).AddMinutes($Minutes)
    while (-not (& $Condition)) {
        if ((Get-Date) -gt $deadline) { throw "$What did not happen within $Minutes minutes." }
        Start-Sleep -Seconds 2
    }
}

# ---- The window ----

$width, $height = 1920, 1080

function Save-Desktop([string] $Name) {
    try {
        $picture = [Drawing.Bitmap]::new($width, $height)
        [Drawing.Graphics]::FromImage($picture).CopyFromScreen(0, 0, 0, 0, $picture.Size)
        $script:pictures++
        $picture.Save((Join-Path $results ('{0:00}-{1}.png' -f $pictures, ($Name.ToLowerInvariant() -replace '\W+', '-'))))
    }
    catch { Write-Host "No picture of ${Name}: $_" }
}

function Open-App {
    $script:app = Start-Process "$env:ProgramFiles\Lab Manager\LabManager.exe" -PassThru
    $script:window = Get-Window
    (Get-Pattern $window Window).SetWindowVisualState('Maximized')
}

function Find-MenuItem([string] $Title) { Get-Elements ListItem, TreeItem | Where-Object { $_.Current.Name -eq $Title } | Select-Object -First 1 }

function Open-Page([string] $Title) {
    if (-not (Find-MenuItem $Title)) {
        # It is in a section that is closed.
        foreach ($item in Get-Elements ListItem, TreeItem) {
            $section = $null
            if ($item.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref] $section) -and $section.Current.ExpandCollapseState -eq 'Collapsed') { $section.Expand() }
        }
    }
    $item = Wait-For { Find-MenuItem $Title } "The menu has no '$Title'."
    $selection = Get-Pattern $item SelectionItem
    # Another page of the same section may be open. Then nothing happens.
    if ($selection.Current.IsSelected) {
        (Get-Pattern (Find-MenuItem 'Settings') SelectionItem).Select()
        Start-Sleep -Seconds 1
    }
    $selection.Select()
    Start-Sleep -Seconds 3
}

<# Agrees to the question that is open. By its place, because a large window has a button named 'Restore' as well. #>
function Confirm-Question { Press-Element (Wait-For { Get-Elements Button | Where-Object { $_.Current.AutomationId -eq 'PrimaryButton' } | Select-Object -First 1 } 'Nothing is asked.') }

<# Agrees to the plan that is shown, and waits for its job. #>
function Approve([string] $What, [int] $Minutes, [string] $Typed) {
    $result = Find-Element Text, StatusBar 'What happens', 'The plan could not be built*' -Seconds 180
    if ($Typed) { Set-Field "Type $Typed to confirm" $Typed | Out-Null }
    Start-Sleep -Seconds 1
    Save-Desktop $What
    if ((Get-Name $result) -ne 'What happens') { throw 'The plan could not be built.' }
    Press-Element (Find-Element Button 'Apply')
    Wait-AppJob $What $Minutes
}

<# Follows the job that was started last, and returns what it says at the end. #>
function Wait-AppJob([string] $What, [int] $Minutes) {
    $log = Wait-For { Get-ChildItem $jobFolder -Filter *.ndjson -ErrorAction SilentlyContinue | Where-Object { -not $seenJobs.Contains($_.Name) } | Select-Object -First 1 } "No job was started: $What." 90
    [void] $seenJobs.Add($log.Name)
    $copy = Join-Path $results ('job-{0:00}-{1}.log' -f $seenJobs.Count, ($What.ToLowerInvariant() -replace '\W+', '-'))
    $deadline = (Get-Date).AddMinutes($Minutes)
    $reader = [IO.StreamReader]::new([IO.File]::Open($log.FullName, 'Open', 'Read', 'ReadWrite'))
    $line = ''
    try {
        while ($true) {
            while ($null -ne ($part = $reader.ReadLine())) {
                $line += $part
                $entry = try { ConvertFrom-Json $line } catch { continue } # the rest is still being written
                $line = ''
                $message = "$($entry.stage) $($entry.message) $($entry.details)".Trim()
                Add-Content $copy ('{0:HH:mm:ss} {1} {2} {3}' -f [datetime] $entry.timestamp, $entry.type, $entry.level, $message)
                if ($entry.type -eq 'progress' -or $entry.level -in 'Warning', 'Error') { Write-Host ('{0:hh\:mm\:ss}  {1}{2}' -f $clock.Elapsed, ($entry.level ? "$($entry.level): " : ''), $message) }
                if ($entry.level -in 'Warning', 'Error') { $report.Add("  $($entry.level): $message") }
                if ($entry.type -eq 'result') { return $entry.data }
                if ($entry.type -in 'error', 'cancelled') { throw "The job '$What' ended with: $message" }
            }
            if ((Get-Date) -gt $deadline) { throw "The job '$What' did not end within $Minutes minutes." }
            Start-Sleep -Seconds 1
        }
    }
    finally { $reader.Dispose() }
}

<# Runs a script in a job of the app, next to the functions of its jobs. For what the app has no button for. #>
function Invoke-JobScript([string] $What, [int] $Minutes, [string] $Text) {
    $id = "$(New-Guid)"
    $request = "$env:ProgramData\LabManager\Requests\$id.json"
    $folders = @{ labSources = (Get-ChildItem C:\, D:\ -Directory -Filter LabSources | Select-Object -First 1).FullName; machines = 'D:\AutomatedLab-VMs' }
    @{ command = 'RunScript'; parameters = @{ script = $Text; importAutomatedLab = $true; folders = $folders } } | ConvertTo-Json -Depth 4 | Set-Content $request
    icacls.exe $request /setowner '*S-1-5-32-544' | Out-Null

    $start = [Diagnostics.ProcessStartInfo]::new("$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe")
    foreach ($argument in '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', "$env:ProgramFiles\Lab Manager\Worker\worker.ps1", '-RunJob', $id, '-RequestFile', $request) { $start.ArgumentList.Add($argument) }
    $start.Environment['PSModulePath'] = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\Modules;$env:ProgramFiles\WindowsPowerShell\Modules;"
    [Diagnostics.Process]::Start($start) | Out-Null
    Wait-AppJob $What $Minutes
}

<# Chooses something from the menu of a row. The lab is the first row on its page. #>
function Use-Menu([string] $Action, $Row = $window) {
    Press-Element (Find-Element Button 'More actions' $Row)
    Press-Element (Find-Element MenuItem $Action)
}

# ---- Machines ----

<# Runs something in a machine, without the app and without the network. #>
function Invoke-Guest([string] $Machine, [scriptblock] $Do, [object[]] $With) { Invoke-Command -VMName $Machine -Credential $account -ScriptBlock $Do -ArgumentList $With }

function Wait-Guest([string] $Machine, [int] $Minutes = 10) { Wait-Until "An answer of $Machine" $Minutes { try { Invoke-Guest $Machine { $true } } catch { } } }

<# Says what a machine is, and whether AutomatedLab has finished it. #>
function Show-Machine([string] $Machine, [string] $Domain) {
    Invoke-Guest $Machine {
        param($Domain)
        $computer = Get-CimInstance Win32_ComputerSystem; $system = Get-CimInstance Win32_OperatingSystem
        "$($computer.Name): $($system.Caption) $($system.Version), domain $($computer.Domain), role $($computer.DomainRole)"
        if ($Domain -and $computer.Domain -ne $Domain) { throw "It is not in the domain $Domain." }
        if (Test-Path C:\Unattend.xml) { throw 'The answer file of the setup is still there. The password of the administrator is in it.' }
    } $Domain
}

<# What this computer has, to compare it later. #>
function Get-Traces {
    # Windows gets these from the internet when a program needs one, and also shows them among the others.
    $ofWindows = (Get-ChildItem Cert:\LocalMachine\AuthRoot).Thumbprint
    [ordered]@{
        Machines     = @(Get-VM | ForEach-Object Name)
        Switches     = @(Get-VMSwitch | ForEach-Object Name)
        NAT          = @(Get-NetNat | ForEach-Object { "$($_.Name) $($_.InternalIPInterfaceAddressPrefix)" })
        Disks        = @(Get-ChildItem C:\, D:\ -Directory | Where-Object Name -like '*AutomatedLab*' | Get-ChildItem -Recurse -File | ForEach-Object { "$($_.FullName) ($([math]::Round($_.Length / 1GB, 1)) GB)" })
        Definitions  = @(Get-ChildItem "$env:ProgramData\AutomatedLab\Labs" -Directory -ErrorAction SilentlyContinue | ForEach-Object Name)
        'Hosts file' = @(Get-Content "$env:SystemRoot\System32\drivers\etc\hosts" | Where-Object { $_ -match '\S' -and $_ -notmatch '^\s*#' -or $_ -match 'lab' })
        Certificates = @(foreach ($store in 'LocalMachine\Root', 'LocalMachine\CA', 'LocalMachine\TrustedPublisher', 'LocalMachine\TrustedPeople', 'CurrentUser\Root', 'CurrentUser\TrustedPublisher') { Get-ChildItem "Cert:\$store" | Where-Object Thumbprint -NotIn $ofWindows | ForEach-Object { "$store $($_.Subject), issued by $($_.Issuer)" } })
        Processes    = @(Get-Process powershell, LabManager -ErrorAction SilentlyContinue | ForEach-Object { "$($_.ProcessName) $($_.Id)" })
    }
}

<# Says what is new since then and what is gone, and stops when some of it is from the lab. #>
function Show-NewTraces($Before) {
    $now = Get-Traces
    $ofLab = foreach ($kind in $now.Keys) {
        $new = @($now[$kind] | Where-Object { $Before[$kind] -notcontains $_ })
        $gone = @($Before[$kind] | Where-Object { $now[$kind] -notcontains $_ })
        Write-Host "${kind}: $($new.Count) new, $($gone.Count) gone"
        $new | Select-Object -First 25 | ForEach-Object { Write-Host "  + $_" }
        $gone | Select-Object -First 25 | ForEach-Object { Write-Host "  - $_" }
        $new | Where-Object { $_ -match '\blab\d|LabNet' }
    }
    if ($ofLab) { throw "The lab has left something: $($ofLab -join ', ')." }
}

# ---- The way of a user ----

<# The app as everybody gets it: the MSI, installed for all users. #>
function Install-App {
    tools/build-installer.ps1 -WithoutSignature *> "$results\installer.log"
    $msi = Get-ChildItem artifacts -Filter *.msi
    $code = (Start-Process msiexec.exe -ArgumentList '/i', "`"$($msi.FullName)`"", '/qn', '/l*', "`"$results\msi.log`"" -Wait -PassThru).ExitCode
    if ($code -ne 0) { throw "The installation ended with code $code." }
    "$($msi.Name), $([int] ($msi.Length / 1MB)) MB, installed: $((Get-ChildItem "$env:ProgramFiles\Lab Manager" -Recurse -File).Count) files"
}

function Use-Fix([string] $Name, [int] $Minutes) {
    Open-Page 'Capabilities'
    Press-Element (Find-Element Button $Name -Seconds 180)
    Approve $Name $Minutes
}

function New-LabNetwork([string] $Name) {
    Open-Page 'Networks'
    Press-Element (Find-Element Button 'New network' -Seconds 90)
    Set-Field 'Name' $Name | Out-Null
    Start-Sleep -Seconds 1
    Save-Desktop 'new-network'
    Press-Element (Find-Element Button 'Review')
    Approve "Network $Name" 5
    Get-VMSwitch $Name | Format-Table Name, SwitchType
    Get-NetIPAddress -InterfaceAlias "vEthernet ($Name)" -AddressFamily IPv4 | Format-Table IPAddress, PrefixLength
    Get-NetNat | Format-Table Name, InternalIPInterfaceAddressPrefix
}

<# The machines in the builder. #>
function Get-Cards { Get-Elements Button | Where-Object { $_.Current.Name -match ' CPU .* GB' } }

<# Adds machines to the lab in the builder. A role goes to the one that was added last, because that is selected. #>
function Add-Parts([string[]] $Titles) {
    Wait-For { (Find-Element Edit 'Find a system or role').Current.IsEnabled } 'The page does not come to an end with reading the lab.' 90 | Out-Null
    foreach ($title in $Titles) {
        Set-Field 'Find a system or role' $title | Out-Null
        Press-Element (Find-Element Button $title)
        Start-Sleep -Seconds 1
    }
    Set-Field 'Find a system or role' '' | Out-Null
}

<# Builds a lab in the builder and deploys it. #>
function Deploy-Lab([string] $Name, [string] $Network, [string[]] $Parts, [int] $Minutes, [scriptblock] $Meanwhile) {
    Open-Page 'New lab'
    # The page looks into every new ISO first.
    Find-Element Text 'Windows Server 20*' -Seconds 300 | Out-Null
    Press-Element (Find-Element Button $Network)
    Add-Parts $Parts
    Set-Field 'Name of the lab' $Name | Out-Null
    Set-Field 'Password of the administrator' $password | Out-Null

    Start-Sleep -Seconds 5 # until it knows the networks of this computer
    Save-Desktop 'builder'

    $deploy = Find-Element Button 'Deploy'
    if (-not $deploy.Current.IsEnabled) { throw "The builder does not accept the lab: $((Get-Elements Text | Where-Object { $_.Current.Name -like "$Name-*:*" } | ForEach-Object { $_.Current.Name }) -join ' ')" }
    Press-Element $deploy
    Find-Element Text, StatusBar 'What happens', 'The plan could not be built*' -Seconds 180 | Out-Null
    Save-Desktop "Deploy $Name"
    Press-Element (Find-Element Button 'Apply')
    Start-Sleep -Seconds 20
    Save-Desktop 'deploying'
    if ($Meanwhile) { & $Meanwhile }
    Wait-AppJob "Deploy $Name" $Minutes | Format-List
    if (-not (Get-VM -Name "$Name-*" -ErrorAction SilentlyContinue)) { throw 'The job says that it has deployed the lab, and there is no machine.' }
}

function Remove-AppLab([string] $Name) {
    Open-Page 'Labs'
    Use-Menu 'Remove lab'
    (Get-Pattern (Find-Element Edit $Name, '') Value).SetValue($Name) # the field has no heading
    Start-Sleep -Seconds 1
    Save-Desktop 'remove-lab'
    Confirm-Question
    Wait-AppJob "Remove $Name" 20
}

<# Says whether the features of its roles are installed in a machine. #>
function Test-Features([string] $Machine, [string[]] $Names) {
    $missing = Invoke-Guest $Machine { $args | Where-Object { -not (Get-WindowsFeature $_).Installed } } $Names
    if ($missing) { throw "Not installed in $($Machine): $($missing -join ', ')" }
    "Installed in $($Machine): $($Names -join ', ')"
}

<# When Windows installed the roles in a machine or failed, and when it started. The clock is that of the machine. #>
function Show-Setup([string] $Machine) {
    Invoke-Guest $Machine {
        Get-WinEvent -FilterHashtable @{ LogName = 'Setup' }, @{ LogName = 'System'; ProviderName = 'EventLog'; Id = 6005, 6006 } -ErrorAction SilentlyContinue |
            Where-Object { $_.LogName -eq 'System' -or $_.Message -match 'update (RemoteAccess|IIS-WebServerRole|CoreFileServer) ' } | Sort-Object TimeCreated |
            ForEach-Object { '{0:HH:mm:ss} {1} {2}' -f $_.TimeCreated, $_.Id, "$($_.Message)".Split("`n")[0].Trim() }
    }
}

<# Says whether a machine reaches the internet by name. #>
function Test-Internet([string] $Machine) {
    Invoke-Guest $Machine {
        Get-NetIPConfiguration | Format-List InterfaceAlias, @{ n = 'Address'; e = { $_.IPv4Address.IPAddress } }, @{ n = 'Gateway'; e = { $_.IPv4DefaultGateway.NextHop } }, @{ n = 'DNS'; e = { $_.DNSServer.ServerAddresses -join ', ' } } | Out-String
        for ($try = 1; $try -le 6; $try++) {
            try { return "The internet answers: $((Invoke-WebRequest http://www.msftconnecttest.com/connecttest.txt -UseBasicParsing -TimeoutSec 20).Content)" }
            catch { $problem = $_ }
            Start-Sleep -Seconds 5
        }
        throw "The internet does not answer: $problem"
    }
}

# ---- Drag and drop ----

Add-Type -Namespace Native -Name Mouse -MemberDefinition '[DllImport("user32.dll")] public static extern void mouse_event(uint flags, int x, int y, uint data, System.UIntPtr extra);'

<# Moves the mouse to a place, and presses (2) or releases (4) its button there. The app does not notice a pointer that is only put somewhere. #>
function Send-Mouse([double[]] $To, [int] $Button = 0) {
    [Native.Mouse]::mouse_event(0x8001 -bor $Button, $To[0] * 65535 / ($width - 1), $To[1] * 65535 / ($height - 1), 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 20
}

function Invoke-Drag([double[]] $From, [double[]] $To) {
    Send-Mouse $From
    Start-Sleep -Milliseconds 300
    Send-Mouse $From 2
    for ($i = 1; $i -le 40; $i++) { Send-Mouse @(($From[0] + ($To[0] - $From[0]) * $i / 40), ($From[1] + ($To[1] - $From[1]) * $i / 40)) }
    Start-Sleep -Milliseconds 300
    Save-Desktop 'dragging'
    Send-Mouse $To 4
    Start-Sleep -Seconds 1
}

<# The middle of something, as soon as it stands still. #>
function Get-Center($Element) {
    $last = ''
    for ($i = 0; $i -lt 40; $i++) {
        $box = $Element.Current.BoundingRectangle
        if (-not $box.IsEmpty -and "$box" -eq $last) { return ($box.X + $box.Width / 2), ($box.Y + $box.Height / 2) }
        $last = "$box"
        Start-Sleep -Milliseconds 250
    }
    throw "'$($Element.Current.Name)' is not on the screen."
}

<# Drags a machine from the palette into the network of a new lab, and a role to that machine. #>
function Test-Drag {
    Open-Page 'New lab'
    Find-Element Text 'Windows Server 20*' -Seconds 300 | Out-Null
    Press-Element (Find-Element Button 'New network')
    Start-Sleep -Seconds 10 # until the page has read everything

    $x, $y = Get-Center @(Get-Elements Text | Where-Object { $_.Current.Name -eq 'LabNet' })[0] # in the picture, before the pane
    Invoke-Drag (Get-Center (Find-Element Text 'Member server')) @($x, ($y + 25))
    $made = @(Get-Cards)
    if ($made.Count -ne 1) { throw "After the first drag, the lab has $($made.Count) machines." }

    Set-Field 'Find a system or role' 'Routing' | Out-Null
    Start-Sleep -Seconds 1
    Invoke-Drag (Get-Center (Find-Element Text 'Routing and Remote Access')) (Get-Center @(Get-Cards)[0])
    Save-Desktop 'dragged'
    if (@(Get-Cards).Count -ne 1 -or -not (Get-Elements Text | Where-Object { $_.Current.Name -eq 'Router' })) { throw 'After the second drag, the machine does not have the role.' }
    'A machine and a role can be dragged.'
}
# ---- What is checked ----

$isGood = $true
try {
    Set-DisplayResolution -Width $width -Height $height -Force
    New-Item $download -ItemType Directory -Force | Out-Null
    $iso = Join-Path $download 'windows-server.iso'
    $loading = Start-Process curl.exe -ArgumentList '--fail', '--location', '--retry', '3', '--silent', '--show-error', '--output', $iso, "`"$windows`"" -PassThru -NoNewWindow
    $null = $loading.Handle # keeps the exit code

    Step 'Build and install the app' { Install-App } -IsNeeded
    $atFirst = Get-Traces
    Step 'Start the app' { Open-App; Start-Sleep -Seconds 10; Save-Desktop 'home' } -IsNeeded
    Step 'Install AutomatedLab' {
        Use-Fix 'Install AutomatedLab' 15
        Get-ChildItem "$env:ProgramFiles\WindowsPowerShell\Modules\AutomatedLab" | ForEach-Object { "AutomatedLab $($_.Name)" }
    } -IsNeeded
    Step 'Let it connect to machines' { Use-Fix 'Let AutomatedLab connect to machines' 5 } -IsNeeded
    Step 'Create LabSources' { Use-Fix 'Create the lab sources folder' 20 } -IsNeeded
    Step 'Put the ISO there' {
        $loading.WaitForExit()
        if ($loading.ExitCode -ne 0) { throw "Windows could not be downloaded (code $($loading.ExitCode))." }
        $folder = Get-ChildItem C:\, D:\ -Directory -Filter LabSources | Select-Object -First 1
        Copy-Item $iso (Join-Path $folder.FullName 'ISOs')
        Remove-Item $iso
        Get-ChildItem (Join-Path $folder.FullName 'ISOs') | Format-Table Name, Length
    } -IsNeeded

    switch ($Scenario) {
        'Domain' {
            Step 'Network with NAT' { New-LabNetwork 'lab-net' } -IsNeeded
            Step 'Deploy the lab' {
                Deploy-Lab 'lab1' 'lab-net' 'Domain controller', 'Member server' 120 { Step 'Drag and drop while the job runs' { Test-Drag } }
            } -IsNeeded
            Step 'Look at the lab' {
                Open-Page 'Labs'
                Save-Desktop 'labs'
                Get-VM | Format-Table Name, State, Heartbeat, Uptime, MemoryAssigned
                foreach ($machine in Get-VM) {
                    Wait-Guest $machine.Name
                    Show-Machine $machine.Name 'lab1.local'
                }
            }
            Step 'The names that a machine in a domain knows' {
                foreach ($machine in (Get-VM).Name) {
                    foreach ($name in 'Administrator', '.\Administrator', "$machine\Administrator", 'lab1.local\Administrator', 'LAB1\Administrator') {
                        $answer = try { Invoke-Command -VMName $machine -Credential ([pscredential]::new($name, $account.Password)) -ScriptBlock { whoami.exe } } catch { "$_" }
                        "${machine}, ${name}: $answer"
                    }
                }
            }
            $server = (Get-VM | Where-Object Name -notlike '*DC*' | Select-Object -First 1).Name
            Step 'The internet from a machine' { Test-Internet $server }
            Step 'Certificates that this computer trusts' {
                $new = @((Get-Traces).Certificates | Where-Object { $atFirst.Certificates -notcontains $_ })
                "$($new.Count) are new."
                if ($ofLab = $new -match '\blab1') { throw "This computer trusts a certificate of the lab: $($ofLab -join ', ')" }
            }
            Step 'Live tests with running machines' {
                $env:LABMANAGER_LIVE_GUESTS = 1
                .github/scripts/build.ps1 -Tests HyperV -Named Guest
                if ($LASTEXITCODE -ne 0) { throw 'They failed. The annotation says how.' }
            }
            Step 'A command in a machine' {
                Open-Page 'Guest access'
                (Get-Pattern (Find-Element ListItem "$server,*" -Seconds 60) SelectionItem).Select()
                (Get-Pattern (Find-Element ListItem, TabItem 'Account') SelectionItem).Select()
                Press-Element (Find-Element Button 'Take from the lab definition')
                (Get-Pattern (Find-Element ListItem, TabItem 'Script') SelectionItem).Select()
                Set-Field 'Script' 'whoami; Get-Service W32Time | Select-Object Name, Status; "2 + 2 = $(2 + 2)"' | Out-Null
                Press-Element (Find-Element Button 'Run in the guest')
                $output = Wait-For {
                    $text = (Get-Pattern (Find-Element Edit 'Output') Value).Current.Value
                    if ($text -match '2 \+ 2 = 4') { return $text }
                    if ($failure = Get-Elements Text | Where-Object { $_.Current.Name -like '*does not accept*' } | Select-Object -First 1) { throw $failure.Current.Name }
                } 'The script did not end.' 90
                Save-Desktop 'guest-script'
                $output
            }
            Step 'SSH' {
                (Get-Pattern (Find-Element ListItem, TabItem 'SSH and console') SelectionItem).Select()
                Press-Element (Find-Element Button 'Turn on SSH')
                # The one on the page has dots at its end.
                Press-Element (Wait-For { Get-Elements Button | Where-Object { $_.Current.Name -ceq 'Turn on SSH' } | Select-Object -First 1 } 'Nothing asks whether to turn it on.')
                Wait-For { Get-Elements Text, StatusBar | Where-Object { $_.Current.Name -like 'SSH is on in*' -or $_.Current.Name -like 'SSH was not turned on*' } | Select-Object -First 1 } 'SSH did not come to an end.' 900 | Out-Null
                Save-Desktop 'ssh'
                (Get-Pattern (Find-Element Edit 'Output') Value).Current.Value
                $address = Invoke-Guest $server { (Get-NetIPAddress -AddressFamily IPv4 | Where-Object PrefixOrigin -ne 'WellKnown' | Select-Object -First 1).IPAddress }
                $folder = "$env:ProgramData\LabManager\ssh"
                ssh.exe -i "$folder\labmanager_ed25519" -o "UserKnownHostsFile=$folder\known_hosts" -o StrictHostKeyChecking=yes -o BatchMode=yes "Administrator@$address" 'hostname'
                if ($LASTEXITCODE -ne 0) { throw "ssh ended with code $LASTEXITCODE." }
            }
            Step 'Stop the lab' {
                Open-Page 'Labs'
                Press-Element (Find-Element Button 'Stop')
                Wait-AppJob 'Stop lab1' 15
                Get-VM | Format-Table Name, State
                if (Get-VM | Where-Object State -ne 'Off') { throw 'Not every machine is off.' }
            }
            Step 'Start the lab' {
                Open-Page 'Labs'
                Press-Element (Find-Element Button 'Start' -Seconds 60)
                Wait-AppJob 'Start lab1' 20
                Get-VM | Format-Table Name, State, Heartbeat
                if (Get-VM | Where-Object State -ne 'Running') { throw 'Not every machine runs.' }
            }
            Step 'Checkpoint' {
                Open-Page 'Labs'
                Use-Menu 'Create checkpoint'
                Set-Field 'Checkpoint name' 'before' | Out-Null
                Confirm-Question
                Wait-AppJob 'Checkpoint of lab1' 15
                Get-VMSnapshot -VMName * | Format-Table VMName, Name, SnapshotType
                Invoke-Guest $server { New-Item C:\later.txt | Out-Null }

                Open-Page 'Labs'
                Use-Menu 'Restore checkpoint'
                Set-Field 'Checkpoint name' 'before' | Out-Null
                Confirm-Question
                Wait-AppJob 'Restore the checkpoint of lab1' 15
                Get-VM | Format-Table Name, State
                Get-VM | Where-Object State -ne 'Running' | Start-VM
                Wait-Guest $server
                if (Invoke-Guest $server { Test-Path C:\later.txt }) { throw 'What was made after the checkpoint is still there.' }
                'What was made after the checkpoint is gone.'
            }
            Step 'Add a machine' {
                Open-Page 'Labs'
                Use-Menu 'Modify'
                Find-Element Text 'Windows Server 20*' -Seconds 120 | Out-Null
                Add-Parts 'Member server', 'Routing and Remote Access'
                Save-Desktop 'modify-add'
                Press-Element (Find-Element Button 'Review changes')
                Approve 'Add a machine to lab1' 60 | Format-List
                Get-VM | Format-Table Name, State
                $script:added = (Get-VM | Where-Object { $_.Name -notlike '*DC*' -and $_.Name -ne $server }).Name
                Wait-Guest $added
                Show-Machine $added 'lab1.local'
                Test-Internet $added
                Test-Features $added 'Routing'
                if (Invoke-Guest $added { (Get-LocalUser Administrator).PasswordExpires }) { throw 'The password of its administrator expires.' }
            }
            # Windows can take a role back when something disturbs it after the restart. AutomatedLab does not notice.
            Step 'A role that is gone again' {
                Invoke-Guest $added { "Without the role: $((Uninstall-WindowsFeature RemoteAccess -WarningAction SilentlyContinue).ExitCode)"; shutdown.exe /r /t 5 }
                Start-Sleep -Seconds 180 # nothing here either may disturb it now
                Wait-Guest $added
                if (Invoke-Guest $added { (Get-WindowsFeature Routing).Installed }) { throw 'It is still there.' }

                Invoke-JobScript 'Look for the role' 40 "`$null = Import-Lab -Name lab1 -NoValidation -NoDisplay; Assert-RoleFeatures -Machines '$added'" | Format-List
                Test-Features $added 'Routing'
                Invoke-Guest $added { if ((Get-Service RemoteAccess).Status -ne 'Running') { throw 'The role is there, and does not run.' } }
            }
            Step 'How Windows installed its role' { Show-Setup $added }
            Step 'Change a machine' {
                Stop-VM $added
                Open-Page 'Labs'
                Use-Menu 'Modify'
                Press-Element (Find-Element Button "$added,*" -Seconds 60)
                Set-Field 'Memory (GB)*' '3' | Out-Null
                Start-Sleep -Seconds 1
                Press-Element (Find-Element Button 'Review changes')
                Approve 'Change a machine of lab1' 15 | Format-List
                Get-VM $added | Format-Table Name, State, @{ n = 'MB'; e = { $_.MemoryStartup / 1MB } }
                if ((Get-VM $added).MemoryStartup -ne 3GB) { throw 'It has not the memory that was wanted.' }
            }
            Step 'Remove a machine' {
                Open-Page 'Labs'
                Use-Menu 'Modify'
                Press-Element (Find-Element Button "$added,*" -Seconds 60)
                Press-Element (Find-Element Button 'Remove from the lab')
                Start-Sleep -Seconds 1
                Press-Element (Find-Element Button 'Review changes')
                Approve 'Remove a machine of lab1' 15 'lab1' | Format-List
                if (Get-VM $added -ErrorAction SilentlyContinue) { throw 'It is still there.' }
            }
            Step 'Remove the lab' { Remove-AppLab 'lab1' }
        }
        'OldIso' {
            # On a switch that AutomatedLab makes and removes. The other lab has one that was there before.
            Step 'Deploy the lab' { Deploy-Lab 'lab2' 'New network' 'Member server' 60; Get-VMSwitch | Format-Table Name, SwitchType } -IsNeeded
            $server = (Get-VM | Select-Object -First 1).Name
            Step 'Look at the machine' { Wait-Guest $server; Show-Machine $server }
            Step 'Remove the lab' { Remove-AppLab 'lab2' }
        }
        'Roles' {
            Step 'Network with NAT' { New-LabNetwork 'lab-net' } -IsNeeded
            Step 'Deploy the lab' { Deploy-Lab 'lab3' 'lab-net' 'Member server', 'Routing and Remote Access', 'Web Server (IIS)', 'File Server' 90 } -IsNeeded
            $server = (Get-VM | Select-Object -First 1).Name
            Step 'Look at the machine' { Wait-Guest $server; Show-Machine $server; Test-Internet $server }
            Step 'The roles' { Test-Features $server 'Routing', 'Web-Server', 'FS-FileServer' }
            Step 'How Windows installed the roles' { Show-Setup $server }
            Step 'Remove the lab' { Remove-AppLab 'lab3' }
        }
    }

    Step 'What is left' { Show-NewTraces $atFirst }
    Step 'What Capabilities says' {
        Open-Page 'Capabilities'
        Start-Sleep -Seconds 20
        Save-Desktop 'capabilities'
        Get-Contents | Set-Content "$results\capabilities.txt"
    }
    Step 'What Cleanup finds' {
        Open-Page 'Cleanup'
        Start-Sleep -Seconds 40
        Save-Desktop 'cleanup'
        Get-Contents | Set-Content "$results\cleanup.txt"
        Get-Elements CheckBox | ForEach-Object { "found: $($_.Current.Name)" }
    }
}
catch {
    Write-Host "Stopped: $($_.Exception.Message)"
    if ($failed.Count -eq 0) { $failed.Add("$_") }
}
finally {
    Copy-Item "$env:ProgramFiles\Lab Manager\*.log", "$env:ProgramData\LabManager\*.log" $results -ErrorAction SilentlyContinue
}

function Write-Annotation([string] $Kind, [string[]] $Lines) { Write-Host ("::${Kind}::" + ($Lines -join "`n").Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A')) }
Write-Annotation notice (@("$Scenario, $([int] $clock.Elapsed.TotalMinutes) minutes") + $report)
if ($failed.Count -gt 0) {
    Write-Annotation error $failed
    exit 1
}
