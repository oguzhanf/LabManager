<#
.SYNOPSIS
  Saves screenshots of the app with sample data, one PNG for each page and theme.
.DESCRIPTION
  Builds src/LabManager.App with -p:SampleData=true and starts it once for each picture. That build shows
  made-up labs, needs no administrator rights and cannot change this machine. The app draws the picture
  itself, so this also works while the desktop is locked or a remote session is disconnected. Its window opens
  out of sight and does not take the focus, so you can go on working.

  A page is given by its tag (FeaturePage.Tag). Add a parameter after a colon: "LabDetail:lab1".
  Every area is at Manage. -Levels shows how the pages look at another access level.
.EXAMPLE
  tools/sample-screenshots.ps1 -Pages Home, Labs, LabDetail:lab1 -OutDir artifacts/screenshots
.EXAMPLE
  tools/sample-screenshots.ps1 -Pages Gallery, Gallery:review -Themes Dark -NoBuild
.EXAMPLE
  tools/sample-screenshots.ps1 -Pages Labs, Cleanup -Levels Labs=View, Cleanup=View
#>
param(
    [Parameter(Mandatory)] [string[]] $Pages,
    [ValidateSet('Light', 'Dark')] [string[]] $Themes = @('Light', 'Dark'),
    [string] $OutDir = 'artifacts/screenshots',
    [int] $Width = 1500,
    [int] $Height = 960,
    # The map page starts a browser engine, which takes a few seconds. Use more on a busy computer: a picture taken
    # too early shows animations halfway.
    [int] $SettleSeconds = 5,
    [string[]] $Levels,
    [switch] $NoBuild
)
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src\LabManager.App\LabManager.App.csproj'
$OutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)

if (-not $NoBuild) {
    dotnet build $project -p:SampleData=true -v quiet -clp:NoSummary -clp:ErrorsOnly
    if ($LASTEXITCODE -ne 0) { throw "The sample build failed ($LASTEXITCODE)." }
}

$exe = Get-ChildItem (Join-Path $root 'src\LabManager.App\bin\Sample') -Recurse -Filter LabManager.exe |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $exe) { throw 'There is no sample build. Run without -NoBuild.' }

# Each checkout has its own sample folder, so that several can take pictures at the same time.
$hash = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($root))
$instance = [BitConverter]::ToString($hash, 0, 2) -replace '-'

# See SampleData/SampleScreenshots.cs: the app saves a picture to the path in this file, then deletes the file.
$userFolder = Join-Path ([Environment]::GetFolderPath('CommonDocuments')) "LabManager.Sample-$instance\User"
$request = Join-Path $userFolder 'screenshot.txt'

function Wait-Until([scriptblock] $Condition, [string] $Otherwise) {
    $deadline = (Get-Date).AddSeconds(90)
    while (-not (& $Condition)) {
        if ($process.HasExited) { throw "The app exited with code $($process.ExitCode). See $userFolder\labmanager-diagnostics.log." }
        if ((Get-Date) -gt $deadline) { throw $Otherwise }
        Start-Sleep -Milliseconds 200
        $process.Refresh()
    }
}

New-Item -ItemType Directory -Force $OutDir | Out-Null

foreach ($page in $Pages) {
    $tag, $parameter = $page -split ':', 2

    foreach ($theme in $Themes) {
        $arguments = @('--page', $tag, '--theme', $theme, '--size', "${Width}x$Height", '--instance', $instance, '--background', $PID)
        if ($Levels) { $arguments += @('--levels', ($Levels -join ',')) }
        if ($parameter) { $arguments += @('--param', $parameter) }

        $name = ($page -replace '[^A-Za-z0-9]+', '-').ToLowerInvariant()
        $file = Join-Path $OutDir "$name-$($theme.ToLowerInvariant()).png"
        Remove-Item $file -ErrorAction SilentlyContinue

        $process = Start-Process $exe.FullName -ArgumentList $arguments -PassThru
        try {
            Wait-Until { $process.MainWindowHandle -ne 0 } 'The app did not open a window.'
            Start-Sleep -Seconds $SettleSeconds

            Set-Content $request $file -NoNewline
            Wait-Until { -not (Test-Path $request) } 'The app did not answer.'
            if (-not (Test-Path $file)) { throw "The picture was not saved. See $userFolder\labmanager-diagnostics.log." }
            $file
        }
        finally {
            if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force; $process.WaitForExit() }
        }
    }
}
