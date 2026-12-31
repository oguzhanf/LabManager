#Requires -Version 7
<#
.SYNOPSIS
  Opens the forms of the app with sample data, fills them in, and saves a picture of each form and of its review.
.DESCRIPTION
  Shows what comes after a click, which tools/sample-screenshots.ps1 cannot. The app is started once for each form, and
  used the way a screen reader uses it (UI Automation). So what is not found here is not found by a screen reader either.
  The script goes as far as the review. It applies nothing, and the sample build could not change anything.

  The forms are in the table below. A new one needs a line that says where it is and what to fill in:

    Page     Where to begin, as for tools/sample-screenshots.ps1. Some pages open a form themselves: "AzureNetworks:new:group".
    Row      A row of a list, by what a screen reader says: "Virtual network, hub,*".
    Card     A card in the pane beside the list, by its title.
    Menu     What to choose in the menu of the row or the card. Without the dots at the end.
    Button   The button to press instead: one of the row, or of the page when there is no row.
    Fill     The fields by their headings: a text, an option of a list, or $true and $false for a check box.
    Then     The button that leads to the review. "Review" when it is left out.
    Refused  What the form says when it must not accept this. There is no review then.
    With     More options for the app: '--azure', 'out' shows it while nobody is signed in to Azure.
    Shows    A text of the page to wait for, when there is nothing to open. The picture is of the page then.

  A line without Fill has no form: what it opens is the review.
.EXAMPLE
  tools/sample-forms.ps1
.EXAMPLE
  tools/sample-forms.ps1 -Forms rule*, nat -Themes Light, Dark -NoBuild
#>
param(
    # Names from the table, also with *. Every form when it is left out.
    [string[]] $Forms,
    [ValidateSet('Light', 'Dark')] [string[]] $Themes = 'Light',
    [string] $OutDir = 'artifacts/forms',
    [int] $Width = 1500,
    [int] $Height = 1040,
    [switch] $NoBuild
)
$ErrorActionPreference = 'Stop'

# The made-up subscription of src/LabManager.App/SampleData/InMemoryArm.cs.
$groups = '/subscriptions/22222222-2222-2222-2222-222222222222/resourceGroups'
$inHub = "$groups/rg-hub/providers/Microsoft.Network"
$inLab = "$groups/azlab1/providers/Microsoft.Network"
$password = "Sample-$(New-Guid)"

$table = [ordered]@{
    # ---- Networks in Azure ----
    'network'        = @{ Page = 'AzureNetworks:new:network'; Fill = [ordered]@{ 'Name' = 'vnet-apps'; 'Resource group' = 'rg-network' } }
    'network-change' = @{ Page = 'AzureNetworks'; Row = 'Virtual network, hub,*'; Menu = 'Change'; Fill = [ordered]@{ 'DNS servers of its machines' = 'These'; 'Servers' = '10.10.1.4' } }
    'network-delete' = @{ Page = 'AzureNetworks'; Row = 'Virtual network, vnet-test,*'; Menu = 'Delete' }
    'subnet'         = @{ Page = 'AzureNetworks'; Row = 'Virtual network, azlab1,*'; Menu = 'Add a subnet'; Fill = [ordered]@{ 'Name' = 'apps'; 'Security group' = 'nsg-shared' } }
    'subnet-change'  = @{ Page = "AzureNetworks:$inLab/virtualNetworks/azlab1"; Card = 'servers'; Menu = 'Change'; Fill = @{ 'Route table' = 'rt-shared' } }
    'peering'        = @{ Page = 'AzureNetworks'; Row = 'Virtual network, hub,*'; Menu = 'Connect to a network'; Fill = [ordered]@{ 'Connect to' = 'vnet-test,*'; 'VPN gateway for both networks' = "That of 'hub'" } }
    'peering-change' = @{ Page = "AzureNetworks:$inHub/virtualNetworks/hub"; Card = 'azlab1'; Menu = 'Change'; Fill = @{ 'Also let in what the other network only passes on' = $false } }
    'peering-delete' = @{ Page = "AzureNetworks:$inHub/virtualNetworks/hub"; Card = 'azlab1'; Menu = 'Disconnect' }
    'nat'            = @{ Page = 'AzureNetworks'; Row = 'Virtual network, azlab1,*'; Menu = 'Add a NAT gateway'; Fill = @{ 'Close idle connections after (minutes)' = '10' } }
    'bastion'        = @{ Page = 'AzureNetworks'; Row = 'Virtual network, azlab1,*'; Menu = 'Add a Bastion host'; Fill = [ordered]@{ 'Tier' = 'Standard*'; "Windows' own Remote Desktop client can connect" = $true } }
    'bastion-change' = @{ Page = "AzureNetworks:$inHub/bastionHosts/bastion-hub"; Row = 'Bastion host, bastion-hub,*'; Menu = 'Change'; Fill = [ordered]@{ 'Tier' = 'Standard*'; 'Instances' = '3' } }
    'security-group' = @{ Page = 'AzureNetworks:new:group'; Fill = [ordered]@{ 'Name' = 'nsg-apps'; 'Resource group' = 'rg-network'; 'Protects the subnet' = 'vnet-test/machines,*' } }
    'rule'           = @{ Page = "AzureNetworks:$inHub/networkSecurityGroups/nsg-shared"; Row = 'Security group, nsg-shared,*'; Menu = 'Add a rule'; Fill = [ordered]@{ 'Name' = 'allow-rdp'; 'Ports' = '3389'; 'From' = '203.0.113.10' } }
    'rule-refused'   = @{ Page = "AzureNetworks:$inHub/networkSecurityGroups/nsg-shared"; Row = 'Security group, nsg-shared,*'; Menu = 'Add a rule'; Fill = [ordered]@{ 'Name' = 'allow-rdp'; 'Ports' = '3389'; 'From' = '*' }; Refused = '*must not be open to everyone*' }
    'access'         = @{ Page = "AzureNetworks:$inHub/networkSecurityGroups/nsg-shared"; Row = 'Security group, nsg-shared,*'; Menu = 'Limit who can connect'; Fill = @{ 'Addresses that can connect' = '203.0.113.10' } }
    'route-table'    = @{ Page = 'AzureNetworks:new:routes'; Fill = [ordered]@{ 'Name' = 'rt-apps'; 'Resource group' = 'rg-network'; 'Used by the subnet' = 'vnet-test/machines,*' } }
    'route'          = @{ Page = "AzureNetworks:$inHub/routeTables/rt-shared"; Row = 'Route table, rt-shared,*'; Menu = 'Add a route'; Fill = [ordered]@{ 'Name' = 'to-branch'; 'Traffic to' = '10.50.0.0/16'; 'Address of the machine' = '10.10.1.4' } }
    'zone'           = @{ Page = 'AzureNetworks:new:zone'; Fill = [ordered]@{ 'Name' = 'apps.contoso.com'; 'Resource group' = 'rg-network' } }
    'zone-link'      = @{ Page = "AzureNetworks:$inHub/privateDnsZones/cloud.contoso.com"; Row = 'Private DNS zone, cloud.contoso.com,*'; Menu = 'Link a network'; Fill = @{ 'Network' = 'azlab1' } }
    'zone-delete'    = @{ Page = "AzureNetworks:$inHub/privateDnsZones/cloud.contoso.com"; Row = 'Private DNS zone, cloud.contoso.com,*'; Menu = 'Delete' }
    'record'         = @{ Page = "AzureNetworks:$inHub/privateDnsZones/cloud.contoso.com"; Row = 'Private DNS zone, cloud.contoso.com,*'; Menu = 'Add a record'; Fill = [ordered]@{ 'Name' = 'intranet'; 'Values' = '10.10.1.30' } }

    # ---- Machines in Azure, and what labs left there ----
    'size'           = @{ Page = 'AzureMachines'; Row = 'Azure machine, azlab1-WEB1,*'; Menu = 'Change the size'; Fill = @{ 'New size' = 'Standard_B4ms' } }
    'shutdown'       = @{ Page = 'AzureMachines'; Row = 'Azure machine, azlab1-CL1,*'; Menu = 'Automatic shutdown'; Fill = [ordered]@{ 'At' = '23:00'; 'For all 3 machines of the lab*' = $true } }
    'machine-delete' = @{ Page = 'AzureMachines'; Row = 'Azure machine, azlab1-WEB1,*'; Menu = 'Delete' }
    'leftover'       = @{ Page = 'AzureLeftovers'; Row = 'Rest of a lab, azlab-old,*'; Button = 'Remove' }

    # ---- What is selected ----
    'pane-network'   = @{ Page = "AzureNetworks:$inHub/virtualNetworks/hub"; Shows = 'Connected networks' }
    'pane-rules'     = @{ Page = "AzureNetworks:$inLab/networkSecurityGroups/nsg"; Shows = 'NecessaryPorts' }
    'pane-machine'   = @{ Page = "AzureMachines:$groups/azlab1/providers/Microsoft.Compute/virtualMachines/azlab1-WEB1"; Shows = 'Ways to connect' }
    'pane-leftover'  = @{ Page = "AzureLeftovers:$groups/azlab-old"; Shows = 'What is there' }

    # ---- Without a sign-in to Azure ----
    'signed-out'     = @{ Page = 'Azure'; With = '--azure', 'out'; Shows = 'Sign in to Azure' }
    'confirm'        = @{ Page = 'Azure'; With = '--azure', 'confirm'; Shows = 'Azure asks you to confirm who you are*' }
    'expired'        = @{ Page = 'AzureNetworks'; With = '--azure', 'expired'; Shows = 'The Azure sign-in has expired*' }
    'lab-signed-out' = @{ Page = 'NewLab:azure:domain'; With = '--azure', 'out'; Shows = 'Nobody is signed in to Azure*' }

    # ---- The lab builder ----
    'lab'            = @{ Page = 'NewLab:domain'; Fill = [ordered]@{ 'Name of the lab' = 'lab4'; 'Password of the administrator' = $password }; Then = 'Deploy' }
    'lab-azure'      = @{ Page = 'NewLab:azure:domain'; Fill = [ordered]@{ 'Name of the lab' = 'azlab2'; 'Password of the administrator' = $password; 'Public addresses' = '203.0.113.10' }; Then = 'Deploy' }
    'lab-change'     = @{ Page = 'ModifyLab:lab1:+Routing'; Fill = @{}; Then = 'Review changes' }
    'lab-azure-change' = @{ Page = 'ModifyLab:azlab1:+WebServer'; Button = 'Add a network adapter'; Fill = @{}; Then = 'Review changes' }
}

$names = @($table.Keys | Where-Object { $name = $_; -not $Forms -or ($Forms | Where-Object { $name -like $_ }) })
if (-not $names) { throw "There is no form named $($Forms -join ' or '). There are: $($table.Keys -join ', ')." }

# ---- The app: see tools/sample-screenshots.ps1 ----

$root = Split-Path $PSScriptRoot -Parent
$OutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
New-Item -ItemType Directory -Force $OutDir | Out-Null

if (-not $NoBuild) {
    dotnet build (Join-Path $root 'src\LabManager.App\LabManager.App.csproj') -p:SampleData=true -v quiet -clp:NoSummary -clp:ErrorsOnly
    if ($LASTEXITCODE -ne 0) { throw "The sample build failed ($LASTEXITCODE)." }
}

$exe = Get-ChildItem (Join-Path $root 'src\LabManager.App\bin\Sample') -Recurse -Filter LabManager.exe |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $exe) { throw 'There is no sample build. Run without -NoBuild.' }

$hash = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($root))
$instance = [BitConverter]::ToString($hash, 0, 2) -replace '-'
$userFolder = Join-Path ([Environment]::GetFolderPath('CommonDocuments')) "LabManager.Sample-$instance\User"
$request = Join-Path $userFolder 'screenshot.txt'

<# Waits until the condition gives something, and returns that. #>
function Wait-For([scriptblock] $Condition, [string] $Otherwise, [int] $Seconds = 30) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ($true) {
        # A page that shows something new throws away the elements it had.
        $found = try { & $Condition } catch { if ($_.Exception.GetBaseException() -isnot [Windows.Automation.ElementNotAvailableException]) { throw } }
        if ($found) { return $found }
        if ($app.HasExited) { throw "The app exited with code $($app.ExitCode)." }
        if ((Get-Date) -gt $deadline) { throw $Otherwise }
        Start-Sleep -Milliseconds 200
    }
}

<# Saves a picture of the window. #>
function Save-Picture([string] $Name) {
    $file = Join-Path $OutDir "$Name-$($theme.ToLowerInvariant()).png"
    Remove-Item $file -ErrorAction SilentlyContinue
    Set-Content $request $file -NoNewline
    Wait-For { -not (Test-Path $request) } 'The app took no picture.' 90 | Out-Null
    if (-not (Test-Path $file)) { throw 'The picture was not saved.' }
    $file
}

# ---- What is in the window ----

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

<# The elements of these kinds, in the order of the page. #>
function Get-Elements([string[]] $Kinds, $Inside = $window) {
    $wanted = foreach ($kind in $Kinds) {
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::$kind)
    }
    $condition = if (@($wanted).Count -eq 1) { $wanted } else { [Windows.Automation.OrCondition]::new([Windows.Automation.Condition[]] $wanted) }
    $Inside.FindAll('Descendants', $condition)
}

<# What a screen reader says, without the dots at the end of a button that asks something first. #>
function Get-Name($Element) { $Element.Current.Name.TrimEnd([char] 0x2026) }

function Get-Kind($Element) { $Element.Current.ControlType.ProgrammaticName -replace '^ControlType\.' }

<# The first element with one of these names, as soon as it is there. #>
function Find-Element([string[]] $Kinds, [string[]] $Names, $Inside = $window, [int] $Seconds = 30) {
    Wait-For {
        foreach ($element in Get-Elements $Kinds $Inside) {
            $name = Get-Name $element
            if ($Names | Where-Object { $name -like $_ }) { return $element }
        }
    } "There is no $($Kinds -join ' or ') named '$($Names -join "' or '")'." $Seconds
}

function Get-Pattern($Element, [string] $Name) { $Element.GetCurrentPattern(("System.Windows.Automation.${Name}Pattern" -as [type])::Pattern) }

function Press-Element($Element) {
    Wait-For { $Element.Current.IsEnabled } "'$(Get-Name $Element)' stays off." | Out-Null
    (Get-Pattern $Element Invoke).Invoke()
}

<# The menu button of a card: the first one below the title. A row of the list can have the same title. #>
function Find-CardMenu([string] $Title) {
    $parents = [Windows.Automation.TreeWalker]::ControlViewWalker
    Wait-For {
        $isBelow = $false
        foreach ($element in Get-Elements Text, Button) {
            if ($isBelow -and $element.Current.Name -eq 'More actions') { return $element }
            if ((Get-Kind $element) -eq 'Text' -and $element.Current.Name -eq $Title) { $isBelow = (Get-Kind $parents.GetParent($element)) -ne 'ListItem' }
        }
    } "There is no card named '$Title'."
}

<# Fills in a field, and returns it. #>
function Set-Field([string] $Name, $Value) {
    $field = Find-Element $(if ($Value -is [bool]) { 'CheckBox' } else { 'Edit', 'ComboBox' }) $Name
    switch (Get-Kind $field) {
        'CheckBox' {
            $toggle = Get-Pattern $field Toggle
            if (($toggle.Current.ToggleState -eq 'On') -ne $Value) { $toggle.Toggle() }
        }
        'ComboBox' {
            $list = Get-Pattern $field ExpandCollapse
            $list.Expand()
            (Get-Pattern (Find-Element ListItem $Value) SelectionItem).Select()
            if ($list.Current.ExpandCollapseState -ne 'Collapsed') { $list.Collapse() }
        }
        'Edit' { (Get-Pattern $field Value).SetValue($Value) }
    }
    $field
}

<# Saves pictures of a form or a review, as many as it takes to see everything in it. #>
function Save-Dialog([string] $Name, $Part) {
    Start-Sleep -Milliseconds 800 # until it stands still
    Save-Picture $Name

    $parents = [Windows.Automation.TreeWalker]::RawViewWalker
    $area = if ($Part) { $parents.GetParent($Part) }
    while ($area -and -not $area.GetCurrentPropertyValue([Windows.Automation.AutomationElement]::IsScrollPatternAvailableProperty)) { $area = $parents.GetParent($area) }
    if (-not $area) { return }

    $scroll = Get-Pattern $area Scroll
    if (-not $scroll.Current.VerticallyScrollable) { return }

    $count = [Math]::Ceiling(100 / $scroll.Current.VerticalViewSize)
    $inside = @(Get-Elements Edit, ComboBox, CheckBox $area)
    for ($i = 2; $i -le $count; $i++) {
        # A form scrolls back to the field that has the focus, so the focus has to move.
        $part = ($i - 1) / ($count - 1)
        if ($inside.Count -gt 1) { $inside[[Math]::Floor($part * ($inside.Count - 1))].SetFocus() }
        else { $scroll.SetScrollPercent([Windows.Automation.ScrollPattern]::NoScroll, 100 * $part) }
        Start-Sleep -Milliseconds 500
        Save-Picture "$Name-$i"
    }
}

# ---- One form ----

function Open-Form($Form) {
    $row = if ($Form.Row) { Find-Element ListItem $Form.Row }
    if ($Form.Card) {
        # The page learns more just after it opens, and builds the pane again.
        Find-CardMenu $Form.Card | Out-Null
        Start-Sleep -Seconds 2
    }

    if ($Form.Menu) {
        Press-Element $(if ($Form.Card) { Find-CardMenu $Form.Card } else { Find-Element Button 'More actions' $row })
        Press-Element (Find-Element MenuItem $Form.Menu)
    }
    elseif ($Form.Button) { Press-Element (Find-Element Button $Form.Button ($row ?? $window)) }
}

function Show-Form([string] $Name, $Form) {
    if ($Form.Shows) {
        Find-Element Text, StatusBar $Form.Shows | Out-Null
        Start-Sleep -Seconds 2 # for what the page reads after that
        Save-Picture $Name
        return
    }

    Open-Form $Form

    if ($null -ne $Form.Fill) {
        $fields = @(foreach ($field in $Form.Fill.GetEnumerator()) { Set-Field $field.Key $field.Value })
        $next = Find-Element Button ($Form.Then ?? 'Review')

        if ($Form.Refused) {
            Find-Element Text, StatusBar $Form.Refused | Out-Null
            if ($next.Current.IsEnabled) { throw 'The form accepts what it must refuse.' }
            Save-Dialog "$Name-form" $fields[0]
            return
        }

        Wait-For { $next.Current.IsEnabled } "The form does not accept what is filled in: '$(Get-Name $next)' stays off." 60 | Out-Null
        Save-Dialog "$Name-form" $fields[0]
        Press-Element $next
    }

    $result = Find-Element Text, StatusBar 'What happens', 'The plan could not be built*' -Seconds 90
    Save-Dialog "$Name-review" $result
    if ((Get-Name $result) -ne 'What happens') { throw 'The plan could not be built.' }
}

<# What the window has when something was not found. #>
function Save-Contents([string] $Name) {
    $all = $window.FindAll('Descendants', [Windows.Automation.Condition]::TrueCondition)
    $lines = foreach ($e in $all) { "$(Get-Kind $e) '$($e.Current.Name)' [$($e.Current.AutomationId)]$(if (-not $e.Current.IsEnabled) { ' off' })" }
    Set-Content (Join-Path $OutDir "$Name.txt") $lines
}

$failed = @()
foreach ($name in $names) {
    $form = $table[$name]
    $tag, $parameter = $form.Page -split ':', 2

    foreach ($theme in $Themes) {
        $arguments = @('--page', $tag, '--theme', $theme, '--size', "${Width}x$Height", '--instance', $instance, '--background', $PID)
        if ($parameter) { $arguments += @('--param', $parameter) }
        if ($form.With) { $arguments += $form.With }

        $app = Start-Process $exe.FullName -ArgumentList $arguments -PassThru
        try {
            Wait-For { $app.Refresh(); $app.MainWindowHandle -ne 0 } 'The app did not open a window.' 90 | Out-Null
            $window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            Show-Form $name $form
        }
        catch {
            $failed += "$name ($theme): $($_.Exception.Message)"
            Write-Warning $failed[-1]
            try {
                Save-Picture "$name-failed"
                Save-Contents "$name-failed"
            }
            catch { Write-Warning "What the app shows could not be saved: $_" }
            Copy-Item (Join-Path $userFolder 'labmanager-diagnostics.log') (Join-Path $OutDir "$name-failed.log") -ErrorAction SilentlyContinue
        }
        finally {
            $window = $null
            if (-not $app.HasExited) { Stop-Process -Id $app.Id -Force; $app.WaitForExit() }
        }
    }
}

if ($failed) { throw "These forms do not work:`n$($failed -join "`n")" }
