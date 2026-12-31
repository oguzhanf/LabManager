<#
.SYNOPSIS
  Does with the installer what a user does: installs Lab Manager, uses it, and uninstalls it again.
.DESCRIPTION
  It changes the machine, so it refuses to run on any other computer than one of GitHub. 'build.ps1 -Installer' has to
  run before it. The pictures go to the folder 'pictures'.
.EXAMPLE
  .github/scripts/try-installer.ps1 -OnNewComputer
.EXAMPLE
  .github/scripts/try-installer.ps1 -BuildOthers
  .github/scripts/try-installer.ps1 -OverOldVersion
#>
[CmdletBinding()]
param(
    # Installs it by hand, on a computer that never had Lab Manager, and lets the app install AutomatedLab.
    [Parameter(ParameterSetName = 'New', Mandatory)] [switch] $OnNewComputer,

    # Builds version 0.1.0 from its tag, and packs this one again with the number of a later release.
    [Parameter(ParameterSetName = 'Build', Mandatory)] [switch] $BuildOthers,

    # Installs version 0.1.0 and uses it, then this version over it, then the later one over that.
    [Parameter(ParameterSetName = 'Over', Mandatory)] [switch] $OverOldVersion
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This script installs and uninstalls Lab Manager. It only runs on a machine of GitHub.' }

Set-Location (Split-Path (Split-Path $PSScriptRoot))
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
Add-Type -Namespace LabManager -Name User32 -MemberDefinition @'
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr window, uint message, IntPtr first, IntPtr second);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
'@

$installer = (Get-Item artifacts/LabManager-*.msi | Select-Object -First 1).FullName
$version = [IO.Path]::GetFileNameWithoutExtension($installer) -replace '^LabManager-'
$later = "$(([version] $version).Major).$(([version] $version).Minor + 1).0"
$others = 'artifacts-others'

$program = "$env:ProgramFiles\Lab Manager"
$state = "$env:ProgramData\LabManager"
$log = "$state\labmanager-diagnostics.log"
$startMenu = "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Lab Manager.lnk"
$ofUser = "$state\Users\$([Security.Principal.WindowsIdentity]::GetCurrent().User.Value)"

# ---- Steps ----

$report = [Collections.Generic.List[string]]::new()
$failed = 0

<# The action throws when something is wrong. What it returns is for the log. #>
function Step([string] $What, [scriptblock] $Action) {
    Write-Host "::group::$What"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        & $Action | Out-Host
        $report.Add("passed: $What ($([int] $clock.Elapsed.TotalSeconds) s)")
    }
    catch {
        $script:failed++
        $report.Add("FAILED: $What. $_")
        Write-Host "$_ $($_.InvocationInfo.PositionMessage)"
        try { Save-Picture "failed-$failed"; Show-Windows } catch { Write-Host "$_" }
    }
    Write-Host '::endgroup::'
    Write-Host $report[-1]
}

function Complete-Report {
    $text = ($report -join "`n").Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A')
    Write-Host "::$($failed ? 'error' : 'notice')::$text"
    exit [int] ($failed -gt 0)
}

function Wait-For([string] $What, [int] $Seconds, [scriptblock] $Find) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ($true) {
        $found = & $Find
        if ($found) { return $found }
        if ((Get-Date) -gt $deadline) { throw "After $Seconds seconds there is no $What." }
        Start-Sleep -Milliseconds 500
    }
}

# ---- Windows and what is in them ----

$element = [System.Windows.Automation.AutomationElement]

function Get-Windows { $element::RootElement.FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition) }

function Get-Window([string] $Name) { Get-Windows | Where-Object { $_.Current.Name -eq $Name } | Select-Object -First 1 }

<# The first with this name, which can have a * in it. Nothing when there is none. #>
function Find-Ui($In, [string] $Type, [string] $Name) {
    $isType = [System.Windows.Automation.PropertyCondition]::new($element::ControlTypeProperty, [System.Windows.Automation.ControlType]::$Type)
    foreach ($window in $In | Where-Object { $_ }) {
        $found = $window.FindAll('Descendants', $isType) | Where-Object { $_.Current.Name -like $Name } | Select-Object -First 1
        if ($found) { return $found }
    }
}

<# The same without knowing what it is. #>
function Find-Any($In, [string] $Name) {
    $In.FindFirst('Descendants', [System.Windows.Automation.PropertyCondition]::new($element::NameProperty, $Name))
}

<# Clicks something in the window of Windows Installer. UI Automation sees its controls, but not that they are buttons. #>
function Use-Setup([string] $Name, [int] $Seconds = 60) {
    $control = Wait-For "'$Name' in the installer" $Seconds { Get-Window 'Lab Manager Setup' | Where-Object { $_ } | ForEach-Object { Find-Any $_ $Name } | Where-Object { $_.Current.IsEnabled } }
    $null = [LabManager.User32]::SetForegroundWindow((Get-Window 'Lab Manager Setup').Current.NativeWindowHandle)
    Start-Sleep -Seconds 1
    Save-Picture "installer-$($Name.Split(' ')[-1].ToLower())"
    $null = [LabManager.User32]::PostMessageW($control.Current.NativeWindowHandle, 0x00F5, 0, 0) # BM_CLICK
}

filter Use-Ui {
    $found = $null
    foreach ($pattern in 'Invoke', 'Toggle', 'SelectionItem', 'ExpandCollapse') {
        if (-not $_.TryGetCurrentPattern(([type] "System.Windows.Automation.${pattern}Pattern")::Pattern, [ref] $found)) { continue }
        switch ($pattern) { Invoke { $found.Invoke() } Toggle { $found.Toggle() } SelectionItem { $found.Select() } ExpandCollapse { $found.Expand() } }
        Start-Sleep -Seconds 1
        return
    }
    throw "'$($_.Current.Name)' cannot be used."
}

function Save-Picture([string] $Name) {
    $screen = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [Drawing.Bitmap]::new($screen.Width, $screen.Height)
    $canvas = [Drawing.Graphics]::FromImage($picture)
    $canvas.CopyFromScreen($screen.Location, [Drawing.Point]::Empty, $screen.Size)
    $picture.Save((Join-Path (New-Item pictures -ItemType Directory -Force) "$($PSCmdlet.ParameterSetName.ToLower())-$Name.png"))
    $canvas.Dispose(); $picture.Dispose()
}

<# For the log, when something was not found. #>
function Show-Windows {
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    foreach ($window in Get-Windows) {
        Write-Host "Window '$($window.Current.Name)' ($($window.Current.ClassName))"
        if ($window.Current.Name -notmatch 'Lab Manager' -and $window.Current.ClassName -ne 'ApplicationFrameWindow') { continue }

        $waiting = [Collections.Stack]::new(@($window))
        $shown = 0
        while ($waiting.Count -and $shown -lt 250) {
            $one = $waiting.Pop()
            if ($one.Current.Name) { $shown++; Write-Host "  $($one.Current.ControlType.ProgrammaticName -replace 'ControlType\.') '$($one.Current.Name)' $($one.Current.IsEnabled ? '' : '(off)')" }
            $child = $walker.GetLastChild($one)
            while ($child) { $waiting.Push($child); $child = $walker.GetPreviousSibling($child) }
        }
    }
}

# ---- Installing ----

<# Without any question. A code other than 0 can also say that Windows wants to restart. #>
function Invoke-Installer([string[]] $Arguments) {
    $file = Join-Path $env:RUNNER_TEMP 'installer.log'
    $process = Start-Process msiexec.exe -ArgumentList ($Arguments + '/qn', '/norestart', '/l*v', "`"$file`"") -PassThru -Wait
    if ($process.ExitCode -eq 0) { return }

    Get-Content $file | Select-String 'Return value 3|Error |in use|RestartManager' -Context 3, 1 | Select-Object -Last 8 | Out-Host
    throw "The installer ended with $($process.ExitCode)."
}

function Get-Installed {
    Get-ChildItem HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall | Get-ItemProperty | Where-Object DisplayName -EQ 'Lab Manager'
}

function Test-Installed([string] $Expected) {
    $entries = @(Get-Installed)
    if ($entries.Count -ne 1 -or $entries[0].DisplayVersion -ne $Expected) { throw "Windows shows '$($entries.DisplayVersion -join "' and '")' as installed instead of $Expected." }
    if (-not (Test-Path $startMenu)) { throw 'There is no entry in the Start menu.' }
    "$($entries[0].DisplayName) $Expected of $($entries[0].Publisher), $([int] ($entries[0].EstimatedSize / 1KB)) MB. The program itself has $((Get-Item "$program\LabManager.exe").VersionInfo.ProductVersion)."
}

function Get-ProgramFiles { Get-ChildItem $program -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($program.Length + 1) } }

<# Where programs usually leave something. #>
function Get-Places {
    foreach ($folder in 'C:\', $env:ProgramFiles, "$env:ProgramFiles\WindowsPowerShell\Modules", $env:ProgramData, $env:LOCALAPPDATA, $env:APPDATA, (Split-Path $startMenu)) {
        (Get-ChildItem $folder -Force -ErrorAction SilentlyContinue).FullName
    }
    foreach ($key in 'HKLM:\SOFTWARE', 'HKCU:\SOFTWARE') { (Get-ChildItem $key).Name }
}

function Uninstall-App([string[]] $Before) {
    Step 'uninstall it' {
        Invoke-Installer '/x', (Get-Installed).PSChildName
        if (Get-Installed) { throw 'Windows still shows it as installed.' }
        foreach ($rest in $program, $startMenu, 'HKLM:\SOFTWARE\LabManager') {
            if (Test-Path $rest) { throw "$rest is still there: $((Get-ChildItem $rest -Recurse -Force).Name -join ', ')" }
        }
    }

    Step 'nothing of it goes on running' {
        Wait-For 'end of its processes' 40 {
            -not (Get-CimInstance Win32_Process | Where-Object { "$($_.CommandLine)" -like "*$program*" -or "$($_.CommandLine)" -like "*$state*" })
        }
    }

    $report.Add('It leaves:')
    foreach ($place in Get-Places | Where-Object { $_ -notin $Before }) {
        $files = @(if ($place -notlike 'HKEY*') { Get-ChildItem $place -Recurse -File -Force -ErrorAction SilentlyContinue })
        $report.Add("  $place" + ($files ? " ($($files.Count) files, $([math]::Ceiling(($files | Measure-Object Length -Sum).Sum / 1KB)) KB)" : ''))
    }
    Write-Host 'In the state folder:'
    Get-ChildItem $state -Recurse -File -Force | ForEach-Object { Write-Host "  $($_.FullName.Substring($state.Length + 1)) $($_.Length)" }
}

# ---- Using the app ----

<# From the Start menu. Returns the window, as large as the screen. #>
function Open-App([switch] $OldVersion) {
    # The Start menu starts version 0.1.0 in its own folder. There it takes its libraries for those of Windows, and cannot
    # load AutomatedLab.
    if ($OldVersion) { Start-Process "$program\LabManager.exe" -WorkingDirectory C:\ } else { Start-Process $startMenu }
    $script:app = Wait-For 'window of the app' 90 { Get-Process LabManager -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -NE 0 | Select-Object -First 1 }
    $window = $element::FromHandle($app.MainWindowHandle)
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState('Maximized')
    Start-Sleep -Seconds 10
    $window
}

function Open-Page($Window, [string] $Name) {
    Wait-For "page '$Name' in the menu" 10 { Find-Ui $Window ListItem $Name } | Use-Ui
    Start-Sleep -Seconds 4
}

function Close-App {
    $null = $app.CloseMainWindow()
    if (-not $app.WaitForExit(30000)) { throw 'The app does not end when its window is closed.' }
}

<# What the worker has written about itself. Nothing before it has loaded AutomatedLab. #>
function Read-Worker { try { Get-Content "$state\worker.lock" -Raw -ErrorAction Stop | ConvertFrom-Json } catch { } }

<# What the app has said about itself, and that it has written only where it should. #>
function Test-Traces([string[]] $Files) {
    Get-Content $log
    $wrong = Get-Content $log | Where-Object { $_ -notlike '*AutomatedLab is not installed*' } |
        Select-String 'exception|cannot secure|worker did not start' | Select-Object -First 1
    if ($wrong) { throw "Its log has: $($wrong.Line)" }

    $new = @(Get-ProgramFiles | Where-Object { $_ -notin $Files })
    if ($new) { throw "It wrote into its own folder: $($new -join ', ')" }
}

switch ($PSCmdlet.ParameterSetName) {
    'New' {
        Set-DisplayResolution -Width 1920 -Height 1080 -Force
        $before = Get-Places

        Step 'install it by hand' {
            # Browsers leave this mark on what they download. Explorer opens the file, as after a double click.
            Set-Content $installer -Stream Zone.Identifier -Value '[ZoneTransfer]', 'ZoneId=3'
            Start-Process explorer.exe -ArgumentList "`"$installer`""

            # Windows does not know who made it. Its window has no name.
            $more = Wait-For 'warning of Windows' 120 { Get-Windows | Where-Object { $_.Current.ClassName -eq 'ApplicationFrameWindow' } | ForEach-Object { Find-Any $_ 'More info' } }
            Save-Picture 'warning'
            $more | Use-Ui
            $run = Wait-For 'button to run it all the same' 20 { Get-Windows | Where-Object { $_.Current.ClassName -eq 'ApplicationFrameWindow' } | ForEach-Object { Find-Any $_ 'Run anyway' } }
            Save-Picture 'warning-more'
            $run | Use-Ui

            Use-Setup 'I accept the terms in the License Agreement'
            Use-Setup 'Install'
            Use-Setup 'Finish' 300
            Start-Sleep -Seconds 3
            if (Get-Window 'Lab Manager Setup') { throw 'The installer does not close.' }
        }
        Step 'Windows shows it as installed' { Test-Installed $version }

        $files = Get-ProgramFiles
        $script:window = $null
        Step 'open it from the Start menu' {
            $script:window = Open-App
            Save-Picture 'home'
        }
        Step 'the map draws' {
            Open-Page $window 'Map'
            Wait-For 'drawn map' 60 { Select-String -Path $log -Pattern 'layout engine ready' -Quiet }
            Start-Sleep -Seconds 5
            Save-Picture 'map'
        }
        Step 'the map uses no browser that belongs to the user' {
            $client = 'Microsoft\EdgeUpdate\ClientState\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
            $ofAll, $ofThisUser = "HKLM:\SOFTWARE\WOW6432Node\$client", "HKCU:\SOFTWARE\$client"
            $folder = (Get-ItemProperty $ofAll).EBWebView
            $null = New-Item $ofThisUser -Force
            Set-ItemProperty $ofThisUser EBWebView $folder
            Remove-ItemProperty $ofAll EBWebView
            try {
                Open-Page $window 'Home'
                Open-Page $window 'Map'
                Wait-For 'simple map' 30 { Select-String -Path $log -Pattern 'not installed for all users' -Quiet }
                Start-Sleep -Seconds 3
                Save-Picture 'map-without-browser'
            }
            finally {
                Set-ItemProperty $ofAll EBWebView $folder
                Remove-Item $ofThisUser -Recurse
            }
        }
        Step 'Capabilities offers AutomatedLab, and the app installs it' {
            Open-Page $window 'Capabilities'
            $offer = Wait-For "button 'Install AutomatedLab'" 120 { Find-Ui $window Button 'Install AutomatedLab' }
            Save-Picture 'capabilities'
            $offer | Use-Ui
            $apply = Wait-For 'review that can be applied' 120 { Find-Ui $window Button 'Apply' | Where-Object { $_.Current.IsEnabled } }
            Save-Picture 'review'
            $apply | Use-Ui
            Start-Sleep -Seconds 5
            Save-Picture 'installing-automatedlab'
            Wait-For 'worker with AutomatedLab' 600 { Test-Path "$state\worker.lock" }
            Start-Sleep -Seconds 15
            Save-Picture 'capabilities-afterwards'
        }
        Step 'it gets a module for a lab job, as for the web client of Remote Desktop' {
            $folder = Join-Path $env:RUNNER_TEMP 'saved modules'
            $answer = & "$program\LabManager.exe" --modules RDWebClientManagement $folder | Out-String
            $answer
            $module = ($answer | ConvertFrom-Json).modules
            if (-not (Test-Path "$folder\$($module.name)\$($module.version)\$($module.name).psd1")) { throw 'It is not in the folder.' }
        }
        Step 'close it, and look at what it wrote' {
            Close-App
            Test-Traces $files
        }

        Uninstall-App $before
        Complete-Report
    }

    'Build' {
        # The script of today, because the one of then makes a key for signing. The app gets its own key of then.
        $old = Join-Path (Split-Path (Get-Location)) 'LabManager-v0.1.0'
        git fetch --quiet --depth 1 origin refs/tags/v0.1.0:refs/tags/v0.1.0
        git worktree add --quiet --detach $old v0.1.0
        if ($LASTEXITCODE -ne 0) { throw 'Version 0.1.0 is not in the repository.' }
        Copy-Item tools/build-installer.ps1 $old/tools -Force
        & $old/tools/build-installer.ps1 -WithoutSignature

        $folder = (New-Item $others -ItemType Directory -Force).FullName
        Copy-Item $old/artifacts/LabManager-0.1.0.msi $folder

        dotnet build installer/LabManager.Installer.wixproj -c Release --no-incremental "-p:Version=$later" "-p:AppPublishDir=$PWD\artifacts\publish\" "-p:OutputPath=$folder\"
        if ($LASTEXITCODE -ne 0) { throw "Version $later could not be packed ($LASTEXITCODE)." }
        Get-ChildItem $folder -Recurse -Filter *.msi | Format-Table FullName, Length
    }

    'Over' {
        Set-DisplayResolution -Width 1920 -Height 1080 -Force
        $old, $next = foreach ($name in "LabManager-0.1.0.msi", "LabManager-$later.msi") { (Get-ChildItem $others -Recurse -Filter $name | Select-Object -First 1).FullName }

        # As if the first trial had not been here. Version 0.1.0 cannot start its worker without lab sources.
        if (Test-Path $state) { Remove-Item $state -Recurse -Force }
        $null = New-Item C:\LabSources -ItemType Directory -Force
        if (-not (Test-Path "$env:ProgramFiles\WindowsPowerShell\Modules\AutomatedLab")) {
            powershell.exe -NoProfile -Command "`$ProgressPreference = 'SilentlyContinue'; Install-Module AutomatedLab -Scope AllUsers -AllowClobber -SkipPublisherCheck -Force"
        }

        $before = Get-Places
        $ofOldVersion = Join-Path $env:LOCALAPPDATA 'LabManager'
        $chat = 'Which labs do I have?'
        $password = "Aa1!$([guid]::NewGuid())"
        $server = 'http://127.0.0.1:8231' # nobody answers there

        Step 'install version 0.1.0' {
            Invoke-Installer '/i', "`"$old`""
            Test-Installed '0.1.0'
        }
        Step 'use version 0.1.0' {
            # There is no model to talk to, so the chat is a file as this version writes it.
            $null = New-Item "$ofOldVersion\Assistant" -ItemType Directory -Force
            $id = [guid]::NewGuid().ToString('N')
            @{
                id = $id; title = $chat; created = '2026-12-05T10:00:00+00:00'; updated = '2026-12-05T10:01:00+00:00'
                messages = @(@{ role = 'user'; content = $chat }, @{ role = 'assistant'; content = 'There is no lab on this computer yet.' })
            } | ConvertTo-Json -Depth 4 | Set-Content "$ofOldVersion\Assistant\$id.json"

            @{ SetupUrl = "$server/setup"; OverrideBaseUrl = ''; OverrideModel = ''; EnableThinking = $false } |
                ConvertTo-Json | Set-Content "$ofOldVersion\assistant-settings.json"

            # There is no guest either, so this is the account for every machine as this version saves it.
            $null = cmdkey.exe /generic:LabManager:guest:default /user:Administrator "/pass:$password"

            $window = Open-App -OldVersion
            Save-Picture 'old-overview'
            Open-Page $window 'Settings'
            Wait-For 'setting for updates' 10 { Find-Ui $window Button 'Automatically install Lab Manager updates*' } | Use-Ui
            Save-Picture 'old-settings'
            $script:oldWorker = Wait-For 'worker of version 0.1.0' 120 { (Read-Worker).pid }
            Close-App
            Get-ChildItem $ofOldVersion -Recurse -File | ForEach-Object { "$($_.FullName): $(Get-Content $_ -Raw)" }
            if ((Get-Content "$ofOldVersion\app-update-settings.json" -Raw | ConvertFrom-Json).AutoInstall) { throw 'It did not save the setting.' }
        }

        Step "install $version over it" {
            Invoke-Installer '/i', "`"$installer`""
            Test-Installed $version
        }
        $files = Get-ChildItem artifacts/publish -Recurse -File | ForEach-Object { $_.FullName.Substring((Get-Item artifacts/publish).FullName.Length + 1) }

        $script:window = $null
        Step 'open it, and it starts a worker of its own with AutomatedLab' {
            $script:window = Open-App
            Wait-For 'worker of this version' 180 { (Read-Worker).pipeName -like "LabManager.Worker.$version.*" }
            if (Get-Process -Id $oldWorker -ErrorAction SilentlyContinue) { throw 'The worker of version 0.1.0 still runs.' }
            Save-Picture 'home'
        }
        Step 'it still has the setting and the chat' {
            Open-Page $window 'Settings'
            $setting = Wait-For 'setting for updates' 10 { Find-Ui $window Button 'Install updates of Lab Manager by itself*' }
            Save-Picture 'settings'
            if ($setting.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne 'Off') { throw 'It installs updates by itself again.' }

            Open-Page $window 'Assistant'
            Wait-For 'button for the history' 10 { Find-Ui $window Button 'History' } | Use-Ui
            # A menu can be a window of its own.
            $entry = Wait-For 'chat in the history' 10 { Find-Ui (Get-Windows | Where-Object { $_.Current.ProcessId -eq $app.Id }) MenuItem "$chat*" }
            Save-Picture 'history'
            $entry | Use-Ui
            $null = Wait-For 'text of the chat' 10 { Find-Ui $window Text $chat }
            Save-Picture 'chat'
        }
        Step 'it asks before it uses the model server of version 0.1.0' {
            $settings = "$ofUser\assistant-settings.json"
            $null = Wait-For "question that names $server" 10 { Find-Ui $window Text "*$server*" }
            if (Test-Path $settings) { throw 'It uses the server before there is an answer.' }
            Save-Picture 'question'

            Find-Ui $window Button 'Use it' | Use-Ui
            $null = Wait-For 'setting with the server' 10 { (Test-Path $settings) -and (Get-Content $settings -Raw).Contains("$server/setup") }
            if (Get-ChildItem "$ofUser\Offered" -File) { throw 'It would ask again.' }
            Save-Picture 'question-answered'
        }
        Step 'the account for guests has left the Credential Manager' {
            if (cmdkey.exe /list | Select-String 'LabManager:guest' -Quiet) { throw 'It is still there.' }
            $saved = [Security.Cryptography.ProtectedData]::Unprotect(
                [IO.File]::ReadAllBytes("$ofUser\guest-accounts.dpapi"), [Text.Encoding]::UTF8.GetBytes('Lab Manager guest accounts'), 'CurrentUser')
            if (-not [Text.Encoding]::UTF8.GetString($saved).Contains($password)) { throw 'The app has not taken it over.' }
        }
        Step 'close it, and look at what it wrote' {
            Close-App
            Test-Traces $files
        }
        Step "a later release ($later) replaces it" {
            Invoke-Installer '/i', "`"$next`""
            Test-Installed $later
        }

        Uninstall-App $before
        Complete-Report
    }
}
