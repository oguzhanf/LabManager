<#
.SYNOPSIS
    The folders that AutomatedLab works with, and who may change them. Loaded by worker.ps1.

.DESCRIPTION
    A job runs as administrator. It runs the scripts that a lab definition names and programs from LabSources, and it builds
    machines on base images. So nobody but administrators and Windows may change any of these. A job checks that before it
    changes anything, although the app has checked it as well, because a job starts later and finds what is there then.

    The app explains and protects the same folders under Capabilities. Its rules are in FolderRules.cs, and a test compares
    the two.

    The user who runs the job counts as somebody else, too. His other programs run without administrator rights, and
    whatever they can change must not decide what a job does.
#>

# Administrators, SYSTEM and TrustedInstaller.
$script:Administrators = @('S-1-5-32-544', 'S-1-5-18', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')

# The rights of a new folder. Users may read LabSources, and every machine may read the files directly in the folder for
# machines, which are the base images. Hyper-V itself gives each machine access to its disks. A machine that runs writes the
# files of a checkpoint itself, so every machine may add something, and may do everything with what it has added.
$script:FolderRights = @{
    Definitions = 'O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)'
    Sources     = 'O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)'
    Machines    = 'O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OINPIO;0x1200a9;;;S-1-5-83-0)(A;CI;0x12008f;;;S-1-5-83-0)(A;OICIIO;GA;;;CO)'
}

# The folders of this request. The app finds them, or the user has chosen them.
$script:Folders = @{ labSources = ''; machines = '' }

# Most items in a folder have the same rights, so each set is judged once.
$script:Judged = @{}

function Set-LabFolders {
    <#
    .SYNOPSIS
        Tells AutomatedLab which folders to use. By itself, it would search every drive for LabSources, also removable ones.
    #>
    param([hashtable]$Parameters)

    $given = $Parameters['folders']
    $script:Folders = @{ labSources = $(if ($given) { "$($given.labSources)" }); machines = $(if ($given) { "$($given.machines)" }) }
    Set-PSFConfig -Module AutomatedLab -Name LabSourcesLocation -Value "$($script:Folders.labSources)"

    # The app always names one, and AutomatedLab does not accept an empty one.
    if ($script:Folders.machines) { Set-PSFConfig -Module AutomatedLab -Name VmPath -Value $script:Folders.machines }
}

function Get-LabStorePath {
    param([string]$LabName)
    Join-Path (Join-Path $env:ProgramData 'AutomatedLab\Labs') $LabName
}

function Test-IsIn {
    <#
    .SYNOPSIS
        Whether a path is a folder or something in it. A definition can have "/" in its paths.
    #>
    param([string]$Path, [string]$Folder)

    if (-not $Folder) { return $false }
    $full = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    $top = [System.IO.Path]::GetFullPath($Folder).TrimEnd('\')
    $full -eq $top -or $full.StartsWith("$top\", [System.StringComparison]::OrdinalIgnoreCase)
}

function Get-OthersWhoCanChange {
    <#
    .SYNOPSIS
        Who can change a file or folder, besides administrators and Windows, as SIDs.
    .PARAMETER Kind
        Definitions, Sources or Machines, as in FolderRules.cs.
    #>
    param([string]$Sddl, [string]$Kind, [switch]$Directory)

    # Write, append, attributes, delete, delete what is in it, change rights and take ownership. By default everybody may add
    # something to a folder of the lab store. That changes no lab, so it does not count there.
    Get-OthersWith -Sddl $Sddl -Kind $Kind -Rights $(if ($Kind -eq 'Definitions' -and $Directory) { 0x500D0040 } else { 0x500D0156 })
}

function Get-OthersWhoCanReplace {
    <#
    .SYNOPSIS
        Who can put something else in the place of what is in a folder, besides administrators and Windows, as SIDs.
    .PARAMETER Drive
        A drive cannot be renamed, but what is directly on it can.
    .PARAMETER Missing
        What should be in the folder is not there, so whoever may add something can create it.
    #>
    param([string]$Sddl, [string]$Kind, [switch]$Drive, [switch]$Missing)

    $rights = if ($Drive) { 0x100C0040 } else { 0x500D0040 }
    if ($Missing) { $rights = $rights -bor 0x40000006 }
    Get-OthersWith -Sddl $Sddl -Kind $Kind -Rights $rights
}

function Get-OthersWith {
    <#
    .SYNOPSIS
        Who has one of these rights, besides administrators and Windows, as SIDs. The owner counts, because he can give
        himself every right.
    #>
    param([string]$Sddl, [string]$Kind, [int]$Rights)

    $item = New-Object System.Security.AccessControl.RawSecurityDescriptor($Sddl)
    $found = @(
        if ($item.Owner) { $item.Owner.Value } else { 'S-1-1-0' }
        if ($null -eq $item.DiscretionaryAcl) { 'S-1-1-0' }   # without a list, everybody may do everything
        else {
            foreach ($entry in $item.DiscretionaryAcl) {
                if ($entry -is [System.Security.AccessControl.CommonAce] -and "$($entry.AceQualifier)" -eq 'AccessAllowed' -and ($entry.AccessMask -band $Rights)) {
                    $entry.SecurityIdentifier.Value
                }
            }
        }
    )

    # S-1-3 stands for the owner of a new item. An app in a sandbox, S-1-15, also needs the rights of its user. Hyper-V gives
    # machines, S-1-5-83, and its own administrators rights on disks.
    @($found | Select-Object -Unique | Where-Object {
        $script:Administrators -notcontains $_ -and $_ -notlike 'S-1-3-*' -and $_ -notlike 'S-1-15-*' -and
        -not ($Kind -eq 'Machines' -and ($_ -like 'S-1-5-83-*' -or $_ -eq 'S-1-5-32-578'))
    })
}

function Find-FolderProblem {
    <#
    .SYNOPSIS
        Why a job must not use a file or folder, as the rest of a sentence, or $null.
    #>
    param([System.IO.FileSystemInfo]$Item, [string]$Kind)

    try {
        if (Test-IsLink -Item $Item) { return 'is a link to another place' }

        $sddl = Get-Sddl -Item $Item
        $isDirectory = $Item -is [System.IO.DirectoryInfo]
        $key = "$Kind $isDirectory $sddl"
        if (-not $script:Judged.ContainsKey($key)) { $script:Judged[$key] = Get-OthersWhoCanChange -Sddl $sddl -Kind $Kind -Directory:$isDirectory }
    }
    catch { return Get-UnreadableText -Problem $_ -Item $Item }

    $other = $script:Judged[$key] | Select-Object -First 1
    if ($other) { "can be changed by $(Get-AccountText -Sid $other)" } else { $null }
}

function Test-IsLink {
    <#
    .SYNOPSIS
        Whether something leads to another place. Throws for a link that administrators may not read.
    #>
    param([System.IO.FileSystemInfo]$Item)

    if (-not ($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) { return $false }

    # Files that Windows compresses or stores only once have this attribute as well, and are no links. LinkType calls the same
    # method, but it is empty when that fails, as for a file that is no link.
    [Microsoft.PowerShell.Commands.InternalSymbolicLinkLinkCodeMethods]::GetLinkType($Item) -in 'SymbolicLink', 'Junction'
}

function Get-Sddl {
    param([System.IO.FileSystemInfo]$Item)

    $parts = [System.Security.AccessControl.AccessControlSections]'Owner, Access'
    $Item.GetAccessControl($parts).GetSecurityDescriptorSddlForm($parts)
}

function Get-UnreadableText {
    <#
    .SYNOPSIS
        Says that something could not be checked: whoever owns it can keep administrators from looking at it. Returns $null
        for something that is gone since, which is what a file of another job can be.
    #>
    param([System.Management.Automation.ErrorRecord]$Problem, [System.IO.FileSystemInfo]$Item)

    if (-not (Test-Path -LiteralPath $Item.FullName)) { return $null }
    "cannot be checked ($($Problem.Exception.GetBaseException().Message.Trim().TrimEnd('.')))"
}

function Get-AccountText {
    param([string]$Sid)

    if ($Sid -in 'S-1-1-0', 'S-1-5-11', 'S-1-5-32-545', 'S-1-5-4') { return 'every user of this computer' }
    if ($Sid -eq [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value) { return 'programs that you run without administrator rights' }
    try { (New-Object System.Security.Principal.SecurityIdentifier($Sid)).Translate([System.Security.Principal.NTAccount]).Value } catch { $Sid }
}

function Find-ProblemInFolder {
    <#
    .SYNOPSIS
        The first problem in a folder and in everything below it, as a sentence, or $null. Does not go into links.
    #>
    param([string]$Path, [string]$Kind)

    $folders = New-Object System.Collections.Stack
    $folders.Push((New-Object System.IO.DirectoryInfo($Path)))
    while ($folders.Count -gt 0) {
        $folder = $folders.Pop()
        $problem = Find-FolderProblem -Item $folder -Kind $Kind
        $items = @()
        if (-not $problem) { try { $items = $folder.GetFileSystemInfos() } catch { $problem = Get-UnreadableText -Problem $_ -Item $folder } }
        if ($problem) { return "'$($folder.FullName)' $problem." }

        foreach ($item in $items) {
            if ($item -is [System.IO.DirectoryInfo]) { $folders.Push($item); continue }
            $problem = Find-FolderProblem -Item $item -Kind $Kind
            if ($problem) { return "'$($item.FullName)' $problem." }
        }
    }
    $null
}

function Find-ProblemWith {
    <#
    .SYNOPSIS
        The first problem with a file, or with a folder and everything below it, as a sentence, or $null.
    #>
    param([System.IO.FileSystemInfo]$Item, [string]$Kind)

    if ($Item -is [System.IO.DirectoryInfo]) { return Find-ProblemInFolder -Path $Item.FullName -Kind $Kind }
    $problem = Find-FolderProblem -Item $Item -Kind $Kind
    if ($problem) { "'$($Item.FullName)' $problem." } else { $null }
}

function Find-ProblemAt {
    <#
    .SYNOPSIS
        Who can change a file or folder, or put something else in its place, as a sentence, or $null. For something that is
        not in one of the folders that Lab Manager looks after.
    #>
    param([string]$Path, [string]$Kind)

    $isThere = Test-Path -LiteralPath $Path
    if ($isThere) {
        $problem = Find-ProblemWith -Item (Get-Item -LiteralPath $Path -Force) -Kind $Kind
        if ($problem) { return $problem }
    }

    Find-ProblemAbove -Path $Path -Kind $Kind -Missing:(-not $isThere)
}

function Find-ProblemAbove {
    <#
    .SYNOPSIS
        A folder above a file or folder that somebody else can rename, or that is a link, as a sentence, or $null. The path
        would then lead to something else.
    .PARAMETER Missing
        The file or folder is not there, so whoever may add something can create it. Leave this out for a folder that a job
        creates with rights of its own and checks afterwards.
    #>
    param([string]$Path, [string]$Kind, [switch]$Missing)

    $isMissing = [bool]$Missing
    for ($above = [System.IO.Path]::GetDirectoryName($Path.TrimEnd('\')); $above; $above = [System.IO.Path]::GetDirectoryName($above)) {
        if (-not (Test-Path -LiteralPath $above)) { continue }

        $item = Get-Item -LiteralPath $above -Force
        $isDrive = $null -eq $item.Parent
        try {
            if (Test-IsLink -Item $item) { return "'$above' is a link to another place." }
            $other = Get-OthersWhoCanReplace -Sddl (Get-Sddl -Item $item) -Kind $Kind -Drive:$isDrive -Missing:$isMissing | Select-Object -First 1
        }
        catch { return "'$above' $(Get-UnreadableText -Problem $_ -Item $item)." }

        if ($other -and $isMissing) { return "'$Path' does not exist, and can be created by $(Get-AccountText -Sid $other)." }
        if ($other) { return "$(if ($isDrive) { 'What is on ' })'$above' can be renamed by $(Get-AccountText -Sid $other), and another folder put in its place." }
        $isMissing = $false
    }
    $null
}

function New-LabFolder {
    <#
    .SYNOPSIS
        Creates a folder that has its rights from the first moment. One that exists stays as it is.
    #>
    param([string]$Path, [string]$Kind)

    $rights = New-Object System.Security.AccessControl.DirectorySecurity
    $rights.SetSecurityDescriptorSddlForm($script:FolderRights[$Kind])
    (New-Object System.IO.DirectoryInfo($Path)).Create($rights)
}

function Assert-LabStore {
    <#
    .SYNOPSIS
        Stops when somebody else can change the folder where AutomatedLab keeps the labs, and files of its own. Creates what
        is missing. LabStoreFolder.cs checks the same before a setup step loads AutomatedLab.
    .DESCRIPTION
        AutomatedLab writes product keys to Assets as soon as it is loaded, and lists to Stores later, all as administrator.
        A link there would lead it to other files. Labs of other people do not count: no job uses them.
    .PARAMETER Again
        The job has changed something since it checked the first time.
    #>
    param([switch]$Again)

    $what = "Open Capabilities, 'Lab definitions', to see what can be done.$(if (-not $Again) { ' Nothing was changed.' })"
    $root = Join-Path $env:ProgramData 'AutomatedLab'
    foreach ($name in 'Labs', 'Assets', 'Stores') {
        if (-not (Test-Path -LiteralPath "$root\$name")) { New-LabFolder -Path "$root\$name" -Kind 'Definitions' }
    }

    foreach ($folder in $root, "$root\Labs") {
        $problem = Find-FolderProblem -Item (Get-Item -LiteralPath $folder -Force) -Kind 'Definitions'
        if ($problem) { throw "The folder with the labs, '$folder', $problem. AutomatedLab runs the scripts that a lab names as administrator, so no job uses these labs. $what" }
    }

    # Everything else is of AutomatedLab.
    $why = 'AutomatedLab writes there as administrator, so no job uses it.'
    foreach ($item in (Get-Item -LiteralPath $root -Force).GetFileSystemInfos()) {
        $problem = if ($item.Name -ne 'Labs') { Find-ProblemWith -Item $item -Kind 'Definitions' }
        if ($problem) { throw "$problem $why $what" }
    }

    # It creates these when they are missing. By default everybody may add something to the folder, and could do that first.
    foreach ($file in 'ProductKeys.xml', 'ProductKeysCustom.xml') {
        $problem = Find-ProblemAt -Path "$root\Assets\$file" -Kind 'Definitions'
        if ($problem) { throw "$problem $why $what" }
    }
}

function Assert-TrustedLab {
    <#
    .SYNOPSIS
        Stops a job when somebody else can change the definition of its lab, or the folders that the labs are in.
    .DESCRIPTION
        A lab that does not exist yet is fine. Everything in its folder counts, because AutomatedLab also reads files there
        that the definition does not name.
    .PARAMETER Again
        The job has changed something since it checked the first time.
    #>
    param([string]$LabName, [switch]$Again)

    Assert-LabName -Name $LabName
    Assert-LabStore -Again:$Again
    $unchanged = if ($Again) { '' } else { ' Nothing was changed.' }
    $what = "Open Capabilities, 'Lab definitions', to see what can be done.$unchanged"

    $lab = Get-LabStorePath -LabName $LabName
    if (-not (Test-Path -LiteralPath $lab)) { return }

    $problem = Find-ProblemInFolder -Path $lab -Kind 'Definitions'
    if ($problem) { throw "The lab '$LabName' is not used, because somebody besides administrators can change what it does. $problem $what" }

    $file = Join-Path $lab 'Lab.xml'
    if (-not (Test-Path -LiteralPath $file)) { return }
    $definition = Read-LabFile -Path $file
    if ($definition.SelectSingleNode('/Lab/VMWareSettings')) {
        throw "The lab '$LabName' has a part on VMware. Lab Manager only works with labs on Hyper-V and in Azure, so nothing was changed."
    }

    # AutomatedLab reads and writes the files that Lab.xml names, wherever they are.
    foreach ($node in $definition.SelectNodes('/Lab/LabFilePath | /Lab/MachineDefinitionFiles/*/@Path | /Lab/DiskDefinitionFiles/*/@Path | /Lab/Sources/UnattendedXml/@Path')) {
        $named = Get-NodeText -Node $node
        if ($named -and -not (Test-IsIn -Path $named -Folder $lab)) {
            throw "The lab '$LabName' is not used, because its definition names '$named', which is not in its own folder. So it is a copy of another lab, or its folder was renamed, and AutomatedLab would work with that file. Use the lab that the file belongs to. If you do not need the copy, choose 'Delete definition only' in its menu.$unchanged"
        }
    }
}

function Save-NewLab {
    <#
    .SYNOPSIS
        Saves the definition of a new lab, and makes sure that AutomatedLab reads back what it wrote.
    .DESCRIPTION
        By default everybody may add something to the lab store. So since the job started, somebody could have made the
        folder of the lab, or a file in it at the moment when AutomatedLab replaces it.
    #>
    param([string]$LabName)

    New-LabFolder -Path (Get-LabStorePath -LabName $LabName) -Kind 'Definitions'
    Assert-TrustedLab -LabName $LabName -Again
    $null = Export-LabDefinition -Force -ExportDefaultUnattendedXml
    Assert-TrustedLab -LabName $LabName -Again
    Assert-NamedSources -LabName $LabName
}

function Assert-NamedSources {
    <#
    .SYNOPSIS
        Stops a job that installs something when somebody else can change what the definition names outside LabSources.
    .DESCRIPTION
        A definition keeps full paths. So a lab can use another LabSources folder than the one that Lab Manager uses now, and
        AutomatedLab runs the scripts of custom roles from there on this computer, as administrator.
    #>
    param([string]$LabName)

    $seen = @{}
    foreach ($file in 'Lab.xml', 'Machines.xml') {
        $definition = Join-Path (Get-LabStorePath -LabName $LabName) $file
        if (-not (Test-Path -LiteralPath $definition)) { continue }

        foreach ($node in (Read-LabFile -Path $definition).SelectNodes('//DependencyFolder/@Path | //ScriptFilePath | //ToolsPath/@Path | //IsoPath | //IsoImage/Path | //InitialDscConfigurationMofPath | //InitialDscLcmConfigurationMofPath | //ReferenceDiskPath')) {
            $path = Get-NodeText -Node $node
            if (-not $path -or $seen.ContainsKey($path)) { continue }
            $seen[$path] = $true

            # A lab in Azure can have them in a storage account of the user.
            if ($path -match '^\\\\[^\\]+\.file\.core\.' -or (Test-IsIn -Path $path -Folder $script:Folders.labSources)) { continue }

            $what = 'Let only administrators change it. For a LabSources folder, choose it in Settings, under Lab folders, and protect it under Capabilities.'
            if ($path.StartsWith('\\')) {
                $problem = "'$path' is on another computer, so Lab Manager cannot tell who can change it."
                $what = 'Copy it to this computer, and define the lab with that folder.'

                # Scripts of a custom role run on this computer. Everything else only goes into the machines.
                if ($node -isnot [System.Xml.XmlAttribute] -or $node.OwnerElement.LocalName -ne 'DependencyFolder') {
                    Send-Log -Level 'Warning' -Message "$problem The lab '$LabName' uses it."
                    continue
                }
            }
            # A definition names every ISO that was there, also those that no machine uses, and one can be gone since.
            elseif ($path -like '*.iso' -and -not (Test-Path -LiteralPath $path)) { continue }
            else { $problem = Find-ProblemAt -Path ([System.IO.Path]::GetFullPath($path)) -Kind $(if ($path -match '\.a?vhdx?$') { 'Machines' } else { 'Sources' }) }

            if ($problem) {
                throw ("The lab '$LabName' uses '$path', which is not in the LabSources folder of Lab Manager. $problem " +
                    "AutomatedLab runs scripts as administrator and installs machines from what a definition names, so nothing was installed. $what")
            }
        }
    }
}

function Assert-LabSources {
    <#
    .SYNOPSIS
        Stops a job that installs something when there is no LabSources folder, or somebody else can change it.
    .DESCRIPTION
        Without the folder, AutomatedLab would download it in the middle of the job, to a place where everybody can change it.
    .PARAMETER LabName
        A lab that exists already. What its definition names counts as well.
    #>
    param([string]$LabName)

    $path = $script:Folders.labSources
    if (-not $path -or -not (Test-Path -LiteralPath $path)) {
        throw "There is no LabSources folder$(if ($path) { " at '$path'" }), and AutomatedLab needs one. Open Capabilities, 'Lab sources', to create it, then try again. Nothing was changed."
    }

    $why = 'AutomatedLab runs programs and scripts from LabSources as administrator.'
    $problem = Find-ProblemAbove -Path $path -Kind 'Sources'
    if ($problem) { throw "$problem $why So '$path' is not used. Open Capabilities, 'Lab sources', to see what can be done. Nothing was changed." }

    $problem = Find-ProblemInFolder -Path $path -Kind 'Sources'
    if ($problem) { throw "$problem $why Open Capabilities, 'Lab sources', to protect the folder, then try again. Nothing was changed." }
    if ($LabName) { Assert-NamedSources -LabName $LabName }
}

function Assert-MachineFolder {
    <#
    .SYNOPSIS
        Stops a job that creates machines when somebody else can change the folder they go to, the base images in it, or a
        folder that is there already for one of the machines. Creates the folder when it is missing.
    .PARAMETER Machines
        The machines of the lab, by the names that they have in Hyper-V.
    #>
    param([string]$Path, [string[]]$Machines)

    if (-not $Path) { throw 'The lab does not say which folder its machines go to. Nothing was changed.' }
    $Path = [System.IO.Path]::GetFullPath($Path)
    $checkAbove = {
        $problem = Find-ProblemAbove -Path $Path -Kind 'Machines'
        if ($problem) { throw "$problem So no machine is created in '$Path'. Open Capabilities, 'Machine folder', to see what can be done. Nothing was changed." }
    }
    . $checkAbove
    if (-not (Test-Path -LiteralPath $Path)) {
        New-LabFolder -Path $Path -Kind 'Machines'
        . $checkAbove   # a folder above it was missing as well, and somebody else can have made it first
    }
    $what = "Open Capabilities, 'Machine folder', to protect the folder, then try again. Nothing was changed."

    # The base images, and the folder for additional disks.
    $folder = Get-Item -LiteralPath $Path -Force
    foreach ($item in @($folder) + @($folder.GetFiles()) + @($folder.GetDirectories('Disks'))) {
        $problem = Find-FolderProblem -Item $item -Kind 'Machines'
        if ($problem) { throw "'$($item.FullName)' $problem, and with it the machines that are built on it. $what" }
    }

    # The folders of machines that exist are not used for new ones.
    $used = @($Machines | Where-Object { $_ -and (Test-Path -LiteralPath (Join-Path $Path $_)) })
    if ($used.Count -gt 0) {
        $existing = @(Get-VM | ForEach-Object { $_.Name })
        $used = @($used | Where-Object { $existing -notcontains $_ })
    }
    foreach ($name in $used) {
        $problem = Find-ProblemInFolder -Path (Join-Path $Path $name) -Kind 'Machines'
        if ($problem) { throw "The folder for the new machine '$name' is there already. $problem $what" }
    }
}
