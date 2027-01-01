# Stand-ins for AutomatedLab and the Az modules, for the tests of the worker's jobs. They keep state, and where it
# matters they do what AutomatedLab 5.60 does: which cmdlets it calls, with what, and in which order.

$global:Calls = New-Object System.Collections.ArrayList    # what was asked of Azure and AutomatedLab
$global:Azure = @{}                                        # every resource, by its id in lower case
$global:Sent = $null; $global:SentParameters = @{}         # the last template that reached Azure
$global:Sub = '/subscriptions/22222222-2222-2222-2222-222222222222'
$global:Fail = @{}                                         # what goes wrong, by place
$global:Answers = New-Object System.Collections.ArrayList  # what machines answer, one command after the other
$global:Busy = 0                                           # how often a machine says that Windows still sets up a role

function global:Note { param([string]$Text) $null = $global:Calls.Add($Text) }

# The folders of a test belong to whoever runs it.
function Assert-TrustedPath { param([string]$Path, [switch]$Directory) }
function New-StateSecurity {
    param([switch]$Directory)
    $security = if ($Directory) { New-Object System.Security.AccessControl.DirectorySecurity } else { New-Object System.Security.AccessControl.FileSecurity }
    $inherit = if ($Directory) { 'ContainerInherit, ObjectInherit' } else { 'None' }
    $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule([System.Security.Principal.WindowsIdentity]::GetCurrent().User, 'FullControl', $inherit, 'None', 'Allow')))
    $security
}

# Records go to the output instead of the job log.
function Send-Record { param([hashtable]$Record) [Console]::WriteLine((ConvertTo-Record -Record $Record)) }

# --- Az ------------------------------------------------------------------------

function global:Get-AzureToken { Add-Secret 'the-access-token'; [pscustomobject]@{ token = 'the-access-token'; account = 'admin@contoso.com' } }
function global:Disable-AzContextAutosave { param($Scope) Note "autosave off for $Scope" }
function global:Connect-AzAccount { [CmdletBinding()] param($AccessToken, $AccountId, $Tenant, $Subscription, $Scope) Note "connect $AccountId for $Scope" }
function global:Get-AzContext { [pscustomobject]@{ Subscription = [pscustomobject]@{ Id = '22222222-2222-2222-2222-222222222222' } } }

function global:Add-Resource {
    param([string]$Group, [string]$Type, [string]$Name, [hashtable]$Properties = @{}, [string]$State = 'Succeeded', $Tags)
    $path = $Name; $kind = $Type.Split('/')
    if ($kind.Count -gt 2) { $n = $Name.Split('/'); $path = "$($n[0])/$($kind[2])/$($n[1])"; $Type = "$($kind[0])/$($kind[1])" }
    $id = "$Sub/resourceGroups/$Group/providers/$Type/$path"
    $global:Azure[$id.ToLowerInvariant()] = [pscustomobject]@{
        id = $id; name = $path.Split('/')[-1]; type = ($kind -join '/'); provisioningState = $State; tags = $Tags; properties = [pscustomobject]$Properties
    }
}
function global:Add-Group { param([string]$Name, [hashtable]$Tags = @{}) $global:Azure["$Sub/resourcegroups/$Name".ToLowerInvariant()] = [pscustomobject]@{ id = "$Sub/resourceGroups/$Name"; name = $Name; tags = [pscustomobject]$Tags } }
function global:Remove-Under { param([string]$Path) foreach ($key in @($global:Azure.Keys | Where-Object { $_ -eq $Path -or $_.StartsWith("$Path/") })) { $global:Azure.Remove($key) } }

function global:Invoke-AzRestMethod {
    [CmdletBinding()] param($Method, $Path, $Uri, $Payload)
    $bare = "$Path$Uri".Split('?')[0]; $key = $bare.ToLowerInvariant()
    if ($Method -ne 'GET') { Note "$Method $($bare.Replace($Sub, ''))" }
    if ($global:Fail['rest'] -and $bare -like $global:Fail['rest']) { return [pscustomobject]@{ StatusCode = 403; Content = '{"error":{"code":"AuthorizationFailed","message":"No permission."}}' } }

    if ($Method -eq 'PUT') { $body = ConvertFrom-Json $Payload; $body | Add-Member -NotePropertyName id -NotePropertyValue $bare -Force; $body | Add-Member -NotePropertyName name -NotePropertyValue $bare.Split('/')[-1] -Force; $global:Azure[$key] = $body; $global:LastPut = $Payload; return [pscustomobject]@{ StatusCode = 200; Content = $Payload } }
    if ($Method -eq 'POST') { return [pscustomobject]@{ StatusCode = 200; Content = '' } }
    if ($key -like '*/providers/microsoft.devtestlab') { return [pscustomobject]@{ StatusCode = 200; Content = '{"registrationState":"Registered"}' } }
    if ($key -like '*/resources' -or $key -like '*/virtualnetworks') {
        $under = $key.Substring(0, $key.LastIndexOf('/') + 1) -replace 'resources/$', ''
        $items = @($global:Azure.Keys | Where-Object { $_.StartsWith($under) -and ($key -like '*/resources' -or $_ -like '*/virtualnetworks/*') -and $_.Split('/').Count -eq 9 } | Sort-Object | ForEach-Object { $global:Azure[$_] })
        return [pscustomobject]@{ StatusCode = 200; Content = (ConvertTo-Json -InputObject @{ value = $items } -Depth 20) }
    }
    if (-not $global:Azure.ContainsKey($key)) { return [pscustomobject]@{ StatusCode = 404; Content = '{"error":{"code":"ResourceNotFound","message":"Not there."}}' } }
    [pscustomobject]@{ StatusCode = 200; Content = (ConvertTo-Json -InputObject $global:Azure[$key] -Depth 20) }
}

$null = New-Module -Name Az.Resources -ScriptBlock {
    function New-AzResourceGroupDeployment {
        [CmdletBinding()] param($Name, $ResourceGroupName, [hashtable]$TemplateObject, [hashtable]$TemplateParameterObject, [switch]$Force)
        $global:Sent = $TemplateObject; $global:SentParameters = $TemplateParameterObject
        Note "deploy $(@($TemplateObject.resources).Count) resources to $ResourceGroupName"
        if ($global:Fail['deployment']) { throw $global:Fail['deployment'] }
        foreach ($r in $TemplateObject.resources) { Add-Resource -Group $ResourceGroupName -Type $r.type -Name $r.name -Properties $(if ($r.properties) { $r.properties } else { @{} }) -Tags $r.tags }
        if ($global:Azure.ContainsKey("$Sub/resourcegroups/$ResourceGroupName/providers/microsoft.network/publicipaddresses/lbip0".ToLowerInvariant())) { $global:Azure["$Sub/resourcegroups/$ResourceGroupName/providers/microsoft.network/publicipaddresses/lbip0".ToLowerInvariant()].properties = [pscustomobject]@{ ipAddress = '198.51.100.20' } }
    }
    function Remove-AzResourceGroup { [CmdletBinding()] param($Name, [switch]$Force) Note "delete group $Name"; if ($global:Fail['delete']) { throw $global:Fail['delete'] }; Remove-Under "$Sub/resourcegroups/$Name".ToLowerInvariant() }
    Export-ModuleMember -Function *
} | Import-Module
$null = New-Module -Name Az.Network -ScriptBlock {
    function Get-AzVirtualNetwork { [CmdletBinding()] param($Name, $ResourceGroupName)
        $global:Azure.Values | Where-Object { $_.PSObject.Properties['type'] -and $_.type -eq 'Microsoft.Network/virtualNetworks' -and (-not $Name -or $_.name -eq $Name) -and (-not $ResourceGroupName -or $_.id -like "*/resourceGroups/$ResourceGroupName/*") } |
            ForEach-Object { [pscustomobject]@{ Id = $_.id; Name = $_.name; DhcpOptions = [pscustomobject]@{ DnsServers = @() } } } }
    Export-ModuleMember -Function *
} | Import-Module

# --- AutomatedLab --------------------------------------------------------------

if (-not ('AutomatedLab.IsoImage' -as [type])) { Add-Type -TypeDefinition @"
using System; using System.Collections.Generic;
namespace AutomatedLab {
    public class ListXmlStore<T> : List<T> {
        public DateTime Timestamp { get; set; }
        public static ListXmlStore<T> Stored;
        public static ListXmlStore<T> ImportFromRegistry(string key, string value) { if (Stored == null) throw new InvalidOperationException("no cache"); return Stored; }
        public void ExportToRegistry(string key, string value) { Stored = this; }
    }
    public class IsoImage { public string Name { get; set; } public string Path { get; set; } public long Size { get; set; } }
}
namespace AutomatedLab.Azure {
    public class AzureOSImage { public string PublisherName { get; set; } public string Offer { get; set; } public string Skus { get; set; } public string Version { get; set; } public string HyperVGeneration { get; set; } public string AutomatedLabOperatingSystemName { get { return ""; } } }
}
"@ }
[AutomatedLab.ListXmlStore[AutomatedLab.Azure.AzureOSImage]]::Stored = $null

function global:Get-Type { param($GenericType, $T) $store = [type]'AutomatedLab.ListXmlStore`1'; $item = [type]$T; $store.MakeGenericType(@($item)) }
$global:Settings = @{}
function global:Set-PSFConfig { param($Module, $Name, $Value) $global:Settings[$Name] = $Value; Note "setting $Name = $Value" }
function global:Test-LabHostRemoting { -not $global:Fail['remoting'] }
function Get-TrustedHosts { if ($global:Fail['trusted hosts']) { $global:Fail['trusted hosts'] } else { '*' } }

# The lab: machines as name -> size, and what AutomatedLab knows about them.
$global:Machines = New-Object System.Collections.ArrayList
$global:Definition = $null
function global:Get-LabSourcesLocation { '\\automatedlabsourcesabcde.file.core.windows.net\labsources' }
function global:New-FakeLab {
    param([string]$Name, [object[]]$Groups = @(), [string]$Engine = 'Azure', [string]$VmPath)
    [pscustomobject]@{
        Name = $Name; DefaultVirtualizationEngine = $Engine; Target = [pscustomobject]@{ Path = $VmPath }; LabFilePath = "$env:ProgramData\AutomatedLab\Labs\$Name\Lab.xml"; Machines = $global:Machines; VirtualNetworks = @([pscustomobject]@{ Name = $Name; ResourceName = $Name })
        DefaultInstallationCredential = [pscustomobject]@{ UserName = 'labadmin'; Password = 'Example "Passw0rd' }
        Sources = [pscustomobject]@{ ISOs = (New-Object System.Collections.ArrayList) }
        AzureSettings = [pscustomobject]@{
            ResourceGroups = [System.Collections.ArrayList]@($Groups)
            DefaultSubscription = [pscustomobject]@{ SubscriptionId = '22222222-2222-2222-2222-222222222222' }; DefaultResourceGroup = [pscustomobject]@{ ResourceGroupName = $Name }
        }
    }
}

$null = New-Module -Name AutomatedLabWorker -ScriptBlock {
    function Get-LWAzureSku { param($Machine) throw "There is no Azure VM image for the operating system of '$($Machine.Name)'. The machine cannot be created. Cancelling lab setup." }
    function Get-LWAzureVmSize { param($Machine) }

    # The shape of AutomatedLab's template: always the whole lab, whatever machine is asked for.
    function New-LabAzureResourceGroupDeployment {
        [CmdletBinding()] param($Lab)
        $tags = @{ AutomatedLab = $Lab.Name }
        $allowed = @(if ($global:Machines.Count -eq 1) { '203.0.113.99' })   # with more machines it finds no address, and lets everyone in
        $resources = @(@{ type = 'Microsoft.Network/networkSecurityGroups'; apiVersion = '2022-01-01'; name = 'nsg'; tags = $tags; properties = @{ securityRules = @(
            @{ name = 'NecessaryPorts'; properties = @{ direction = 'Inbound'; access = 'Allow'; sourceAddressPrefix = $(if ($allowed) { $null } else { '*' }); sourceAddressPrefixes = $allowed; destinationPortRanges = @('22', '3389', '5985', '5986') } }
            @{ name = 'BastionMgmtOut'; properties = @{ direction = 'Outbound'; access = 'Allow'; sourceAddressPrefix = '*'; sourceAddressPrefixes = @() } }) } })
        $resources += @{ type = 'Microsoft.Network/virtualNetworks'; apiVersion = '2022-01-01'; name = $Lab.Name; tags = $tags; dependsOn = @("[resourceId('Microsoft.Network/networkSecurityGroups', 'nsg')]"); properties = @{ subnets = @(@{ name = 'servers' }) } }
        $resources += @{ type = 'Microsoft.Network/publicIPAddresses'; apiVersion = '2022-01-01'; name = 'lbip0'; tags = $tags; properties = @{} }
        $resources += @{ type = 'Microsoft.Network/loadBalancers'; apiVersion = '2022-01-01'; name = 'lb0'; tags = $tags; dependsOn = @("[resourceId('Microsoft.Network/publicIPAddresses', 'lbip0')]")
            properties = @{ inboundNatRules = @($global:Machines | ForEach-Object { @{ name = "$($_.Name.ToLower())rdpin"; properties = @{ frontendPort = $_.LoadBalancerRdpPort } }; @{ name = "$($_.Name.ToLower())winrmin"; properties = @{ frontendPort = $_.LoadBalancerRdpPort + 1 } } }) } }
        foreach ($m in $global:Machines) {
            $resources += @{ type = 'Microsoft.Network/networkInterfaces'; apiVersion = '2022-01-01'; name = "$($m.Name)nic0"; tags = $tags; properties = @{}
                dependsOn = @("[resourceId('Microsoft.Network/virtualNetworks', '$($Lab.Name)')]", "[resourceId('Microsoft.Network/loadBalancers', 'lb0')]") }
            $image = Get-LWAzureSku -Machine $m
            $size = Get-LWAzureVmSize -Machine $m
            if (-not $size) { throw "No valid VM size found for '$($m.Name)'." }
            $resources += @{ type = 'Microsoft.Compute/virtualMachines'; apiVersion = '2022-03-01'; name = $m.Name; tags = $tags; dependsOn = @("[resourceId('Microsoft.Network/networkInterfaces', '$($m.Name)nic0')]")
                properties = @{ hardwareProfile = @{ vmSize = $size.Name }; storageProfile = @{ imageReference = $image }; osProfile = @{ adminUsername = 'labadmin'; adminPassword = $Lab.DefaultInstallationCredential.Password } } }
        }
        if ($global:Fail['extra']) { $resources += @{ type = 'Microsoft.Storage/storageAccounts'; apiVersion = '2022-01-01'; name = 'surprise'; properties = @{} } }

        $template = @{ '$schema' = 'x'; contentVersion = '1.0.0.0'; parameters = @{}; resources = $resources }
        $file = Join-Path $env:ProgramData "AutomatedLab\Labs\$($Lab.Name)\armtemplate.json"
        $null = New-Item -ItemType Directory -Force (Split-Path $file)
        ConvertTo-Json -InputObject $template -Depth 42 | Set-Content -Path $file
        New-AzResourceGroupDeployment -TemplateObject $template -ResourceGroupName $Lab.AzureSettings.DefaultResourceGroup.ResourceGroupName -Force -ErrorAction Stop
    }
    Export-ModuleMember -Function *
} | Import-Module

$null = New-Module -Name AutomatedLabCore -ScriptBlock {
    function Get-LabAzureAvailableSku { Note 'asked Azure for every image'; @() }

    # What the definition script calls.
    function New-LabDefinition { [CmdletBinding()] param($Name, $DefaultVirtualizationEngine = 'Azure', $VmPath = $global:Settings['VmPath'], $Notes)
        Note "New-LabDefinition $Name"; $global:Definition = New-FakeLab -Name $Name -Engine $DefaultVirtualizationEngine -VmPath $VmPath }
    function Get-LabVirtualNetworkDefinition { }
    function Add-LabAzureSubscription {
        [CmdletBinding()] param($SubscriptionId, $DefaultLocationName, $DefaultResourceGroupName)
        if ($global:Fail['subscription']) { throw $global:Fail['subscription'] }
        $images = [AutomatedLab.ListXmlStore[AutomatedLab.Azure.AzureOSImage]]::new()
        foreach ($i in Get-LabAzureAvailableSku) { $images.Add($i) }
        $images.ExportToRegistry('Cache', 'AzureOperatingSystems')
        Note "$($images.Count) images for the definition"
        if ($global:Fail['harmless']) { Write-Error $global:Fail['harmless'] }
    }
    function Add-LabMachineDefinition { [CmdletBinding()] param($Name, $Size, $Role, $HostType = 'Azure')
        foreach ($m in @($global:Machines | Where-Object { $_.Name -eq $Name })) { $global:Machines.Remove($m) }   # the definition was loaded again since
        $port = 5000 + 4 * $global:Machines.Count
        $null = $global:Machines.Add([pscustomobject]@{ Name = $Name; ResourceName = $Name; HostType = $HostType; Size = $Size; SkipDeployment = $false; Disks = @(); Roles = $(if ($Role) { , @([pscustomobject]@{ Name = $Role }) }); LoadBalancerRdpPort = $port; InstallationUser = [pscustomobject]@{ Password = 'Example "Passw0rd' }; OperatingSystem = [pscustomobject]@{ BaseDiskPath = $null; Installation = 'Server' } }) }
    function Get-LabMachineDefinition { [CmdletBinding()] param([string[]]$ComputerName, [switch]$All) $global:Machines | Where-Object { -not $ComputerName -or $ComputerName -contains $_.Name } }
    function Get-LabDefinition { [CmdletBinding()] param() $global:Definition }
    function Export-LabDefinition { [CmdletBinding()] param([switch]$Force, [switch]$ExportDefaultUnattendedXml)
        Note 'Export-LabDefinition'; $dir = Join-Path $env:ProgramData "AutomatedLab\Labs\$($global:Definition.Name)"; $null = New-Item -ItemType Directory -Force $dir; Set-Content "$dir\Lab.xml" '<Lab />' }
    function Import-LabDefinition { [CmdletBinding()] param($Name) $global:Definition = New-FakeLab -Name $Name }
    function Import-Lab { [CmdletBinding()] param($Name, $Path, [switch]$NoValidation, [switch]$NoDisplay)
        if (-not (Test-LabHostRemoting)) { throw 'Windows PowerShell is in NonInteractive mode. Read and Prompt functionality is not available.' } # it asks here
        if (-not $NoValidation -and -not (Test-LabDefinition -Path $Path -Quiet)) { break } # this is what it really does
        # From the disk each time, so a change to the lab that was loaded before is gone.
        $global:Lab = if ($global:PreparedLab) { [System.Management.Automation.PSSerializer]::Deserialize([System.Management.Automation.PSSerializer]::Serialize($global:PreparedLab, 6)) }
            elseif ($Path) { $global:Definition } else { New-FakeLab -Name $Name } }
    # Says what is wrong on the screen, and returns whether the lab may be installed.
    function Test-LabDefinition { [CmdletBinding()] param($Path, [switch]$Quiet)
        Write-Host '12:00:00|00:00:01|00:00:00.250| - Could not invoke validator AutomatedLab.UnknownRoleProperties' -ForegroundColor Yellow   # so it does for most labs
        foreach ($rule in @($global:Fail['rule warnings'] | Where-Object { $_ })) { Write-Host "12:00:00|00:00:01|00:00:00.250| - Issue: 'lab1-DC1'. Cause: $rule" -ForegroundColor Yellow }
        foreach ($rule in @($global:Fail['rules'] | Where-Object { $_ })) { Write-Host "12:00:00|00:00:01|00:00:00.250| - Issue: 'lab1-DC1'. Cause: $rule" -ForegroundColor Red }
        -not $global:Fail['rules'] }
    function Get-Lab { [CmdletBinding()] param() $global:Lab }
    function Get-LabVM { [CmdletBinding()] param([string[]]$ComputerName, [string[]]$Role, [switch]$All)
        $wanted = @($Role | ForEach-Object { if ($_ -eq 'SQLServer') { 'SQLServer2019', 'SQLServer2022' } else { $_ } })   # some roles stand for several
        $global:Machines | Where-Object { (-not $ComputerName -or $ComputerName -contains $_.Name) -and (-not $Role -or @($_.Roles | Where-Object { $_ -and $wanted -contains $_.Name }).Count) } }
    function Start-LabVM { [CmdletBinding()] param([string[]]$ComputerName, [switch]$All, [switch]$Wait) Note "Start-LabVM $($ComputerName -join ', ')" }
    function Restart-LabVM { [CmdletBinding()] param([string[]]$ComputerName, [switch]$Wait) Note "Restart-LabVM $($ComputerName -join ', ')$(if ($Wait) { ' -Wait' })" }
    function Wait-LabVM { param([string[]]$ComputerName, [switch]$NoNewLine) Note "Wait-LabVM $($ComputerName -join ', ')" }
    function Invoke-LabCommand { [CmdletBinding()] param([string[]]$ComputerName, $ActivityName, [scriptblock]$ScriptBlock, [object[]]$ArgumentList, [switch]$UseLocalCredential, [switch]$IgnoreAzureLabSources, [switch]$NoDisplay, [switch]$PassThru)
        Note "in $($ComputerName -join ', '): $("$ScriptBlock".Trim())"
        if ("$ScriptBlock" -like '*PackagesPending*') { if ($global:Busy -gt 0) { $global:Busy--; 'busy' } else { 'done' } }
        elseif ($PassThru -and $global:Answers.Count) { $global:Answers[0]; $global:Answers.RemoveAt(0) } }
    function Sync-LabAzureLabSources { [CmdletBinding()] param($Filter, [switch]$NoDisplay) Note "upload $Filter" }
    function Install-Lab {
        [CmdletBinding()] param([switch]$NetworkSwitches, [switch]$BaseImages, [switch]$VMs, [switch]$AzureServices, [switch]$Domains, [switch]$Routing, [switch]$DHCP, [switch]$AdTrusts, [switch]$SQLServers, [switch]$WebServers, [switch]$StartRemainingMachines, [switch]$PostInstallations, [switch]$InstallRdsCertificates, [switch]$InstallSshKnownHosts, [switch]$PostDeploymentTests)
        Note "Install-Lab $(($PSBoundParameters.Keys | Sort-Object) -join ', ')"
        if ($Domains -and $global:Fail['stray break']) { break }
        if ($Domains -and $global:Fail['domain error']) { Write-Error $global:Fail['domain error'] }
        if ($Domains -and $global:Fail['domain stop']) { throw $global:Fail['domain stop'] }
    }

    function New-LabVM {
        [CmdletBinding()] param([string[]]$Name)
        $lab = Get-Lab
        try { $deployment = New-LabAzureResourceGroupDeployment -Lab $lab }
        catch { throw "Deployment of resource group '$($lab.Name)' failed with '$($_.Exception.Message) $($_.Exception.Message)'" }
        if ($deployment) { Note "New-LabVM went on for $($Name -join ', ')" }
    }
    # Remove-Lab: the groups it picks, this host's switches of the same name, and then the definition.
    function Remove-Lab {
        [CmdletBinding(SupportsShouldProcess)] param($Name)
        if ($Name) { Import-Lab -Name $Name -NoValidation -NoDisplay }
        $lab = Get-Lab
        if ($lab.DefaultVirtualizationEngine -eq 'HyperV') { Remove-HostLab; return }
        $doomed = @($lab.AzureSettings.ResourceGroups | Where-Object { $_.Tags.AutomatedLab -eq $lab.Name })
        if (-not $doomed) { $doomed = @($lab.AzureSettings.DefaultResourceGroup) }
        foreach ($g in $doomed) { Remove-AzResourceGroup -Name $g.ResourceGroupName -Force | Out-Null }
        foreach ($s in Get-VMSwitch | Where-Object Name -in $lab.VirtualNetworks.Name) { Remove-VMSwitch -Name $s.Name }
        Note 'Remove-Lab deleted the definition'
        Remove-Item -Recurse -Force (Join-Path $env:ProgramData "AutomatedLab\Labs\$($lab.Name)")
    }
    # On this host: the machines, then the switches that the lab made, and the definition. The note about a switch stays.
    function Remove-HostLab {
        [CmdletBinding()] param()
        $lab = Get-Lab; $folder = Join-Path $env:ProgramData "AutomatedLab\Labs\$($lab.Name)"
        if ($global:Fail['machine']) { Write-Error $global:Fail['machine'] } else { $global:Vms = @($global:Vms | Where-Object { $_ -notlike "$($lab.Name)-*" }) }
        Write-Error "Cannot remove machine '$($lab.Name)-NEVERMADE' because lab meta data could not be retrieved"
        if (-not $global:Definition) { (New-Object System.Collections.ArrayList).AddRange($null) }   # Get-LabVHDX asks for the machines of the definition
        foreach ($s in $lab.VirtualNetworks) {
            if (Test-Path "$folder\Network_$($s.Name).xml") { $global:Switches = @($global:Switches | Where-Object { $_ -ne $s.Name }) }
            else {
                Write-Error "The file '$folder\Network_$($s.Name).xml' did not exist. Cannot import metadata of network switch '$($s.Name)'"
                Write-Error "Cannot remove virtual network '$($s.Name)' because lab meta data for this object could not be retrieved"
            }
        }
        Remove-Item "$folder\Lab.xml", "$folder\Machines.xml"
        if (-not (Get-ChildItem $folder)) { Remove-Item $folder }
    }
    Export-ModuleMember -Function *
} | Import-Module

# --- a request -----------------------------------------------------------------

function New-Request {
    param([string[]]$Machines = @('azlab1-DC1'), [hashtable]$More = @{})
    $keys = 'microsoft.network/networksecuritygroups/nsg', 'microsoft.network/virtualnetworks/azlab1', 'microsoft.network/publicipaddresses/lbip0', 'microsoft.network/loadbalancers/lb0'
    foreach ($m in $Machines) { $n = $m.ToLower(); $keys += "microsoft.network/networkinterfaces/$($n)nic0", "microsoft.compute/virtualmachines/$n", "microsoft.network/loadbalancers/inboundnatrules/lb0/$($n)rdpin", "microsoft.network/loadbalancers/inboundnatrules/lb0/$($n)winrmin" }
    $request = @{
        labName = 'azlab1'; labId = '44444444-4444-4444-4444-444444444444'; hostId = '99999999-9999-9999-9999-999999999999'; tenantId = '11111111-1111-1111-1111-111111111111'
        subscriptionId = '22222222-2222-2222-2222-222222222222'; subscriptionName = 'Contoso labs'; resourceGroup = 'azlab1'; region = 'westeurope'
        signIn = [pscustomobject]@{ fileName = 'LabManager.exe'; arguments = @('--azure-token') }; allowedAddresses = @('203.0.113.10'); expected = $keys
        machines = @($Machines | ForEach-Object { [pscustomobject]@{ name = $_; os = 'Windows Server 2025 Datacenter'; size = 'Standard_D2s_v5'; publisher = 'MicrosoftWindowsServer'; offer = 'WindowsServer'; sku = '2025-datacenter-core-g2'; version = '26100.1'; generation = 'V2' } })
        shutdownTime = '0200'; shutdownTimeZone = 'Arabian Standard Time'
    }
    # The app names the folders in every request.
    $null = New-Item -ItemType Directory -Force "$env:ProgramData\LabSources"
    $request.folders = [pscustomobject]@{ labSources = "$env:ProgramData\LabSources"; machines = "$env:ProgramData\Machines" }
    foreach ($key in $More.Keys) { $request[$key] = $More[$key] }
    $request
}

function Invoke-Job {
    param([string]$Command, [hashtable]$Request)
    try { $data = Invoke-Streamed -Body { Invoke-LongCommand -Command $Command -Parameters $Request }; [Console]::WriteLine("DONE $(ConvertTo-Json $data -Compress -Depth 5)") }
    catch { [Console]::WriteLine((Hide-Secrets "FAILED $($_.Exception.Message)")) }
}
function Show-Calls { foreach ($c in $global:Calls) { [Console]::WriteLine("CALL $c") } }
function Test-TcpPort { param($Address, $Port, $Milliseconds) -not $global:Fail['unreachable'] }