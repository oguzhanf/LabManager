<#
.SYNOPSIS
    The base images of AutomatedLab, and whether machines can start from them. Loaded by worker.ps1.

.DESCRIPTION
    AutomatedLab puts each Windows on one disk, and the disk of a machine only has what is different from it. At the end,
    bcdboot of this computer copies the boot files. An updated Windows looks for newer ones than older ISO files have. The
    ISO of Windows Server 2022 in Microsoft's evaluation center is such a file.

    AutomatedLab up to 5.61.0 does not notice that bcdboot failed. The machines then never start, the deployment waits an
    hour for them, and later labs get the same image. A job that was cancelled can leave an image like that, too. So a job
    looks at the images itself.
#>

$script:Bcdboot = Join-Path ([Environment]::SystemDirectory) 'bcdboot.exe'
$script:SystemPartition = '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'

function Install-BaseImages {
    <#
    .SYNOPSIS
        Lets AutomatedLab make the base images that are missing, and makes sure that machines can start from all of them.
    #>
    $earlier = @(Get-ChildItem -LiteralPath "$((Get-Lab).Target.Path)" -Filter 'BASE_*.vhdx' -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    $null = Install-Lab -BaseImages
    $broken = @(Find-BrokenImages)

    # Of an earlier one, nobody knows whether the rest of it is complete.
    $old = @($broken | Where-Object { $earlier -contains (Split-Path $_ -Leaf) })
    if ($old) {
        foreach ($image in $old) {
            Send-Log -Level 'Warning' -Message "The base image '$(Split-Path $image -Leaf)' from an earlier lab has no boot files, so no machine can start from it. It is made again."
            Remove-Item -LiteralPath $image -Force
        }
        $null = Install-Lab -BaseImages
        $broken = @(Find-BrokenImages)
    }

    foreach ($image in $broken) {
        Send-Log -Level 'Warning' -Message "The base image '$(Split-Path $image -Leaf)' has no boot files, because bcdboot of this computer looks for newer ones than the ISO has. It gets the ones of the ISO now."
        Add-BootFiles -Image $image
        if (-not (Test-BootFiles -Image $image)) { throw "The base image '$(Split-Path $image -Leaf)' still has no boot files, so no machine could start from it." }
    }
}

function Find-BrokenImages {
    <#
    .SYNOPSIS
        The base images of this lab that no machine can start from. Stops when machines use one of them.
    #>
    $images = @(Get-LabVM -All | Where-Object { $_.OperatingSystem } | ForEach-Object { "$($_.OperatingSystem.BaseDiskPath)" } |
        Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -Unique)

    foreach ($image in $images) {
        $name = Split-Path $image -Leaf
        try {
            if ((Get-VHD -Path $image).Attached) {
                # Running machines hold it open. A Windows that answers proves that it is good.
                if (Get-MachinesOnDisk -Path $image | Where-Object { "$($_.Heartbeat)" -like 'Ok*' }) { continue }

                # So does a job that was cancelled.
                Dismount-VHD -Path $image -ErrorAction SilentlyContinue
            }
            if (Test-BootFiles -Image $image) { continue }
        }
        catch {
            Send-Log -Level 'Warning' -Message "The base image '$name' could not be opened, so nobody checked whether machines can start from it: $($_.Exception.Message)"
            continue
        }

        # A change to this disk would destroy the disks that are based on it.
        $machines = @(Get-MachinesOnDisk -Path $image)
        if ($machines) {
            throw "The base image '$name' has no boot files, so a new machine could not start from it. It cannot be repaired while machines use it. Remove these, and then try again: $($machines.Name -join ', ')."
        }
        $image
    }
}

function Get-ImagePartitions {
    <#
    .SYNOPSIS
        The partitions of a disk that was just opened. Windows needs a moment before they have paths.
    #>
    param([int]$DiskNumber)

    for ($try = 1; $try -le 50; $try++) {
        $partitions = @(Get-Partition -DiskNumber $DiskNumber -ErrorAction SilentlyContinue)
        $system = $partitions | Where-Object { $_.GptType -eq $script:SystemPartition } | Select-Object -First 1
        if ($partitions -and (-not $system -or @($system.AccessPaths | Where-Object { $_ }))) { return $partitions }
        Start-Sleep -Milliseconds 200
    }
    throw 'Windows did not show what is on it.'
}

function Test-BootFiles {
    <#
    .SYNOPSIS
        Whether a disk has what a machine needs to start from it. Always true for a disk without an EFI system partition:
        there are no newer boot files for those.
    #>
    param([string]$Image)

    $disk = Mount-VHD -Path $Image -ReadOnly -NoDriveLetter -Passthru
    try {
        $system = Get-ImagePartitions -DiskNumber $disk.DiskNumber | Where-Object { $_.GptType -eq $script:SystemPartition } | Select-Object -First 1
        if (-not $system) { return $true }

        # A path without a letter, such as "\\?\Volume{...}\". A new letter would make Windows ask what to do with it.
        $root = @($system.AccessPaths | Where-Object { $_ })[0]
        @('EFI\Boot\bootx64.efi', 'EFI\Microsoft\Boot\BCD' | Where-Object { -not (Test-Path -LiteralPath "$root$_") }).Count -eq 0
    }
    finally { Dismount-VHD -Path $Image }
}

function Add-BootFiles {
    <#
    .SYNOPSIS
        Copies the boot files of the Windows on a disk to its system partition.
    #>
    param([string]$Image)

    $disk = Mount-VHD -Path $Image -NoDriveLetter -Passthru
    try {
        $partitions = @(Get-ImagePartitions -DiskNumber $disk.DiskNumber)
        $system = $partitions | Where-Object { $_.GptType -eq $script:SystemPartition } | Select-Object -First 1
        $windows = $partitions | Sort-Object Size -Descending | Select-Object -First 1

        # bcdboot only takes letters.
        $used = @([System.IO.DriveInfo]::GetDrives() | ForEach-Object { $_.Name.Substring(0, 1) }) + @(Get-PSDrive -PSProvider FileSystem | ForEach-Object { $_.Name })
        $from, $to = [char[]](68..90) | Where-Object { $used -notcontains "$_" } | Select-Object -First 2 | ForEach-Object { "${_}:" }
        Add-PartitionAccessPath -DiskNumber $disk.DiskNumber -PartitionNumber $windows.PartitionNumber -AccessPath $from -ErrorAction Stop
        Add-PartitionAccessPath -DiskNumber $disk.DiskNumber -PartitionNumber $system.PartitionNumber -AccessPath $to -ErrorAction Stop

        # Without /offline, it takes newer files when this computer uses them itself.
        $output = & $script:Bcdboot "$from\Windows" /s $to /f UEFI /offline
        $code = $LASTEXITCODE

        # Windows remembers the letters, also for the disks of machines that are based on this one. AutomatedLab looks for
        # Windows on the partition that has a letter, so the other one must not have one.
        Remove-PartitionAccessPath -DiskNumber $disk.DiskNumber -PartitionNumber $system.PartitionNumber -AccessPath $to -ErrorAction Stop
        if ($code -ne 0) {
            throw "The base image '$(Split-Path $Image -Leaf)' has no boot files, so no machine could start from it, and bcdboot of this computer cannot add them (code $code). Use a newer ISO of this system. $(@($output | Where-Object { "$_".Trim() }) -join ' ')".Trim()
        }
    }
    finally { Dismount-VHD -Path $Image }
}

function Get-MachinesOnDisk {
    <#
    .SYNOPSIS
        The machines with a disk that is based on this one, also through a checkpoint.
    #>
    param([string]$Path)

    foreach ($machine in Get-VM) {
        $drives = @(Get-VMHardDiskDrive -VM $machine) + @(Get-VMSnapshot -VM $machine | ForEach-Object { Get-VMHardDiskDrive -VMSnapshot $_ })
        foreach ($disk in @($drives | ForEach-Object { "$($_.Path)" } | Select-Object -Unique)) {
            while ($disk -and $disk -ne $Path) {
                $details = Get-VHD -Path $disk -ErrorAction SilentlyContinue
                $disk = if ($details) { "$($details.ParentPath)" } else { '' }
            }
            if ($disk) { $machine; break }
        }
    }
}
