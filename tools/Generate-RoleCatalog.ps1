<#
.SYNOPSIS
    Generates LabManager.Core/Roles/RoleCatalogData.g.cs from the live
    [AutomatedLab.Roles] flags enum.

.DESCRIPTION
    The role list, its bit values and which entries are composite masks are facts
    owned by AutomatedLab, not by us. Generating them guarantees the catalogue
    cannot drift from the installed module.

    Run under Windows PowerShell 5.1 with AutomatedLab installed. Commit the
    generated file; re-run it when AutomatedLab is upgraded.

.EXAMPLE
    powershell.exe -File tools\Generate-RoleCatalog.ps1
#>
[CmdletBinding()]
param(
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'

if (-not $OutputPath) {
    $root = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
    $OutputPath = Join-Path $root '..\src\LabManager.Core\Roles\RoleCatalogData.g.cs'
}

Import-Module AutomatedLabDefinition -ErrorAction Stop

$enumType = [AutomatedLab.Roles]
$names = [enum]::GetNames($enumType)

# Category is our editorial grouping for the role picker, keyed by name pattern.
function Get-Category([string]$name) {
    switch -Regex ($name) {
        '^(RootDC|FirstChildDC|DC|ADDS)$'                { 'ActiveDirectory'; break }
        '^Ca(Root|Subordinate)$'                         { 'CertificateServices'; break }
        '^(FileServer|FailoverStorage|FailoverNode)$'    { 'FileAndStorage'; break }
        '^(DHCP|Routing)$'                               { 'Networking'; break }
        '^WebServer$'                                    { 'Web'; break }
        '^SQLServer'                                     { 'Database'; break }
        '^SharePoint'                                    { 'SharePoint'; break }
        '^Office'                                        { 'Productivity'; break }
        '^VisualStudio'                                  { 'Development'; break }
        '^(Tfs|AzDevOps)'                                { 'DevOps'; break }
        '^ADFS'                                          { 'Federation'; break }
        '^(WindowsAdminCenter|Orchestrator2012|DSCPullServer)$' { 'Management'; break }
        '^(Scvmm|SCVMM)'                                 { 'VirtualizationManagement'; break }
        '^(Scom|SCOM)'                                   { 'Monitoring'; break }
        '^Dynamics'                                      { 'Dynamics'; break }
        '^(RemoteDesktop|RDS$)'                          { 'RemoteDesktop'; break }
        '^ConfigurationManager$'                         { 'ConfigurationManager'; break }
        '^HyperV$'                                       { 'Virtualization'; break }
        default                                          { 'Other' }
    }
}

$displayNames = @{
    RootDC = 'Root Domain Controller'; FirstChildDC = 'First Child Domain Controller'
    DC = 'Additional Domain Controller'; ADDS = 'Active Directory Domain Services (all)'
    FileServer = 'File Server'; WebServer = 'Web Server (IIS)'; DHCP = 'DHCP Server'
    Routing = 'Routing and Remote Access'; CaRoot = 'Root Certificate Authority'
    CaSubordinate = 'Subordinate Certificate Authority'; DSCPullServer = 'DSC Pull Server'
    ADFS = 'AD Federation Services'; ADFSWAP = 'AD FS Web Application Proxy'
    ADFSProxy = 'AD FS Proxy'; FailoverStorage = 'Failover Cluster Storage'
    FailoverNode = 'Failover Cluster Node'; HyperV = 'Hyper-V Host (nested)'
    AzDevOps = 'Azure DevOps Server'; TfsBuildWorker = 'TFS Build Agent'
    WindowsAdminCenter = 'Windows Admin Center'; Orchestrator2012 = 'System Center Orchestrator 2012'
    ConfigurationManager = 'Configuration Manager'
    ScomManagement = 'SCOM Management Server'; ScomConsole = 'SCOM Console'
    ScomWebConsole = 'SCOM Web Console'; ScomReporting = 'SCOM Reporting'
    ScomGateway = 'SCOM Gateway'; SCOM = 'System Center Operations Manager (all)'
    SCVMM = 'System Center Virtual Machine Manager (all)'
    DynamicsFull = 'Dynamics (full)'; DynamicsFrontend = 'Dynamics Front End'
    DynamicsBackend = 'Dynamics Back End'; DynamicsAdmin = 'Dynamics Admin'
    Dynamics = 'Dynamics (all)'
    RemoteDesktopGateway = 'RD Gateway'; RemoteDesktopWebAccess = 'RD Web Access'
    RemoteDesktopSessionHost = 'RD Session Host'; RemoteDesktopConnectionBroker = 'RD Connection Broker'
    RemoteDesktopLicensing = 'RD Licensing'; RemoteDesktopVirtualizationHost = 'RD Virtualization Host'
    RDS = 'Remote Desktop Services (all)'; SharePoint = 'SharePoint (all)'
    SQLServer = 'SQL Server (all versions)'
}

$descriptions = @{
    RootDC = 'Creates a new forest and its first domain controller. A lab needs exactly one.'
    FirstChildDC = 'Creates a child domain under an existing root domain.'
    DC = 'Adds a replica domain controller to an existing domain.'
    ADDS = 'Composite mask covering RootDC, FirstChildDC and DC.'
    FileServer = 'Installs the File Server role and creates sample shares.'
    WebServer = 'Installs IIS with the common feature set.'
    DHCP = 'Installs and authorises a DHCP server for the lab network.'
    Routing = 'Installs Routing and Remote Access, allowing the machine to route between lab networks.'
    CaRoot = 'Installs an enterprise root certification authority.'
    CaSubordinate = 'Installs a subordinate CA, requiring a root CA in the lab.'
    DSCPullServer = 'Installs a Desired State Configuration pull server.'
    ADFS = 'Installs Active Directory Federation Services.'
    ADFSWAP = 'Installs the Web Application Proxy role for AD FS.'
    ADFSProxy = 'Installs the AD FS proxy role.'
    FailoverStorage = 'Provides iSCSI target storage for a failover cluster.'
    FailoverNode = 'Joins the machine to a failover cluster.'
    HyperV = 'Installs the Hyper-V role inside the VM, requiring nested virtualisation.'
    WindowsAdminCenter = 'Installs Windows Admin Center in gateway mode.'
    ConfigurationManager = 'Installs Microsoft Configuration Manager. Requires SQL Server.'
    TfsBuildWorker = 'Installs a build agent and registers it with a TFS or Azure DevOps server.'
}

$sb = New-Object System.Text.StringBuilder
$null = $sb.AppendLine('// <auto-generated>')
$null = $sb.AppendLine('//     Generated by tools/Generate-RoleCatalog.ps1 from [AutomatedLab.Roles].')
$null = $sb.AppendLine("//     AutomatedLab version: $((Get-Module AutomatedLabDefinition).Version)")
$null = $sb.AppendLine('//     Do not edit by hand; re-run the generator instead.')
$null = $sb.AppendLine('// </auto-generated>')
$null = $sb.AppendLine()
$null = $sb.AppendLine('namespace LabManager.Core.Roles;')
$null = $sb.AppendLine()
$null = $sb.AppendLine('public static partial class RoleCatalog')
$null = $sb.AppendLine('{')
$null = $sb.AppendLine("    /// <summary>The AutomatedLab version this catalogue was generated from.</summary>")
$null = $sb.AppendLine("    public const string GeneratedFromAutomatedLabVersion = `"$((Get-Module AutomatedLabDefinition).Version)`";")
$null = $sb.AppendLine()
$null = $sb.AppendLine('    private static readonly LabRole[] AllRoles =')
$null = $sb.AppendLine('    [')

foreach ($name in $names) {
    $value = [uint64]$enumType::$name
    $isComposite = -not (($value -ne 0) -and (($value -band ($value - 1)) -eq 0))

    # Which single-bit roles a composite mask expands to.
    $members = @()
    if ($isComposite) {
        foreach ($other in $names) {
            $ov = [uint64]$enumType::$other
            $otherIsSingle = ($ov -ne 0) -and (($ov -band ($ov - 1)) -eq 0)
            if ($otherIsSingle -and (($value -band $ov) -eq $ov)) { $members += $other }
        }
    }

    $display = if ($displayNames.ContainsKey($name)) { $displayNames[$name] } else { $name }
    $desc = if ($descriptions.ContainsKey($name)) { $descriptions[$name] } else { '' }
    $category = Get-Category $name
    $memberList = if ($members.Count -gt 0) { '[' + (($members | ForEach-Object { "`"$_`"" }) -join ', ') + ']' } else { '[]' }

    $null = $sb.AppendLine("        new() { Name = `"$name`", DisplayName = `"$display`", Category = RoleCategory.$category, Value = ${value}UL, IsComposite = $($isComposite.ToString().ToLower()), ComposedOf = $memberList, Description = `"$desc`" },")
}

$null = $sb.AppendLine('    ];')
$null = $sb.AppendLine('}')

$dir = Split-Path -Parent $OutputPath
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
[System.IO.File]::WriteAllText($OutputPath, $sb.ToString(), (New-Object System.Text.UTF8Encoding $false))

Write-Host "Wrote $($names.Count) roles to $OutputPath"

