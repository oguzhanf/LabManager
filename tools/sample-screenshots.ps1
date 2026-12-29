<#
.SYNOPSIS
  Saves screenshots of the app with sample data, one PNG for each page and theme.
.DESCRIPTION
  Builds src/LabManager.App with -p:SampleData=true and starts it once for each picture. That build shows
  made-up labs, needs no administrator rights and cannot change this machine. The window is read directly, so
  it may be covered by other windows, but the desktop must be unlocked.

  A page is given by its tag (FeaturePage.Tag). Add a parameter after a colon: "LabDetail:lab1".
.EXAMPLE
  tools/sample-screenshots.ps1 -Pages Overview, Labs, LabDetail:lab1 -OutDir artifacts/screenshots
.EXAMPLE
  tools/sample-screenshots.ps1 -Pages Jobs -Themes Dark -NoBuild
#>
param(
    [Parameter(Mandatory)] [string[]] $Pages,
    [ValidateSet('Light', 'Dark')] [string[]] $Themes = @('Light', 'Dark'),
    [string] $OutDir = 'artifacts/screenshots',
    [int] $Width = 1500,
    [int] $Height = 960,
    # The map page starts a browser engine, which takes a few seconds.
    [int] $SettleSeconds = 6,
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

Add-Type -AssemblyName System.Drawing
if (-not ('LabManagerShot' -as [type])) {
    # Two assemblies, because System.Drawing is split differently in Windows PowerShell and PowerShell 7.
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class LabManagerShot
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr target, uint flags);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);
}
'@
}

function Save-Window([IntPtr] $window, [string] $path) {
    $outer = New-Object LabManagerShot+Rect
    $visible = New-Object LabManagerShot+Rect
    [void][LabManagerShot]::GetWindowRect($window, [ref] $outer)

    # DWMWA_EXTENDED_FRAME_BOUNDS: without the invisible borders that Windows adds for resizing.
    [void][LabManagerShot]::DwmGetWindowAttribute($window, 9, [ref] $visible, 16)

    $full = New-Object System.Drawing.Bitmap(($outer.Right - $outer.Left), ($outer.Bottom - $outer.Top))
    $graphics = [System.Drawing.Graphics]::FromImage($full)
    $target = $graphics.GetHdc()
    try {
        # PW_RENDERFULLCONTENT: also what the GPU composes, which is all of a WinUI window.
        if (-not [LabManagerShot]::PrintWindow($window, $target, 2)) { throw 'The window could not be read.' }
    }
    finally { $graphics.ReleaseHdc($target); $graphics.Dispose() }

    $crop = New-Object System.Drawing.Rectangle(
        ($visible.Left - $outer.Left), ($visible.Top - $outer.Top),
        ($visible.Right - $visible.Left), ($visible.Bottom - $visible.Top))
    $picture = $full.Clone($crop, $full.PixelFormat)
    $picture.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $picture.Dispose()
    $full.Dispose()
}

New-Item -ItemType Directory -Force $OutDir | Out-Null

# Per-monitor aware, so sizes are real pixels.
[void][LabManagerShot]::SetThreadDpiAwarenessContext([IntPtr](-4))

foreach ($page in $Pages) {
    $tag, $parameter = $page -split ':', 2

    foreach ($theme in $Themes) {
        $arguments = @('--page', $tag, '--theme', $theme)
        if ($parameter) { $arguments += @('--param', $parameter) }

        $process = Start-Process $exe.FullName -ArgumentList $arguments -PassThru
        try {
            $deadline = (Get-Date).AddSeconds(30)
            while ($process.MainWindowHandle -eq 0) {
                if ($process.HasExited) { throw "The app exited with code $($process.ExitCode). See labmanager-diagnostics.log in the user folder of the sample data." }
                if ((Get-Date) -gt $deadline) { throw 'The app did not open a window.' }
                Start-Sleep -Milliseconds 200
                $process.Refresh()
            }

            $window = $process.MainWindowHandle
            $scale = [LabManagerShot]::GetDpiForWindow($window) / 96
            # SWP_NOZORDER | SWP_NOACTIVATE: neither raised nor focused.
            [void][LabManagerShot]::SetWindowPos($window, [IntPtr]::Zero, 40, 40, $Width * $scale, $Height * $scale, 0x14)
            Start-Sleep -Seconds $SettleSeconds

            $name = ($page -replace '[^A-Za-z0-9]+', '-').ToLowerInvariant()
            $file = Join-Path $OutDir "$name-$($theme.ToLowerInvariant()).png"
            Save-Window $window $file
            $file
        }
        finally {
            if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force; $process.WaitForExit() }
        }
    }
}
