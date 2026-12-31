<#
.SYNOPSIS
  Checks the built app from outside: that settings of other programs do not count, and that the licenses are in it.
.DESCRIPTION
  The app runs as administrator, and every program of the user can set variables for it and start it. This does both and
  looks at how the app ends. It needs administrator rights, like the app, and changes nothing on the computer: the app
  ends before it opens a window.

  GitHub runs it after the build of the solution.
.EXAMPLE
  tools/verify-app.ps1 -Folder artifacts/publish
#>
param(
    # The folder with the app. Without it, the newest build that is not the one with sample data.
    [string] $Folder
)
$ErrorActionPreference = 'Stop'

if (-not $Folder) {
    $app = Get-ChildItem (Join-Path $PSScriptRoot '..\src\LabManager.App\bin') -Recurse -Filter LabManager.exe |
        Where-Object FullName -NotLike '*\Sample\*' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $app) { throw 'There is no build of the app.' }
    $Folder = $app.DirectoryName
}

$failed = 0

<# The check returns what is wrong, or nothing. #>
function Test-App([string] $What, [scriptblock] $Check) {
    $problem = try { & $Check } catch { "$_" }
    if ($problem) { $script:failed++ }
    if ($problem) { "failed: $What`: $problem" } else { "passed: $What" }
}

function Start-App([string[]] $Arguments, [hashtable] $Variables = @{}) {
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $Folder 'LabManager.exe'))
    $start.UseShellExecute = $false
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    foreach ($name in $Variables.Keys) { $start.Environment[$name] = $Variables[$name] }

    $process = [Diagnostics.Process]::Start($start)
    $text = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(60000)) { $process.Kill($true); throw 'The app did not end.' }
    [pscustomobject]@{ Code = $process.ExitCode; Text = $text.Result.Trim() }
}

Test-App '.NET loads no startup hook' {
    # It would end the app before its first line, because this file does not exist. With 2 the app itself refuses the arguments.
    $end = Start-App '--apply-plan' @{ DOTNET_STARTUP_HOOKS = 'C:\Elsewhere\hook.dll' }
    if ($end.Code -ne 2) { "the app ended with $($end.Code). $($end.Text)" }
}

Test-App 'a plan job takes no other state folder' {
    $other = Join-Path ([IO.Path]::GetTempPath()) "labmanager-$([guid]::NewGuid())"
    New-Item -ItemType Directory $other | Out-Null
    try {
        $end = Start-App '--apply-plan', "$([guid]::NewGuid())", '--request', "$other\Requests\request.json", '--state', $other
        $written = @(Get-ChildItem $other).Name
        if ($end.Code -ne 2 -or $written) { "the app ended with $($end.Code) and wrote '$written'. $($end.Text)" }
    }
    finally { Remove-Item $other -Recurse }
}

Test-App 'the map takes its browser from no variable' {
    # The app also removes the variable. This asks the library itself, which reads settings of the user in the registry too.
    $loader = Get-ChildItem $Folder -Recurse -Filter WebView2Loader.dll | Select-Object -First 1
    $type = Add-Type -PassThru -Namespace LabManager -Name WebView2 -MemberDefinition @"
        [DllImport(@"$($loader.FullName)", CharSet = CharSet.Unicode)]
        public static extern int GetAvailableCoreWebView2BrowserVersionString(string folder, out string version);
"@
    $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = 'C:\Elsewhere'
    $version = $null
    $result = $type::GetAvailableCoreWebView2BrowserVersionString([NullString]::Value, [ref] $version)
    $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = $null
    if ($result -ne 0 -or -not $version) { 'it found no browser ({0:x8}), so it looked in the folder of the variable' -f $result }
}

Test-App 'the licenses are there' {
    $text = Get-Content (Join-Path $Folder 'Licenses\Microsoft.Web.WebView2.txt') -Raw
    if ($text -notmatch 'Redistribution and use in source and binary forms') { 'the one of WebView2 has another text' }
    $null = Get-Item (Join-Path $Folder 'Licenses\THIRD-PARTY-NOTICES.md')
}

exit [int] ($failed -gt 0)