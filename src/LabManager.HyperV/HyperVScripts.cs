namespace LabManager.HyperV;

/// <summary>
/// The PowerShell text of every Hyper-V operation.
///
/// Each script is a constant. Operation parameters never become part of this text:
/// they arrive as JSON on stdin and are read into <c>$P</c>, so a VM name holding a
/// quote or a semicolon is only ever data. Bodies assign <c>$global:LmResult</c>
/// instead of emitting output, so a stray object from a cmdlet cannot corrupt the
/// structured result.
/// </summary>
internal static class HyperVScripts
{
    /// <summary>Marks the one result line in stdout, so warnings printed around it are ignored.</summary>
    internal const string ResultMarker = "@@LM@@";

    private const string Head = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        function Write-LmResult($Ok, $Data, $Err, $Detail) {
            if ($Ok) { $o = @{ ok = $true; data = $Data } }
            else { $o = @{ ok = $false; error = [string]$Err; detail = [string]$Detail } }
            [Console]::Out.WriteLine('@@LM@@' + (ConvertTo-Json -InputObject $o -Compress -Depth 8))
        }
        try {
            $raw = [Console]::In.ReadToEnd()
            $P = if ($raw.Trim().Length -gt 0) { $raw | ConvertFrom-Json } else { $null }
            $global:LmResult = $null
        """;

    private const string ImportHyperV = "\n    Import-Module Hyper-V -ErrorAction Stop";

    private const string Tail = """
            Write-LmResult $true $global:LmResult
            exit 0
        } catch {
            Write-LmResult $false $null $_.Exception.Message ($_ | Out-String)
            exit 1
        }
        """;

    private const string Helpers = """
            function Get-LmVm { Get-VM -Id ([guid]$P.VmId) }
            function Get-LmNic($vm) {
                $n = @(Get-VMNetworkAdapter -VM $vm | Where-Object { $_.Id -eq $P.NicId })
                if ($n.Count -eq 0) { throw 'The network adapter no longer exists on this VM.' }
                $n[0]
            }
            function Get-LmSnapshot($vm) {
                $s = @(Get-VMSnapshot -VM $vm | Where-Object { $_.Id -eq [guid]$P.CheckpointId })
                if ($s.Count -eq 0) { throw 'The checkpoint no longer exists on this VM.' }
                $s[0]
            }
            function Get-LmSwitch { Get-VMSwitch -Id ([guid]$P.SwitchId) }
            function Get-LmDiskChain($path) {
                $chain = @()
                while ($path) {
                    $chain += $path
                    try { $path = (Get-VHD -Path $path).ParentPath } catch { $path = $null }
                }
                $chain
            }
            function Convert-LmVhd($path, $info) {
                $o = [ordered]@{ Path = $path; SizeBytes = $null; FileSizeBytes = $null; VhdType = $null; VhdFormat = $null; ParentPath = $null }
                if ($info) {
                    $o.SizeBytes = [long]$info.Size
                    $o.FileSizeBytes = [long]$info.FileSize
                    $o.VhdType = $info.VhdType.ToString()
                    $o.VhdFormat = $info.VhdFormat.ToString()
                    $o.ParentPath = $info.ParentPath
                }
                $o
            }
            function Get-LmVhdList($vm) {
                @(Get-VMHardDiskDrive -VM $vm | ForEach-Object {
                    $info = $null
                    try { $info = Get-VHD -Path $_.Path } catch { }
                    $o = Convert-LmVhd $_.Path $info
                    $o.ControllerType = $_.ControllerType.ToString()
                    $o.ControllerNumber = [int]$_.ControllerNumber
                    $o.ControllerLocation = [int]$_.ControllerLocation
                    $o
                })
            }
            function Get-LmCheckpointList($vm) {
                @(Get-VMSnapshot -VM $vm | ForEach-Object {
                    [ordered]@{
                        Id = $_.Id.ToString()
                        Name = $_.Name
                        Created = $_.CreationTime.ToString('o')
                        ParentId = if ($_.ParentSnapshotId) { $_.ParentSnapshotId.ToString() } else { $null }
                        Type = $_.SnapshotType.ToString()
                    }
                })
            }
            function Get-LmBootKey($e) {
                # Device.Id is unique even when two NICs share a name.
                $id = if ($e.Device -and $e.Device.Id) { $e.Device.Id } else { $e.FirmwarePath }
                $e.BootType.ToString() + '|' + $id
            }
            function Get-LmFirmware($vm) {
                if ($vm.Generation -eq 2) {
                    $fw = Get-VMFirmware -VM $vm
                    [ordered]@{
                        Generation = 2
                        SecureBootEnabled = ($fw.SecureBoot.ToString() -eq 'On')
                        SecureBootTemplate = $fw.SecureBootTemplate
                        BootOrder = @($fw.BootOrder | ForEach-Object { [ordered]@{ Key = (Get-LmBootKey $_); Description = $_.BootType.ToString() + ': ' + $(if ($_.Device) { $_.Device.Name } else { $_.FirmwarePath }) } })
                    }
                } else {
                    $bios = Get-VMBios -VM $vm
                    [ordered]@{
                        Generation = 1
                        SecureBootEnabled = $false
                        SecureBootTemplate = $null
                        BootOrder = @($bios.StartupOrder | ForEach-Object { [ordered]@{ Key = $_.ToString(); Description = $_.ToString() } })
                    }
                }
            }
            function Get-LmIntegrationServices($vm) {
                @(Get-VMIntegrationService -VM $vm | ForEach-Object {
                    [ordered]@{ Name = $_.Name; Enabled = [bool]$_.Enabled; Status = [string]$_.PrimaryStatusDescription }
                })
            }
        """;

    /// <summary>Wraps an operation body in the shared prelude and result protocol.</summary>
    internal static string Compose(string body) =>
        Head + ImportHyperV + "\n" + Helpers + "\n    $null = & {\n" + Indent(body) + "\n    }\n" + Tail + "\n";

    /// <summary>The same for a script that has to run where Hyper-V is not installed yet.</summary>
    internal static string ComposeWithoutHyperV(string body) =>
        Head + "\n    $null = & {\n" + Indent(body) + "\n    }\n" + Tail + "\n";

    private static string Indent(string body) =>
        string.Join("\n", body.Trim().Split('\n').Select(l => "        " + l.TrimEnd('\r')));

    // --- power --------------------------------------------------------------

    internal const string StartVm = "$vm = Get-LmVm\nStart-VM -VM $vm";
    internal const string StopVm = "$vm = Get-LmVm\nStop-VM -VM $vm -TurnOff -Force";
    // No -Force: a graceful shutdown must fail rather than fall back to cutting power.
    internal const string ShutdownVm = "$vm = Get-LmVm\nStop-VM -VM $vm";
    internal const string SaveVm = "$vm = Get-LmVm\nSave-VM -VM $vm";
    internal const string SuspendVm = "$vm = Get-LmVm\nSuspend-VM -VM $vm";
    internal const string RestartVm = "$vm = Get-LmVm\nRestart-VM -VM $vm -Type Reset -Force";

    internal const string ResumeVm = """
        $vm = Get-LmVm
        if ($vm.State.ToString() -eq 'Saved') { Start-VM -VM $vm } else { Resume-VM -VM $vm }
        """;

    internal const string RenameVm = "$vm = Get-LmVm\nRename-VM -VM $vm -NewName $P.NewName";

    // --- removal ------------------------------------------------------------

    internal const string GetRemovalPlan = """
        $vm = Get-LmVm
        $otherChains = @(Get-VM | Where-Object { $_.Id -ne $vm.Id } | Get-VMHardDiskDrive | ForEach-Object { Get-LmDiskChain $_.Path })
        $disks = @()
        foreach ($d in @(Get-VMHardDiskDrive -VM $vm)) {
            foreach ($path in @(Get-LmDiskChain $d.Path)) {
                $info = $null
                try { $info = Get-VHD -Path $path } catch { }
                $o = Convert-LmVhd $path $info
                $o.SharedWithOtherVm = [bool]($otherChains -contains $path)
                $o.AttachedDirectly = ($path -eq $d.Path)
                $disks += $o
            }
        }
        $global:LmResult = [ordered]@{
            Name = $vm.Name
            State = $vm.State.ToString()
            CheckpointCount = @(Get-VMSnapshot -VM $vm).Count
            Disks = @($disks)
        }
        """;

    internal const string RemoveVm = """
        $vm = Get-LmVm
        if ($vm.State.ToString() -ne 'Off') { throw "The VM must be turned off before it is removed (current state: $($vm.State))." }
        $chain = @()
        foreach ($d in @(Get-VMHardDiskDrive -VM $vm)) { $chain += @(Get-LmDiskChain $d.Path) }
        $otherChains = @(Get-VM | Where-Object { $_.Id -ne $vm.Id } | Get-VMHardDiskDrive | ForEach-Object { Get-LmDiskChain $_.Path })
        Remove-VM -VM $vm -Force
        $deleted = @(); $skipped = @()
        if ($P.DeleteVhds -eq $true) {
            foreach ($path in @($P.VhdPaths)) {
                if ($chain -notcontains $path) { $skipped += [ordered]@{ Path = $path; Reason = 'Not a disk of this VM.' }; continue }
                if ($otherChains -contains $path) { $skipped += [ordered]@{ Path = $path; Reason = 'Still used by another VM.' }; continue }
                try { Remove-Item -LiteralPath $path -Force; $deleted += $path }
                catch { $skipped += [ordered]@{ Path = $path; Reason = 'Could not be deleted: ' + $_.Exception.Message } }
            }
        }
        $global:LmResult = [ordered]@{ DeletedVhds = @($deleted); SkippedVhds = @($skipped) }
        """;

    // --- compute ------------------------------------------------------------

    internal const string SetProcessorCount = "$vm = Get-LmVm\nSet-VMProcessor -VM $vm -Count ([int]$P.Count)";

    internal const string SetMemory = """
        $vm = Get-LmVm
        $splat = @{ VM = $vm; DynamicMemoryEnabled = ($P.Dynamic -eq $true) }
        if ($null -ne $P.StartupBytes) { $splat.StartupBytes = [long]$P.StartupBytes }
        if ($P.Dynamic -eq $true) {
            if ($null -ne $P.MinimumBytes) { $splat.MinimumBytes = [long]$P.MinimumBytes }
            if ($null -ne $P.MaximumBytes) { $splat.MaximumBytes = [long]$P.MaximumBytes }
        }
        Set-VMMemory @splat
        """;

    internal const string SetAutomaticActions = """
        $vm = Get-LmVm
        $splat = @{ VM = $vm }
        if ($P.StartAction) { $splat.AutomaticStartAction = $P.StartAction }
        if ($null -ne $P.StartDelaySeconds) { $splat.AutomaticStartDelay = [int]$P.StartDelaySeconds }
        if ($P.StopAction) { $splat.AutomaticStopAction = $P.StopAction }
        Set-VM @splat
        """;

    // --- details ------------------------------------------------------------

    internal const string GetVmDetails = """
        $vm = Get-LmVm
        $global:LmResult = [ordered]@{
            Id = $vm.Id.ToString()
            Name = $vm.Name
            State = $vm.State.ToString()
            Generation = [int]$vm.Generation
            ProcessorCount = [int]$vm.ProcessorCount
            DynamicMemory = [bool]$vm.DynamicMemoryEnabled
            MemoryStartupBytes = [long]$vm.MemoryStartup
            MemoryMinimumBytes = [long]$vm.MemoryMinimum
            MemoryMaximumBytes = [long]$vm.MemoryMaximum
            AutomaticStartAction = $vm.AutomaticStartAction.ToString()
            AutomaticStartDelaySeconds = [int]$vm.AutomaticStartDelay
            AutomaticStopAction = $vm.AutomaticStopAction.ToString()
            Firmware = Get-LmFirmware $vm
            Checkpoints = @(Get-LmCheckpointList $vm)
            Disks = @(Get-LmVhdList $vm)
            IntegrationServices = @(Get-LmIntegrationServices $vm)
        }
        """;

    // --- checkpoints --------------------------------------------------------

    internal const string ListCheckpoints = "$vm = Get-LmVm\n$global:LmResult = @(Get-LmCheckpointList $vm)";
    internal const string CreateCheckpoint = "$vm = Get-LmVm\nCheckpoint-VM -VM $vm -SnapshotName $P.Name";

    internal const string ApplyCheckpoint =
        "$vm = Get-LmVm\n$s = Get-LmSnapshot $vm\nRestore-VMSnapshot -VMSnapshot $s -Confirm:$false";

    internal const string RemoveCheckpoint = """
        $vm = Get-LmVm
        $s = Get-LmSnapshot $vm
        if ($P.IncludeChildren -eq $true) { Remove-VMSnapshot -VMSnapshot $s -IncludeAllChildSnapshots -Confirm:$false }
        else { Remove-VMSnapshot -VMSnapshot $s -Confirm:$false }
        """;

    internal const string RenameCheckpoint =
        "$vm = Get-LmVm\n$s = Get-LmSnapshot $vm\nRename-VMSnapshot -VMSnapshot $s -NewName $P.NewName";

    // --- virtual hard disks ---------------------------------------------------

    internal const string ListVhds = "$vm = Get-LmVm\n$global:LmResult = @(Get-LmVhdList $vm)";

    internal const string AttachVhd = """
        $vm = Get-LmVm
        $splat = @{ VM = $vm; Path = $P.Path }
        if ($P.ControllerType) { $splat.ControllerType = $P.ControllerType }
        if ($null -ne $P.ControllerNumber) { $splat.ControllerNumber = [int]$P.ControllerNumber }
        if ($null -ne $P.ControllerLocation) { $splat.ControllerLocation = [int]$P.ControllerLocation }
        Add-VMHardDiskDrive @splat
        """;

    internal const string DetachVhd = """
        $vm = Get-LmVm
        $d = @(Get-VMHardDiskDrive -VM $vm | Where-Object {
            $_.ControllerType.ToString() -eq $P.ControllerType -and
            $_.ControllerNumber -eq [int]$P.ControllerNumber -and
            $_.ControllerLocation -eq [int]$P.ControllerLocation })
        if ($d.Count -eq 0) { throw 'No disk is attached at that controller location.' }
        $path = $d[0].Path
        if ($P.DeleteFile -eq $true) {
            $others = @(Get-VM | Where-Object { $_.Id -ne $vm.Id } | Get-VMHardDiskDrive | ForEach-Object { Get-LmDiskChain $_.Path })
            if ($others -contains $path) { throw 'The disk is still used by another VM, so it was not detached or deleted.' }
        }
        Remove-VMHardDiskDrive -VMHardDiskDrive $d[0]
        if ($P.DeleteFile -eq $true) { Remove-Item -LiteralPath $path -Force }
        $global:LmResult = [ordered]@{ Path = $path; Deleted = ($P.DeleteFile -eq $true) }
        """;

    internal const string CreateVhd = """
        $splat = @{ Path = $P.Path; SizeBytes = [long]$P.SizeBytes }
        if ($P.Dynamic -eq $true) { $splat.Dynamic = $true } else { $splat.Fixed = $true }
        $info = New-VHD @splat
        $global:LmResult = Convert-LmVhd $info.Path $info
        """;

    internal const string InspectVhd = """
        $info = Get-VHD -Path $P.Path
        $global:LmResult = Convert-LmVhd $P.Path $info
        """;

    internal const string ResizeVhd = "Resize-VHD -Path $P.Path -SizeBytes ([long]$P.SizeBytes)";

    // --- network adapters -----------------------------------------------------

    internal const string AddNic = """
        $vm = Get-LmVm
        $splat = @{ VM = $vm }
        if ($P.Name) { $splat.Name = $P.Name }
        if ($P.Legacy -eq $true) { $splat.IsLegacy = $true }
        if ($P.SwitchId) { $splat.SwitchName = (Get-LmSwitch).Name }
        Add-VMNetworkAdapter @splat
        """;

    internal const string RemoveNic = "$vm = Get-LmVm\n$n = Get-LmNic $vm\nRemove-VMNetworkAdapter -VMNetworkAdapter $n";

    internal const string ConnectNic =
        "$vm = Get-LmVm\n$n = Get-LmNic $vm\nConnect-VMNetworkAdapter -VMNetworkAdapter $n -VMSwitch (Get-LmSwitch)";

    internal const string DisconnectNic =
        "$vm = Get-LmVm\n$n = Get-LmNic $vm\nDisconnect-VMNetworkAdapter -VMNetworkAdapter $n";

    internal const string SetVlan = """
        $vm = Get-LmVm
        $n = Get-LmNic $vm
        switch ($P.Mode) {
            'Untagged' { Set-VMNetworkAdapterVlan -VMNetworkAdapter $n -Untagged }
            'Access' { Set-VMNetworkAdapterVlan -VMNetworkAdapter $n -Access -VlanId ([int]$P.VlanId) }
            'Trunk' { Set-VMNetworkAdapterVlan -VMNetworkAdapter $n -Trunk -NativeVlanId ([int]$P.NativeVlanId) -AllowedVlanIdList $P.AllowedVlanIds }
            default { throw 'Unknown VLAN mode.' }
        }
        """;

    internal const string SetMac = """
        $vm = Get-LmVm
        $n = Get-LmNic $vm
        if ($P.Dynamic -eq $true) { Set-VMNetworkAdapter -VMNetworkAdapter $n -DynamicMacAddress }
        else { Set-VMNetworkAdapter -VMNetworkAdapter $n -StaticMacAddress $P.MacAddress }
        """;

    // --- firmware -------------------------------------------------------------

    internal const string SetBootOrder = """
        $vm = Get-LmVm
        $keys = @($P.Keys)
        if ($vm.Generation -eq 2) {
            $fw = Get-VMFirmware -VM $vm
            $order = @()
            foreach ($k in $keys) {
                $m = @($fw.BootOrder | Where-Object { (Get-LmBootKey $_) -eq $k })
                if ($m.Count -eq 0) { throw "Unknown boot entry: $k" }
                $order += $m[0]
            }
            foreach ($e in $fw.BootOrder) { if ($keys -notcontains (Get-LmBootKey $e)) { $order += $e } }
            Set-VMFirmware -VM $vm -BootOrder $order
        } else {
            Set-VMBios -VM $vm -StartupOrder ([string[]]$keys)
        }
        """;

    internal const string SetSecureBoot = """
        $vm = Get-LmVm
        if ($vm.Generation -ne 2) { throw 'Secure Boot exists only on Generation 2 VMs.' }
        $splat = @{ VM = $vm; EnableSecureBoot = $(if ($P.Enabled -eq $true) { 'On' } else { 'Off' }) }
        if ($P.Template) { $splat.SecureBootTemplate = $P.Template }
        Set-VMFirmware @splat
        """;

    // --- integration services ---------------------------------------------------

    internal const string ListIntegrationServices = "$vm = Get-LmVm\n$global:LmResult = @(Get-LmIntegrationServices $vm)";

    internal const string SetIntegrationService = """
        $vm = Get-LmVm
        if ($P.Enabled -eq $true) { Enable-VMIntegrationService -VM $vm -Name $P.ServiceName }
        else { Disable-VMIntegrationService -VM $vm -Name $P.ServiceName }
        """;

    // --- switches ---------------------------------------------------------------

    internal const string ListHostAdapters = """
        $used = @(Get-VMSwitch | ForEach-Object { $_.NetAdapterInterfaceDescription })
        $global:LmResult = @(Get-NetAdapter -Physical | ForEach-Object {
            [ordered]@{
                Name = $_.Name
                InterfaceDescription = $_.InterfaceDescription
                Status = [string]$_.Status
                LinkSpeed = [string]$_.LinkSpeed
                UsedBySwitch = [bool]($used -contains $_.InterfaceDescription)
            }
        })
        """;

    internal const string CreateSwitch = """
        $splat = @{ Name = $P.Name }
        switch ($P.SwitchType) {
            'External' {
                $splat.NetAdapterInterfaceDescription = $P.AdapterDescription
                $splat.AllowManagementOS = ($P.AllowManagementOs -eq $true)
            }
            'Internal' { $splat.SwitchType = 'Internal' }
            'Private' { $splat.SwitchType = 'Private' }
            default { throw 'Unknown switch type.' }
        }
        $sw = New-VMSwitch @splat
        $global:LmResult = [ordered]@{ Id = $sw.Id.ToString(); Name = $sw.Name }
        """;

    internal const string ModifySwitch = """
        $sw = Get-LmSwitch
        if ($P.NewName -and $P.NewName -ne $sw.Name) { Rename-VMSwitch -VMSwitch $sw -NewName $P.NewName; $sw = Get-LmSwitch }
        if ($null -ne $P.AllowManagementOs) { Set-VMSwitch -VMSwitch $sw -AllowManagementOS ($P.AllowManagementOs -eq $true) }
        if ($P.AdapterDescription) { Set-VMSwitch -VMSwitch $sw -NetAdapterInterfaceDescription $P.AdapterDescription }
        if ($P.SwitchType) { Set-VMSwitch -VMSwitch $sw -SwitchType $P.SwitchType }
        """;

    internal const string RemoveSwitch = "$sw = Get-LmSwitch\nRemove-VMSwitch -VMSwitch $sw -Force";
}
