<#
.SYNOPSIS
  Builds, tests and takes pictures on GitHub, and says in annotations how it went.
.DESCRIPTION
  'gh run view' shows the annotations of a run and nothing else of its log. GitHub keeps only ten of a kind for each
  step, so a project gets a single one, with everything that failed in it.
.EXAMPLE
  .github/scripts/build.ps1 -Build src/LabManager.App -SampleData
.EXAMPLE
  .github/scripts/build.ps1 -Tests Core, HyperV
#>
[CmdletBinding()]
param(
    [Parameter(ParameterSetName = 'Build', Mandatory)] [string] $Build,
    [Parameter(ParameterSetName = 'Build')] [switch] $SampleData,

    # Test projects by the middle of their names, such as Core for LabManager.Core.Tests. They run side by side, and each
    # one runs whatever happens to the others.
    [Parameter(ParameterSetName = 'Test', Mandatory)] [string[]] $Tests,

    # Only the tests with this in their name.
    [Parameter(ParameterSetName = 'Test')] [string] $Named,

    # A script for Node or PowerShell that ends with another code than 0 when something is wrong.
    [Parameter(ParameterSetName = 'Check', Mandatory)] [string] $Check,

    # A commit message with [pictures] in it, [pictures Home LabDetail:lab1] for these pages only, or
    # [pictures Labs Labs=View] for a page at another access level.
    [Parameter(ParameterSetName = 'Pictures', Mandatory)] [string] $PicturesFor,

    # A commit message with [forms] in it, [forms rule nat] for these forms only, or [forms rule Dark] for dark pictures.
    [Parameter(ParameterSetName = 'Forms', Mandatory)] [string] $FormsFor,

    # Builds an installer for trying it out. It is no release: no installed copy takes it as an update.
    [Parameter(ParameterSetName = 'Installer', Mandatory)] [switch] $Installer
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

$root = Split-Path (Split-Path $PSScriptRoot)
Set-Location $root

# GitHub cuts the rest of an annotation.
$longest = 4000

function Write-Annotation([string] $Kind, [string[]] $Lines) {
    $text = Limit ($Lines -join "`n") $longest
    Write-Host ("::${Kind}::" + $text.Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A'))
}

function Limit([string] $Text, [int] $Length) {
    if ($Text.Length -gt $Length) { $Text.Substring(0, $Length) + '…' } else { $Text }
}

<# Says how to get the pictures in a folder. #>
function Show-Pictures([string] $Of, [string] $Folder = 'pictures') {
    Write-Annotation notice "$(@(Get-ChildItem $Folder -Filter *.png -ErrorAction SilentlyContinue).Count) pictures of $Of. To get them: gh run download $env:GITHUB_RUN_ID -n pictures -D artifacts/pictures"
}

<# Says whether it worked. #>
function Invoke-Build([string] $What, [string[]] $Options) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    dotnet restore $What -v quiet @Options | Tee-Object -Variable output | Out-Host
    $restored = [int] $clock.Elapsed.TotalSeconds
    if ($LASTEXITCODE -eq 0) { dotnet build $What --no-restore -v quiet -clp:NoSummary @Options | Tee-Object -Variable output | Out-Host }
    Write-Host "Packages: $restored s. Build: $([int] $clock.Elapsed.TotalSeconds - $restored) s."
    if ($LASTEXITCODE -eq 0) { return $true }

    # Every project that needs a broken one repeats its errors.
    $errors = @($output | Where-Object { $_ -match '\berror\b' } |
        ForEach-Object { $_.Trim().Replace("$root\", '') -replace '\s*\[[^\]]+proj[^\]]*\]$' } | Select-Object -Unique)
    if (-not $errors) { $errors = @($output | Select-Object -Last 20) }
    Write-Annotation error (@("$What does not compile") + ($errors | Select-Object -First 20 | ForEach-Object { Limit $_ 500 }))
    $false
}

<# Says whether every test passed. #>
function Show-Results([string] $Name, [string] $File, [int] $ExitCode, [string[]] $Output) {
    if (-not (Test-Path $File)) {
        Write-Annotation error (@("${Name}: the tests did not run (code $ExitCode)") + ($Output | Select-Object -Last 20))
        return $false
    }

    $run = ([xml] (Get-Content $File -Raw)).TestRun
    $counts = $run.ResultSummary.Counters
    $seconds = ([datetime] $run.Times.finish - [datetime] $run.Times.start).TotalSeconds
    $summary = "${Name}: $($counts.passed) passed, $($counts.failed) failed, $($counts.total - $counts.executed) skipped, $([int] $seconds) s"

    $results = @($run.Results.UnitTestResult)
    Write-Host 'The slowest:'
    $results | Where-Object duration | Sort-Object { [timespan] $_.duration } -Descending | Select-Object -First 8 |
        ForEach-Object { Write-Host ('{0,7:n1} s  {1}' -f ([timespan] $_.duration).TotalSeconds, $_.testName) }

    $failed = @($results | Where-Object outcome -eq 'Failed')
    if ($ExitCode -eq 0 -and -not $failed) {
        Write-Annotation notice $summary
        return $true
    }

    # As many with their messages as fit, and of the others at least the names.
    $lines = @($summary)
    $alsoFailed = @()
    foreach ($test in $failed) {
        $info = $test.Output.ErrorInfo
        $at = "$($info.StackTrace)" -split '\r?\n' | Where-Object { $_ -match ':line \d+' } | Select-Object -First 1
        $details = '', "FAILED $($test.testName)", (Limit "$($info.Message)".Trim() 700), "$at".Trim().Replace("$root\", '')
        if (($lines + $details -join "`n").Length -lt $longest * 0.75) { $lines += $details } else { $alsoFailed += $test.testName }
    }
    if ($alsoFailed) { $lines += '', "ALSO FAILED ($($alsoFailed.Count)): $($alsoFailed -join ', ')" }

    # The test process ended early, for example.
    if (-not $failed) { $lines += "The run failed (code $ExitCode)."; $lines += $run.ResultSummary.RunInfos.RunInfo.Text }
    Write-Annotation error $lines
    $false
}

switch ($PSCmdlet.ParameterSetName) {
    'Build' {
        $options = if ($SampleData) { '-p:SampleData=true' }
        if (-not (Invoke-Build $Build $options)) { exit 1 }
    }

    'Test' {
        $names = @(Get-ChildItem tests -Directory -Name | Where-Object {
            $name = $_ -replace '^LabManager\.|\.Tests$'
            @($Tests | Where-Object { $name -like $_ }).Count -gt 0
        })
        if (-not $names) { throw "There is no test project named $($Tests -join ', ')." }

        # A solution of only these: they do not need the app, which takes longest to build.
        $projects = foreach ($name in $names) { "<Project Path='tests/$name/$name.csproj' />" }
        "<Solution>$projects</Solution>" | Set-Content Tests.slnx
        $isGood = Invoke-Build Tests.slnx

        $runs = $names | ForEach-Object -ThrottleLimit $names.Count -Parallel {
            # A job can run several of the tests of a project one after the other.
            $file = Join-Path $using:root "TestResults\$_$(if ($using:Named) { ".$using:Named" }).trx"
            $only = if ($using:Named) { '--filter', "FullyQualifiedName~$using:Named" }
            $output = dotnet test (Join-Path $using:root "tests\$_") --no-build -v quiet --logger "trx;LogFileName=$file" @only 2>&1 | ForEach-Object { "$_" }
            @{ Name = $_; File = $file; ExitCode = $LASTEXITCODE; Output = $output }
        }
        foreach ($run in $runs | Sort-Object { $_.Name }) {
            Write-Host "::group::$($run.Name)"
            $run.Output | Out-Host
            $isGood = (Show-Results $run.Name $run.File $run.ExitCode $run.Output) -and $isGood
            Write-Host '::endgroup::'
        }
        if (-not $isGood) { exit 1 }
    }

    'Check' {
        $program, $options = if ($Check -like '*.ps1') { 'pwsh', '-NoProfile', '-File' } else { 'node' }
        & $program @options $Check 2>&1 | Tee-Object -Variable output | Out-Host
        if ($LASTEXITCODE -ne 0) {
            Write-Annotation error (@("$Check failed") + ($output | ForEach-Object { "$_" } | Select-Object -Last 30))
            exit 1
        }
        Write-Annotation notice "${Check}: passed"
    }

    'Pictures' {
        $words = if ($PicturesFor -match '\[pictures([^\]]*)\]') { $Matches[1] -split '[\s,]+' | Where-Object { $_ -match '\w' } }
        $levels = @($words | Where-Object { $_ -like '*=*' })
        $pages = @($words | Where-Object { $_ -notlike '*=*' })
        if (-not $pages) {
            $pages = 'Home', 'Map', 'Labs', 'LabDetail:lab1', 'LabDetail:azlab1', 'Machines', 'Networks', 'AddressPlan', 'NetworkHealth',
                'Links', 'NewLab', 'Jobs', 'Guest', 'LabSources', 'Cleanup', 'Assistant', 'Capabilities', 'Settings'
        }

        # Windows does not make a window larger than the screen, and that of the runner is small.
        Set-DisplayResolution -Width 1920 -Height 1080 -Force
        # The first start of a page with a map takes longest here.
        tools/sample-screenshots.ps1 -Pages $pages -Levels $levels -OutDir pictures -NoBuild -SettleSeconds 8
        Show-Pictures (($pages + $levels) -join ', ')
    }

    'Forms' {
        $words = @(if ($FormsFor -match '\[forms([^\]]*)\]') { $Matches[1] -split '[\s,]+' | Where-Object { $_ -match '\w' } })
        $themes = @($words | Where-Object { $_ -in 'Light', 'Dark' })
        $forms = @($words | Where-Object { $_ -notin 'Light', 'Dark' })
        $isGood = $true

        Set-DisplayResolution -Width 1920 -Height 1080 -Force
        try {
            tools/sample-forms.ps1 -Forms $forms -Themes ($themes ? $themes : 'Light') -OutDir pictures/forms -NoBuild
        }
        catch {
            Write-Annotation error "$_"
            $isGood = $false
        }
        Show-Pictures ($forms ? "the forms $($forms -join ', ')" : 'all forms') pictures/forms
        if (-not $isGood) { exit 1 }
    }

    'Installer' {
        # Each run has a number of its own. With it, the version is above the last release, and below the next one when
        # that gets another second number. So Windows installs each over the one before.
        $last = [version] (Select-Xml '//Version' Directory.Build.props).Node.InnerText
        $version = "$($last.Major).$($last.Minor).$env:GITHUB_RUN_NUMBER"
        tools/build-installer.ps1 -WithoutSignature -Version $version

        $file = Get-Item "artifacts/LabManager-$version.msi"
        Write-Annotation notice "$($file.Name), $([int] ($file.Length / 1MB)) MB. To get it: gh run download $env:GITHUB_RUN_ID -n $($file.Name)"
    }
}
