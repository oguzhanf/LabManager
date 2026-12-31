using System.Diagnostics;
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
    /// <summary>On the drive of Windows, which has the rights that Windows gives a drive. GitHub sets up the other one.</summary>
    private readonly string _root = $@"C:\live-{Guid.NewGuid():N}"[..16];

    private string Machines => Path.Combine(_root, "AutomatedLab-VMs");
    private string Sources => Path.Combine(_root, "LabSources");
    private string BaseImage => Path.Combine(Machines, "BASE_live.vhdx");
    private string DiskOf(string machine) => Path.Combine(Machines, machine, $"{machine}.vhdx");

    /// <summary>
    /// A folder that every user can change, as on a drive where everybody may, with a base image and three machines that
    /// are built on it. One runs, one is off and has a checkpoint, and one is saved.
    /// </summary>
    public Task InitializeAsync() => RealHost.AskAsync($$"""
        $null = New-Item '{{_root}}' -ItemType Directory
        $null = icacls '{{_root}}' /inheritance:r /grant '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F'
        {{WriteDownRefusals}}
        foreach ($folder in '{{Machines}}', '{{Sources}}\ISOs') { $null = New-Item $folder -ItemType Directory -Force }
        foreach ($folder in '{{Machines}}', '{{Sources}}') { $null = icacls $folder /grant '*S-1-5-32-545:(OI)(CI)M' /t }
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
        Get-LocalUser | Where-Object { $_.Name -like 'live-*' } | Remove-LocalUser
        Remove-Item '{{_root}}', '{{HolderScript}}' -Recurse -Force -ErrorAction SilentlyContinue
        exit 0
        """);

    /// <summary>
    /// Lets Windows write down whom it refuses something in the folder. "Access is denied" says neither to whom, nor which
    /// file and right it is about.
    /// </summary>
    private string WriteDownRefusals => $$"""
        foreach ($what in '{0CCE921D-69AE-11D9-BED3-505054503030}', '{0CCE9223-69AE-11D9-BED3-505054503030}') { $null = auditpol /set "/subcategory:$what" /failure:enable }
        $rights = Get-Acl '{{_root}}' -Audit
        $everyone = New-Object Security.Principal.SecurityIdentifier 'S-1-1-0'
        $rights.AddAuditRule((New-Object Security.AccessControl.FileSystemAuditRule($everyone, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Failure')))
        Set-Acl '{{_root}}' $rights
        """;

    private async Task<string> ReadRefusalsAsync() => string.Join('\n', await RealHost.AskAsync($$"""
        Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = 4656; StartTime = (Get-Date).AddMinutes(-1) } -ErrorAction SilentlyContinue | ForEach-Object {
            $data = @{}
            foreach ($part in ([xml]$_.ToXml()).Event.EventData.Data) { $data[$part.Name] = $part.'#text' }
            if ($data.ObjectName -like '{{_root}}*') { "Refused: $($data.AccessMask) on '$($data.ObjectName)' to $($data.SubjectUserName) in $($data.ProcessName)" }
        } | Select-Object -Unique
        """));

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
        // Hyper-V Manager puts disks directly in the folder, and lets a machine make a checkpoint at each start.
        var top = Path.Combine(Machines, "live-top.vhdx");
        await RealHost.AskAsync($"""
            $null = New-VHD -Path '{top}' -SizeBytes 1GB -Dynamic
            $null = New-VM -Name live-top -Path '{Machines}' -Generation 2 -MemoryStartupBytes 512MB -VHDPath '{top}'
            Set-VM -Name live-top -AutomaticCheckpointsEnabled $true
            """);

        await ProtectAsync(Machines, LabFolderKind.Machines);
        await AssertStatesAsync("live-off Off", "live-runs Running", "live-saved Saved", "live-top Off");

        // This one has not started again since.
        await CheckpointWhileItRunsAsync("live-runs");

        // A machine that runs has its disks open already, so it has to start again.
        await DoAsync("turn off", _hyperV.StopVmAsync(await IdOfAsync("live-runs")));
        await StartAsync("live-runs", "live-off", "live-saved", "live-top");
        foreach (var name in (string[])["live-runs", "live-saved", "live-top"]) await CheckpointWhileItRunsAsync(name);

        await DoAsync("save", _hyperV.SaveVmAsync(await IdOfAsync("live-runs")));
        await StartAsync("live-runs");

        var off = await IdOfAsync("live-off");
        await DoAsync("checkpoint of live-off", _hyperV.CreateCheckpointAsync(off, "after"));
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

    /// <summary>It reads its base image, and writes its checkpoints.</summary>
    [ThrowawayHostFact]
    public async Task InAProtectedFolder_ANewMachineWorks()
    {
        await ProtectAsync(Machines, LabFolderKind.Machines);

        await RealHost.AskAsync(NewMachine("live-new"));
        await StartAsync("live-new");
        await CheckpointWhileItRunsAsync("live-new");

        AssertProtected(Machines, LabFolderKind.Machines);
    }

    /// <summary>The same for a folder that the app has made. Nothing in it has rights from before.</summary>
    [ThrowawayHostFact]
    public async Task InAFolderOfTheApp_AMachineWorks()
    {
        var folder = Path.Combine(_root, "New");
        new FolderTree(LabFolderKind.Machines).Create(folder);

        await RealHost.AskAsync($"$null = New-VHD -Path '{Path.Combine(folder, "BASE_new.vhdx")}' -SizeBytes 1GB -Dynamic");
        await RealHost.AskAsync(NewMachine("live-new").Replace(BaseImage, Path.Combine(folder, "BASE_new.vhdx")).Replace(Machines, folder));
        await StartAsync("live-new");
        await CheckpointWhileItRunsAsync("live-new");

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

    private const string HolderScript = @"C:\Users\Public\live-open.ps1";

    /// <summary>
    /// Windows checks rights when something is opened and not again. So a program of somebody else that may change the rights
    /// of a folder could give them back to him after the plan. One that only shows the folder changes nothing.
    /// </summary>
    [ThrowawayHostFact]
    public async Task WhatAnotherUserCouldStillOpenUp_IsNotProtected_UntilHisProgramEnds()
    {
        var (folder, file) = (Path.Combine(Sources, "Tools"), Path.Combine(Sources, "SoftwarePackages", "setup.exe"));
        var password = $"Aa1!{Guid.NewGuid()}";
        await RealHost.AskAsync($$"""
            $null = New-Item '{{folder}}' -ItemType Directory; $null = New-Item '{{file}}' -Value x -Force
            $null = New-LocalUser -Name live-other -Password (ConvertTo-SecureString '{{password}}' -AsPlainText -Force)
            foreach ($path in '{{folder}}', '{{file}}') { $null = icacls $path /grant 'live-other:F' }
            """);

        Process Start(string program, string workingDirectory, params string[] arguments) => Process.Start(new ProcessStartInfo(program, arguments)
        {
            UserName = "live-other", Domain = ".", PasswordInClearText = password, LoadUserProfile = true,
            WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        })!;

        // A file, because Windows takes no more than 1024 characters to start a program as somebody else.
        await File.WriteAllTextAsync(HolderScript, $$"""
            Add-Type -Namespace Held -Name File -MemberDefinition '[DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern System.IntPtr CreateFileW(string name, uint access, uint share, System.IntPtr security, uint disposition, uint flags, System.IntPtr template);'
            $open = foreach ($path in '{{folder}}', '{{file}}') { [Held.File]::CreateFileW($path, 0x40000, 7, [IntPtr]::Zero, 3, 0x02000000, [IntPtr]::Zero) }
            [Console]::Out.WriteLine("open: $open"); Start-Sleep -Seconds 600
            """);

        // One is only in the folder, and one has the folder and the file open to change their rights.
        using var viewer = Start("ping.exe", folder, "-n", "600", "127.0.0.1");
        using var holder = Start("powershell.exe", @"C:\", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", HolderScript);
        try
        {
            string? said = "";
            while (said is not null && !said.StartsWith("open: ", StringComparison.Ordinal)) said = await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2));
            output.WriteLine($"The other program has {said}");
            Assert.NotNull(said);
            Assert.DoesNotContain("-1", said);

            var plan = await new FolderPlans(Runner, Path.Combine(_root, "state")).ProtectAsync(Sources, LabFolderKind.Sources, []);
            Assert.Empty(plan.Blockers);
            var result = await new PlanRunner(new FixedAccess(AccessLevel.Manage)).RunAsync(plan, new PlanApproval(plan.Id), new FolderPlanExecutor(Runner));
            output.WriteLine($"The plan says: {result.Error}");
            Assert.Contains($"'{folder}' in powershell", result.Error);
            Assert.Contains($"'{file}' in powershell", result.Error);
            Assert.False(FolderTree.Inspect(Sources, LabFolderKind.Sources, CancellationToken.None).IsProtected);

            holder.Kill();
            await holder.WaitForExitAsync();
            await ProtectAsync(Sources, LabFolderKind.Sources);
            Assert.False(viewer.HasExited);
        }
        finally
        {
            foreach (var process in new[] { viewer, holder }.Where(p => !p.HasExited)) process.Kill();
        }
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

    private async Task<ChangePlan> ProtectAsync(string folder, LabFolderKind kind)
    {
        var plan = await new FolderPlans(Runner, Path.Combine(_root, "state")).ProtectAsync(folder, kind, ["lab1"]);
        await ApplyAsync(plan, new FolderPlanExecutor(Runner), output);

        AssertProtected(folder, kind);
        return plan;
    }

    /// <summary>Applies a plan as a job does: it has been through JSON.</summary>
    internal static async Task ApplyAsync(ChangePlan plan, IPlanExecutor executor, ITestOutputHelper output)
    {
        output.WriteLine($"Plan: {plan.Title}");
        foreach (var change in plan.Steps.SelectMany(s => s.Changes)) output.WriteLine($"  {change.Name}: {change.Before} -> {change.After}");
        foreach (var warning in plan.Warnings) output.WriteLine($"  Warning: {warning}");
        Assert.Empty(plan.Blockers);

        var result = await new PlanRunner(new FixedAccess(AccessLevel.Manage)).RunAsync(
            PlanJson.FromElement<ChangePlan>(PlanJson.ToElement(plan)), new PlanApproval(plan.Id), executor,
            onEvent: e => { if (e is PlanEvent.Log line) output.WriteLine($"  {line.Message}"); });
        Assert.True(result.Succeeded, result.Error);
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
        var problem = result.Success ? "" : $" {result.Error}\n{await ReadRefusalsAsync()}";
        output.WriteLine($"{(result.Success ? "Done" : "FAILED")}: {what}.{problem}");
        Assert.True(result.Success, what + problem);
    }

    private async Task StartAsync(params string[] machines)
    {
        foreach (var machine in machines)
        {
            await DoAsync($"start {machine}", _hyperV.StartVmAsync(await IdOfAsync(machine)));
            Assert.Contains($"{machine} Running", await StatesAsync());
        }
    }

    /// <summary>
    /// The machine itself writes the files of the checkpoint then, and joins them with its disk again once all of its
    /// checkpoints are deleted.
    /// </summary>
    private async Task CheckpointWhileItRunsAsync(string machine)
    {
        var id = await IdOfAsync(machine);
        await DoAsync($"checkpoint of {machine}, which runs", _hyperV.CreateCheckpointAsync(id, "running"));
        foreach (var checkpoint in (await _hyperV.ListCheckpointsAsync(id)).GetData<List<CheckpointInfo>>()!)
            await DoAsync($"delete '{checkpoint.Name}'", _hyperV.RemoveCheckpointAsync(id, checkpoint.Id));

        var left = await RealHost.AskAsync($$"""
            for ($i = 0; $i -lt 60; $i++) {
                $files = @(Get-ChildItem '{{_root}}' -Filter '{{machine}}*.avhdx' -Recurse)
                if (-not $files) { break }
                Start-Sleep -Seconds 1
            }
            $files | ForEach-Object { $_.FullName }
            (Get-VM -Name '{{machine}}').State.ToString()
            """);
        Assert.Equal(["Running"], left);
    }

    private static async Task<string> IdOfAsync(string machine) => Assert.Single(await RealHost.AskAsync($"(Get-VM -Name '{machine}').Id.ToString()"));

    private static Task<IReadOnlyList<string>> StatesAsync() =>
        RealHost.AskAsync("""Get-VM | Where-Object { $_.Name -like 'live-*' } | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.State)" }""");

    private static async Task AssertStatesAsync(params string[] states) => Assert.Equal(states, await StatesAsync());
}
