<#
.SYNOPSIS
    The folders that AutomatedLab works with, and who may change them. Loaded by worker.ps1.

.DESCRIPTION
    A job runs as administrator. It runs the scripts that a lab definition names and programs from LabSources, and it builds
    machines on base images. So nobody but administrators and Windows may change any of these. A job checks that before it
    changes anything, although the app has checked it as well, because a job starts later and finds what is there then.

    The app explains and protects the same folders under Capabilities. Its rules are in FolderRules.cs, and a test compares
    the two.

    Nobody else means no other account. What only programs of the same user can change does not stop a job, except for lab
    definitions: Capabilities shows it.
#>

# Administrators, SYSTEM and TrustedInstaller.
$script:Administrators = @('S-1-5-32-544', 'S-1-5-18', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')

# The rights of a new folder. Users may read LabSources, and every machine may read the files directly in the folder for
# machines, which are the base images. Hyper-V itself gives each machine access to its disks.
$script:FolderRights = @{
    Definitions = 'O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)'
    Sources     = 'O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)'
    Machines    = 'O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OINPIO;0x1200a9;;;S-1-5-83-0)'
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
    Set-PSFConfig -Module AutomatedLab -Name VmPath -Value "$($script:Folders.machines)"
}

function Get-LabStorePath {
    param([string]$LabName)
    Join-Path (Join-Path $env:ProgramData 'AutomatedLab\Labs') $LabName
}

function Get-OthersWhoCanChange {
    <#
    .SYNOPSIS
        Who can change a file or folder, besides administrators and Windows, as SIDs. The owner counts, because he can give
        himself every right.
    .PARAMETER Kind
        Definitions, Sources or Machines, as in FolderRules.cs.
    #>
    param([string]$Sddl, [string]$Kind, [switch]$Directory)

    # Write, append, attributes, delete, delete what is in it, change rights and take ownership. By default everybody may add
    # something to a folder of the lab store. That changes no lab, so it does not count there.
    $change = if ($Kind -eq 'Definitions' -and $Directory) { 0x500D0040 } else { 0x500D0156 }

    $item = New-Object System.Security.AccessControl.RawSecurityDescriptor($Sddl)
    $found = @(
        if ($item.Owner) { $item.Owner.Value } else { 'S-1-1-0' }
        if ($null -eq $item.DiscretionaryAcl) { 'S-1-1-0' }   # without a list, everybody may do everything
        else {
            foreach ($entry in $item.DiscretionaryAcl) {
                if ($entry -is [System.Security.AccessControl.CommonAce] -and "$($entry.AceQualifier)" -eq 'AccessAllowed' -and ($entry.AccessMask -band $change)) {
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
    .PARAMETER AlsoOwnUser
        The user who runs the job counts as somebody else, too: his other programs run without administrator rights.
    #>
    param([System.IO.FileSystemInfo]$Item, [string]$Kind, [switch]$AlsoOwnUser)

    # Files that Windows compresses or stores only once have this attribute as well, and are no links.
    if (($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -and (Get-Item -LiteralPath $Item.FullName -Force).LinkType -in 'SymbolicLink', 'Junction') {
        return 'is a link to another place'
    }

    $parts = [System.Security.AccessControl.AccessControlSections]'Owner, Access'
    $sddl = $Item.GetAccessControl($parts).GetSecurityDescriptorSddlForm($parts)
    $isDirectory = $Item -is [System.IO.DirectoryInfo]

    $key = "$Kind $isDirectory $sddl"
    if (-not $script:Judged.ContainsKey($key)) { $script:Judged[$key] = Get-OthersWhoCanChange -Sddl $sddl -Kind $Kind -Directory:$isDirectory }

    $own = if ($AlsoOwnUser) { '' } else { [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value }
    $other = @($script:Judged[$key] | Where-Object { $_ -ne $own }) | Select-Object -First 1
    if ($other) { "can be changed by $(Get-AccountText -Sid $other)" } else { $null }
}

function Get-AccountText {
    param([string]$Sid)

    if ($Sid -in 'S-1-1-0', 'S-1-5-11', 'S-1-5-32-545', 'S-1-5-4') { return 'every user of this computer' }
    try { (New-Object System.Security.Principal.SecurityIdentifier($Sid)).Translate([System.Security.Principal.NTAccount]).Value } catch { $Sid }
}

function Find-ProblemInFolder {
    <#
    .SYNOPSIS
        The first problem in a folder and in everything below it, as a sentence, or $null. Does not go into links.
    #>
    param([string]$Path, [string]$Kind, [switch]$AlsoOwnUser)

    $folders = New-Object System.Collections.Stack
    $folders.Push((New-Object System.IO.DirectoryInfo($Path)))
    while ($folders.Count -gt 0) {
        $folder = $folders.Pop()
        $problem = Find-FolderProblem -Item $folder -Kind $Kind -AlsoOwnUser:$AlsoOwnUser
        if ($problem) { return "'$($folder.FullName)' $problem." }

        foreach ($item in $folder.GetFileSystemInfos()) {
            if ($item -is [System.IO.DirectoryInfo]) { $folders.Push($item); continue }
            $problem = Find-FolderProblem -Item $item -Kind $Kind -AlsoOwnUser:$AlsoOwnUser
            if ($problem) { return "'$($item.FullName)' $problem." }
        }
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

function Assert-TrustedLab {
    <#
    .SYNOPSIS
        Stops a job when somebody else can change the definition of its lab, or the folders that the labs are in.
    .DESCRIPTION
        A lab that does not exist yet is fine. Everything in its folder counts, because AutomatedLab also reads files there
        that the definition does not name.
    #>
    param([string]$LabName)

    Assert-LabName -Name $LabName
    $what = "Open Capabilities, 'Lab definitions', to see what can be done. Nothing was changed."

    $store = Split-Path -Path (Get-LabStorePath -LabName $LabName) -Parent
    foreach ($folder in (Split-Path -Path $store -Parent), $store) {
        if (-not (Test-Path -LiteralPath $folder)) { New-LabFolder -Path $folder -Kind 'Definitions' }
        $problem = Find-FolderProblem -Item (Get-Item -LiteralPath $folder -Force) -Kind 'Definitions'
        if ($problem) { throw "The folder with the labs, '$folder', $problem. AutomatedLab runs the scripts that a lab names as administrator, so no job uses these labs. $what" }
    }

    $lab = Join-Path $store $LabName
    if (-not (Test-Path -LiteralPath $lab)) { return }

    $problem = Find-ProblemInFolder -Path $lab -Kind 'Definitions' -AlsoOwnUser
    if ($problem) { throw "The lab '$LabName' is not used, because somebody besides administrators can change what it does. $problem $what" }

    $file = Join-Path $lab 'Lab.xml'
    if ((Test-Path -LiteralPath $file) -and (Read-LabFile -Path $file).SelectSingleNode('/Lab/VMWareSettings')) {
        throw "The lab '$LabName' has a part on VMware. Lab Manager only works with labs on Hyper-V and in Azure, so nothing was changed."
    }
}

function Assert-LabSources {
    <#
    .SYNOPSIS
        Stops a job that installs something when there is no LabSources folder, or somebody else can change it.
    .DESCRIPTION
        Without the folder, AutomatedLab would download it in the middle of the job, to a place where everybody can change it.
    #>
    $path = $script:Folders.labSources
    if (-not $path -or -not (Test-Path -LiteralPath $path)) {
        throw "There is no LabSources folder$(if ($path) { " at '$path'" }), and AutomatedLab needs one. Open Capabilities, 'Lab sources', to create it, then try again. Nothing was changed."
    }

    $problem = Find-ProblemInFolder -Path $path -Kind 'Sources'
    if ($problem) {
        throw "$problem AutomatedLab runs programs and scripts from LabSources as administrator. Open Capabilities, 'Lab sources', to protect the folder, then try again. Nothing was changed."
    }
}

function Assert-MachineFolder {
    <#
    .SYNOPSIS
        Stops a job that creates machines when somebody else can change the folder they go to, or the base images in it.
        Creates the folder when it is missing.
    #>
    param([string]$Path)

    if (-not $Path) { throw 'The lab does not say which folder its machines go to. Nothing was changed.' }
    if (-not (Test-Path -LiteralPath $Path)) { New-LabFolder -Path $Path -Kind 'Machines' }

    # Machines in folders of their own are not used for new ones.
    $folder = Get-Item -LiteralPath $Path -Force
    foreach ($item in @($folder) + @($folder.GetFiles())) {
        $problem = Find-FolderProblem -Item $item -Kind 'Machines'
        if ($problem) {
            throw "'$($item.FullName)' $problem, and with it the machines that are built on it. Open Capabilities, 'Machine folder', to protect the folder, then try again. Nothing was changed."
        }
    }
}
