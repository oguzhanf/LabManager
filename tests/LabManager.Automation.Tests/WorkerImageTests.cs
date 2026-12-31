namespace LabManager.Automation.Tests;

/// <summary>
/// AutomatedLab does not notice when a base image has no boot files. Its machines never start, and the next lab gets the same
/// image. So a job looks at the images before it makes machines from them.
/// </summary>
public sealed class WorkerImageTests : IClassFixture<WorkerFunctions>, IDisposable
{
    private const string Image = "BASE_Server2022.vhdx";

    /// <summary>
    /// Disks are made up: the file of a disk names a folder, and "system" and "windows" in it are its partitions. Here,
    /// bcdboot of this computer only finds the boot files of an ISO with /offline, as on an updated Windows.
    /// </summary>
    private const string Disks = """
        function global:New-Disk { param($Path)
            $id = [guid]::NewGuid(); Set-Content $Path $id
            $null = New-Item -ItemType Directory "$env:ProgramData\Disks\$id\system", "$env:ProgramData\Disks\$id\windows" }
        function global:Get-Folder { param($Path) "$env:ProgramData\Disks\$(Get-Content $Path)" }
        function global:Get-VHD { [CmdletBinding()] param($Path) [pscustomobject]@{ Attached = $Path -eq $global:Open; ParentPath = $global:Parents[$Path] } }
        function global:Mount-VHD { param($Path, [switch]$ReadOnly, [switch]$NoDriveLetter, [switch]$Passthru)
            if ($global:Open) { throw "'$($global:Open)' is still open." }
            $global:Open = $Path; Note "$(if ($ReadOnly) { 'look at' } else { 'change' }) $(Split-Path $Path -Leaf)"
            [pscustomobject]@{ DiskNumber = 7 } }
        function global:Dismount-VHD { [CmdletBinding()] param($Path) $global:Open = $null; Get-PSDrive | Where-Object Description -eq 'test' | Remove-PSDrive -Scope Global }
        function global:Get-Partition { [CmdletBinding()] param($DiskNumber)
            [pscustomobject]@{ PartitionNumber = 2; GptType = '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'; Size = 100MB; AccessPaths = @("$(Get-Folder $global:Open)\system\") }
            [pscustomobject]@{ PartitionNumber = 4; GptType = '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'; Size = 50GB; AccessPaths = @("$(Get-Folder $global:Open)\windows\") } }
        function global:Remove-PartitionAccessPath { [CmdletBinding()] param($DiskNumber, $PartitionNumber, $AccessPath) $global:Letters.Remove($PartitionNumber) }
        function global:Add-PartitionAccessPath { [CmdletBinding()] param($DiskNumber, $PartitionNumber, $AccessPath)
            $global:Letters[$PartitionNumber] = $AccessPath
            $null = New-PSDrive -Name $AccessPath.TrimEnd(':') -PSProvider FileSystem -Root "$(Get-Folder $global:Open)\$(if ($PartitionNumber -eq 2) { 'system' } else { 'windows' })" -Description 'test' -Scope Global }
        function global:Invoke-Bcdboot {
            Note "bcdboot $($args[2..5] -join ' ' -replace '\b[A-Z]:', 'X:')"
            $global:LASTEXITCODE = 193
            if ($args -notcontains '/offline' -or $global:Fail['bcdboot']) { 'Failure when attempting to copy boot files.'; return }
            foreach ($file in 'EFI\Boot\bootx64.efi', 'EFI\Microsoft\Boot\BCD') { $null = New-Item -Force "$($args[2])\$file" }
            $global:LASTEXITCODE = 0 }
        $script:Bcdboot = 'Invoke-Bcdboot'
        $global:Open = $null; $global:Parents = @{}; $global:Letters = @{}
        function global:Get-VM { }

        # AutomatedLab makes an image when there is none. It does not notice that bcdboot failed.
        $global:InstallLab = ${function:Install-Lab}
        function global:Install-Lab { [CmdletBinding()] param([switch]$BaseImages, [switch]$VMs)
            if ($VMs -and $global:Letters.Count -gt 1) { throw "Cannot find drive. A drive with the name '$($global:Letters.Values)' does not exist." } # Windows remembers them
            if ($BaseImages) {
                foreach ($machine in $global:Machines) {
                    $machine.OperatingSystem.BaseDiskPath = "$((Get-Lab).Target.Path)\BASE_Server2022.vhdx"
                    if (Test-Path $machine.OperatingSystem.BaseDiskPath) { continue }
                    New-Disk $machine.OperatingSystem.BaseDiskPath; Note 'new image'
                    if ($global:Fail['nothing']) { foreach ($file in 'EFI\Boot\bootx64.efi', 'EFI\Microsoft\Boot\BCD') { $null = New-Item -Force "$(Get-Folder $machine.OperatingSystem.BaseDiskPath)\system\$file" } }
                }
            }
            & $global:InstallLab @PSBoundParameters
        }

        $null = New-Item -ItemType Directory -Force "$env:ProgramData\LabSources\Tools"
        $deploy = @{
            labName = 'lab1'; installationPassword = 'Example-Passw0rd'; phases = @('BaseImages', 'VMs')
            folders = [pscustomobject]@{ labSources = "$env:ProgramData\LabSources"; machines = "$env:ProgramData\Machines" }
            script = "New-LabDefinition -Name 'lab1' -DefaultVirtualizationEngine HyperV`nAdd-LabMachineDefinition -Name 'lab1-DC1' -HostType HyperV"
        }

        """;

    private readonly WorkerFunctions _worker;
    private readonly string _programData = Path.Combine(Path.GetTempPath(), "labimages-" + Guid.NewGuid().ToString("N"));

    public WorkerImageTests(WorkerFunctions worker)
    {
        _worker = worker;
        Directory.CreateDirectory(_programData);
    }

    public void Dispose() => Directory.Delete(_programData, recursive: true);

    /// <summary>Deploys a lab with one machine, and returns what happened with its image and after it, and how the job ended.</summary>
    private async Task<(string[] Steps, string End, string[] Output)> DeployAsync(string before = "")
    {
        var standIns = Path.Combine(AppContext.BaseDirectory, "StandIns", "FakeAutomatedLab.ps1").Replace("'", "''");
        var output = await _worker.RunAsync(_programData, $"""
            . '{standIns}'
            {Disks}
            {before}
            Invoke-Job 'DeployLab' $deploy
            Show-Calls
            """);

        var steps = output.Where(l => l.StartsWith("CALL ", StringComparison.Ordinal)).Select(l => l[5..]).SkipWhile(l => l != "Export-LabDefinition").Skip(1);
        return ([.. steps], Assert.Single(output, l => l.StartsWith("DONE ", StringComparison.Ordinal) || l.StartsWith("FAILED ", StringComparison.Ordinal)), output);
    }

    [Fact]
    public async Task ANewImageWithoutBootFiles_GetsThem_BeforeMachinesAreMade()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (steps, end, _) = await DeployAsync();

        Assert.StartsWith("DONE ", end);
        Assert.Equal(
        [
            "new image", "Install-Lab BaseImages", $"look at {Image}",
            $"change {Image}", "bcdboot X: /f UEFI /offline", $"look at {Image}",
            "Install-Lab VMs",
        ], steps);
    }

    [Fact]
    public async Task AnImageThatIsComplete_IsOnlyLookedAt()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (steps, end, _) = await DeployAsync("$global:Fail['nothing'] = $true");

        Assert.StartsWith("DONE ", end);
        Assert.Equal(["new image", "Install-Lab BaseImages", $"look at {Image}", "Install-Lab VMs"], steps);
    }

    /// <summary>It can be half finished, when the job that made it was cancelled. Then it is also still open.</summary>
    [Fact]
    public async Task AnImageOfAnEarlierLab_IsMadeAgain()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (steps, end, _) = await DeployAsync($"""
            $null = New-Item -ItemType Directory "$env:ProgramData\Machines"
            New-Disk "$env:ProgramData\Machines\{Image}"
            $global:Open = "$env:ProgramData\Machines\{Image}"
            """);

        Assert.StartsWith("DONE ", end);
        Assert.Equal(
        [
            "Install-Lab BaseImages", $"look at {Image}",
            "new image", "Install-Lab BaseImages", $"look at {Image}",
            $"change {Image}", "bcdboot X: /f UEFI /offline", $"look at {Image}",
            "Install-Lab VMs",
        ], steps);
    }

    [Fact]
    public async Task AnImageThatMachinesUse_StaysAsItIs_AndTheJobNamesThem()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Only a checkpoint of the second machine is based on the image.
        var (steps, end, _) = await DeployAsync($$"""
            $null = New-Item -ItemType Directory "$env:ProgramData\Machines"
            New-Disk "$env:ProgramData\Machines\{{Image}}"
            $global:Parents = @{ 'C:\old1.vhdx' = "$env:ProgramData\Machines\{{Image}}"; 'C:\old2-now.avhdx' = 'C:\old2.vhdx'; 'C:\old2.vhdx' = "$env:ProgramData\Machines\{{Image}}"; 'C:\other.vhdx' = $null }
            function global:Get-VM { foreach ($name in 'other', 'old1', 'old2') { [pscustomobject]@{ Name = $name } } }
            function global:Get-VMSnapshot { param($VM) if ($VM.Name -eq 'old2') { 'before' } }
            function global:Get-VMHardDiskDrive { param($VM, $VMSnapshot)
                $path = if ($VMSnapshot) { 'C:\old2-now.avhdx' } elseif ($VM.Name -eq 'old2') { 'C:\gone.vhdx' } else { "C:\$($VM.Name).vhdx" }
                [pscustomobject]@{ Path = $path } }
            """);

        Assert.StartsWith($"FAILED The base image '{Image}' has no boot files", end);
        Assert.EndsWith("Remove these, and then try again: old1, old2.", end);
        Assert.Equal(["Install-Lab BaseImages", $"look at {Image}"], steps);
    }

    /// <summary>Hyper-V keeps the image open for it, and refuses to close it.</summary>
    [Fact]
    public async Task AnImageThatWindowsRunsFrom_IsGood()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (steps, end, output) = await DeployAsync($$"""
            $null = New-Item -ItemType Directory "$env:ProgramData\Machines"
            New-Disk "$env:ProgramData\Machines\{{Image}}"
            $global:Open = "$env:ProgramData\Machines\{{Image}}"; $global:Parents = @{ 'C:\old1.vhdx' = $global:Open }
            function global:Get-VM { [pscustomobject]@{ Name = 'old1'; Heartbeat = 'OkApplicationsHealthy' } }
            function global:Get-VMSnapshot { }
            function global:Get-VMHardDiskDrive { [pscustomobject]@{ Path = 'C:\old1.vhdx' } }
            """);

        Assert.StartsWith("DONE ", end);
        Assert.Equal(["Install-Lab BaseImages", "Install-Lab VMs"], steps);
        Assert.DoesNotContain(output, l => l.Contains("\"level\":\"Warning\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenTheBootFilesCannotBeAdded_NoMachineIsMade()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (steps, end, _) = await DeployAsync("$global:Fail['bcdboot'] = $true");

        Assert.StartsWith($"FAILED The base image '{Image}' has no boot files", end);
        Assert.EndsWith("(code 193). Use a newer ISO of this system. Failure when attempting to copy boot files.", end);
        Assert.DoesNotContain("Install-Lab VMs", steps);
    }

    [Fact]
    public async Task AnImageThatCannotBeOpened_DoesNotStopTheJob()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (steps, end, output) = await DeployAsync("function global:Mount-VHD { throw 'The process cannot access the file.' }");

        Assert.StartsWith("DONE ", end);
        Assert.Equal("Install-Lab VMs", steps[^1]);
        Assert.Contains(output, l => l.Contains("could not be opened", StringComparison.Ordinal) && l.Contains("\"level\":\"Warning\"", StringComparison.Ordinal));
    }
}
