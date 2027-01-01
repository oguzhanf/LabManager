<#
.SYNOPSIS
  Uses the window of the app the way a screen reader does (UI Automation).
.DESCRIPTION
  Only functions, for scripts that dot-source this file: tools/sample-forms.ps1 and .github/scripts/deploy.ps1. Such a script
  sets $app to the process of the app, and $window to what Get-Window returns.

  Names are compared with -like, and without the dots at the end of a button that asks something first.
#>
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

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

function Get-Window {
    Wait-For { $app.Refresh(); $app.MainWindowHandle -ne 0 } 'The app did not open a window.' 90 | Out-Null
    [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
}

<# The elements of these kinds, in the order of the page. #>
function Get-Elements([string[]] $Kinds, $Inside = $window) {
    $wanted = foreach ($kind in $Kinds) {
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::$kind)
    }
    Find-All $(if (@($wanted).Count -eq 1) { $wanted } else { [Windows.Automation.OrCondition]::new([Windows.Automation.Condition[]] $wanted) }) $Inside
}

<# Searches again when the window changes meanwhile. #>
function Find-All($Condition, $Inside = $window) {
    for ($try = 1; ; $try++) {
        try { return $Inside.FindAll('Descendants', $Condition) }
        catch { if ($try -eq 5 -or $_.Exception.GetBaseException() -isnot [Windows.Automation.ElementNotAvailableException]) { throw } }
        Start-Sleep -Milliseconds 300
    }
}

function Get-Name($Element) { "$($Element.Current.Name)".TrimEnd([char] 0x2026) } # some have no name for a moment

function Get-Kind($Element) { $Element.Current.ControlType.ProgrammaticName -replace '^ControlType\.' }

function Get-Pattern($Element, [string] $Name) { $Element.GetCurrentPattern(("System.Windows.Automation.${Name}Pattern" -as [type])::Pattern) }

<# The first element with one of these names, as soon as it is there. #>
function Find-Element([string[]] $Kinds, [string[]] $Names, $Inside = $window, [int] $Seconds = 30) {
    Wait-For {
        foreach ($element in Get-Elements $Kinds $Inside) {
            $name = Get-Name $element
            if ($Names | Where-Object { $name -like $_ }) { return $element }
        }
    } "There is no $($Kinds -join ' or ') named '$($Names -join "' or '")'." $Seconds
}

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

<# Fills in a field, and returns it. A check box takes $true or $false, and a list the option to choose. #>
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

<# Everything the window has, one line each. For when something was not found. #>
function Get-Contents {
    foreach ($e in Find-All ([Windows.Automation.Condition]::TrueCondition)) {
        try { "$(Get-Kind $e) '$($e.Current.Name)' [$($e.Current.AutomationId)]$(if (-not $e.Current.IsEnabled) { ' off' })" }
        catch { if ($_.Exception.GetBaseException() -isnot [Windows.Automation.ElementNotAvailableException]) { throw } } # gone meanwhile
    }
}
