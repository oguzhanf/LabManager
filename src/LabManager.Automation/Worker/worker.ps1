<#
.SYNOPSIS
    Lab Manager's AutomatedLab worker and job runner.

.DESCRIPTION
    AutomatedLab is a Windows PowerShell 5.1 module, so it cannot be hosted inside
    the .NET 10 UI process. This script is that host. It runs in two modes:

    Serve (-PipeName)
        The warm worker. Imports AutomatedLab once and serves QUICK commands over a
        named pipe as newline-delimited JSON. Import-Module AutomatedLab costs 7-8
        seconds, so one worker is started at app launch and kept warm.

    Job (-RunJob <jobId> -RequestFile <path>)
        A detached, single-purpose process for one LONG command (deploying a lab,
        removing one ...). It reads its request, writes
        %ProgramData%\LabManager\Jobs\<jobId>.ndjson, and exits. The job log is the
        source of truth: the app follows it, and finds it again after a restart.
        Long commands never run in the warm worker, so they cannot block it and a
        worker restart cannot kill them.

    Secrets (the installation password) travel only in the request file, which lives
    in an Administrators/SYSTEM-only directory and is deleted as soon as it is read.
    They are never written to the job log or placed on a command line.

.PARAMETER PipeName
    Named pipe to listen on (serve mode).

.PARAMETER RunJob
    Job id (a GUID) to run (job mode).

.PARAMETER RequestFile
    Path to the job's request file (job mode).

.PARAMETER StateDirectory
    Where the lock file, job logs and request files live.

.NOTES
    Must run under Windows PowerShell 5.1, elevated.
#>
[CmdletBinding(DefaultParameterSetName = 'Serve')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Serve')]
    [string]$PipeName,

    [Parameter(Mandatory, ParameterSetName = 'Job')]
    [string]$RunJob,

    [Parameter(Mandatory, ParameterSetName = 'Job')]
    [string]$RequestFile,

    [string]$StateDirectory = (Join-Path $env:ProgramData 'LabManager')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # nobody sees a bar here, and drawing one makes downloads many times slower

function Get-UntrustedModuleFolders {
    <#
    .SYNOPSIS
        The folders where PowerShell looks for modules, apart from those of Windows and Program Files.
    .DESCRIPTION
        There should be none: the app sets the folders (ModuleFolders.cs), and the processes that AutomatedLab starts
        get them from this one. But Windows PowerShell adds the user's Documents folder when it takes the setting for its
        own default, and every program of the user can put a module there. Uses no command that comes from a module.
    #>
    $trusted = @("$PSHOME\Modules", "$([Environment]::GetFolderPath('ProgramFiles'))\WindowsPowerShell\Modules")
    $env:PSModulePath -split ';' | Where-Object { $_ -and $trusted -notcontains $_ }
}

# First of all, before a command loads a module.
if (Get-UntrustedModuleFolders) { exit 3 }   # WorkerHost.UntrustedModuleFolders

function Assert-SecureStateRoot {
    <#
    .SYNOPSIS
        Refuses to run unless the state directory is safe to trust.
    .DESCRIPTION
        An ordinary user can pre-create a folder under %ProgramData% and own it, then
        swap its subfolders under an elevated process. The app secures the directory
        before starting this script; this is the same check from the other side. It is
        never "fixed" here by taking over a directory someone else owns.
    #>
    $trusted = @('S-1-5-32-544', 'S-1-5-18')   # Administrators, SYSTEM

    if (-not (Test-Path -LiteralPath $StateDirectory)) {
        $security = New-StateSecurity -Directory
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $StateDirectory) -Force
        $info = New-Object System.IO.DirectoryInfo($StateDirectory)
        $info.Create($security)
    }

    $item = Get-Item -LiteralPath $StateDirectory -Force
    if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
        throw "Refusing to use '$StateDirectory': it is a junction or symbolic link."
    }

    # .NET directly: Get-Acl needs the Security module, which may not autoload.
    $owner = $item.GetAccessControl([System.Security.AccessControl.AccessControlSections]::Owner).GetOwner(
        [System.Security.Principal.SecurityIdentifier]).Value
    if ($trusted -notcontains $owner) {
        throw "Refusing to use '$StateDirectory': it is owned by $owner, not Administrators or SYSTEM."
    }
}

function New-StateSecurity {
    <#
    .SYNOPSIS
        Owner Administrators and a protected SYSTEM + Administrators DACL. Passed at creation, so an
        object is never owned by the elevated user's own SID (a non-elevated process of that user
        could re-secure it).
    #>
    param([switch]$Directory)

    $admins = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $system = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')
    $security = if ($Directory) { New-Object System.Security.AccessControl.DirectorySecurity }
                else { New-Object System.Security.AccessControl.FileSecurity }
    $security.SetOwner($admins)
    $security.SetAccessRuleProtection($true, $false)
    $inherit = if ($Directory) { 'ContainerInherit, ObjectInherit' } else { 'None' }
    foreach ($sid in @($admins, $system)) {
        $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
            $sid, 'FullControl', $inherit, 'None', 'Allow')))
    }
    $security
}

function New-StateFileStream {
    <#
    .SYNOPSIS
        Creates a new file (CreateNew) owned by Administrators and returns its write stream.
    #>
    param([string]$Path, [System.IO.FileShare]$Share = 'None')

    New-Object System.IO.FileStream($Path, [System.IO.FileMode]::CreateNew,
        [System.Security.AccessControl.FileSystemRights]'WriteData, AppendData',
        $Share, 4096, [System.IO.FileOptions]::None, (New-StateSecurity))
}

function Assert-TrustedPath {
    <#
    .SYNOPSIS
        Refuses a path that is a link or is not owned by Administrators or SYSTEM.
    #>
    param([string]$Path, [switch]$Directory)

    $item = Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
        throw "Refusing to use '$Path': it is a junction or symbolic link."
    }
    $owner = $item.GetAccessControl([System.Security.AccessControl.AccessControlSections]::Owner).GetOwner(
        [System.Security.Principal.SecurityIdentifier]).Value
    if (@('S-1-5-32-544', 'S-1-5-18') -notcontains $owner) {
        throw "Refusing to use '$Path': it is owned by $owner, not Administrators or SYSTEM."
    }
}

function Use-StateSubdirectory {
    <#
    .SYNOPSIS
        Returns a state subfolder (Jobs, Requests, Scripts) after checking it is a real,
        trusted folder. Created folders inherit the secured root's ACL.
    #>
    param([string]$Name)

    $path = Join-Path $StateDirectory $Name
    if (-not (Test-Path -LiteralPath $path)) { (New-Object System.IO.DirectoryInfo($path)).Create((New-StateSecurity -Directory)) }
    Assert-TrustedPath -Path $path -Directory
    $path
}

function Write-NewFile {
    <#
    .SYNOPSIS
        Writes a file with CreateNew semantics, so a pre-planted file or link is never
        written through. An existing trusted regular file is deleted first.
    #>
    param([string]$Path, [string]$Text)

    if (Test-Path -LiteralPath $Path) {
        Assert-TrustedPath -Path $Path
        Remove-Item -LiteralPath $Path -Force
    }
    $stream = New-StateFileStream -Path $Path
    try {
        $writer = New-Object System.IO.StreamWriter($stream, (New-Object System.Text.UTF8Encoding $false))
        $writer.Write($Text)
        $writer.Dispose()
    }
    finally { $stream.Dispose() }
}

Assert-SecureStateRoot

$script:JobDirectory = Use-StateSubdirectory -Name 'Jobs'

$script:Pipe = $null
$script:Writer = $null

# Context for the request or job being served. Records are stamped with these.
$script:CurrentRequestId = ''
$script:CurrentJobId = $null

# The one value a command hands back. Anything else a command writes to the
# pipeline is discarded, so cmdlets that return objects cannot pollute results.
$script:CommandResult = $null
$script:CollectOutput = $false
$script:CollectedOutput = $null

# Commands that run as jobs. The warm worker refuses them.
$script:LongCommands = @(
    'DeployLab', 'InstallLab', 'StartLab', 'StopLab', 'StartLabVM', 'StopLabVM', 'RemoveLab',
    'CheckpointLab', 'RestoreLabCheckpoint', 'RemoveLabCheckpoint', 'ExportLab',
    'RunScript', 'ModifyLab',
    'DeployAzureLab', 'InstallAzureLab', 'ModifyAzureLab', 'RemoveAzureLab'
)

# The folders of the labs, and labs in Azure.
. (Join-Path $PSScriptRoot 'folders.ps1')
. (Join-Path $PSScriptRoot 'azure.ps1')
. (Join-Path $PSScriptRoot 'images.ps1')

# Values that must never leave this process. AutomatedLab repeats a password in some of its messages.
$script:Secrets = New-Object System.Collections.ArrayList

# --- record emission ---------------------------------------------------------

function Add-Secret {
    <#
    .SYNOPSIS
        From here on, every record shows "(hidden)" instead of this value.
    #>
    param([string]$Value)

    # A very short value would hide parts of ordinary words.
    if ($Value.Length -ge 6 -and -not $script:Secrets.Contains($Value)) { $null = $script:Secrets.Add($Value) }
}

function Hide-Secrets {
    <#
    .SYNOPSIS
        Replaces secrets in a line of JSON, where some characters are written in another way.
    #>
    param([string]$Json)

    foreach ($secret in $script:Secrets) {
        $quoted = ConvertTo-Json -InputObject $secret -Compress
        $Json = $Json.Replace($quoted.Substring(1, $quoted.Length - 2), '(hidden)').Replace($secret, '(hidden)')
    }
    $Json
}

function ConvertTo-Record {
    param([hashtable]$Record)

    $Record['timestamp'] = (Get-Date).ToUniversalTime().ToString('o')
    # Depth matters: AutomatedLab objects nest several levels deep.
    Hide-Secrets -Json (ConvertTo-Json -InputObject $Record -Depth 12 -Compress)
}

function Write-JobLog {
    <#
    .SYNOPSIS
        Appends a record to the job's durable log. Always happens first.
    #>
    param([string]$JobId, [string]$Line)

    if (-not $JobId) { return }

    $path = Join-Path $script:JobDirectory "$JobId.ndjson"
    if (Test-Path -LiteralPath $path) { Assert-TrustedPath -Path $path }
    # Readable from the first moment: the app looks for this file all the time while it starts the job.
    else { (New-StateFileStream -Path $path -Share ReadWrite).Dispose() }
    # UTF8 without BOM, append, readable by the app while we hold it open.
    $stream = [System.IO.File]::Open($path, 'Append', 'Write', 'ReadWrite')
    try {
        $writer = New-Object System.IO.StreamWriter($stream, (New-Object System.Text.UTF8Encoding $false))
        $writer.WriteLine($Line)
        $writer.Flush()
        $writer.Dispose()
    }
    finally {
        $stream.Dispose()
    }
}

function Send-Record {
    <#
    .SYNOPSIS
        Persists a record (jobs only), then tries to push it to the connected client.
    .DESCRIPTION
        The pipe write is deliberately best-effort. If the UI has gone away the
        record is already durable in the job log and the job continues unaffected.
    #>
    param([hashtable]$Record)

    $line = ConvertTo-Record -Record $Record

    if ($script:CurrentJobId) { Write-JobLog -JobId $script:CurrentJobId -Line $line }

    if ($null -ne $script:Writer) {
        try {
            $script:Writer.WriteLine($line)
            $script:Writer.Flush()
        }
        catch {
            # Client vanished mid-write. Drop the notification and keep going.
            $script:Writer = $null
        }
    }
}

function Send-Result {
    param($Data)
    Send-Record -Record @{ type = 'result'; id = $script:CurrentRequestId; data = $Data }
}

function Send-Error {
    param([string]$Message, [string]$Details)
    Send-Record -Record @{
        type = 'error'; id = $script:CurrentRequestId; message = $Message; details = $Details
    }
}

function Send-Log {
    param([string]$Message, [string]$Level = 'Info')
    Send-Record -Record @{
        type = 'log'; id = $script:CurrentRequestId; level = $Level; message = $Message
    }
}

function Send-Progress {
    param([string]$Stage, [string]$Message, [int]$StageIndex, [int]$StageCount)
    Send-Record -Record @{
        type = 'progress'; id = $script:CurrentRequestId; stage = $Stage; message = $Message
        stageIndex = $StageIndex; stageCount = $StageCount
    }
}

function Set-CommandResult {
    param($Value)
    $script:CommandResult = $Value
}

function Invoke-Streamed {
    <#
    .SYNOPSIS
        Runs a command body, republishing its streams as log records.
    .DESCRIPTION
        AutomatedLab writes through Write-Host, which is the information stream in
        5.1. Everything is merged and classified by record type, so warnings and
        errors keep their level. Plain pipeline output is discarded (or collected,
        for RunScript); a command reports its result with Set-CommandResult.
    #>
    param([scriptblock]$Body)

    $script:CommandResult = $null

    & $Body *>&1 | ForEach-Object {
        $item = $_

        if ($item -is [System.Management.Automation.WarningRecord]) {
            Send-Log -Level 'Warning' -Message $item.Message
        }
        elseif ($item -is [System.Management.Automation.ErrorRecord]) {
            Send-Log -Level 'Error' -Message ($item.ToString())
        }
        elseif ($item -is [System.Management.Automation.InformationRecord]) {
            $text = "$item"
            if ($text.Trim()) { Send-Log -Message $text }
        }
        elseif ($item -is [System.Management.Automation.VerboseRecord] -or
                $item -is [System.Management.Automation.DebugRecord]) {
            Send-Log -Level 'Verbose' -Message $item.Message
        }
        elseif ($script:CollectOutput) {
            [void]$script:CollectedOutput.Add($item)
        }
    }

    # Unary comma: hand the value back as ONE object, so a one-element array stays
    # an array instead of unrolling into its element.
    , $script:CommandResult
}

# --- helpers -----------------------------------------------------------------

# LabManager.exe, once a job needs it.
$script:AppPath = $null

function Assert-LabName {
    param([string]$Name)

    if (-not $Name) { throw 'labName is required.' }
    # The name becomes part of file and directory paths.
    if ($Name -notmatch '^[A-Za-z0-9][A-Za-z0-9_.\-]{0,62}$') {
        throw "'$Name' is not a valid lab name. Use letters, digits, '-', '_' and '.' only."
    }
}

function Use-CertificatesOfTheComputer {
    <#
    .SYNOPSIS
        Lets the HTTPS connections of this process trust a server only because of a root certificate of the whole computer.
    .DESCRIPTION
        Windows also accepts those that only the user has, and every program of the user can add one. AutomatedLab downloads
        tools in this process, and the Az modules send a token. The same rule as in TrustedHttp.cs.
    #>
    Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

public static class LabManagerTrust
{
    public static void Use() { ServicePointManager.ServerCertificateValidationCallback = Check; }

    public static bool Check(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
    {
        if (errors != SslPolicyErrors.None || certificate == null || chain == null || chain.ChainElements.Count == 0) return false;

        X509Certificate2 root = chain.ChainElements[chain.ChainElements.Count - 1].Certificate;
        var ofTheComputer = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        ofTheComputer.Open(OpenFlags.ReadOnly);
        try
        {
            foreach (X509Certificate2 one in ofTheComputer.Certificates.Find(X509FindType.FindByThumbprint, root.Thumbprint, false))
                if (Convert.ToBase64String(one.RawData) == Convert.ToBase64String(root.RawData)) return true;
            return false;
        }
        finally { ofTheComputer.Close(); }
    }
}
'@
    [LabManagerTrust]::Use()
}

function Invoke-App {
    <#
    .SYNOPSIS
        Starts the app in one of its modes without a window. It answers with one line of JSON.
    #>
    param([string]$Path, [string[]]$Arguments, [string]$Purpose)

    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $Path
    $start.Arguments = ($Arguments | ForEach-Object { '"{0}"' -f ($_ -replace '(\\+)$', '$1$1') }) -join ' ' # a \ before " would hide it
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true

    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $text = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
    }
    finally { $process.Dispose() }

    $answer = $null
    try { $answer = ConvertFrom-Json -InputObject $text -ErrorAction Stop } catch { }
    if (-not $answer) { throw "Lab Manager did not give the job $Purpose." }
    if ($answer.PSObject.Properties['error']) { throw "$($answer.error)" }
    $answer
}

function Get-ModuleFromApp {
    <#
    .SYNOPSIS
        Asks the app for modules from the source that the user has chosen. With a folder, it saves them there.
    .PARAMETER Versions
        Those that will do, as packages write them: "[5.3.0, ]" or "[9.1.0]".
    #>
    param([string[]]$Name, [string]$Folder, [string]$Versions)

    $arguments = @('--modules', ($Name -join ','))
    if ($Folder) { $arguments += $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Folder), $Versions }

    $answer = Invoke-App -Path $script:AppPath -Arguments $arguments -Purpose "the module $($Name -join ', ')"
    foreach ($module in $answer.modules) {
        if ($Folder) { Send-Log -Message "The module $($module.name) $($module.version) comes from $($answer.source)." }
        [pscustomobject]@{ Name = $module.name; Version = $module.version }
    }
}

function Set-ModuleCommands {
    <#
    .SYNOPSIS
        Puts functions in front of all commands of PowerShell for modules and packages.
    .DESCRIPTION
        Those commands load programs that the registry of the user names, and every program of the user can change that.
        AutomatedLab uses some of them for a few roles. For these, the app gets the modules instead.
    #>
    param([string]$AppPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'LabManager.exe'))

    $script:AppPath = $AppPath

    # One of the others would load the modules again, and with them the commands that are replaced below.
    foreach ($command in Get-Module -ListAvailable -Name PackageManagement, PowerShellGet | ForEach-Object { $_.ExportedCommands.Keys } | Sort-Object -Unique) {
        Set-Item -Path "function:global:$command" -Value {
            [CmdletBinding()] param([Parameter(ValueFromRemainingArguments)]$Arguments)
            Write-Error "$($MyInvocation.MyCommand.Name) does not work in the jobs of Lab Manager. Find-Module, Save-Module and Install-Module do."
        }
    }

    function global:Install-PackageProvider { }

    function global:Get-PSRepository {
        [CmdletBinding()] param([string[]]$Name = 'PSGallery')
        $source = (Invoke-App -Path $script:AppPath -Arguments '--modules' -Purpose 'the source of modules').source
        foreach ($item in $Name) { [pscustomobject]@{ Name = $item; SourceLocation = $source; PublishLocation = "$source/package/"; InstallationPolicy = 'Trusted' } }
    }

    function global:Find-Module {
        [CmdletBinding()] param([Parameter(Mandatory)][string[]]$Name, [string]$Repository)
        Get-ModuleFromApp -Name $Name
    }

    function global:Save-Module {
        [CmdletBinding()]
        param(
            [Parameter(Mandatory, ValueFromPipelineByPropertyName)][string[]]$Name, [Parameter(ValueFromPipeline)]$InputObject, [Parameter(Mandatory)][string]$Path,
            [string]$MinimumVersion, [string]$MaximumVersion, [string]$RequiredVersion, [string]$Repository, [switch]$AllowPrerelease, [switch]$AcceptLicense, [switch]$Force)
        process {
            $versions = if ($RequiredVersion) { "[$RequiredVersion]" } else { "[$MinimumVersion, $MaximumVersion]" }
            $null = Get-ModuleFromApp -Name $Name -Folder $Path -Versions $versions
        }
    }

    function global:Install-Module {
        [CmdletBinding()]
        param(
            [Parameter(Mandatory, ValueFromPipelineByPropertyName)][string[]]$Name, [Parameter(ValueFromPipeline)]$InputObject, [string]$Scope,
            [string]$MinimumVersion, [string]$MaximumVersion, [string]$RequiredVersion, [string]$Repository, [switch]$AllowPrerelease, [switch]$AllowClobber,
            [switch]$SkipPublisherCheck, [switch]$AcceptLicense, [switch]$Force)
        process {
            $versions = if ($RequiredVersion) { "[$RequiredVersion]" } else { "[$MinimumVersion, $MaximumVersion]" }
            $null = Get-ModuleFromApp -Name $Name -Folder "$([Environment]::GetFolderPath('ProgramFiles'))\WindowsPowerShell\Modules" -Versions $versions
        }
    }
}

function Get-InstalledAutomatedLab {
    Get-Module -ListAvailable -Name AutomatedLab |
        Sort-Object Version -Descending |
        Select-Object -First 1
}

function Get-SettingsModule {
    # PSFramework keeps the settings of AutomatedLab.
    Get-Module -ListAvailable -Name PSFramework | Sort-Object Version -Descending | Select-Object -First 1
}

function Disable-StoredSettings {
    <#
    .SYNOPSIS
        Makes PSFramework start without the settings stored on this computer. Returns the script that does so.
    .DESCRIPTION
        The settings decide, among other things, in which folders AutomatedLab works. They are stored in places that other
        people or programs of the user can change. PSFramework reads them once, when it is loaded, and this tells it that
        it has done so. Settings that are made afterwards count as usual.
    #>
    param($Module)

    $library = (Join-Path $Module.ModuleBase 'bin\PSFramework.dll').Replace("'", "''")
    $text = "Add-Type -Path '$library'; [PSFramework.Configuration.ConfigurationHost]::ImportFromRegistryDone = `$true"
    try { $null = & ([scriptblock]::Create($text)) }
    catch { throw "AutomatedLab was not loaded, because PSFramework $($Module.Version) would use settings that others can change: $($_.Exception.Message)" }
    $text
}

function Import-AutomatedLab {
    <#
    .SYNOPSIS
        Loads AutomatedLab without the settings stored for it, or says what to do when it is missing.
    #>
    $settings = Get-SettingsModule
    if (-not (Get-InstalledAutomatedLab) -or -not $settings) {
        throw 'AutomatedLab is not installed for all users of this computer. Open Capabilities to install it.'
    }

    $prepare = Disable-StoredSettings -Module $settings
    Import-Module -Name $settings.Path -ErrorAction Stop

    # While it loads, AutomatedLab reads the samples in LabSources, and it stops when there is no such folder. So it gets one
    # without samples. Set-LabFolders names the right one before each command.
    Set-PSFConfig -Module AutomatedLab -Name LabSourcesLocation -Value $settings.ModuleBase
    try { Import-Module AutomatedLab -ErrorAction Stop }
    catch { throw "AutomatedLab could not be loaded. It stopped $("$($_.ScriptStackTrace)".Split("`n")[0].Trim()). $($_.Exception.Message)" }

    # AutomatedLab starts processes that load it again. A default is needed in each module, because modules do not see
    # those of the session, and in braces, because PowerShell runs a plain script block and takes its result.
    $default = [scriptblock]::Create("{ $prepare }")
    foreach ($module in Get-Module -All -Name 'AutomatedLab*' | Where-Object { $_.ModuleType -eq 'Script' }) {
        & $module { param($Value) $PSDefaultParameterValues['Start-Job:InitializationScript'] = $Value } $default
    }

    # Without this, the definition of a lab begins with a download of LabSources and of the tools of Sysinternals. That takes
    # minutes, no lab needs them, and no review says so.
    Set-PSFConfig -Module AutomatedLab -Name SkipSysInternals -Value $true

    Use-QuietRestart

    # AutomatedLab's tests of a deployment have empty lists for roles that a lab does not have. Pester 6 takes these for
    # mistakes, and AutomatedLab then says that the deployment has failed.
    foreach ($module in Get-Module -All -Name AutomatedLabTest) {
        & $module {
            function script:Invoke-Pester {
                param($Configuration)
                if ($Configuration.Run.PSObject.Properties['FailOnNullOrEmptyForEach']) { $Configuration.Run.FailOnNullOrEmptyForEach = $false }
                Pester\Invoke-Pester -Configuration $Configuration
            }
        }
    }
}

$script:RestartLabVM = 'Restart-LabVM'   # that of AutomatedLab

function Use-QuietRestart {
    <#
    .SYNOPSIS
        Makes AutomatedLab restart machines with Restart-Machines.
    #>
    $core = Get-Module -Name AutomatedLabCore | Select-Object -First 1
    $isDone = $script:RestartLabVM -isnot [string]
    if ($isDone -or -not $core -or -not (& $core { Test-Path -Path function:Restart-LabVM })) { return }

    $script:RestartLabVM = & $core { ${function:Restart-LabVM} }
    & $core { param($Value) Set-Item -Path function:script:Restart-LabVM -Value $Value } ${function:Restart-Machines}
}

function Restart-Machines {
    <#
    .SYNOPSIS
        Restarts machines of the lab, and lets Windows finish the roles that it sets up after a restart.
    .DESCRIPTION
        One of its installers opens the registry of every user then. A session closes that of its account when it ends, and
        at the wrong moment the installer fails (0x800f0922). Windows takes back every role that it was setting up, and
        restarts once more. AutomatedLab connects as soon as it can, in a process that ends at once. Here it is one session
        that stays open until Windows has finished: AutomatedLab uses a session again for the next command.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory, Position = 0, ValueFromPipeline, ValueFromPipelineByPropertyName)]
        [string[]]$ComputerName,
        [switch]$Wait,
        [double]$ShutdownTimeoutInMinutes,
        [int]$ProgressIndicator,
        [switch]$NoDisplay,
        [switch]$NoNewLine
    )

    process {
        $given = @{}
        foreach ($key in $PSBoundParameters.Keys | Where-Object { $_ -ne 'Wait' }) { $given[$key] = $PSBoundParameters[$key] }
        & $script:RestartLabVM @given
        if (-not $Wait) { return }

        foreach ($machine in @(Get-LabVM -ComputerName $ComputerName | Where-Object { -not $_.SkipDeployment } | ForEach-Object { "$($_.Name)" })) {
            $until = (Get-Date).AddMinutes(20)
            while ($true) {
                # Without IgnoreAzureLabSources, AutomatedLab closes each session to Azure again. And it says on the screen
                # that it cannot connect, as long as the machine starts.
                $state = try {
                    Invoke-LabCommand -ComputerName $machine -ActivityName 'Looking whether Windows has finished its roles' -UseLocalCredential -IgnoreAzureLabSources -NoDisplay -PassThru -ErrorAction SilentlyContinue -ScriptBlock {
                        $servicing = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing'
                        # With RebootPending, Windows waits for a restart.
                        if ((Test-Path "$servicing\PackagesPending") -and -not (Test-Path "$servicing\RebootPending")) { 'busy' } else { 'done' }
                    } 6>$null
                }
                catch { }   # it does not answer yet
                if ($state -eq 'done') { break }
                if ((Get-Date) -gt $until) {
                    Send-Log -Level 'Warning' -Message "After 20 minutes, '$machine' has still not finished its restart."
                    break
                }
                Start-Sleep -Seconds 5
            }
        }
        Wait-LabVM -ComputerName $ComputerName -NoNewLine
    }
}

function Get-ChildDirectoryNames {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return @() }
    @(Get-ChildItem -Path $Path -Directory -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name)
}

function Get-ChildFileNames {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return @() }
    @(Get-ChildItem -Path $Path -File -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name)
}

function Get-ChildNames {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return @() }
    @(Get-ChildItem -Path $Path -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name)
}

function Get-DriveReport {
    <#
    .SYNOPSIS
        Free and total bytes of every fixed drive, plus the drives holding the
        given paths (LabSources can live on a mapped drive).
    #>
    param([hashtable]$Holds)

    $drives = @{}
    foreach ($drive in [System.IO.DriveInfo]::GetDrives()) {
        if ($drive.DriveType -eq 'Fixed' -and $drive.IsReady) { $drives[$drive.Name] = $drive }
    }

    $labelsByRoot = @{}
    foreach ($label in $Holds.Keys) {
        $path = $Holds[$label]
        if (-not $path) { continue }
        $root = [System.IO.Path]::GetPathRoot($path)
        if (-not $root) { continue }
        if (-not $labelsByRoot.ContainsKey($root)) { $labelsByRoot[$root] = @() }
        $labelsByRoot[$root] += $label

        if (-not $drives.ContainsKey($root)) {
            try {
                $extra = New-Object System.IO.DriveInfo($root)
                if ($extra.IsReady) { $drives[$root] = $extra }
            }
            catch { }  # UNC roots and the like have no DriveInfo.
        }
    }

    @($drives.Keys | Sort-Object | ForEach-Object {
        $d = $drives[$_]
        @{
            name       = $d.Name
            freeBytes  = [int64]$d.AvailableFreeSpace
            totalBytes = [int64]$d.TotalSize
            holds      = @(if ($labelsByRoot.ContainsKey($_)) { $labelsByRoot[$_] })
        }
    })
}

# --- quick commands ----------------------------------------------------------

function Invoke-PingCommand {
    Set-CommandResult @{
        pid                 = $PID
        powerShellVersion   = $PSVersionTable.PSVersion.ToString()
        automatedLabVersion = (Get-Module AutomatedLab).Version.ToString()
        isElevated          = ([Security.Principal.WindowsPrincipal] `
                [Security.Principal.WindowsIdentity]::GetCurrent()
        ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }
}

function Invoke-GetModuleInfoCommand {
    $installed = Get-InstalledAutomatedLab

    Set-CommandResult @{
        installedVersion = if ($installed) { $installed.Version.ToString() } else { $null }
        loadedVersion    = (Get-Module AutomatedLab).Version.ToString()
        labSourcesPath   = $script:Folders.labSources
    }
}

function Invoke-GetLabSourcesCommand {
    $root = $script:Folders.labSources
    $vmPath = $script:Folders.machines
    $drives = Get-DriveReport -Holds @{ 'LabSources' = $root; 'VM path' = $vmPath }

    if (-not $root -or -not (Test-Path $root)) {
        Set-CommandResult @{
            path = $root; exists = $false; isos = @(); customRoles = @(); postInstallActivities = @()
            softwarePackages = @(); tools = @(); drives = $drives; vmPath = $vmPath
        }
        return
    }

    $isoDir = Join-Path $root 'ISOs'
    $isos = @()
    if (Test-Path $isoDir) {
        $isos = @(Get-ChildItem -Path $isoDir -Filter *.iso -File -ErrorAction SilentlyContinue |
            ForEach-Object {
                @{
                    name         = $_.Name
                    path         = $_.FullName
                    sizeBytes    = $_.Length
                    lastModified = $_.LastWriteTimeUtc.ToString('o')
                }
            })
    }

    Set-CommandResult @{
        path                  = $root
        exists                = $true
        isos                  = $isos
        customRoles           = @(Get-ChildDirectoryNames (Join-Path $root 'CustomRoles'))
        postInstallActivities = @(Get-ChildDirectoryNames (Join-Path $root 'PostInstallationActivities'))
        softwarePackages      = @(Get-ChildFileNames (Join-Path $root 'SoftwarePackages'))
        tools                 = @(Get-ChildNames (Join-Path $root 'Tools'))
        drives                = $drives
        vmPath                = $vmPath
    }
}

function Invoke-GetAvailableOperatingSystemsCommand {
    <#
    .SYNOPSIS
        Enumerates the operating systems installable from the ISOs present.
    .DESCRIPTION
        Slow: AutomatedLab mounts each ISO and reads its image index. The caller
        caches the result; this always does the real work.
    #>
    Send-Log -Message 'Scanning ISO images. This mounts each ISO and can take a while.'

    $operatingSystems = @(Get-LabAvailableOperatingSystem -NoDisplay -ErrorAction Stop)

    Set-CommandResult @($operatingSystems | ForEach-Object {
        @{
            operatingSystemName = $_.OperatingSystemName
            version             = if ($_.Version) { $_.Version.ToString() } else { '' }
            architecture        = "$($_.Architecture)"
            edition             = $_.Edition
            installation        = "$($_.Installation)"
            isoPath             = $_.IsoPath
            imageIndex          = $_.ImageIndex
            sizeBytes           = $_.Size
        }
    })
}

function Invoke-GetHostVirtualSwitchesCommand {
    Set-CommandResult @(Get-VMSwitch -ErrorAction Stop | ForEach-Object {
        @{
            name               = $_.Name
            switchType         = "$($_.SwitchType)"
            adapterDescription = $_.NetAdapterInterfaceDescription
            allowManagementOs  = [bool]$_.AllowManagementOS
        }
    })
}

# --- job commands ------------------------------------------------------------

# Install-Lab exposes no percentage, but it does expose explicit phase switches.
# Driving it one phase at a time is what lets us report honest progress.
#
# Derived from the Install-Lab parameters of AutomatedLab 5.61, in the order
# Install-Lab runs its own blocks. Not phases: NoValidation and
# DelayBetweenComputers (modifiers) and CreateCheckPoints (only modifies the
# domain stage). InstallRdsCertificates is left out: it makes this computer trust
# whatever certificate a lab machine hands over, as a root and for everything.
#
# Domains, Routing, DHCP and AdTrusts are ONE stage on purpose: inside Install-Lab
# the order is root DC, routing, DHCP, child DCs, other DCs, trusts. Run alone,
# -Domains would install the child DCs before routing exists.
#
# Roles lets a stage be skipped when the lab has no machine for it (each
# Install-Lab call has fixed overhead). A stage without Roles always runs.
$script:InstallPhases = @(
    @{ Name = 'NetworkSwitches'; Switches = @('NetworkSwitches'); Label = 'Creating virtual switches' }
    @{ Name = 'BaseImages'; Switches = @('BaseImages'); Label = 'Preparing base images' }
    @{ Name = 'VMs'; Switches = @('VMs'); Label = 'Creating virtual machines' }
    @{ Name = 'Domains'; Switches = @('Domains', 'Routing', 'DHCP', 'AdTrusts'); Label = 'Installing domains, routing and DHCP' }
    @{ Name = 'FileServer'; Switches = @('FileServer'); Label = 'Installing file servers'; Roles = @('FileServer') }
    @{ Name = 'CA'; Switches = @('CA'); Label = 'Installing certificate authorities'; Roles = @('CaRoot', 'CaSubordinate') }
    @{ Name = 'HyperV'; Switches = @('HyperV'); Label = 'Installing Hyper-V hosts'; Roles = @('HyperV') }
    @{ Name = 'FailoverStorage'; Switches = @('FailoverStorage'); Label = 'Installing failover storage'; Roles = @('FailoverStorage') }
    @{ Name = 'FailoverCluster'; Switches = @('FailoverCluster'); Label = 'Installing failover clusters'; Roles = @('FailoverNode', 'FailoverStorage') }
    @{ Name = 'SQLServers'; Switches = @('SQLServers'); Label = 'Installing SQL Server'; Roles = @('SQLServer') }
    @{ Name = 'ConfigurationManager'; Switches = @('ConfigurationManager'); Label = 'Installing Configuration Manager'; Roles = @('ConfigurationManager') }
    @{ Name = 'RemoteDesktop'; Switches = @('RemoteDesktop'); Label = 'Installing Remote Desktop Services'; Roles = @('RDS') }
    @{ Name = 'Dynamics'; Switches = @('Dynamics'); Label = 'Installing Dynamics'; Roles = @('Dynamics') }
    @{ Name = 'DSCPullServer'; Switches = @('DSCPullServer'); Label = 'Installing DSC pull servers'; Roles = @('DSCPullServer') }
    @{ Name = 'ADFS'; Switches = @('ADFS'); Label = 'Installing AD FS'; Roles = @('ADFS') }
    @{ Name = 'WebServers'; Switches = @('WebServers'); Label = 'Installing web servers'; Roles = @('WebServer') }
    @{ Name = 'WindowsAdminCenter'; Switches = @('WindowsAdminCenter'); Label = 'Installing Windows Admin Center'; Roles = @('WindowsAdminCenter') }
    @{ Name = 'Orchestrator2012'; Switches = @('Orchestrator2012'); Label = 'Installing Orchestrator'; Roles = @('Orchestrator2012') }
    @{ Name = 'SharepointServer'; Switches = @('SharepointServer'); Label = 'Installing SharePoint'; Roles = @('SharePoint') }
    @{ Name = 'VisualStudio'; Switches = @('VisualStudio'); Label = 'Installing Visual Studio'; Roles = @('VisualStudio2013', 'VisualStudio2015') }
    @{ Name = 'Office2013'; Switches = @('Office2013'); Label = 'Installing Office 2013'; Roles = @('Office2013') }
    @{ Name = 'Office2016'; Switches = @('Office2016'); Label = 'Installing Office 2016'; Roles = @('Office2016') }
    @{ Name = 'TeamFoundation'; Switches = @('TeamFoundation'); Label = 'Installing Team Foundation Server'; Roles = @('Tfs2015', 'Tfs2017', 'Tfs2018', 'TfsBuildWorker', 'AzDevOps') }
    @{ Name = 'Scvmm'; Switches = @('Scvmm'); Label = 'Installing System Center VMM'; Roles = @('SCVMM') }
    @{ Name = 'Scom'; Switches = @('Scom'); Label = 'Installing System Center Operations Manager'; Roles = @('SCOM') }
    @{ Name = 'StartRemainingMachines'; Switches = @('StartRemainingMachines'); Label = 'Starting remaining machines' }
    @{ Name = 'PostInstallations'; Switches = @('PostInstallations'); Label = 'Running post-installation activities' }
    @{ Name = 'AzureServices'; Switches = @('AzureServices'); Label = 'Configuring Azure services' }
    @{ Name = 'InstallSshKnownHosts'; Switches = @('InstallSshKnownHosts'); Label = 'Registering SSH known hosts' }
    @{ Name = 'PostDeploymentTests'; Switches = @('PostDeploymentTests'); Label = 'Running post-deployment tests' }
)

function Get-RequestedPhases {
    param($Wanted)

    $all = $script:InstallPhases
    if (-not $Wanted) { return @($all) }

    $names = @($Wanted)
    foreach ($name in $names) {
        $known = $all | Where-Object { $_.Name -eq $name -or $_.Switches -contains $name }
        if (-not $known) { throw "Unknown install phase '$name'." }
    }

    @($all | Where-Object {
        $phase = $_
        $names | Where-Object { $_ -eq $phase.Name -or $phase.Switches -contains $_ }
    })
}

function Test-PhaseNeeded {
    param($Phase)

    if (-not $Phase.ContainsKey('Roles')) { return $true }
    try { return [bool](@(Get-LabVM -Role $Phase.Roles -ErrorAction Stop).Count) }
    catch { return $true }  # Cannot tell: run the stage, Install-Lab decides.
}

function Invoke-InstallPhase {
    <#
    .SYNOPSIS
        Runs one stage of Install-Lab.
    #>
    param([hashtable]$Phase, [string[]]$Without)

    $splat = @{}
    foreach ($switch in $Phase.Switches | Where-Object { $Without -notcontains $_ }) { $splat[$switch] = $true }
    $null = Install-Lab @splat
}

function Invoke-InstallPhases {
    <#
    .SYNOPSIS
        Runs Install-Lab one stage at a time, reporting the stage that is running.
    .PARAMETER Without
        Switches of Install-Lab that are left out.
    #>
    param($Wanted, [string[]]$Without, [int]$StageOffset = 0, [int]$ExtraStages = 0)

    $phases = @(Get-RequestedPhases -Wanted $Wanted | Where-Object { Test-PhaseNeeded -Phase $_ })
    $total = $phases.Count + $ExtraStages
    $index = $StageOffset

    $finished = @()
    foreach ($phase in $phases) {
        $index++
        Send-Progress -Stage $phase.Name -Message $phase.Label -StageIndex $index -StageCount $total

        # Write-Host lands on the information stream in 5.1, which is how
        # AutomatedLab's own progress output gets captured and republished.
        if ($phase.Name -eq 'BaseImages') { Install-BaseImages } else { Invoke-InstallPhase -Phase $phase -Without $Without }
        $finished += $phase.Name
    }

    # See Invoke-LongCommand: a stray 'break' ends this loop.
    if ($finished.Count -lt $phases.Count) { throw "AutomatedLab stopped in the middle of '$($phases[$finished.Count].Label)' and did not say why. The last lines of the log can help." }
    $finished
}

function Get-InstalledMachineNames {
    <#
    .SYNOPSIS
        The machines with Windows that AutomatedLab has installed: all of the lab, except those that it leaves out.
    #>
    , [string[]]@(Get-LabVM | Where-Object { -not $_.SkipDeployment } | ForEach-Object { "$($_.Name)" })
}

function Remove-AnswerFiles {
    <#
    .SYNOPSIS
        Removes the answer file of the Windows setup from new machines. The password of the administrator is in it, and
        everybody who signs in to the machine can read it.
    .DESCRIPTION
        AutomatedLab only does this for a new lab whose tests pass, in a background job that ends with this process.
    #>
    param([string[]]$Machines)

    if (-not $Machines) { return }
    try {
        $null = Invoke-LabCommand -ComputerName $Machines -ActivityName 'Removing the answer file of the setup' -NoDisplay -ScriptBlock {
            Remove-Item -Path C:\Unattend.xml -Force -ErrorAction SilentlyContinue
        }
    }
    catch {
        Send-Log -Level 'Warning' -Message "C:\Unattend.xml could not be removed from $($Machines -join ', '). Delete it there, because the password of the administrator is in it. $($_.Exception.Message)"
    }
}

function Assert-LabRules {
    <#
    .SYNOPSIS
        Stops when AutomatedLab refuses the lab that was just saved, and says why. Its definition goes again, unless there was
        one before.
    .DESCRIPTION
        Import-Lab checks the same, but leaves with 'break' when it refuses a lab, see Invoke-LongCommand.
    #>
    param([string]$LabName, [bool]$IsNew)

    $issues = @()
    $other = @()
    $isGood = Test-LabDefinition -Path (Get-LabDefinition).LabFilePath -Quiet 6>&1 | ForEach-Object {
        if ($_ -is [System.Management.Automation.InformationRecord]) {
            # "12:00:00|00:00:01|00:00:00.250| - Issue: 'lab1-DC1'. Cause: ...", in yellow when it is only a warning
            $text = ("$_" -replace '^[\d:.]+\|[\d:.]+\|[\d:.]+\|[\s-]*').Trim().TrimEnd('.')
            if ($text -match "(?s)^Issue: '(.*?)'\. Cause: (.+)$") {
                $issues += @{ Text = "$($Matches[1]): $($Matches[2])"; IsWarning = "$($_.MessageData.ForegroundColor)" -like '*Yellow' }
            }
            elseif ($text -match '\w') { $other += $text }
        }
        else { $_ }
    }

    # Two of its rules forbid what works. With one adapter, a router connects no networks, but it can be the gateway of a hybrid
    # link. And a machine can have other DNS servers next to its domain controller; another rule sees to it that it has that one.
    $counting = @($issues | Where-Object {
        $_.Text -notlike '*does not have at least 2 network interfaces for routing' -and $_.Text -notlike '*The DNS server client address * does not point to a valid DNS server in the lab'
    })
    $reasons = @($counting | Where-Object { -not $_.IsWarning } | ForEach-Object { $_.Text })
    if (($isGood | Select-Object -Last 1) -or ($counting.Count -lt $issues.Count -and -not $reasons)) {
        foreach ($issue in $counting) { Send-Log -Level 'Warning' -Message $issue.Text }
        foreach ($text in $other) { Send-Log -Message $text }
        return
    }

    if (-not $reasons) { $reasons = $other }
    if ($IsNew) { [System.IO.Directory]::Delete((Get-LabStorePath -LabName $LabName), $true) }
    throw "AutomatedLab refuses this lab, and nothing was created. $(if ($reasons) { $reasons -join '. ' } else { 'It did not say why' })."
}

# The Windows features without which a role is not there. AutomatedLab installs these in the background, and does not look at
# what comes out.
$script:RoleFeatures = @{ Routing = 'Routing'; WebServer = 'Web-Server'; FileServer = 'FS-FileServer'; HyperV = 'Hyper-V' }

function Find-MissingFeatures {
    <#
    .SYNOPSIS
        The features that a machine does not have.
    #>
    param([string]$Machine, [string[]]$Names)

    Invoke-LabCommand -ComputerName $Machine -ActivityName 'Looking for the features of its roles' -NoDisplay -PassThru -ArgumentList (, $Names) -ScriptBlock {
        $args[0] | Where-Object { -not (Get-WindowsFeature -Name $_).Installed }
    }
}

function Assert-RoleFeatures {
    <#
    .SYNOPSIS
        Makes sure that machines have the Windows features of their roles, or stops and says what Windows says.
    .DESCRIPTION
        Windows can take a role back that it sets up after a restart, see Restart-Machines. The machine is then there
        without its role, and AutomatedLab does not say so.
    #>
    param([string[]]$Machines)

    foreach ($machine in @(Get-LabVM -ComputerName $Machines | Where-Object { "$($_.OperatingSystem.Installation)" -ne 'Client' })) {
        $names = [string[]]@($machine.Roles | Where-Object { $_ -and $script:RoleFeatures.ContainsKey("$($_.Name)") } | ForEach-Object { $script:RoleFeatures["$($_.Name)"] })
        if (-not $names) { continue }
        $missing = [string[]]@(Find-MissingFeatures -Machine $machine.Name -Names $names)
        if (-not $missing) { continue }

        Send-Log -Level 'Warning' -Message "AutomatedLab has not installed $($missing -join ', ') in '$($machine.Name)'. This is done now."
        $said = Invoke-LabCommand -ComputerName $machine.Name -ActivityName 'Installing the features of its roles' -NoDisplay -PassThru -ArgumentList (, $missing) -ScriptBlock {
            try { $null = Install-WindowsFeature -Name $args[0] -IncludeAllSubFeature -IncludeManagementTools -WarningAction SilentlyContinue -ErrorAction Stop } catch { "$_" }
        }
        $null = Restart-Machines -ComputerName $machine.Name -Wait
        $missing = [string[]]@(Find-MissingFeatures -Machine $machine.Name -Names $missing)
        if ($missing) { throw "'$($machine.Name)' is there, but Windows does not install $($missing -join ', ') in it. $said".Trim() }

        # AutomatedLab sets up routing after the installation, so that had no effect.
        if ($names -contains 'Routing') { $null = Install-Lab -Routing }
    }
}

function Disable-PasswordExpiry {
    <#
    .SYNOPSIS
        Keeps the password of the local administrator of new machines from expiring. After six weeks, neither AutomatedLab
        nor the user could sign in with the password of the lab any more.
    .DESCRIPTION
        AutomatedLab does the same when it starts the machines of a new lab, and not for machines that are added later.
    #>
    param([string[]]$Machines)

    # A domain controller has no local accounts.
    $members = [string[]]@(Get-LabVM -ComputerName $Machines |
        Where-Object { -not ($_.Roles | Where-Object { $_ -and "$($_.Name)" -in 'RootDC', 'FirstChildDC', 'DC' }) } | ForEach-Object { "$($_.Name)" })
    if (-not $members) { return }
    try {
        $null = Invoke-LabCommand -ComputerName $members -ActivityName 'Keeping the password from expiring' -NoDisplay -ArgumentList "$((Get-Lab).DefaultInstallationCredential.UserName)" -ScriptBlock {
            Get-CimInstance -ClassName Win32_UserAccount -Filter "LocalAccount = TRUE AND Name = '$($args[0])'" | Set-CimInstance -Property @{ PasswordExpires = $false }
        }
    }
    catch {
        Send-Log -Level 'Warning' -Message "The password of the local administrator of $($members -join ', ') will expire after some weeks, because that could not be changed: $($_.Exception.Message)"
    }
}

function Invoke-DeployLabCommand {
    <#
    .SYNOPSIS
        Defines, exports and installs a lab.
    .DESCRIPTION
        Runs the generated definition script (New-LabDefinition, Add-LabMachineDefinition
        ...), which only builds the definition in memory. It must then be exported with
        Export-LabDefinition: nothing is written to the lab store until it is, so
        Import-Lab -Name would not find the lab. Installation then runs phase by phase.

        The script is run from memory, not from disk: a script file in a directory
        ordinary users can write to would be code execution as administrator.
    #>
    param([hashtable]$Parameters)

    $labName = $Parameters['labName']
    $scriptText = $Parameters['script']
    $password = $Parameters['installationPassword']

    Assert-LabName -Name $labName
    if (-not $scriptText) { throw 'script is required.' }
    if (-not $password) { throw 'installationPassword is required.' }
    Add-Secret -Value $password

    $existing = Get-OtherPlatform -Directory (Get-LabStorePath -LabName $labName)
    if ($existing) {
        throw "A lab named '$labName' already exists on $existing. Deploying over it would replace its definition and leave its machines without a lab."
    }
    Assert-LabSources

    # A copy for the record, so what ran is recoverable. It holds no password.
    $scriptDirectory = Use-StateSubdirectory -Name 'Scripts'
    $scriptPath = Join-Path $scriptDirectory "$labName.ps1"
    Write-NewFile -Path $scriptPath -Text $scriptText
    Send-Log -Message "Saved a copy of the lab definition to $scriptPath."

    # StageCount 0: the number of install stages is only known once the lab exists.
    Send-Progress -Stage 'Define' -Message 'Defining the lab' -StageIndex 1 -StageCount 0

    $script:LabManagerInstallationPassword = $password
    try {
        # Dot-sourced so the definition runs in this session, where AutomatedLab
        # holds the definition state that Export-LabDefinition and Install-Lab use.
        . ([scriptblock]::Create($scriptText))
    }
    finally {
        Remove-Variable -Name LabManagerInstallationPassword -Scope Script -ErrorAction SilentlyContinue
        $password = $null
    }

    $definition = Get-LabDefinition -ErrorAction SilentlyContinue
    if (-not $definition) { throw 'The definition script did not create a lab (no New-LabDefinition call).' }
    if ($definition.Name -ne $labName) {
        throw "The definition script created lab '$($definition.Name)', not '$labName'."
    }

    $platforms = @("$($definition.DefaultVirtualizationEngine)") +
        @(Get-LabMachineDefinition -All | ForEach-Object { "$($_.HostType)" }) +
        @(Get-LabVirtualNetworkDefinition | ForEach-Object { "$($_.HostType)" })
    $other = $platforms | Where-Object { $_ -and $_ -ne 'HyperV' } | Select-Object -First 1
    if ($other) { throw "The definition script places part of the lab on $other. DeployLab only deploys to Hyper-V." }
    Assert-MachineFolder -Path "$($definition.Target.Path)" -Machines @(Get-LabMachineDefinition -All | ForEach-Object { $_.ResourceName })

    Send-Progress -Stage 'Export' -Message 'Saving the lab definition' -StageIndex 2 -StageCount 0
    $isNew = -not (Test-Path -LiteralPath (Get-LabStorePath -LabName $labName))
    Save-NewLab -LabName $labName
    Assert-LabRules -LabName $labName -IsNew $isNew

    # Import what was just exported, exactly as Install-Lab would, so the lab is
    # registered before the stages are chosen from its machines.
    $null = Import-Lab -Path (Get-LabDefinition).LabFilePath -NoValidation -NoDisplay -ErrorAction Stop

    $run = Invoke-InstallPhases -Wanted $Parameters['phases'] -StageOffset 2 -ExtraStages 2
    if (-not $Parameters['phases']) {
        Remove-AnswerFiles -Machines (Get-InstalledMachineNames)
        Assert-RoleFeatures -Machines (Get-InstalledMachineNames)
    }

    Set-CommandResult @{ labName = $labName; scriptPath = $scriptPath; phasesRun = @($run) }
}

function Invoke-InstallLabCommand {
    param([hashtable]$Parameters)

    $labName = $Parameters['labName']
    Assert-LabName -Name $labName
    Assert-HyperVLab -LabName $labName -Command 'InstallLab'
    Assert-LabSources -LabName $labName

    $null = Import-Lab -Name $labName -NoValidation -NoDisplay -ErrorAction Stop
    if (@(Get-RequestedPhases -Wanted $Parameters['phases'] | Where-Object { $_.Name -in 'BaseImages', 'VMs' }).Count -gt 0) {
        Assert-MachineFolder -Path "$((Get-Lab).Target.Path)" -Machines @(Get-LabVM -All | ForEach-Object { $_.ResourceName })
    }

    $run = Invoke-InstallPhases -Wanted $Parameters['phases']
    if (-not $Parameters['phases']) {
        Remove-AnswerFiles -Machines (Get-InstalledMachineNames)
        Assert-RoleFeatures -Machines (Get-InstalledMachineNames)
    }

    Set-CommandResult @{ labName = $labName; phasesRun = @($run) }
}

function Read-LabFile {
    <#
    .SYNOPSIS
        Reads an XML file of a lab.
    .DESCRIPTION
        AutomatedLab writes no document type. One could name other files and addresses, and Windows PowerShell would open them.
    #>
    param([string]$Path)

    $settings = New-Object System.Xml.XmlReaderSettings
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null

    $xml = New-Object System.Xml.XmlDocument
    $xml.XmlResolver = $null
    $stream = $null
    try {
        $stream = [System.IO.File]::OpenRead($Path)
        $xml.Load([System.Xml.XmlReader]::Create($stream, $settings))
    }
    catch { throw "'$Path' cannot be read: $($_.Exception.GetBaseException().Message)" }
    finally { if ($stream) { $stream.Dispose() } }
    , $xml
}

function Get-NodeText {
    <#
    .SYNOPSIS
        The text of an element or an attribute. PowerShell cannot read InnerText of an attribute.
    #>
    param([System.Xml.XmlNode]$Node)
    "$(if ($Node -is [System.Xml.XmlAttribute]) { $Node.Value } else { $Node.InnerText })".Trim()
}

function Get-OtherPlatform {
    <#
    .SYNOPSIS
        Names the platform a lab directory uses besides Hyper-V, or returns $null.
    .DESCRIPTION
        AutomatedLab keeps Azure labs in the same store. A missing platform means Hyper-V. A definition file that
        cannot be read throws, so a command never runs on a lab it knows nothing about.
    #>
    param([string]$Directory)

    foreach ($file in 'Lab.xml', 'Machines.xml') {
        $path = Join-Path $Directory $file
        if (-not (Test-Path -LiteralPath $path)) { continue }

        $xml = Read-LabFile -Path $path
        foreach ($node in $xml.SelectNodes('/Lab/DefaultVirtualizationEngine | /Lab/VirtualNetworks/VirtualNetwork/@HostType | /*/Machine/HostType')) {
            $name = Get-NodeText -Node $node
            if ($name -and $name -ne 'HyperV') { return $name }
        }
        if ($xml.SelectSingleNode('/Lab/AzureSettings')) { return 'Azure' }
    }

    $null
}

function Assert-HyperVLab {
    <#
    .SYNOPSIS
        Refuses a lab with parts outside Hyper-V.
    .DESCRIPTION
        For such a lab AutomatedLab's commands would contact Azure, where this job has no sign-in, and commands
        that look up VMs by name would act on a VM here that only shares the name.
    #>
    param([string]$LabName, [string]$Command)

    $platform = Get-OtherPlatform -Directory (Get-LabStorePath -LabName $LabName)
    if ($platform) {
        throw "'$LabName' is not a Hyper-V lab: it has parts on $platform. $Command only works on Hyper-V labs, so nothing was changed."
    }
}

function Get-OtherLabs {
    <#
    .SYNOPSIS
        The folders of all labs except one. Without those that somebody else can change: everybody may add a lab to the
        store, and could otherwise stop the removal of a real one by naming its machines.
    #>
    param([string]$LabName)

    $store = Split-Path -Path (Get-LabStorePath -LabName $LabName) -Parent
    if (-not (Test-Path -LiteralPath $store)) { return }
    foreach ($lab in Get-ChildItem -LiteralPath $store -Directory -Force) {
        if ($lab.Name -ieq $LabName) { continue }
        $problem = Find-ProblemInFolder -Path $lab.FullName -Kind 'Definitions' -AlsoOwnUser
        if ($problem) { Send-Log -Level 'Warning' -Message "The lab '$($lab.Name)' is ignored: $problem" } else { $lab }
    }
}

function Get-HyperVMachinesFromLabDirectory {
    <#
    .SYNOPSIS
        Machines a lab directory's Machines.xml places on Hyper-V, with the names of their VMs.
    #>
    param([string]$Directory)

    $file = Join-Path $Directory 'Machines.xml'
    if (-not (Test-Path -LiteralPath $file)) { return @() }

    $xml = Read-LabFile -Path $file
    @($xml.DocumentElement.SelectNodes('Machine') | ForEach-Object {
        $platform = $_.SelectSingleNode('HostType')
        if ($platform -and $platform.InnerText.Trim() -and $platform.InnerText.Trim() -ne 'HyperV') { return }

        $name = $_.SelectSingleNode('Name')
        if (-not $name -or -not $name.InnerText) { return }

        # AutomatedLab names the VM after FriendlyName when there is one.
        $friendly = $_.SelectSingleNode('FriendlyName')
        $resource = if ($friendly -and $friendly.InnerText.Trim()) { $friendly.InnerText } else { $name.InnerText }
        @{ Name = $name.InnerText; ResourceName = $resource }
    })
}

function Get-MachineNamesFromLabDirectory {
    <#
    .SYNOPSIS
        Hyper-V VM names defined by a lab directory's Machines.xml.
    #>
    param([string]$Directory)

    @(Get-HyperVMachinesFromLabDirectory -Directory $Directory | ForEach-Object { $_.ResourceName })
}

function Assert-LabCanBeRemoved {
    <#
    .SYNOPSIS
        Refuses to remove a lab whose VMs another lab also defines.
    .DESCRIPTION
        Remove-Lab deletes VMs by name. A lab directory that was copied (for example
        lab1-backup-*) defines the same VM names, so removing either one would
        delete the other's virtual machines.
    #>
    param([string]$LabName)

    $own = @(Get-MachineNamesFromLabDirectory -Directory (Get-LabStorePath -LabName $LabName))
    if ($own.Count -eq 0) { return }

    $conflicts = @()
    foreach ($other in Get-OtherLabs -LabName $LabName) {
        $shared = @(Get-MachineNamesFromLabDirectory -Directory $other.FullName |
            Where-Object { $own -contains $_ })   # -contains is case-insensitive

        if ($shared.Count -gt 0) {
            $conflicts += "'$($other.Name)' (shares $($shared.Count) machine(s), e.g. $($shared[0]))"
        }
    }

    if ($conflicts.Count -gt 0) {
        throw ("Refusing to remove '$LabName': its virtual machines are also defined by " +
            ($conflicts -join ', ') +
            ". Removing it would delete those machines. Delete the duplicate lab definition first.")
    }
}

function Assert-OwnDiskFolder {
    <#
    .SYNOPSIS
        Refuses to remove a machine when more than the machine would be deleted: AutomatedLab deletes the whole folder that
        holds its first disk.
    #>
    param($Vm, [string]$Name, [string]$ResourceName)

    $disk = @(Get-VMHardDiskDrive -VM $Vm | Select-Object -First 1)
    if ($disk.Count -eq 0) { return }

    $folder = Split-Path -Path $disk[0].Path -Parent
    if ((Split-Path -Path $folder -Leaf) -ine $ResourceName) {
        throw "Refusing to remove '$Name': its disk is in '$folder', which is not a folder named after the VM, so deleting it could delete other files."
    }
}

function Remove-HyperVLab {
    <#
    .SYNOPSIS
        Removes a lab with its machines, and makes sure that nothing of it is left.
    .DESCRIPTION
        Remove-Lab goes on after an error, and depends on it. When the first error stops it, the machines are gone, and the
        definition, the entries in the hosts file and the switches stay.
    #>
    param([string]$LabName, [string[]]$Machines)

    $switches = @((Get-Lab).VirtualNetworks | ForEach-Object { "$($_.ResourceName)" })

    # Remove-Lab loads the lab, but not its definition. It asks for that one too, and gets an error of .NET when nobody has
    # loaded it. Such an error ends a job, whatever the preference says.
    $null = Import-LabDefinition -Name $LabName

    $errors = New-Object System.Collections.ArrayList
    $before = $global:ErrorActionPreference
    $global:ErrorActionPreference = 'Continue'
    try {
        Remove-Lab -Name $LabName -Confirm:$false *>&1 | ForEach-Object {
            if ($_ -is [System.Management.Automation.ErrorRecord]) { $null = $errors.Add("$_") } else { $_ }
        }
    }
    finally { $global:ErrorActionPreference = $before }

    # It reports every switch that it did not make as an error, although nothing is wrong then.
    foreach ($name in $switches | Where-Object { Test-VMSwitch -Name $_ }) { Send-Log -Message "The virtual switch '$name' stays: this lab did not make it, or other machines use it." }
    $errors = @($errors | Where-Object { $_ -notlike 'Cannot remove virtual network *' -and $_ -notlike '* metadata of network switch *' })
    $reason = if ($errors) { " AutomatedLab says: $($errors[0])" }

    $left = @($Machines | Where-Object { Get-VM -Name $_ -ErrorAction SilentlyContinue })
    if ($left) { throw "These machines of '$LabName' are still there: $($left -join ', ').$reason" }
    $folder = Get-LabStorePath -LabName $LabName
    if (Test-Path -LiteralPath (Join-Path $folder 'Lab.xml')) { throw "The machines of '$LabName' are gone, but its definition is still there.$reason" }

    # A switch that the lab made is gone with it, and the note about it stays. The folder would look like a lab that was
    # never finished.
    foreach ($note in Get-ChildItem -LiteralPath $folder -Filter 'Network_*.xml' -ErrorAction SilentlyContinue) {
        if (-not (Test-VMSwitch -Name $note.BaseName.Substring('Network_'.Length))) { Remove-Item -LiteralPath $note.FullName }
    }
    if ((Test-Path -LiteralPath $folder) -and -not (Get-ChildItem -LiteralPath $folder -Force)) { Remove-Item -LiteralPath $folder }

    # The same for a machine that was never made. All others are gone, as seen above.
    foreach ($message in $errors | Where-Object { $_ -notlike 'Cannot remove machine *' }) { Send-Log -Level 'Warning' -Message $message }
}

function Test-VMSwitch {
    param([string]$Name)
    [bool](Get-VMSwitch -Name ([WildcardPattern]::Escape($Name)) -ErrorAction SilentlyContinue)
}

function Get-LabMachineOrThrow {
    param([string]$MachineName)

    if (-not $MachineName) { throw 'machineName is required.' }
    $machine = Get-LabVM -ComputerName $MachineName -ErrorAction SilentlyContinue
    if (-not $machine) { throw "Machine '$MachineName' is not part of this lab." }
    $machine
}

function Assert-CheckpointName {
    param([string]$Name)

    if (-not $Name -or $Name -match '[\x00-\x1f]') { throw 'checkpointName is required.' }
}

function Invoke-LabLifecycleCommand {
    param([string]$Command, [hashtable]$Parameters)

    $labName = $Parameters['labName']
    Assert-LabName -Name $labName
    Assert-HyperVLab -LabName $labName -Command $Command

    if ($Command -eq 'RemoveLab') {
        Assert-LabCanBeRemoved -LabName $labName
        $machines = Get-MachineNamesFromLabDirectory -Directory (Get-LabStorePath -LabName $labName)
        foreach ($name in $machines) {
            foreach ($vm in @(Get-VM -Name $name -ErrorAction SilentlyContinue)) { Assert-OwnDiskFolder -Vm $vm -Name $name -ResourceName $name }
        }
    }

    $null = Import-Lab -Name $labName -NoValidation -NoDisplay -ErrorAction Stop

    switch ($Command) {
        'RemoveLab' { Remove-HyperVLab -LabName $labName -Machines $machines }
        'StartLab' { $null = Start-LabVM -All -Wait }
        'StopLab' { $null = Stop-LabVM -All -Wait }
        'StartLabVM' {
            $machine = Get-LabMachineOrThrow -MachineName $Parameters['machineName']
            $null = Start-LabVM -ComputerName $machine.Name -Wait
        }
        'StopLabVM' {
            $machine = Get-LabMachineOrThrow -MachineName $Parameters['machineName']
            $null = Stop-LabVM -ComputerName $machine.Name -Wait
        }
        'CheckpointLab' {
            Assert-CheckpointName -Name $Parameters['checkpointName']
            $null = Checkpoint-LabVM -All -SnapshotName $Parameters['checkpointName']
        }
        'RestoreLabCheckpoint' {
            Assert-CheckpointName -Name $Parameters['checkpointName']
            $null = Restore-LabVMSnapshot -All -SnapshotName $Parameters['checkpointName']
        }
        'RemoveLabCheckpoint' {
            Assert-CheckpointName -Name $Parameters['checkpointName']
            # Remove-LabVMSnapshot has no -All; -AllMachines is the equivalent.
            $null = Remove-LabVMSnapshot -AllMachines -SnapshotName $Parameters['checkpointName']
        }
        default { throw "Unknown lifecycle command '$Command'." }
    }

    $result = @{ labName = $labName; command = $Command }
    if ($Parameters.ContainsKey('machineName')) { $result['machineName'] = $Parameters['machineName'] }
    if ($Parameters.ContainsKey('checkpointName')) { $result['checkpointName'] = $Parameters['checkpointName'] }
    Set-CommandResult $result
}

function Invoke-ExportLabCommand {
    param([hashtable]$Parameters)

    $labName = $Parameters['labName']
    $destination = $Parameters['destinationPath']

    Assert-LabName -Name $labName
    if (-not $destination -or -not [System.IO.Path]::IsPathRooted($destination)) {
        throw 'destinationPath must be an absolute path.'
    }
    Assert-HyperVLab -LabName $labName -Command 'ExportLab'

    $null = Import-Lab -Name $labName -NoValidation -NoDisplay -ErrorAction Stop

    $target = Join-Path $destination $labName
    $null = New-Item -ItemType Directory -Path $target -Force

    $exported = @()
    foreach ($machine in @(Get-LabVM -All)) {
        $vmName = if ($machine.ResourceName) { $machine.ResourceName } else { $machine.Name }
        Send-Log -Message "Exporting $vmName to $target."
        $null = Export-VM -Name $vmName -Path $target -ErrorAction Stop
        $exported += $vmName
    }

    Set-CommandResult @{ labName = $labName; destinationPath = $target; machines = @($exported) }
}

# --- ModifyLab ---------------------------------------------------------------
#
# Adds machines to, removes machines from and resizes machines of an existing lab.
#
# AutomatedLab 5.61 cmdlets this command uses. Each was confirmed to exist, and its
# parameters read, with Get-Command and the function source in the installed module.
# Nothing was run against a lab or a VM while writing this.
#   AutomatedLabCore       Import-Lab (-Name | -Path, -NoValidation, -NoDisplay), Get-LabVM,
#                          Remove-LabVM (-ComputerName), Start-LabVM, Install-Lab (phase switches)
#   AutomatedLabDefinition Import-LabDefinition (-Name), Get-LabDefinition,
#                          Get-LabMachineDefinition (-ComputerName | -All),
#                          Add-LabMachineDefinition, Remove-LabMachineDefinition (-Name),
#                          Export-LabDefinition (-Force)
#   Hyper-V                Get-VM, Set-VM (-ProcessorCount, -MemoryStartupBytes)
#
# Two module states are involved and they are separate:
#   Import-Lab            fills the state Get-Lab, Remove-LabVM and Install-Lab read.
#   Import-LabDefinition  fills the state Get-LabMachineDefinition, Add-/Remove-LabMachineDefinition
#                         and Export-LabDefinition read and write.
# Import-LabDefinition and Import-Lab both call Clear-Lab, which is in AutomatedLabCore and sets
# the $Script:data that Get-Lab returns to $null (verified in the module source). So
# Import-LabDefinition after Import-Lab leaves Remove-LabVM without a lab. The order below
# therefore loads the definition first (validate), then Import-Lab (host steps), then the
# definition again (write).
#
# Order, chosen so everything that can fail cheaply fails before anything is deleted:
#   1  refuse unsafe requests, back up Lab.xml, Machines.xml and Disks.xml
#   A  Import-LabDefinition, run the add script, check the removals and resizes are defined,
#      all in memory (an unknown OS, a bad network or a duplicate name stops here)
#   B  Import-Lab; check every removal can be done safely (the VM folder is the VM's own);
#      Remove-LabVM for each removed machine; Set-VM for each resize on a VM that is off
#   C  Import-LabDefinition again, drop what was removed, set the new sizes, run the add script
#      again, Export-LabDefinition -Force, so the lab store lists exactly what exists now
#   D  Import-Lab on the exported file, then the Install-Lab phases the new machines need
# If a step in B fails, C still records what was removed, no machine is added, and the job fails
# with a message and the path of the definition backup.
#
# Install-Lab does not touch existing machines destructively. New-LabVM -> New-LWHypervVM
# returns with the warning "The machine '...' does already exist" for a VM that is there, and
# Install-LabRootDcs skips a machine for which Test-LabADReady is true. Install-Lab is still not
# run whole: StartRemainingMachines and PostInstallations would start every stopped VM of the
# lab and rerun post-installation activities, so only the phases the new machines need run.

function Assert-MachineName {
    param([string]$Name)

    if ($Name -notmatch '^[A-Za-z0-9][A-Za-z0-9-]{0,14}$') { throw "'$Name' is not a valid machine name." }
}

function Assert-ModifiableLab {
    <#
    .SYNOPSIS
        Refuses to modify a lab that is a copy of another, and to remove a machine another lab also defines.
    .DESCRIPTION
        Remove-LabVM deletes by VM name, so a backup copy of a lab (mylab-backup-*) or an
        extension lab that redefines machines would delete the other lab's VMs.
    #>
    param([string]$LabName, [string[]]$Remove)

    $machines = @(Get-HyperVMachinesFromLabDirectory -Directory (Get-LabStorePath -LabName $LabName))
    $own = @($machines | ForEach-Object { $_.ResourceName })
    if ($own.Count -eq 0) { throw "Lab '$LabName' defines no machines, so there is nothing to modify." }

    $sharedWith = @{}
    foreach ($other in Get-OtherLabs -LabName $LabName) {
        foreach ($name in @(Get-MachineNamesFromLabDirectory -Directory $other.FullName)) {
            if ($own -contains $name) { $sharedWith["$name"] = $other.Name }
        }
    }

    if ($sharedWith.Count -ge $own.Count) {
        throw "Refusing to modify '$LabName': every machine in it is also defined by another lab, so it is a copy. Modify the original lab."
    }

    foreach ($machine in $machines) {
        if ($Remove -contains $machine.Name -and $sharedWith.ContainsKey($machine.ResourceName)) {
            throw "Refusing to remove '$($machine.Name)': lab '$($sharedWith[$machine.ResourceName])' also defines it, so its VM would be deleted from under that lab."
        }
    }
}

function Backup-LabDefinitionFiles {
    <#
    .SYNOPSIS
        Copies the lab's definition files into the state folder (not the lab store, where a copy would show up as another lab).
    #>
    param([string]$LabName)

    $source = Get-LabStorePath -LabName $LabName
    $root = Use-StateSubdirectory -Name 'LabBackups'
    $target = Join-Path $root ('{0}-{1}' -f $LabName, (Get-Date -Format 'yyyyMMdd-HHmmss'))
    (New-Object System.IO.DirectoryInfo($target)).Create((New-StateSecurity -Directory))

    foreach ($file in 'Lab.xml', 'Machines.xml', 'Disks.xml') {
        $path = Join-Path $source $file
        if (-not (Test-Path -LiteralPath $path)) { continue }
        Write-NewFile -Path (Join-Path $target $file) -Text ([System.IO.File]::ReadAllText($path))
    }

    $target
}

function Invoke-ModifyAddScript {
    <#
    .SYNOPSIS
        Runs the add script and returns the names of the machine definitions it added.
    .DESCRIPTION
        Dot-sourced so the definitions land in this session's AutomatedLab definition state.
    #>
    param([string]$Text)

    $before = @(Get-LabMachineDefinition -All | ForEach-Object { $_.Name })
    . ([scriptblock]::Create($Text))
    @(Get-LabMachineDefinition -All | Where-Object { $before -notcontains $_.Name } | ForEach-Object { $_.Name })
}

function Get-ModifyPhaseNames {
    <#
    .SYNOPSIS
        The Install-Lab phases new machines need: the infrastructure phases, and those of their roles.
    .DESCRIPTION
        The lab has to be loaded, because AutomatedLab says who has a role. It knows that SQLServer2022 is one of the
        roles of SQLServer.
    #>
    param([string[]]$AddedNames)

    $names = @('NetworkSwitches', 'BaseImages', 'VMs')
    foreach ($phase in $script:InstallPhases) {
        # A new lab always runs it, so the table names no roles for it.
        $roles = if ($phase.Name -eq 'Domains') { 'RootDC', 'FirstChildDC', 'DC', 'Routing' } else { $phase['Roles'] }
        if ($roles -and (Get-LabVM -Role $roles | Where-Object { $AddedNames -contains $_.Name })) { $names += $phase.Name }
    }

    , $names
}

function Invoke-ModifyLabCommand {
    param([hashtable]$Parameters)

    $labName = $Parameters['labName']
    Assert-LabName -Name $labName

    $addScript = "$($Parameters['addScript'])"
    $remove = @($Parameters['removeMachines'] | Where-Object { $_ } | ForEach-Object { "$_" })
    $resize = @($Parameters['resize'] | Where-Object { $_ })

    foreach ($name in $remove) { Assert-MachineName -Name $name }
    foreach ($item in $resize) {
        Assert-MachineName -Name "$($item.name)"
        $cpu = [int]$item.processors
        $memory = [int]$item.memoryMb
        if ($cpu -lt 1 -or $cpu -gt 64) { throw "processors for '$($item.name)' must be between 1 and 64." }
        if ($memory -lt 128 -or $memory -gt 131072) { throw "memoryMb for '$($item.name)' must be between 128 and 131072." }
    }

    if (-not $addScript.Trim() -and $remove.Count -eq 0 -and $resize.Count -eq 0) { throw 'ModifyLab has nothing to do.' }

    # The add script comes from the app and only defines machines. Anything else is refused.
    if ($addScript -match '(?i)New-LabDefinition|Install-Lab\b|Remove-Lab\b|Remove-LabVM|Stop-LabVM|Set-LabInstallationCredential|Invoke-Expression|\biex\b') {
        throw 'addScript may only add machine definitions.'
    }

    Assert-HyperVLab -LabName $labName -Command 'ModifyLab'
    Assert-ModifiableLab -LabName $labName -Remove $remove
    if ($addScript.Trim()) { Assert-LabSources -LabName $labName }

    $backup = Backup-LabDefinitionFiles -LabName $labName
    Send-Log -Message "Saved a copy of the lab definition to $backup."

    # ---- A: validate in memory. Nothing is deleted or written yet. ----
    # Import-LabDefinition runs Clear-Lab, which clears the state Get-Lab reads (Clear-Lab lives in
    # AutomatedLabCore and sets its $Script:data to $null), so Import-Lab has to come AFTER this
    # phase for Remove-LabVM to work. That is why the definition is loaded twice.
    Send-Progress -Stage 'Check' -Message 'Checking the change' -StageIndex 1 -StageCount 0
    $null = Import-LabDefinition -Name $labName

    $added = @()
    if ($addScript.Trim()) {
        $added = @(Invoke-ModifyAddScript -Text $addScript)
        if ($added.Count -eq 0) { throw 'The add script did not define a machine.' }
        Assert-MachineFolder -Path "$((Get-LabDefinition).Target.Path)" -Machines @(Get-LabMachineDefinition -All | ForEach-Object { $_.ResourceName })
    }

    foreach ($name in $remove) {
        if (-not (Get-LabMachineDefinition -ComputerName $name)) { throw "'$name' is not defined in lab '$labName'." }
    }

    foreach ($item in $resize) {
        if (-not (Get-LabMachineDefinition -ComputerName "$($item.name)")) { throw "'$($item.name)' is not defined in lab '$labName'." }
    }

    # ---- B: the host. Import-Lab fills the state Remove-LabVM and Get-LabVM read. ----
    Send-Progress -Stage 'Load' -Message 'Loading the lab' -StageIndex 2 -StageCount 0
    $null = Import-Lab -Name $labName -NoValidation -NoDisplay -ErrorAction Stop

    # Pre-flight for removals: nothing is deleted until every one passes.
    $doomed = @()
    foreach ($name in $remove) {
        $labVm = Get-LabVM -ComputerName $name -ErrorAction SilentlyContinue
        $resource = if ($labVm -and $labVm.ResourceName) { $labVm.ResourceName } else { $name }
        $hvVm = @(Get-VM -Name $resource -ErrorAction SilentlyContinue)

        if ($hvVm.Count -gt 1) {
            throw "More than one VM is named '$resource'. Rename one in Hyper-V Manager before removing it."
        }

        if ($hvVm.Count -eq 1) { Assert-OwnDiskFolder -Vm $hvVm[0] -Name $name -ResourceName $resource }

        $doomed += @{ Name = $name; Resource = $resource; HasVm = ($hvVm.Count -eq 1) }
    }

    $removed = @()
    $problems = @()
    $step = 2
    foreach ($item in $doomed) {
        $step++
        try {
            if ($item.HasVm) {
                Send-Progress -Stage 'Remove' -Message "Removing $($item.Name) and its disks" -StageIndex $step -StageCount 0
                Remove-LabVM -ComputerName $item.Name -ErrorAction Stop
                if (Get-VM -Name $item.Resource -ErrorAction SilentlyContinue) {
                    throw "The VM '$($item.Resource)' still exists after Remove-LabVM."
                }
            }
            else {
                Send-Log -Message "'$($item.Name)' has no virtual machine; only its definition is removed."
            }

            $removed += $item.Name
        }
        catch {
            # Stop at the first failure. What was removed so far is still taken out of the definition below.
            $problems += "Could not remove '$($item.Name)': $($_.Exception.Message)"
            break
        }
    }

    # Resize. Hyper-V refuses a processor or memory change on a VM that is not off, so such a VM is skipped.
    $resized = @()
    $pending = @()
    if ($problems.Count -eq 0) {
        foreach ($item in $resize) {
            $name = "$($item.name)"
            $labVm = Get-LabVM -ComputerName $name -ErrorAction SilentlyContinue
            $resource = if ($labVm -and $labVm.ResourceName) { $labVm.ResourceName } else { $name }
            $hvVm = @(Get-VM -Name $resource -ErrorAction SilentlyContinue)
            $step++

            if ($hvVm.Count -gt 1) { $problems += "More than one VM is named '$resource'; not resized."; continue }

            if ($hvVm.Count -eq 1) {
                if ($hvVm[0].State -ne 'Off') {
                    $pending += $name
                    Send-Log -Message "'$name' is $($hvVm[0].State), not Off. The new size is not applied; turn it off and apply again." -Level 'Warning'
                    continue
                }

                Send-Progress -Stage 'Resize' -Message "Resizing $name" -StageIndex $step -StageCount 0
                try {
                    Set-VM -VM $hvVm[0] -ProcessorCount ([int]$item.processors) -MemoryStartupBytes ([int64]$item.memoryMb * 1MB) -ErrorAction Stop
                }
                catch {
                    $problems += "Could not resize '$name': $($_.Exception.Message)"
                    continue
                }
            }

            # Applied to the VM, or the machine is not deployed and only the definition changes.
            $resized += $item
        }
    }

    # ---- C: write the definition. Adds are defined only when nothing above failed. ----
    $phases = @()
    $changedDefinition = ($removed.Count -gt 0) -or ($resized.Count -gt 0) -or (($added.Count -gt 0) -and ($problems.Count -eq 0))
    if ($changedDefinition) {
        Send-Progress -Stage 'Export' -Message 'Saving the lab definition' -StageIndex ($step + 1) -StageCount 0

        $null = Import-LabDefinition -Name $labName
        foreach ($name in $removed) { Remove-LabMachineDefinition -Name $name }

        foreach ($item in $resized) {
            $definition = Get-LabMachineDefinition -ComputerName "$($item.name)"
            $definition.Processors = [int]$item.processors
            $definition.Memory = [int64]$item.memoryMb * 1MB
        }

        if ($problems.Count -eq 0 -and $added.Count -gt 0) { $null = Invoke-ModifyAddScript -Text $addScript }

        $null = Export-LabDefinition -Force
    }

    # ---- D: install what the new machines need ----
    # Note: the VMs phase also creates any OTHER machine the lab defines but has not deployed.
    if ($problems.Count -eq 0 -and $added.Count -gt 0) {
        Assert-TrustedLab -LabName $labName -Again   # by default everybody may add a file while AutomatedLab replaces one
        $null = Import-Lab -Path (Get-LabDefinition).LabFilePath -NoValidation -NoDisplay -ErrorAction Stop

        $wanted = Get-ModifyPhaseNames -AddedNames $added
        # With the domains, AutomatedLab would also restart every router of the lab.
        $without = if (-not (Get-LabVM -Role Routing | Where-Object { $added -contains $_.Name })) { 'Routing' }
        $phases = Invoke-InstallPhases -Wanted $wanted -Without $without -StageOffset ($step + 1) -ExtraStages 1

        Send-Progress -Stage 'Start' -Message 'Starting the new machines' -StageIndex ($step + 2 + @($phases).Count) -StageCount ($step + 2 + @($phases).Count)
        $null = Start-LabVM -ComputerName $added -Wait
        Disable-PasswordExpiry -Machines $added
        Remove-AnswerFiles -Machines $added
        Assert-RoleFeatures -Machines $added
    }

    if ($problems.Count -gt 0) {
        throw ("Some steps failed. " + ($problems -join ' ') + " Backup of the definition: $backup")
    }

    $resizedNames = @($resized | ForEach-Object { "$($_.name)" })

    Set-CommandResult @{
        labName       = $labName
        added         = @($added)
        removed       = @($removed)
        resized       = @($resizedNames)
        pendingResize = @($pending)
        phasesRun     = @($phases)
        backupPath    = $backup
    }
}

function Invoke-RunScriptCommand {
    <#
    .SYNOPSIS
        Runs an arbitrary script the user approved in the UI.
    .DESCRIPTION
        Output objects become the result, as JSON (depth 4, truncated to about
        200 KB). Streams become log records with their level.
    #>
    param([hashtable]$Parameters)

    $scriptText = $Parameters['script']
    if (-not $scriptText) { throw 'script is required.' }

    $limit = 200KB
    $userScript = [scriptblock]::Create($scriptText)

    $script:CollectedOutput = New-Object System.Collections.ArrayList
    $script:CollectOutput = $true
    try {
        # Run in a child scope of this one; its output flows into Invoke-Streamed's
        # pipeline, which collects it.
        $null = Invoke-Streamed -Body { & $userScript }
    }
    finally {
        $script:CollectOutput = $false
    }

    $objects = @($script:CollectedOutput)
    $script:CollectedOutput = $null

    $json = '[]'
    if ($objects.Count -gt 0) {
        try { $json = ConvertTo-Json -InputObject $objects -Depth 4 -Compress }
        catch { $json = ConvertTo-Json -InputObject @($objects | ForEach-Object { "$_" }) -Compress }
    }

    $truncated = $false
    if ($json.Length -gt $limit) {
        $json = $json.Substring(0, $limit)
        $truncated = $true
    }

    Set-CommandResult @{ outputJson = $json; truncated = $truncated; objectCount = $objects.Count }
}

function Invoke-QuickCommand {
    param([string]$Command, [hashtable]$Parameters)

    Set-LabFolders -Parameters $Parameters
    switch ($Command) {
        'Ping' { Invoke-PingCommand }
        'GetModuleInfo' { Invoke-GetModuleInfoCommand }
        'GetLabSources' { Invoke-GetLabSourcesCommand }
        'GetHostVirtualSwitches' { Invoke-GetHostVirtualSwitchesCommand }
        'GetAvailableOperatingSystems' { Invoke-GetAvailableOperatingSystemsCommand }
        default { throw "Unknown command '$Command'." }
    }
}

function Get-TrustedHosts { (Get-Item -Path Microsoft.WSMan.Management\WSMan::localhost\Client\TrustedHosts -Force).Value }

function Assert-LabRemoting {
    <#
    .SYNOPSIS
        Stops a job when this computer may not connect to lab machines the way AutomatedLab does.
    .DESCRIPTION
        Import-Lab tests the same for every lab, and asks whether to change it. A job has nobody to answer, so it would
        fail there, for a new lab after its definition was saved. It is a decision of the user, so a job never makes it.
    #>
    # AutomatedLab's test also accepts a list with more than '*' in it, and Import-Lab then refuses that list.
    if ((Test-LabHostRemoting) -and (Get-TrustedHosts) -eq '*') { return }

    throw ("PowerShell remoting to lab machines is not set up on this computer. AutomatedLab needs it, and it lets this computer send credentials to any host. " +
        "If you want that, open Capabilities and set up 'Connecting to lab machines', then try again. Nothing was changed.")
}

function Invoke-LongCommand {
    param([string]$Command, [hashtable]$Parameters)

    # All others load a lab.
    if ($Command -ne 'RunScript') {
        Assert-LabRemoting
        Assert-TrustedLab -LabName "$($Parameters['labName'])"
        Set-LabFolders -Parameters $Parameters
    }

    switch ($Command) {
        'DeployLab' { Invoke-DeployLabCommand -Parameters $Parameters }
        'InstallLab' { Invoke-InstallLabCommand -Parameters $Parameters }
        'ExportLab' { Invoke-ExportLabCommand -Parameters $Parameters }
        'ModifyLab' { Invoke-ModifyLabCommand -Parameters $Parameters }
        'DeployAzureLab' { Invoke-DeployAzureLabCommand -Parameters $Parameters }
        'InstallAzureLab' { Invoke-InstallAzureLabCommand -Parameters $Parameters }
        'ModifyAzureLab' { Invoke-ModifyAzureLabCommand -Parameters $Parameters }
        'RemoveAzureLab' { Invoke-RemoveAzureLabCommand -Parameters $Parameters }
        'RunScript' { Invoke-RunScriptCommand -Parameters $Parameters }
        { $_ -in 'StartLab', 'StopLab', 'StartLabVM', 'StopLabVM', 'RemoveLab',
                 'CheckpointLab', 'RestoreLabCheckpoint', 'RemoveLabCheckpoint' } {
            Invoke-LabLifecycleCommand -Command $Command -Parameters $Parameters
        }
        default { throw "Unknown command '$Command'." }
    }

    # A 'break' outside of a loop ends every function up to the next loop or switch, such as the one above, and it is no
    # error. AutomatedLab has some of these. Each command says at its end what it has done, so without that it did not get there.
    if ($null -eq $script:CommandResult) {
        throw "$(if ($Command -eq 'RunScript') { 'The script' } else { 'AutomatedLab' }) stopped in the middle and did not say why. The last lines of the log can help."
    }
}

function ConvertTo-Hashtable {
    param($Object)

    $result = @{}
    if ($null -eq $Object) { return $result }

    foreach ($property in $Object.PSObject.Properties) {
        $result[$property.Name] = $property.Value
    }
    $result
}

# --- serve mode --------------------------------------------------------------

function Invoke-Request {
    param([string]$Json)

    $request = $null
    try { $request = ConvertFrom-Json -InputObject $Json -ErrorAction Stop }
    catch {
        $script:CurrentRequestId = ''
        Send-Error -Message 'Malformed request JSON.' -Details $_.Exception.Message
        return
    }

    $script:CurrentRequestId = if ($request.PSObject.Properties['id']) { $request.id } else { '' }
    $command = if ($request.PSObject.Properties['command']) { $request.command } else { '' }

    $parameters = @{}
    if ($request.PSObject.Properties['parameters']) {
        $parameters = ConvertTo-Hashtable -Object $request.parameters
    }

    try {
        if ($script:LongCommands -contains $command) {
            throw "'$command' runs as a job. Start it with StartJobAsync; the warm worker only serves quick commands."
        }

        $data = Invoke-Streamed -Body { Invoke-QuickCommand -Command $command -Parameters $parameters }
        Send-Result -Data $data
    }
    catch {
        Send-Error -Message $_.Exception.Message -Details ($_ | Out-String)
    }
}

function New-WorkerPipe {
    <#
    .SYNOPSIS
        The pipe the app talks to the worker through. Without rights of its own, everybody on this computer could connect
        and keep its only connection busy.
    #>
    param([string]$Name)

    $security = New-Object System.IO.Pipes.PipeSecurity
    foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {   # SYSTEM, Administrators
        $security.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule(
            (New-Object System.Security.Principal.SecurityIdentifier($sid)), 'FullControl', 'Allow')))
    }

    New-Object System.IO.Pipes.NamedPipeServerStream(
        $Name, [System.IO.Pipes.PipeDirection]::InOut, 1, [System.IO.Pipes.PipeTransmissionMode]::Byte,
        [System.IO.Pipes.PipeOptions]::Asynchronous, 0, 0, $security)
}

function Wait-ForApp {
    <#
    .SYNOPSIS
        Waits until the app connects. False when the app was uninstalled: this process outlives it, and nobody would end it.
    #>
    param([System.IO.Pipes.NamedPipeServerStream]$Pipe, [string]$ScriptPath = $PSCommandPath, [int]$Seconds = 10)

    $connection = $Pipe.BeginWaitForConnection($null, $null)
    while (-not $connection.AsyncWaitHandle.WaitOne($Seconds * 1000)) {
        if (-not (Test-Path -LiteralPath $ScriptPath)) { return $false }
    }

    $Pipe.EndWaitForConnection($connection)
    $true
}

function Start-WorkerServer {
    Use-CertificatesOfTheComputer
    Import-AutomatedLab

    $lockFile = Join-Path $StateDirectory 'worker.lock'
    if (Test-Path -LiteralPath $lockFile) { Assert-TrustedPath -Path $lockFile; Remove-Item -LiteralPath $lockFile -Force }
    # processStart identifies this exact process: pids are reused, so the app
    # checks pid + start time before trusting a lock file.
    $identity = @{
        pid          = $PID
        pipeName     = $PipeName
        startedAt    = (Get-Date).ToUniversalTime().ToString('o')
        processStart = (Get-Process -Id $PID).StartTime.ToUniversalTime().ToString('o')
    } | ConvertTo-Json

    # In one go: the app looks for this file all the time, and opening it a second time would fail when it does so just then.
    $stream = New-StateFileStream -Path $lockFile
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($identity)
        $stream.Write($bytes, 0, $bytes.Length)
    }
    finally { $stream.Dispose() }

    try {
        while ($true) {
            $script:Pipe = New-WorkerPipe -Name $PipeName
            if (-not (Wait-ForApp -Pipe $script:Pipe)) { break }

            $encoding = New-Object System.Text.UTF8Encoding $false
            $reader = New-Object System.IO.StreamReader($script:Pipe, $encoding)
            $script:Writer = New-Object System.IO.StreamWriter($script:Pipe, $encoding)

            $script:CurrentRequestId = ''
            Send-Record -Record @{
                type                = 'ready'
                pid                 = $PID
                automatedLabVersion = (Get-Module AutomatedLab).Version.ToString()
            }

            try {
                while ($null -ne ($line = $reader.ReadLine())) {
                    if (-not $line.Trim()) { continue }
                    Invoke-Request -Json $line
                }
            }
            catch {
                # Client disconnected mid-request. Fall through and wait for the next.
            }
            finally {
                $script:Writer = $null
                $script:Pipe.Dispose()
                $script:Pipe = $null
            }
        }
    }
    finally {
        Remove-Item -Path $lockFile -Force -ErrorAction SilentlyContinue
    }
}

function Start-Worker {
    <#
    .SYNOPSIS
        Serves the app. When that is not possible, it leaves the reason in a file, because the app reads no output of this
        process: the worker outlives it.
    #>
    try { Start-WorkerServer }
    catch {
        $problem = $_
        try { Write-NewFile -Path (Join-Path $StateDirectory 'worker.error') -Text $problem.Exception.Message } catch { }
        throw $problem
    }
}

# --- job mode ----------------------------------------------------------------

function Get-SafeJobParameters {
    <#
    .SYNOPSIS
        The request parameters as they may appear in the job log: no secrets.
    #>
    param([string]$Command, [hashtable]$Parameters)

    if ($Command -eq 'RunScript') {
        # The user approved exactly this text, so it is the record of what ran.
        return @{ description = "$($Parameters['description'])"; script = "$($Parameters['script'])" }
    }

    $safe = @{}
    foreach ($key in $Parameters.Keys) {
        if ($key -match 'password|secret|credential|token|apikey|key$') { continue }
        if ($key -match 'script$') { $safe[$key] = "<$("$($Parameters[$key])".Length) characters>"; continue }
        $safe[$key] = $Parameters[$key]
    }
    $safe
}

function Read-JobRequest {
    <#
    .SYNOPSIS
        Reads the request file, then deletes it, whether or not reading worked.
    #>
    $requestRoot = [System.IO.Path]::GetFullPath((Use-StateSubdirectory -Name 'Requests')).TrimEnd('\') + '\'
    $full = [System.IO.Path]::GetFullPath($RequestFile)
    if (-not $full.StartsWith($requestRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'The request file is not in the request directory.'
    }

    try {
        Assert-TrustedPath -Path $full
        $raw = [System.IO.File]::ReadAllText($full, (New-Object System.Text.UTF8Encoding $false))
        ConvertFrom-Json -InputObject $raw -ErrorAction Stop
    }
    finally {
        Remove-Item -LiteralPath $full -Force -ErrorAction SilentlyContinue
    }
}

function Import-JobModules {
    <#
    .SYNOPSIS
        Loads AutomatedLab for the commands that need it.
    #>
    param([string]$Command, [hashtable]$Parameters)

    # A script only gets it when it asks.
    if ($Command -ne 'RunScript' -or ($Parameters.ContainsKey('importAutomatedLab') -and [bool]$Parameters['importAutomatedLab'])) {
        Import-AutomatedLab
        Set-LabFolders -Parameters $Parameters
        return
    }

    # It can still call AutomatedLab, and PowerShell then loads it.
    $settings = Get-SettingsModule
    if ($settings) { $null = Disable-StoredSettings -Module $settings }
}

function Invoke-JobMain {
    if ($RunJob -notmatch '^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$') {
        [Console]::Error.WriteLine("'$RunJob' is not a job id.")
        $script:ExitCode = 2
        return
    }

    $script:CurrentJobId = $RunJob
    $script:CurrentRequestId = $RunJob

    $command = 'Unknown'
    $parameters = @{}
    $request = $null
    $readError = $null

    try {
        $request = Read-JobRequest
        $command = "$($request.command)"
        $parameters = ConvertTo-Hashtable -Object $request.parameters
    }
    catch { $readError = $_ }

    # First record, before the slow module import, so the app sees the job at once.
    Send-Record -Record @{
        type         = 'jobStarted'
        id           = $RunJob
        jobId        = $RunJob
        command      = $command
        pid          = $PID
        processStart = (Get-Process -Id $PID).StartTime.ToUniversalTime().ToString('o')
        parameters   = (Get-SafeJobParameters -Command $command -Parameters $parameters)
    }

    try {
        if ($readError) { throw $readError }
        if ($script:LongCommands -notcontains $command) {
            throw "'$command' is not a job command."
        }

        Use-CertificatesOfTheComputer
        if ($command -ne 'RunScript') { Set-ModuleCommands } # a script runs as the user has read it
        $null = Invoke-Streamed -Body { Import-JobModules -Command $command -Parameters $parameters }
        $data = Invoke-Streamed -Body { Invoke-LongCommand -Command $command -Parameters $parameters }
        Send-Result -Data $data
        $script:ExitCode = 0
    }
    catch {
        Send-Error -Message $_.Exception.Message -Details ($_ | Out-String)
        $script:ExitCode = 1
    }
}

# --- entry point -------------------------------------------------------------

if ($PSCmdlet.ParameterSetName -eq 'Job') {
    $script:ExitCode = 1
    Invoke-JobMain
    exit $script:ExitCode
}
else {
    Start-Worker
}
