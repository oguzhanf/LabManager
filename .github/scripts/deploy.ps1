<#
.SYNOPSIS
  Runs Windows in virtual machines on a machine of GitHub.
.DESCRIPTION
  It changes the machine, so it refuses to run on any other computer. GitHub throws the machine away after the job.

  Windows comes from Microsoft's evaluation center, in every run again. We may not pass it on, so neither the ISO nor a disk
  with Windows on it may get into a cache or an artifact. Only what is in the folder 'results' is kept.
.EXAMPLE
  .github/scripts/deploy.ps1 -TryWindows
#>
[CmdletBinding()]
param(
    # Starts two machines with Windows and says how long everything takes.
    [Parameter(ParameterSetName = 'TryWindows', Mandatory)] [switch] $TryWindows
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This script changes the computer it runs on. It only runs on a machine of GitHub.' }

$results = Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'results'
$work = 'D:\live' # the drive with the most room
New-Item $results, $work -ItemType Directory -Force | Out-Null

# Windows Server 2025, evaluation, English. The one of 2022 is older than the boot files that the tools of this machine want.
$windows = 'https://go.microsoft.com/fwlink/?linkid=2293312&clcid=0x409&culture=en-us&country=us'

$clock = [Diagnostics.Stopwatch]::StartNew()
$laps = [ordered]@{}

<# Runs one part, and remembers how long it took. #>
function Measure-Part([string] $What, [scriptblock] $Do) {
    $before = $clock.Elapsed.TotalSeconds
    & $Do
    $laps[$What] = [int] ($clock.Elapsed.TotalSeconds - $before)
    Write-Host ('{0,6:n0} s  {1}: {2} s' -f $clock.Elapsed.TotalSeconds, $What, $laps[$What])
}

function Wait-Until([string] $What, [int] $Minutes, [scriptblock] $Condition) {
    $deadline = (Get-Date).AddMinutes($Minutes)
    while (-not (& $Condition)) {
        if ((Get-Date) -gt $deadline) { throw "$What did not happen within $Minutes minutes." }
        Start-Sleep -Seconds 2
    }
}

function Get-Iso([string] $File) {
    if (Test-Path $File) { return }
    curl.exe --fail --location --retry 3 --silent --show-error --output $File $windows
    if ($LASTEXITCODE -ne 0) { throw "Windows could not be downloaded (code $LASTEXITCODE)." }
}

<# A disk on which Windows is ready to start for the first time. #>
function New-WindowsDisk([string] $Path, [string] $Iso, [int] $Index, [string] $Password) {
    $media = (Mount-DiskImage $Iso -PassThru | Get-Volume).DriveLetter
    $disk = New-VHD -Path $Path -SizeBytes 40GB -Dynamic | Mount-VHD -Passthru | Initialize-Disk -PartitionStyle GPT -PassThru
    try {
        $disk | New-Partition -Size 260MB -DriveLetter S | Format-Volume -FileSystem FAT32 -Force | Out-Null
        $disk | New-Partition -UseMaximumSize -DriveLetter W | Format-Volume -FileSystem NTFS -Force | Out-Null

        $output = dism.exe /Apply-Image "/ImageFile:${media}:\sources\install.wim" "/Index:$Index" /ApplyDir:W:\
        if ($LASTEXITCODE -ne 0) { throw "Windows could not be put on the disk: $($output | Select-Object -Last 5)" }
        # AutomatedLab does it like this. The tool of a new Windows can refuse an older one.
        $output = bcdboot.exe W:\Windows /s S: /f UEFI /v
        Write-Host "       bcdboot of this machine: code $LASTEXITCODE, EFI_EX in the image: $(Test-Path W:\Windows\Boot\EFI_EX)"
        if ($LASTEXITCODE -ne 0) {
            $output | Out-Host
            $output = W:\Windows\System32\bcdboot.exe W:\Windows /s S: /f UEFI /v
            if ($LASTEXITCODE -ne 0) { throw "The disk could not be made ready to start (code $LASTEXITCODE): $($output -join "`n")" }
        }

        New-Item W:\Windows\Panther -ItemType Directory -Force | Out-Null
        Set-Content W:\Windows\Panther\unattend.xml @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend">
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <OOBE><HideEULAPage>true</HideEULAPage><SkipMachineOOBE>true</SkipMachineOOBE><SkipUserOOBE>true</SkipUserOOBE></OOBE>
      <UserAccounts><AdministratorPassword><Value>$Password</Value><PlainText>true</PlainText></AdministratorPassword></UserAccounts>
    </component>
  </settings>
</unattend>
"@
        Get-Partition -DriveLetter S | Set-Partition -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
    }
    finally {
        Dismount-VHD $Path
        Dismount-DiskImage $Iso | Out-Null
    }
}

<# What the screen of a machine shows, for when it does not answer. #>
function Save-Screen([string] $Machine) {
    try {
        $space = 'root\virtualization\v2'
        $system = Get-CimInstance -Namespace $space -ClassName Msvm_ComputerSystem -Filter "ElementName='$Machine'"
        $settings = Get-CimAssociatedInstance $system -Association Msvm_SettingsDefineState -ResultClassName Msvm_VirtualSystemSettingData
        $answer = Get-CimInstance -Namespace $space -ClassName Msvm_VirtualSystemManagementService |
            Invoke-CimMethod -MethodName GetVirtualSystemThumbnailImage -Arguments @{ TargetSystem = [ref] $settings; WidthPixels = [uint16] 1024; HeightPixels = [uint16] 768 }

        Add-Type -AssemblyName System.Drawing.Common
        $picture = [Drawing.Bitmap]::new(1024, 768, [Drawing.Imaging.PixelFormat]::Format16bppRgb565)
        $data = $picture.LockBits([Drawing.Rectangle]::new(0, 0, 1024, 768), 'WriteOnly', $picture.PixelFormat)
        [Runtime.InteropServices.Marshal]::Copy([byte[]] $answer.ImageData, 0, $data.Scan0, $answer.ImageData.Count)
        $picture.UnlockBits($data)
        $picture.Save((Join-Path $results "$Machine.png"))
    }
    catch { Write-Host "No picture of ${Machine}: $_" }
}

switch ($PSCmdlet.ParameterSetName) {
    'TryWindows' {
        $iso = "$work\windows.iso"
        $password = "Aa1-$(New-Guid)"
        $account = [pscredential]::new('Administrator', (ConvertTo-SecureString $password -AsPlainText -Force))
        $names = 'try1', 'try2'

        try {
            Measure-Part 'Download of Windows' { Get-Iso $iso }
            Measure-Part 'Look at the ISO' {
                $letter = (Mount-DiskImage $iso -PassThru | Get-Volume).DriveLetter
                Get-WindowsImage -ImagePath "${letter}:\sources\install.wim" | Format-Table ImageIndex, ImageName, @{ n = 'GB'; e = { [math]::Round($_.ImageSize / 1GB, 1) } } | Out-Host
                Dismount-DiskImage $iso | Out-Null
            }
            Measure-Part 'Disk with Windows (no desktop)' { New-WindowsDisk "$work\base.vhdx" $iso 1 $password }

            New-VMSwitch -Name try -SwitchType Internal | Out-Null
            foreach ($name in $names) {
                New-VHD -Path "$work\$name.vhdx" -ParentPath "$work\base.vhdx" -Differencing | Out-Null
                New-VM -Name $name -Generation 2 -MemoryStartupBytes 2GB -VHDPath "$work\$name.vhdx" -SwitchName try | Out-Null
                Set-VM -Name $name -ProcessorCount 2 -StaticMemory -AutomaticCheckpointsEnabled $false
            }

            Measure-Part 'First start of two machines, until both take commands' {
                Start-VM -Name $names
                Wait-Until 'The heartbeat' 15 { @(Get-VM $names | Where-Object { "$($_.Heartbeat)" -notlike 'Ok*' }).Count -eq 0 }
                Write-Host ('{0,6:n0} s  both have a heartbeat' -f $clock.Elapsed.TotalSeconds)
                foreach ($name in $names) {
                    Wait-Until "The first answer of $name" 15 { try { Invoke-Command -VMName $name -Credential $account { $true } -ErrorAction Stop } catch { } }
                    Write-Host ('{0,6:n0} s  {1} takes commands' -f $clock.Elapsed.TotalSeconds, $name)
                }
            }
            $names | ForEach-Object { Save-Screen $_ }

            Measure-Part 'Second start of one machine' {
                Restart-VM -Name try1 -Force
                Wait-Until 'The answer after the restart' 10 {
                    try { Invoke-Command -VMName try1 -Credential $account { (Get-Date) - (Get-CimInstance Win32_OperatingSystem).LastBootUpTime -lt [timespan]::FromMinutes(3) } -ErrorAction Stop } catch { }
                }
            }

            # What a gateway of a hybrid link needs.
            Measure-Part 'Role Routing' {
                $answer = Invoke-Command -VMName try1 -Credential $account { Install-WindowsFeature Routing -IncludeManagementTools -WarningAction SilentlyContinue }
                Write-Host "       Routing: $($answer.ExitCode), restart needed: $($answer.RestartNeeded)"
            }
            Invoke-Command -VMName try1 -Credential $account { Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version; Get-Service RemoteAccess, IKEEXT | Select-Object Name, Status, StartType } | Format-Table | Out-Host

            Write-Host "::notice::Windows starts in virtual machines here. $(($laps.GetEnumerator() | ForEach-Object { "$($_.Key): $($_.Value) s" }) -join '. '). Free memory with two machines: $([int] ((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB)) GB."
        }
        catch {
            $names | ForEach-Object { Save-Screen $_ }
            Get-VM | Format-Table Name, State, Status, Heartbeat, Uptime, MemoryAssigned | Out-Host
            Write-Host "::error::$("$_".Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A')) So far: $(($laps.GetEnumerator() | ForEach-Object { "$($_.Key): $($_.Value) s" }) -join '. ')."
            exit 1
        }
    }
}
