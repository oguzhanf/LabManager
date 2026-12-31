using System.Security.AccessControl;
using System.Text.RegularExpressions;
using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.Core.Plans;
using LabManager.HyperV.Folders;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Protects folders that the machines of a real Hyper-V host use, the way the app does, and then uses the machines. They
/// have no operating system. Hyper-V needs their disks to start them all the same.
/// </summary>
[Collection("Real host")]
public sealed partial class LabFolderLiveTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly PowerShellProcessRunner Runner = new();

    private readonly HyperVOperations _hyperV = new(new FixedAccess(AccessLevel.Manage), Runner);
    private readonly string _root = $@"D:\live-{Guid.NewGuid():N}"[..16];

    private string Machines => Path.Combine(_root, "AutomatedLab-VMs");
    private string Sources => Path.Combine(_root, "LabSources");
    private string BaseImage => Path.Combine(Machines, "BASE_live.vhdx");
    private string DiskOf(string machine) => Path.Combine(Machines, machine, $"{machine}.vhdx");

    /// <summary>
    /// A folder that every user can change, as on a drive where everybody may, with a base image and three machines that
    /// are built on it. One runs, one is off and has a checkpoint, and one is saved.
    /// </summary>
    public Task InitializeAsync() => RealHost.AskAsync($$"""
        foreach ($folder in '{{Machines}}', '{{Sources}}\ISOs') { $null = New-Item $folder -ItemType Directory -Force }
        $null = icacls '{{_root}}' /grant '*S-1-5-32-545:(OI)(CI)M' /t
        $null = New-VHD -Path '{{BaseImage}}' -SizeBytes 1GB -Dynamic
        {{NewMachine("live-runs")}}
        {{NewMachine("live-off")}}
        {{NewMachine("live-saved")}}
        Checkpoint-VM -Name live-off -SnapshotName before
        Start-VM -Name live-runs, live-saved
        Save-VM -Name live-saved
        """);

    public Task DisposeAsync() => RealHost.AskAsync($$"""
        $ErrorActionPreference = 'Continue'
        Get-VM | Where-Object { $_.Name -like 'live-*' } | ForEach-Object { if ($_.State -ne 'Off') { Stop-VM -VM $_ -TurnOff -Force }; Remove-VM -VM $_ -Force }
        Remove-Item '{{_root}}' -Recurse -Force
        exit 0
        """);

    /// <summary>PowerShell that makes a machine like AutomatedLab does: with a disk of its own that is based on an image.</summary>
    private string NewMachine(string name) => $$"""
        $null = New-Item '{{Path.GetDirectoryName(DiskOf(name))}}' -ItemType Directory -Force
        $null = New-VHD -Path '{{DiskOf(name)}}' -ParentPath '{{BaseImage}}' -Differencing
        $null = New-VM -Name '{{name}}' -Path '{{Machines}}' -Generation 2 -MemoryStartupBytes 512MB -VHDPath '{{DiskOf(name)}}'
        """;

    // ---- machines ----

    [ThrowawayHostFact]
    public async Task AfterTheirFolderWasProtected_MachinesStart_AndCheckpointsWork()
    {
        await ProtectAsync(Machines, LabFolderKind.Machines);
        await AssertStatesAsync("live-off Off", "live-runs Running", "live-saved Saved");

        // A machine that runs has its disks open already, so it has to start again.
        await DoAsync("turn off", _hyperV.StopVmAsync(await IdOfAsync("live-runs")));
        await StartAsync("live-runs", "live-off", "live-saved");

        foreach (var name in (string[])["live-runs", "live-off", "live-saved"]) await DoAsync($"checkpoint of {name}", _hyperV.CreateCheckpointAsync(await IdOfAsync(name), "after"));

        var off = await IdOfAsync("live-off");
        var checkpoints = (await _hyperV.ListCheckpointsAsync(off)).GetData<List<CheckpointInfo>>()!;
        Assert.Equal(["after", "before"], checkpoints.Select(c => c.Name).Order());
        foreach (var checkpoint in checkpoints)
        {
            await DoAsync($"go back to {checkpoint.Name}", _hyperV.ApplyCheckpointAsync(off, checkpoint.Id));
            await StartAsync("live-off");
            await DoAsync("turn off", _hyperV.StopVmAsync(off));
        }
        foreach (var checkpoint in checkpoints) await DoAsync($"delete {checkpoint.Name}", _hyperV.RemoveCheckpointAsync(off, checkpoint.Id));
        await StartAsync("live-off");

        // The rights that Hyper-V has added meanwhile count as its own.
        AssertProtected(Machines, LabFolderKind.Machines);
    }

    [ThrowawayHostFact]
    public async Task InAProtectedFolder_ANewMachineReadsItsBaseImage()
    {
        await ProtectAsync(Machines, LabFolderKind.Machines);

        await RealHost.AskAsync(NewMachine("live-new"));
        await StartAsync("live-new");

        AssertProtected(Machines, LabFolderKind.Machines);
    }

    /// <summary>The same for a folder that the app has made. Nothing in it has rights from before.</summary>
    [ThrowawayHostFact]
    public async Task InAFolderOfTheApp_AMachineReadsItsBaseImage()
    {
        var folder = Path.Combine(_root, "New");
        new FolderTree(LabFolderKind.Machines).Create(folder);

        await RealHost.AskAsync($"$null = New-VHD -Path '{Path.Combine(folder, "BASE_new.vhdx")}' -SizeBytes 1GB -Dynamic");
        await RealHost.AskAsync(NewMachine("live-new").Replace(BaseImage, Path.Combine(folder, "BASE_new.vhdx")).Replace(Machines, folder));
        await StartAsync("live-new");

        AssertProtected(folder, LabFolderKind.Machines);
    }

    [ThrowawayHostFact]
    public async Task TheCommandInTheReview_SetsTheRightsOfBefore()
    {
        var before = RightsIn(Machines);
        var plan = await ProtectAsync(Machines, LabFolderKind.Machines);
        Assert.NotEqual(before, RightsIn(Machines));

        var note = plan.Steps[0].ReversalNote!;
        var said = await RealHost.AskAsync(note[note.IndexOf("icacls", StringComparison.Ordinal)..] + "\nif ($LASTEXITCODE) { throw \"icacls ended with code $LASTEXITCODE\" }");
        output.WriteLine($"icacls: {said[^1]}");

        Assert.Equal(before, RightsIn(Machines));
        await DoAsync("turn off", _hyperV.StopVmAsync(await IdOfAsync("live-runs")));
        await StartAsync("live-runs", "live-off", "live-saved");

        // It can be protected again.
        await ProtectAsync(Machines, LabFolderKind.Machines);
    }

    [ThrowawayHostFact]
    public async Task FromAProtectedFolder_ASingleDiskIsDeleted_AndAMachineWithItsDisks()
    {
        var data = Path.Combine(Machines, "live-off", "data.vhdx");
        await RealHost.AskAsync($"$null = New-VHD -Path '{data}' -SizeBytes 1GB -Dynamic; Add-VMHardDiskDrive -VMName live-off -Path '{data}'");
        await ProtectAsync(Machines, LabFolderKind.Machines);

        var off = await IdOfAsync("live-off");
        var disk = (await _hyperV.GetVmDetailsAsync(off)).GetData<VmDetails>()!.Disks.Single(d => d.Path == data);
        await DoAsync("delete a disk", _hyperV.DetachVhdAsync(off, disk.ControllerType!, disk.ControllerNumber, disk.ControllerLocation, disk.Path));
        Assert.False(File.Exists(data));

        var removal = (await _hyperV.GetRemovalPlanAsync(off)).GetData<RemovalPlan>()!;
        output.WriteLine($"Disks: {string.Join(", ", removal.Disks.Select(d => $"{Path.GetFileName(d.Path)}{(d.SharedWithOtherVm ? " (shared)" : "")}"))}");
        var own = removal.Disks.Where(d => !d.SharedWithOtherVm).Select(d => d.Path).ToList();

        var removed = await _hyperV.RemoveVmAsync(off, own);
        Assert.True(removed.Success, removed.Error);
        var outcome = removed.GetData<RemoveVmOutcome>()!;
        output.WriteLine($"Deleted: {string.Join(", ", outcome.DeletedVhds)}. Not deleted: {string.Join(", ", outcome.SkippedVhds.Select(s => $"{s.Path}: {s.Reason}"))}");

        Assert.Empty(outcome.SkippedVhds);
        Assert.DoesNotContain(own, File.Exists);
        Assert.True(File.Exists(BaseImage));
        await StartAsync("live-saved");
    }

    /// <summary>Which right the process of a machine needs in the folder of its disk. Only prints.</summary>
    [ThrowawayHostFact]
    public async Task Explore_WhatACheckpointOfARunningMachineNeeds()
    {
        var folder = Path.Combine(_root, "New");
        new FolderTree(LabFolderKind.Machines).Create(folder);
        var image = Path.Combine(folder, "BASE_new.vhdx");

        var lines = await RealHost.AskAsync($$"""
            $ErrorActionPreference = 'Continue'
            $hostOf = Get-VMHost
            "==== folders of Hyper-V itself"
            icacls $hostOf.VirtualHardDiskPath; icacls $hostOf.VirtualMachinePath; "$(Get-Acl $hostOf.VirtualHardDiskPath | ForEach-Object Sddl)"
            "==== rights of the folder before it was protected, as Hyper-V left them"
            icacls '{{Machines}}\live-runs' /t
            $null = New-VHD -Path '{{image}}' -SizeBytes 1GB -Dynamic
            {{NewMachine("live-new").Replace(BaseImage, image).Replace(Machines, folder)}}
            Start-VM live-new
            $vm = Get-VM live-new; $own = '{{folder}}\live-new'
            $sid = (New-Object Security.Principal.NTAccount("NT VIRTUAL MACHINE\$($vm.Id)")).Translate([Security.Principal.SecurityIdentifier]).Value
            "==== a new machine in a folder of the app, $sid"
            icacls $own /t
            function Try-Checkpoint($name) {
                try { Checkpoint-VM -Name live-new -SnapshotName $name -ErrorAction Stop; "works: $name"; icacls "$own\*.avhdx"; "$(Get-Acl $own | ForEach-Object Sddl)" }
                catch { "fails: $name. $("$_".Split("`n")[-1])" }
                Get-VMSnapshot -VMName live-new -ErrorAction SilentlyContinue | Remove-VMSnapshot
                while ((Get-VM live-new).Status -like '*erg*' -or (Test-Path "$own\*.avhdx")) { Start-Sleep -Milliseconds 500; if (($i = $i + 1) -gt 60) { "still merging"; break } }
            }
            Try-Checkpoint 'as it is'
            $grants = [ordered]@{
                'machine: create files'             = "*${sid}:(WD)"
                'machine: create and list'          = "*${sid}:(S,RD,WD,X,RA,REA,RC)"
                'group: create files'               = '*S-1-5-83-0:(WD)'
                'group: create and list'            = '*S-1-5-83-0:(S,RD,WD,X,RA,REA,RC)'
                'group: read'                       = '*S-1-5-83-0:(RX)'
            }
            foreach ($what in $grants.Keys) {
                $null = icacls $own /grant $grants[$what]
                Try-Checkpoint $what
                $null = icacls $own /remove ($grants[$what] -replace ':.*')
            }
            "==== the process of a machine"
            Get-CimInstance Win32_Process -Filter "Name = 'vmwp.exe'" | ForEach-Object { $o = Invoke-CimMethod -InputObject $_ -MethodName GetOwner; "$($_.CommandLine): $($o.Domain)\$($o.User)" }
            exit 0
            """);
        foreach (var line in lines) output.WriteLine(line);
    }

    // ---- lab sources ----

    [ThrowawayHostFact]
    public async Task MachinesStartWithAnIsoFromLabSources_BeforeAndAfterThatIsProtected()
    {
        var iso = Path.Combine(Sources, "ISOs", "live.iso");
        await RealHost.AskAsync($"{IsoWriter}\nNew-Iso '{iso}'\nAdd-VMDvdDrive -VMName live-off -Path '{iso}'");

        await ProtectAsync(Sources, LabFolderKind.Sources);
        await StartAsync("live-off");

        await RealHost.AskAsync($"Stop-VM -Name live-saved -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VMSavedState -VMName live-saved -ErrorAction SilentlyContinue; Add-VMDvdDrive -VMName live-saved -Path '{iso}'");
        await StartAsync("live-saved");

        AssertProtected(Sources, LabFolderKind.Sources);
    }

    /// <summary>Writes a small ISO with the component of Windows that burns discs. It gives a COM stream, which only C# can read.</summary>
    private const string IsoWriter = """
        Add-Type -TypeDefinition @'
        using System.IO; using System.Runtime.InteropServices; using System.Runtime.InteropServices.ComTypes;
        public static class ComStream {
            public static void Save(object source, string path) {
                var buffer = new byte[65536]; var count = Marshal.AllocHGlobal(4);
                using (var file = File.Create(path))
                    do { ((IStream)source).Read(buffer, buffer.Length, count); file.Write(buffer, 0, Marshal.ReadInt32(count)); } while (Marshal.ReadInt32(count) > 0);
            }
        }
        '@
        function New-Iso($path) {
            $image = New-Object -ComObject IMAPI2FS.MsftFileSystemImage
            $image.FileSystemsToCreate = 3
            $image.VolumeName = 'LIVE'
            $image.Root.AddDirectory('content')
            [ComStream]::Save($image.CreateResultImage().ImageStream, $path)
        }
        """;

    // ---- how it is done ----

    /// <summary>Plans it and applies it as a job does: the plan has been through JSON.</summary>
    private async Task<ChangePlan> ProtectAsync(string folder, LabFolderKind kind)
    {
        var plan = await new FolderPlans(Runner, Path.Combine(_root, "state")).ProtectAsync(folder, kind, ["lab1"]);
        foreach (var change in plan.Steps.SelectMany(s => s.Changes)) output.WriteLine($"  {change.Name}: {change.Before} -> {change.After}");
        foreach (var warning in plan.Warnings) output.WriteLine($"  Warning: {warning}");
        Assert.Empty(plan.Blockers);

        var result = await new PlanRunner(new FixedAccess(AccessLevel.Manage)).RunAsync(
            PlanJson.FromElement<ChangePlan>(PlanJson.ToElement(plan)), new PlanApproval(plan.Id), new FolderPlanExecutor(Runner),
            onEvent: e => { if (e is PlanEvent.Log line) output.WriteLine($"  {line.Message}"); });
        Assert.True(result.Succeeded, result.Error);

        AssertProtected(folder, kind);
        return plan;
    }

    private static void AssertProtected(string folder, LabFolderKind kind)
    {
        var report = FolderTree.Inspect(folder, kind, CancellationToken.None);
        Assert.True(report.IsProtected, $"{folder}: {report.Obstacle} changed by {string.Join(", ", report.ChangedBy)}; seen by {string.Join(", ", report.SeenBy)}; {string.Join(", ", report.Foreign)}");
    }

    /// <summary>The list of rights of a folder and of everything in it, without the mark that Windows has worked it out.</summary>
    private static SortedDictionary<string, string> RightsIn(string folder)
    {
        static string Read(FileSystemInfo item)
        {
            var rights = item is DirectoryInfo directory ? (FileSystemSecurity)directory.GetAccessControl(AccessControlSections.Access) : ((FileInfo)item).GetAccessControl(AccessControlSections.Access);
            return AutoInherited().Replace(rights.GetSecurityDescriptorSddlForm(AccessControlSections.Access), "$1");
        }

        var root = new DirectoryInfo(folder);
        return new(root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories).Prepend(root).ToDictionary(i => i.FullName, Read));
    }

    [GeneratedRegex("^(D:P?)(AI|AR)+")]
    private static partial Regex AutoInherited();

    private async Task DoAsync(string what, Task<HyperVOperationResult> operation)
    {
        var result = await operation;
        output.WriteLine($"{(result.Success ? "Done" : "FAILED")}: {what}. {result.Error}");
        Assert.True(result.Success, $"{what}: {result.Error}");
    }

    private async Task StartAsync(params string[] machines)
    {
        foreach (var machine in machines)
        {
            await DoAsync($"start {machine}", _hyperV.StartVmAsync(await IdOfAsync(machine)));
            Assert.Contains($"{machine} Running", await StatesAsync());
        }
    }

    private static async Task<string> IdOfAsync(string machine) => Assert.Single(await RealHost.AskAsync($"(Get-VM -Name '{machine}').Id.ToString()"));

    private static Task<IReadOnlyList<string>> StatesAsync() =>
        RealHost.AskAsync("""Get-VM | Where-Object { $_.Name -like 'live-*' } | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.State)" }""");

    private static async Task AssertStatesAsync(params string[] states) => Assert.Equal(states, await StatesAsync());
}
