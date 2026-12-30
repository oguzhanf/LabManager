<#
.SYNOPSIS
    The jobs that deploy, extend, finish and remove labs in Azure. Loaded by worker.ps1.

.DESCRIPTION
    AutomatedLab does the work, as it does on Hyper-V. Three things around it are different.

    Sign-in. AutomatedLab uses the Az modules of its own process and asks for a sign-in when there is none, which a
    job cannot answer. So the job asks the app for a short-lived access token of the user's sign-in. It comes through a
    pipe, stays in this process and is renewed before every stage and during long ones.

    Guards. The user has reviewed what is created or deleted. Functions with the names of the cmdlets that AutomatedLab
    calls stand in front of them (PowerShell finds a function first). A deployment only creates what was reviewed, never
    opens a port to an address the user did not confirm, and does not touch what already exists. Only reviewed resource
    groups can be deleted. And this host's Hyper-V is out of reach: AutomatedLab looks for local switches with the names
    of the lab's networks, and those are somebody else's.

    Errors. AutomatedLab reports conditions as errors that do no harm, and stops by itself when it cannot go on. So a
    stage runs with PowerShell's normal error handling, and the job says at its end which stages reported errors.
#>

# What the running job works on: the request and what was found out since.
$script:AzureJob = $null

# --- Azure Resource Manager --------------------------------------------------

function Get-AzureToken {
    <#
    .SYNOPSIS
        Asks the app for an access token of the user's sign-in.
    #>
    param([int]$MinimumMinutes = 45)

    $signIn = $script:AzureJob.signIn
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = "$($signIn.fileName)"
    $start.Arguments = (@($signIn.arguments) + @($script:AzureJob.tenantId, "$MinimumMinutes") | ForEach-Object { '"{0}"' -f $_ }) -join ' '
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
    if (-not $answer) { throw 'Lab Manager did not give the job a sign-in for Azure.' }
    if ($answer.PSObject.Properties['error']) { throw "$($answer.error)" }

    Add-Secret -Value "$($answer.token)"
    $answer
}

function Connect-Azure {
    <#
    .SYNOPSIS
        Signs the Az modules of this process in, or renews their token.
    .DESCRIPTION
        Nothing is written to the user's Azure profile: what he uses in his own PowerShell stays as it is.
    #>
    $answer = Get-AzureToken

    if (-not $script:AzureJob.connected) { $null = Disable-AzContextAutosave -Scope Process }
    $null = Connect-AzAccount -AccessToken "$($answer.token)" -AccountId "$($answer.account)" -Tenant $script:AzureJob.tenantId `
        -Subscription $script:AzureJob.subscriptionId -Scope Process -ErrorAction Stop -WarningAction SilentlyContinue

    $context = Get-AzContext
    if (-not $context -or "$($context.Subscription.Id)" -ne $script:AzureJob.subscriptionId) {
        throw "The sign-in does not reach the subscription '$($script:AzureJob.subscriptionName)' any more. Nothing was changed."
    }
    $script:AzureJob.connected = $true
}

function Start-AzureRenewal {
    <#
    .SYNOPSIS
        Renews the token while a stage runs. Some directories give tokens for a day, others for an hour.
    #>
    param([double]$Minutes = 25)

    if (Get-EventSubscriber | Where-Object { $_.SourceIdentifier -eq 'LabManagerAzure' }) { return }
    $timer = New-Object System.Timers.Timer ($Minutes * 60 * 1000)
    $timer.AutoReset = $true
    # A failure is not the end: the old token may last, and the next stage renews again and says what is wrong.
    $null = Register-ObjectEvent -InputObject $timer -EventName Elapsed -SourceIdentifier 'LabManagerAzure' -Action {
        try { Connect-Azure } catch { }
    }
    $timer.Start()
}

function Invoke-Azure {
    <#
    .SYNOPSIS
        One request to Azure Resource Manager. Returns the answer, or $null for something that does not exist.
    #>
    param([string]$Method, [string]$Path, $Body)

    $request = @{ Method = $Method }
    if ($Path -like 'https:*') { $request.Uri = $Path } else { $request.Path = $Path }
    if ($null -ne $Body) { $request.Payload = ConvertTo-Json -InputObject $Body -Depth 20 -Compress }

    $response = Invoke-AzRestMethod @request -ErrorAction Stop
    $content = $null
    if ("$($response.Content)".Trim()) { try { $content = ConvertFrom-Json -InputObject $response.Content } catch { } }

    if ($response.StatusCode -eq 404 -and $Method -eq 'GET') { return $null }
    if ($response.StatusCode -ge 400) {
        $message = "Azure answered with status $($response.StatusCode)."
        if ($content -and $content.PSObject.Properties['error'] -and $content.error.message) { $message = "$($content.error.message)" }
        throw $message
    }
    $content
}

function Get-AzureList {
    <#
    .SYNOPSIS
        Every item of a list, across its pages.
    #>
    param([string]$Path)

    while ($Path) {
        $page = Invoke-Azure -Method GET -Path $Path
        if (-not $page) { return }
        $page.value
        $Path = if ($page.PSObject.Properties['nextLink']) { "$($page.nextLink)" } else { '' }
    }
}

function Get-AzureGroupPath { "/subscriptions/$($script:AzureJob.subscriptionId)/resourceGroups/$($script:AzureJob.resourceGroup)" }

function Get-AzureGroupResources {
    <#
    .SYNOPSIS
        What is in a resource group, by "type/name" in lower case.
    #>
    param([string]$Path = (Get-AzureGroupPath))

    $found = @{}
    foreach ($resource in Get-AzureList -Path "$Path/resources?api-version=2021-04-01&`$expand=provisioningState") {
        $found["$($resource.type)/$($resource.name)".ToLowerInvariant()] = $resource
    }
    $found
}

# --- guards ------------------------------------------------------------------

function Set-AzureGuards {
    <#
    .SYNOPSIS
        Puts functions in front of the cmdlets AutomatedLab must not call freely in this process.
    #>

    # This host. Reading finds nothing, and changing is refused.
    function global:Get-VM { }
    function global:Get-VMSwitch { }
    foreach ($name in 'New-VM', 'Set-VM', 'Start-VM', 'Stop-VM', 'Remove-VM', 'New-VMSwitch', 'Set-VMSwitch', 'Remove-VMSwitch') {
        Set-Item -Path "function:global:$name" -Value { throw 'This job works in Azure and does not change this computer.' }
    }

    # Features that every subscription has by now. Asking would register them and wait.
    function global:Get-AzProviderFeature { [pscustomobject]@{ RegistrationState = 'Registered'; FeatureName = ''; ProviderName = '' } }
    function global:Register-AzProviderFeature { Get-AzProviderFeature }

    # The other end of a peering is in a network that is not the lab's. The review says that it stays.
    function global:Remove-AzVirtualNetworkPeering { }

    # AutomatedLab asks for its network by name alone, and would get every network of that name in the subscription.
    function global:Get-AzVirtualNetwork {
        [CmdletBinding()]
        param([Parameter(ValueFromPipelineByPropertyName)][string]$Name, [Parameter(ValueFromPipelineByPropertyName)][string]$ResourceGroupName)
        process {
            $splat = @{}
            if ($Name) { $splat.Name = $Name; $splat.ResourceGroupName = if ($ResourceGroupName) { $ResourceGroupName } else { $script:AzureJob.resourceGroup } }
            elseif ($ResourceGroupName) { $splat.ResourceGroupName = $ResourceGroupName }
            Az.Network\Get-AzVirtualNetwork @splat
        }
    }

    # AutomatedLab only changes a network to set its DNS servers, and sends all of it. This sets them when there are
    # none, and leaves out the subnets, which makes Azure keep them. DNS servers that somebody chose since stay.
    function global:Set-AzVirtualNetwork {
        [CmdletBinding()]
        param([Parameter(ValueFromPipeline)]$VirtualNetwork)
        process {
            $path = "$($VirtualNetwork.Id)?api-version=2024-07-01"
            $live = Invoke-Azure -Method GET -Path $path
            $servers = @($VirtualNetwork.DhcpOptions.DnsServers | Where-Object { $_ })
            $now = @(if ($live.properties.PSObject.Properties['dhcpOptions'] -and $live.properties.dhcpOptions) { $live.properties.dhcpOptions.dnsServers | Where-Object { $_ } })
            if ($servers.Count -gt 0 -and $now.Count -eq 0) {
                foreach ($name in 'subnets', 'provisioningState', 'dhcpOptions') { $live.properties.PSObject.Properties.Remove($name) }
                $live.PSObject.Properties.Remove('etag')
                $live.properties | Add-Member -NotePropertyName dhcpOptions -NotePropertyValue @{ dnsServers = $servers }
                $null = Invoke-Azure -Method PUT -Path $path -Body $live
            }
            $VirtualNetwork
        }
    }

    function global:New-AzResourceGroupDeployment {
        [CmdletBinding()]
        param([hashtable]$TemplateObject, [string]$ResourceGroupName, [switch]$Force, [switch]$AsJob)

        try {
            if ($ResourceGroupName -ne $script:AzureJob.resourceGroup) {
                throw "AutomatedLab wanted to deploy to the resource group '$ResourceGroupName', which was not in the review."
            }

            $template = Resolve-AzureTemplate -Template $TemplateObject
            $parameters = Protect-AzureTemplate -Template $template
            Save-AzureTemplate -Template $template

            if ($template.resources.Count -gt 0) {
                Send-Log -Message "Creating $($template.resources.Count) resources in '$ResourceGroupName'."
                $null = Az.Resources\New-AzResourceGroupDeployment -Name ('lab-manager-{0:yyyyMMddHHmmss}' -f (Get-Date)) -ResourceGroupName $ResourceGroupName `
                    -TemplateObject $template -TemplateParameterObject $parameters -Force -ErrorAction Stop
            }
            else { Send-Log -Message 'Everything is there already.' }

            Assert-MachinesReachable
        }
        catch {
            # AutomatedLab reports it with its own words around it, and many times over.
            $script:AzureJob.refusal = "$($_.Exception.Message)"
            throw
        }
        [pscustomobject]@{ ProvisioningState = 'Succeeded'; ResourceGroupName = $ResourceGroupName }
    }

    function global:Remove-AzResourceGroup {
        [CmdletBinding()]
        param([string]$Name, [switch]$Force)

        if (@($script:AzureJob.groups) -notcontains $Name) {
            throw "AutomatedLab wanted to delete the resource group '$Name', which was not in the review. It was not deleted."
        }

        $path = "/subscriptions/$($script:AzureJob.subscriptionId)/resourceGroups/$($Name)?api-version=2021-04-01"
        if (-not (Invoke-Azure -Method GET -Path $path)) { Send-Log -Message "The resource group '$Name' is gone already."; return }

        $null = Az.Resources\Remove-AzResourceGroup -Name $Name -Force -ErrorAction Stop
        # AutomatedLab deletes the definition next. Without it, nobody would find what is left in Azure.
        if (Invoke-Azure -Method GET -Path $path) { throw "The resource group '$Name' is still there. The definition of the lab was kept." }
    }
}

# --- the template ------------------------------------------------------------

function Get-AzureReferenceKey {
    <#
    .SYNOPSIS
        "[resourceId('Microsoft.Network/loadBalancers', 'lb0')]" is "microsoft.network/loadbalancers/lb0".
    #>
    param([string]$Expression)

    if ($Expression -notmatch "^\[resourceId\('([^']+)'((?:\s*,\s*'[^']+')+)\s*\)\]$") { return $null }
    $type = $Matches[1].TrimEnd('/')
    $names = [regex]::Matches($Matches[2], "'([^']+)'") | ForEach-Object { $_.Groups[1].Value }
    "$type/$($names -join '/')".ToLowerInvariant()
}

function Resolve-AzureTemplate {
    <#
    .SYNOPSIS
        AutomatedLab's template, limited to what the user reviewed and what is not there yet.
    .DESCRIPTION
        AutomatedLab always describes the whole lab. Sending that again would undo what was changed since: subnets
        that are not in its list are deleted, a VPN gateway's included, and DNS servers and rules are reset. So what
        exists stays out, and new machines get their ports as single rules of the existing load balancer.
    #>
    param([hashtable]$Template)

    $rulesType = 'Microsoft.Network/loadBalancers/inboundNatRules'
    $existing = Get-AzureGroupResources

    $kept = New-Object System.Collections.ArrayList

    foreach ($resource in @($Template.resources)) {
        $key = "$($resource.type)/$($resource.name)".ToLowerInvariant()

        # A child such as a peering is not in the list of the group. It was created together with its parent.
        $parts = "$($resource.type)".Split('/')
        if ($parts.Count -gt 2) { $key = "$($parts[0])/$($parts[1])/$("$($resource.name)".Split('/')[0])".ToLowerInvariant() }

        # What failed earlier is created again. A network is not: sent again, it would lose what is not in the template.
        $isThere = $existing.ContainsKey($key) -and ("$($existing[$key].provisioningState)" -ne 'Failed' -or $key -like 'microsoft.network/virtualnetworks/*')
        if (-not $isThere) {
            if (Test-OtherMachine -Type $resource.type -Name $resource.name) { Send-Log -Message "'$($resource.name)' is not in Azure. The review did not include it, so it is not created." }
            else { $null = $kept.Add($resource) }
            continue
        }

        if ($resource.type -eq 'Microsoft.Network/loadBalancers') {
            $live = Invoke-Azure -Method GET -Path "$($existing[$key].id)?api-version=$($resource.apiVersion)"
            $names = @($live.properties.inboundNatRules | ForEach-Object { "$($_.name)" })
            $previous = $null
            foreach ($rule in @($resource.properties.inboundNatRules | Where-Object { $_ -and $names -notcontains $_.name -and -not (Test-OtherMachine -Type $rulesType -Name $_.name) })) {
                # One after the other: Azure refuses two changes of a load balancer at the same time.
                $null = $kept.Add(@{
                    type = $rulesType; apiVersion = $resource.apiVersion; name = "$($resource.name)/$($rule.name)"
                    properties = $rule.properties; dependsOn = @(if ($previous) { $previous })
                })
                $previous = "[resourceId('$rulesType', '$($resource.name)', '$($rule.name)')]"
            }
        }
    }

    $keys = @($kept | ForEach-Object { "$($_.type)/$($_.name)".ToLowerInvariant() })
    $rules = @($kept | Where-Object { $_.type -eq $rulesType } | ForEach-Object { $n = $_.name.Split('/'); "[resourceId('$rulesType', '$($n[0])', '$($n[1])')]" })

    foreach ($resource in $kept) {
        $key = "$($resource.type)/$($resource.name)".ToLowerInvariant()
        if (@($script:AzureJob.expected) -notcontains $key) {
            throw "AutomatedLab wants to create '$($resource.name)' ($($resource.type)), which was not in the review. Nothing was created."
        }

        switch ($resource.type) {
            'Microsoft.Network/networkSecurityGroups' { Set-AzureRuleSources -Group $resource }
            'Microsoft.Compute/virtualMachines' { Set-AzureMachineImage -Resource $resource }
        }

        # A reference to something that is not in the template is an error, even when it exists.
        if ($resource.ContainsKey('dependsOn')) {
            $resource.dependsOn = @($resource.dependsOn | Where-Object { $target = Get-AzureReferenceKey -Expression $_; -not $target -or $keys -contains $target })
            if ($resource.type -eq 'Microsoft.Network/networkInterfaces') { $resource.dependsOn += $rules }
        }
    }

    $Template.resources = @($kept)
    $Template
}

function Test-OtherMachine {
    <#
    .SYNOPSIS
        Whether a resource belongs to a machine that the lab defines and the review does not name.
    #>
    param([string]$Type, [string]$Name)

    $reviewed = @($script:AzureJob.machines | ForEach-Object { "$($_.name)" })
    foreach ($machine in @((Get-Lab).Machines | Where-Object { $reviewed -notcontains $_.Name })) {
        $own = [regex]::Escape("$($machine.ResourceName)")
        $isIts = switch ($Type) {
            'Microsoft.Compute/virtualMachines' { $Name -match "^$own$" }
            'Microsoft.Network/networkInterfaces' { $Name -match "^$($own)nic\d+$" }
            'Microsoft.Network/loadBalancers/inboundNatRules' { $Name -match "^$own(rdpin|winrmin|winrmhttpsin|sshin)$" }
            'Microsoft.Compute/disks' { @($machine.Disks | Where-Object { $_ } | ForEach-Object { "$($_.Name)" }) -contains $Name }
        }
        if ($isIts) { return $true }
    }
    $false
}

function Set-AzureRuleSources {
    <#
    .SYNOPSIS
        Lets only the addresses in that the user confirmed.
    .DESCRIPTION
        AutomatedLab 5.60 finds these addresses only in a lab with a single machine. With more machines it opens
        Remote Desktop, PowerShell remoting and SSH to the whole internet.
    #>
    param([hashtable]$Group)

    $allowed = @($script:AzureJob.allowedAddresses | Select-Object -Unique)
    $tooMuch = @($allowed | Where-Object { $_ -notmatch '^\d{1,3}(\.\d{1,3}){3}(/(1[6-9]|2\d|3[0-2]))?$' })
    if ($allowed.Count -eq 0 -or $tooMuch.Count -gt 0) {
        throw "The review does not say which addresses may reach the machines$(if ($tooMuch.Count -gt 0) { ": '$($tooMuch -join "', '")' is too much" }). Nothing was created."
    }

    foreach ($rule in $Group.properties.securityRules) {
        if ($rule.properties.direction -ne 'Inbound' -or $rule.properties.access -ne 'Allow') { continue }
        $rule.properties.Remove('sourceAddressPrefix')
        $rule.properties.sourceAddressPrefixes = $allowed
    }
}

function Set-AzureMachineImage {
    <#
    .SYNOPSIS
        Gives a machine the image and size of the review.
    #>
    param([hashtable]$Resource)

    $reviewed = @($script:AzureJob.machines) | Where-Object { $_.name -eq $Resource.name }
    if (-not $reviewed) { throw "The machine '$($Resource.name)' was not in the review. Nothing was created." }

    $Resource.properties.storageProfile.imageReference = @{
        publisher = "$($reviewed.publisher)"; offer = "$($reviewed.offer)"; sku = "$($reviewed.sku)"; version = "$($reviewed.version)"
    }
    $Resource.properties.hardwareProfile.vmSize = "$($reviewed.size)"
}

function Protect-AzureTemplate {
    <#
    .SYNOPSIS
        Moves passwords out of the template into secure parameters, which Azure does not keep in its history.
    .OUTPUTS
        The values of the parameters.
    #>
    param([hashtable]$Template)

    $values = @{}
    $Template.parameters = @{}
    foreach ($resource in @($Template.resources | Where-Object { $_.type -eq 'Microsoft.Compute/virtualMachines' })) {
        $password = "$($resource.properties.osProfile.adminPassword)"
        if (-not $password -or $password -like '`[parameters(*') { continue }

        $name = $values.Keys | Where-Object { $values[$_] -ceq $password } | Select-Object -First 1
        if (-not $name) {
            $name = "adminPassword$($values.Count + 1)"
            $values[$name] = $password
            $Template.parameters[$name] = @{ type = 'secureString' }
        }
        $resource.properties.osProfile.adminPassword = "[parameters('$name')]"
    }
    $values
}

function Save-AzureTemplate {
    <#
    .SYNOPSIS
        Replaces the copy AutomatedLab keeps in the lab's folder, which has the password in it.
    #>
    param([hashtable]$Template)

    $path = Join-Path (Get-LabStorePath -LabName $script:AzureJob.labName) 'armtemplate.json'
    if (Test-Path -LiteralPath $path) { [System.IO.File]::WriteAllText($path, (ConvertTo-Json -InputObject $Template -Depth 42)) }
}

function Get-LabStorePath {
    param([string]$LabName)
    Join-Path (Join-Path $env:ProgramData 'AutomatedLab\Labs') $LabName
}

function Assert-MachinesReachable {
    <#
    .SYNOPSIS
        Finds out early whether this computer may connect. AutomatedLab would wait for an hour.
    #>
    param([int]$Seconds = 420)

    if (@((Get-Lab).VirtualNetworks).Count -ne 1) { return } # Each network has a load balancer of its own.
    $names = @($script:AzureJob.machines | ForEach-Object { "$($_.name)" })
    $ports = @(Get-LabVM -All | Where-Object { $names -contains $_.Name -and $_.LoadBalancerRdpPort } | ForEach-Object { [int]$_.LoadBalancerRdpPort })
    $address = Invoke-Azure -Method GET -Path "$(Get-AzureGroupPath)/providers/Microsoft.Network/publicIPAddresses/lbip0?api-version=2024-07-01"
    if ($ports.Count -eq 0 -or -not $address -or -not $address.properties.PSObject.Properties['ipAddress']) { return }

    $ip = "$($address.properties.ipAddress)"
    $until = (Get-Date).AddSeconds($Seconds)
    do {
        foreach ($port in $ports) { if (Test-TcpPort -Address $ip -Port $port) { return } }
        Start-Sleep -Seconds 5
    } while ((Get-Date) -lt $until)

    throw ("This computer cannot reach the new machines at $ip. The review let in $(@($script:AzureJob.allowedAddresses) -join ', '). " +
        "The public address of this computer has to be among them, and its own firewall or proxy must not block the ports $(($ports | Measure-Object -Minimum).Minimum) and up.")
}

function Test-TcpPort {
    param([string]$Address, [int]$Port, [int]$Milliseconds = 3000)

    $client = New-Object System.Net.Sockets.TcpClient
    try { $client.ConnectAsync($Address, $Port).Wait($Milliseconds) -and $client.Connected }
    catch { $false }
    finally { $client.Dispose() }
}

# --- stages ------------------------------------------------------------------

function Start-AzureJob {
    <#
    .SYNOPSIS
        Checks the request, signs in and puts the guards in place. Changes nothing.
    #>
    param([hashtable]$Parameters)

    Assert-LabName -Name $Parameters['labName']
    foreach ($name in 'tenantId', 'subscriptionId', 'resourceGroup', 'signIn') { if (-not $Parameters[$name]) { throw "$name is required." } }

    $script:AzureJob = @{ connected = $false; stage = 0; createdGroup = $false; refusal = ''; phasesRun = @(); problems = (New-Object System.Collections.ArrayList) }
    foreach ($name in 'labName', 'labId', 'hostId', 'tenantId', 'subscriptionId', 'subscriptionName', 'resourceGroup', 'region', 'signIn') { $script:AzureJob[$name] = $Parameters[$name] }
    foreach ($name in 'machines', 'expected', 'allowedAddresses', 'media', 'groups', 'resources') { $script:AzureJob[$name] = @($Parameters[$name] | Where-Object { $_ }) }

    Send-Progress -Stage 'SignIn' -Message 'Connecting to Azure' -StageIndex 1 -StageCount 0
    $script:AzureJob.stage = 1
    Connect-Azure
    Start-AzureRenewal
    Set-AzureGuards

    # AutomatedLab would ask, and a job has nobody to answer. These hold for this process only.
    Set-PSFConfig -Module AutomatedLab -Name DoNotPrompt -Value $true
    # The template was written for the versions AutomatedLab names. The newest ones can mean something else.
    Set-PSFConfig -Module AutomatedLab -Name UseLatestAzureProviderApi -Value $false
    # AutomatedLab gives this computer another power plan when it loads a lab, which does nothing for one in Azure.
    Set-PSFConfig -Module AutomatedLab -Name OverridePowerPlan -Value $false

    # With prompts off, AutomatedLab would change how this computer hands out credentials without asking.
    if (-not (Test-LabHostRemoting)) {
        throw ("PowerShell remoting to lab machines is not set up on this computer. AutomatedLab needs it, and it lets this computer send credentials to any host. " +
            "If you want that, run Enable-LabHostRemoting in Windows PowerShell as administrator, then try again. Nothing was created.")
    }
}

function Invoke-AzureStage {
    <#
    .SYNOPSIS
        Runs one stage of AutomatedLab with a fresh token and its own way of handling errors.
    #>
    param([string]$Name, [string]$Message, [scriptblock]$Body)

    $script:AzureJob.stage++
    Send-Progress -Stage $Name -Message $Message -StageIndex $script:AzureJob.stage -StageCount 0
    Connect-Azure

    $errors = New-Object System.Collections.ArrayList
    $before = $global:ErrorActionPreference
    $global:ErrorActionPreference = 'Continue'
    try {
        & $Body *>&1 | ForEach-Object {
            if ($_ -is [System.Management.Automation.ErrorRecord]) { $null = $errors.Add("$_") }
            $_
        }
    }
    finally { $global:ErrorActionPreference = $before }

    if ($errors.Count -gt 0) { $null = $script:AzureJob.problems.Add(@{ Stage = $Message; First = $errors[0]; Count = $errors.Count }) }
}

function Assert-Outcome {
    <#
    .SYNOPSIS
        Stops when a stage did not bring what the next ones build on. An error that AutomatedLab reported says why.
    #>
    param([bool]$Condition, [string]$Message)

    if ($Condition) { return }
    $problem = @($script:AzureJob.problems) | Select-Object -Last 1
    throw "$Message$(if ($problem) { " $($problem.First)" })"
}

function Initialize-AzureGroup {
    <#
    .SYNOPSIS
        Creates the lab's resource group with the tags that prove whose it is.
    .DESCRIPTION
        AutomatedLab takes over a group that exists without asking, and deletes it with the lab. So it is created here,
        and one that exists has to carry this lab's id: a first attempt may have failed halfway.
    #>
    $path = "$(Get-AzureGroupPath)?api-version=2021-04-01"
    $group = Invoke-Azure -Method GET -Path $path

    if ($group) {
        $tags = if ($group.PSObject.Properties['tags'] -and $group.tags) { $group.tags } else { [pscustomobject]@{} }
        $id = if ($tags.PSObject.Properties['lab-manager-lab']) { "$($tags.'lab-manager-lab')" } else { '' }
        if (-not $id -or $id -ne $script:AzureJob.labId) {
            throw "The subscription already has a resource group named '$($script:AzureJob.resourceGroup)' that does not belong to this lab. Nothing was changed."
        }
        return
    }

    $null = Invoke-Azure -Method PUT -Path $path -Body @{
        location = $script:AzureJob.region
        tags     = @{
            AutomatedLab       = $script:AzureJob.labName
            CreationTime       = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
            'lab-manager-lab'  = $script:AzureJob.labId
            'lab-manager-host' = "$($script:AzureJob.hostId)"
        }
    }
    $script:AzureJob.createdGroup = $true
    Send-Log -Message "Created the resource group '$($script:AzureJob.resourceGroup)'."
}

function Undo-AzureGroup {
    <#
    .SYNOPSIS
        Takes the resource group away again when the definition failed and nothing is in it.
    #>
    if (-not $script:AzureJob -or -not $script:AzureJob.createdGroup) { return }
    if (Test-Path -LiteralPath (Join-Path (Get-LabStorePath -LabName $script:AzureJob.labName) 'Lab.xml')) { return }
    try {
        if ((Get-AzureGroupResources).Count -gt 0) { return }
        $null = Az.Resources\Remove-AzResourceGroup -Name $script:AzureJob.resourceGroup -Force -ErrorAction Stop
        Send-Log -Message "Deleted the empty resource group '$($script:AzureJob.resourceGroup)' again."
    }
    catch { Send-Log -Level 'Warning' -Message "The empty resource group '$($script:AzureJob.resourceGroup)' could not be deleted again: $_" }
}

function New-LabImages {
    <#
    .SYNOPSIS
        The images of the review as AutomatedLab keeps them.
    #>
    $made = @{}
    foreach ($machine in $script:AzureJob.machines) {
        $key = "$($machine.os)|$($machine.offer)|$($machine.sku)"
        if ($made.ContainsKey($key)) { continue }

        $image = New-Object AutomatedLab.Azure.AzureOSImage
        $image.PublisherName = "$($machine.publisher)"
        $image.Offer = "$($machine.offer)"
        $image.Skus = "$($machine.sku)"
        $image.Version = "$($machine.version)"
        $image.HyperVGeneration = "$($machine.generation)"
        # AutomatedLab works this name out from the image, and does not know newer systems.
        $image | Add-Member -NotePropertyName AutomatedLabOperatingSystemName -NotePropertyValue "$($machine.os)" -Force
        $made[$key] = $image
    }
    @($made.Values)
}

function Set-LabImageQuery {
    <#
    .SYNOPSIS
        Lets AutomatedLab find the reviewed images instead of asking Azure for every image there is, which takes many minutes.
    #>
    & (Get-Module -Name AutomatedLabCore | Select-Object -First 1) { Set-Item -Path function:script:Get-LabAzureAvailableSku -Value { New-LabImages } }
}

function Set-LabLookups {
    <#
    .SYNOPSIS
        Stops AutomatedLab from looking for images and sizes. The review has both, see Set-AzureMachineImage.
    .DESCRIPTION
        AutomatedLab looks for them for every machine of the lab, also for those that are there already, and stops when
        it finds none. It does not know newer systems and sizes, cannot tell SQL Server images for different Windows
        versions apart, and takes the newest edition, paid ones included.
    #>
    $module = Get-Module -Name AutomatedLabWorker | Select-Object -First 1
    if (-not $module) { throw 'AutomatedLab is not loaded completely.' }
    & $module {
        Set-Item -Path function:script:Get-LWAzureSku -Value { @{ publisher = ''; offer = ''; sku = ''; version = '' } }
        Set-Item -Path function:script:Get-LWAzureVmSize -Value { [pscustomobject]@{ Name = 'See the review' } }
    }
}

function Reset-LabImageCache {
    <#
    .SYNOPSIS
        AutomatedLab keeps what it found for a week, for every lab of this user. The short list must not stay there.
    #>
    param($Before)

    $type = Get-Type -GenericType AutomatedLab.ListXmlStore -T AutomatedLab.Azure.AzureOSImage
    $list = $Before
    if (-not $list) { $list = New-Object $type; $list.Timestamp = (Get-Date).AddYears(-1) }
    $list.ExportToRegistry('Cache', 'AzureOperatingSystems')
}

function Get-LabImageCache {
    $type = Get-Type -GenericType AutomatedLab.ListXmlStore -T AutomatedLab.Azure.AzureOSImage
    try { $type::ImportFromRegistry('Cache', 'AzureOperatingSystems') } catch { $null }
}

function Import-AzureLab {
    <#
    .SYNOPSIS
        Loads the lab and tells AutomatedLab where the media are that its roles are installed from.
    #>
    $null = Import-Lab -Name $script:AzureJob.labName -NoValidation -NoDisplay -ErrorAction Stop
    $lab = Get-Lab
    Set-LabLookups

    $credentials = @($lab.DefaultInstallationCredential) + @($lab.Machines | ForEach-Object { $_.InstallationUser })
    foreach ($credential in $credentials) { if ($credential) { Add-Secret -Value "$($credential.Password)" } }

    foreach ($item in $script:AzureJob.media) {
        $file = Split-Path -Path "$($item.path)" -Leaf
        Send-Log -Message "Copying '$file' to the LabSources storage, unless it is there already."
        Sync-LabAzureLabSources -Filter $file -NoDisplay

        $iso = New-Object AutomatedLab.IsoImage
        $iso.Name = "$($item.role)"
        $iso.Path = Join-Path (Join-Path (Get-LabSourcesLocation) 'ISOs') $file
        $iso.Size = [int64]$item.sizeBytes
        $old = @($lab.Sources.ISOs | Where-Object { $_.Name -eq $iso.Name })
        foreach ($entry in $old) { $null = $lab.Sources.ISOs.Remove($entry) }
        $lab.Sources.ISOs.Add($iso)
    }
}

function New-AzureMachines {
    <#
    .SYNOPSIS
        Creates machines and makes sure that every one of them is there.
    #>
    param([string[]]$Names)

    if ($Names.Count -eq 0) { return }
    try { Invoke-AzureStage -Name 'VMs' -Message "Creating $($Names.Count) virtual machines and their network" -Body { $null = New-LabVM -Name $Names } }
    catch { if ($script:AzureJob.refusal) { throw $script:AzureJob.refusal } else { throw } }

    $existing = Get-AzureGroupResources
    $missing = @($Names | Where-Object { -not $existing.ContainsKey("microsoft.compute/virtualmachines/$_".ToLowerInvariant()) })
    Assert-Outcome -Condition ($missing.Count -eq 0) -Message "These machines were not created: $($missing -join ', ')."
}

function Invoke-AzurePhases {
    <#
    .SYNOPSIS
        Runs AutomatedLab's install stages. Those for switches and base images have nothing to do in Azure.
    #>
    param($Wanted)

    $notInAzure = 'NetworkSwitches', 'BaseImages', 'VMs', 'AzureServices'
    $run = @(Get-RequestedPhases -Wanted $Wanted | Where-Object { $notInAzure -notcontains $_.Name -and (Test-PhaseNeeded -Phase $_) })
    foreach ($phase in $run) {
        $splat = @{}
        foreach ($switch in $phase.Switches) { $splat[$switch] = $true }
        Invoke-AzureStage -Name $phase.Name -Message $phase.Label -Body { $null = Install-Lab @splat }
    }
    $script:AzureJob.phasesRun = @($run | ForEach-Object { $_.Name })
}

function Set-AzureShutdown {
    <#
    .SYNOPSIS
        Turns on the daily shutdown, now that nothing is installed any more that it could interrupt.
    #>
    param([string[]]$Names, [string]$Time, [string]$TimeZone)

    if (-not $Time -or $Names.Count -eq 0) { return }
    $script:AzureJob.stage++
    Send-Progress -Stage 'Shutdown' -Message 'Setting the automatic shutdown' -StageIndex $script:AzureJob.stage -StageCount 0
    Connect-Azure

    $provider = "/subscriptions/$($script:AzureJob.subscriptionId)/providers/Microsoft.DevTestLab"
    $state = Invoke-Azure -Method GET -Path "$($provider)?api-version=2021-04-01"
    if ("$($state.registrationState)" -ne 'Registered') {
        $null = Invoke-Azure -Method POST -Path "$provider/register?api-version=2021-04-01"
        $until = (Get-Date).AddMinutes(10)
        while ("$((Invoke-Azure -Method GET -Path "$($provider)?api-version=2021-04-01").registrationState)" -ne 'Registered' -and (Get-Date) -lt $until) { Start-Sleep -Seconds 10 }
    }

    foreach ($name in $Names) {
        try {
            $null = Invoke-Azure -Method PUT -Path "$(Get-AzureGroupPath)/providers/Microsoft.DevTestLab/schedules/shutdown-computevm-$($name)?api-version=2018-09-15" -Body @{
                location   = $script:AzureJob.region
                properties = @{
                    status = 'Enabled'; taskType = 'ComputeVmShutdownTask'; dailyRecurrence = @{ time = $Time }; timeZoneId = $TimeZone
                    targetResourceId = "$(Get-AzureGroupPath)/providers/Microsoft.Compute/virtualMachines/$name"
                }
            }
        }
        catch { $null = $script:AzureJob.problems.Add(@{ Stage = 'Setting the automatic shutdown'; First = "'$name' is not stopped automatically: $_"; Count = 1 }) }
    }
}

function Complete-AzureJob {
    <#
    .SYNOPSIS
        Reports the result, or which stages had errors.
    #>
    param([hashtable]$Result)

    $problems = @($script:AzureJob.problems)
    if ($problems.Count -gt 0) {
        $text = ($problems | ForEach-Object { "$($_.Stage): $($_.First)$(if ($_.Count -gt 1) { " (and $($_.Count - 1) more)" })" }) -join ' '
        throw "The job went through, but these stages reported errors, so check their machines. $text"
    }
    Set-CommandResult $Result
}

function Assert-AzureMachines {
    <#
    .SYNOPSIS
        Refuses a definition with a part that is not in Azure.
    #>
    param([object[]]$Machines)

    foreach ($machine in $Machines) {
        if ("$($machine.HostType)" -ne 'Azure') { throw "The definition places '$($machine.Name)' on $($machine.HostType), and this job only deploys to Azure." }
    }
}

function Assert-LabLoaded {
    $lab = Get-Lab -ErrorAction SilentlyContinue
    Assert-Outcome -Condition ($null -ne $lab -and $lab.Name -eq $script:AzureJob.labName) -Message "The definition of '$($script:AzureJob.labName)' could not be loaded."
}

function Assert-MachineScript {
    param([string]$Text)
    if ($Text -match '(?i)New-LabDefinition|Install-Lab\b|Remove-Lab\b|Remove-LabVM|Stop-LabVM|Add-LabAzureSubscription|Set-LabInstallationCredential|Invoke-Expression|\biex\b') {
        throw 'addScript may only add machine definitions.'
    }
}

# --- commands ----------------------------------------------------------------

function Invoke-DeployAzureLabCommand {
    <#
    .SYNOPSIS
        Defines a lab, creates it in Azure and installs its roles.
    #>
    param([hashtable]$Parameters)

    $labName = $Parameters['labName']
    Assert-LabName -Name $labName
    if (-not $Parameters['script']) { throw 'script is required.' }
    if (-not $Parameters['installationPassword']) { throw 'installationPassword is required.' }
    if (-not $Parameters['labId']) { throw 'labId is required.' }
    Add-Secret -Value "$($Parameters['installationPassword'])"

    if (Test-Path -LiteralPath (Join-Path (Get-LabStorePath -LabName $labName) 'Lab.xml')) {
        throw "A lab named '$labName' already exists on this computer. To finish a deployment that stopped, use Install."
    }

    try { Install-DefinedAzureLab -Parameters $Parameters }
    catch { Undo-AzureGroup; throw }
}

function Install-DefinedAzureLab {
    param([hashtable]$Parameters)

    Start-AzureJob -Parameters $Parameters
    Initialize-AzureGroup
    $labName = $script:AzureJob.labName

    # A copy for the record, so what ran is recoverable. It holds no password.
    $scriptPath = Join-Path (Use-StateSubdirectory -Name 'Scripts') "$labName.ps1"
    Write-NewFile -Path $scriptPath -Text $Parameters['script']
    Send-Log -Message "Saved a copy of the lab definition to $scriptPath."

    $cache = Get-LabImageCache
    Set-LabImageQuery
    try {
        Invoke-AzureStage -Name 'Define' -Message 'Defining the lab' -Body {
            $script:LabManagerInstallationPassword = "$($Parameters['installationPassword'])"
            try { . ([scriptblock]::Create($Parameters['script'])) }
            finally { Remove-Variable -Name LabManagerInstallationPassword -Scope Script -ErrorAction SilentlyContinue }
        }
    }
    finally { Reset-LabImageCache -Before $cache }

    $names = @($script:AzureJob.machines | ForEach-Object { "$($_.name)" })
    $definition = Get-LabDefinition -ErrorAction SilentlyContinue
    Assert-Outcome -Condition ($null -ne $definition -and $definition.Name -eq $labName) -Message "The definition script did not create the lab '$labName'."
    $defined = @(Get-LabMachineDefinition -All)
    Assert-Outcome -Condition (@($names | Where-Object { @($defined | ForEach-Object { $_.Name }) -notcontains $_ }).Count -eq 0) -Message 'The definition script did not define every machine.'
    Assert-AzureMachines -Machines $defined

    Invoke-AzureStage -Name 'Export' -Message 'Saving the lab definition' -Body {
        $null = Export-LabDefinition -Force -ExportDefaultUnattendedXml
        Import-AzureLab
    }
    Assert-LabLoaded

    New-AzureMachines -Names $names
    Invoke-AzurePhases -Wanted $Parameters['phases']
    Set-AzureShutdown -Names $names -Time "$($Parameters['shutdownTime'])" -TimeZone "$($Parameters['shutdownTimeZone'])"

    Complete-AzureJob -Result @{ labName = $labName; scriptPath = $scriptPath; machines = $names; phasesRun = $script:AzureJob.phasesRun }
}

function Invoke-InstallAzureLabCommand {
    <#
    .SYNOPSIS
        Finishes a lab: creates the machines that are missing in Azure and runs install stages.
    #>
    param([hashtable]$Parameters)

    Start-AzureJob -Parameters $Parameters
    Initialize-AzureGroup
    Invoke-AzureStage -Name 'Load' -Message 'Loading the lab' -Body { Import-AzureLab }
    Assert-LabLoaded
    Assert-AzureMachines -Machines @(Get-LabVM -All)

    $names = @($script:AzureJob.machines | ForEach-Object { "$($_.name)" })
    New-AzureMachines -Names $names
    Invoke-AzurePhases -Wanted $Parameters['phases']
    Set-AzureShutdown -Names $names -Time "$($Parameters['shutdownTime'])" -TimeZone "$($Parameters['shutdownTimeZone'])"

    Complete-AzureJob -Result @{ labName = $script:AzureJob.labName; machines = $names; phasesRun = $script:AzureJob.phasesRun }
}

function Invoke-ModifyAzureLabCommand {
    <#
    .SYNOPSIS
        Adds machines to a lab. Machines are removed and resized by plans, which need no AutomatedLab.
    #>
    param([hashtable]$Parameters)

    $labName = $Parameters['labName']
    Assert-LabName -Name $labName
    $addScript = "$($Parameters['addScript'])"
    if (-not $addScript.Trim()) { throw 'addScript is required.' }
    Assert-MachineScript -Text $addScript

    Start-AzureJob -Parameters $Parameters
    $names = @($script:AzureJob.machines | ForEach-Object { "$($_.name)" })

    $backup = Backup-LabDefinitionFiles -LabName $labName
    Send-Log -Message "Saved a copy of the lab definition to $backup."

    Invoke-AzureStage -Name 'Define' -Message 'Defining the new machines' -Body {
        $null = Import-LabDefinition -Name $labName
        $script:AzureJob.added = @(Invoke-ModifyAddScript -Text $addScript)
    }

    $added = @($script:AzureJob['added'])
    Assert-Outcome -Condition ($added.Count -gt 0 -and @(Compare-Object -ReferenceObject $names -DifferenceObject $added).Count -eq 0) `
        -Message "The review says that $($names -join ', ') is added, and $(if ($added.Count) { $added -join ', ' } else { 'nothing' }) was defined. Nothing was changed."
    Assert-AzureMachines -Machines @(Get-LabMachineDefinition -ComputerName $added)
    $phases = Get-ModifyPhaseNames -AddedNames $added

    Invoke-AzureStage -Name 'Export' -Message 'Saving the lab definition' -Body {
        $null = Export-LabDefinition -Force
        Import-AzureLab
    }
    Assert-LabLoaded

    New-AzureMachines -Names $added
    if ($phases -contains 'Domains') { Invoke-AzurePhases -Wanted @('Domains') }

    # Starting them is also what joins them to their domain.
    Invoke-AzureStage -Name 'Start' -Message 'Starting the new machines' -Body { $null = Start-LabVM -ComputerName $added -Wait }
    $roles = @($phases | Where-Object { $_ -notin 'NetworkSwitches', 'BaseImages', 'VMs', 'Domains' })
    if ($roles.Count -gt 0) { Invoke-AzurePhases -Wanted $roles }
    Set-AzureShutdown -Names $added -Time "$($Parameters['shutdownTime'])" -TimeZone "$($Parameters['shutdownTimeZone'])"

    Complete-AzureJob -Result @{ labName = $labName; added = $added; backupPath = $backup }
}

function Invoke-RemoveAzureLabCommand {
    <#
    .SYNOPSIS
        Removes a lab with everything in its resource groups, and its definition.
    .DESCRIPTION
        The review proved that all of it is this lab's. Here the job makes sure that nothing has changed since: the
        same groups, and nothing in them that was not listed.
    #>
    param([hashtable]$Parameters)

    Start-AzureJob -Parameters $Parameters
    $labName = $script:AzureJob.labName

    $script:AzureJob.stage++
    Send-Progress -Stage 'Check' -Message 'Checking what will be deleted' -StageIndex $script:AzureJob.stage -StageCount 0
    $null = Import-Lab -Name $labName -NoValidation -NoDisplay -ErrorAction Stop
    $lab = Get-Lab
    if ("$($lab.DefaultVirtualizationEngine)" -ne 'Azure') { throw "'$labName' is not a lab in Azure." }
    if ("$($lab.AzureSettings.DefaultSubscription.SubscriptionId)" -ne $script:AzureJob.subscriptionId) { throw "'$labName' is in another subscription." }

    # The way Remove-Lab chooses: every group tagged with the lab's name when it was defined, or the lab's own.
    $doomed = @($lab.AzureSettings.ResourceGroups | Where-Object { $_.Tags -and $_.Tags['AutomatedLab'] -eq $lab.Name } | ForEach-Object { "$($_.ResourceGroupName)" })
    if ($doomed.Count -eq 0) { $doomed = @("$($lab.AzureSettings.DefaultResourceGroup.ResourceGroupName)") }
    $unreviewed = @($doomed | Where-Object { $script:AzureJob.groups -notcontains $_ })
    if ($unreviewed.Count -gt 0) { throw "AutomatedLab would also delete the resource group '$($unreviewed -join "', '")', which was not in the review. Nothing was deleted." }

    foreach ($name in $doomed) { Assert-AzureGroupUnchanged -Name $name }
    Send-Log -Message "Saved a copy of the lab definition to $(Backup-LabDefinitionFiles -LabName $labName)."

    $script:AzureJob.stage++
    Send-Progress -Stage 'Remove' -Message "Deleting $($doomed.Count) resource group(s) and everything in them" -StageIndex $script:AzureJob.stage -StageCount 0
    $before = $global:ErrorActionPreference
    $global:ErrorActionPreference = 'Continue'
    try { Remove-Lab -Name $labName -Confirm:$false } finally { $global:ErrorActionPreference = $before }

    foreach ($name in $doomed) {
        if (Invoke-Azure -Method GET -Path "/subscriptions/$($script:AzureJob.subscriptionId)/resourceGroups/$($name)?api-version=2021-04-01") {
            throw "The resource group '$name' is still there. AutomatedLab did not delete it."
        }
    }
    Set-CommandResult @{ labName = $labName; groups = $doomed }
}

function Assert-AzureGroupUnchanged {
    <#
    .SYNOPSIS
        Refuses to delete a group that has something in it the user did not see.
    #>
    param([string]$Name)

    $path = "/subscriptions/$($script:AzureJob.subscriptionId)/resourceGroups/$Name"
    if (-not (Invoke-Azure -Method GET -Path "$($path)?api-version=2021-04-01")) { return }

    $new = @(Get-AzureList -Path "$path/resources?api-version=2021-04-01" | Where-Object { $script:AzureJob.resources -notcontains "$($_.id)" })
    if ($new.Count -gt 0) {
        throw "Since the review, '$(($new | ForEach-Object { $_.name }) -join "', '")' came into the resource group '$Name'. Review the removal again. Nothing was deleted."
    }

    # A gateway can sit in a network of the lab and belong to another group. Azure would then stop the deletion halfway.
    foreach ($network in Get-AzureList -Path "$path/providers/Microsoft.Network/virtualNetworks?api-version=2024-07-01") {
        foreach ($subnet in @($network.properties.subnets | Where-Object { $_.name -eq 'GatewaySubnet' })) {
            if ($subnet.properties.PSObject.Properties['ipConfigurations'] -and @($subnet.properties.ipConfigurations).Count -gt 0) {
                throw "The network '$($network.name)' has a gateway. Remove its link on the Hybrid links page first. Nothing was deleted."
            }
        }
    }
}
