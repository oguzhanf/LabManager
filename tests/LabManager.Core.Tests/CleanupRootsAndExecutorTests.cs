using System.Diagnostics;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;

namespace LabManager.Core.Tests;

public class CleanupRootsTests
{
    private static readonly CleanupRoots Roots =
        new(@"C:\ProgramData\AutomatedLab\Labs", [@"D:\AutomatedLab-VMs"], @"C:\ProgramData\LabManager");

    [Theory]
    [InlineData(@"C:\ProgramData\AutomatedLab\Labs\lab1", true)]
    [InlineData(@"C:\programdata\automatedlab\labs\LAB1", true)]
    [InlineData(@"C:\ProgramData\AutomatedLab\Labs\lab1\", true)]
    [InlineData(@"C:\ProgramData\AutomatedLab\Labs", false)]                    // the store itself
    [InlineData(@"C:\ProgramData\AutomatedLab\Labs\lab1\sub", false)]          // not a direct child
    [InlineData(@"C:\ProgramData\AutomatedLab\Labs\..", false)]
    [InlineData(@"C:\ProgramData\AutomatedLab\Labs\..\Evil", false)]
    [InlineData(@"C:\ProgramData\AutomatedLab\Labs\lab1\..\..\Windows", false)]
    [InlineData(@"C:\ProgramData\AutomatedLab\LabsEvil\x", false)]              // shared prefix
    [InlineData(@"C:\ProgramData\AutomatedLab\Labs\lab1::$DATA", false)]       // stream marker
    [InlineData(@"C:\ProgramData\AutomatedLab\Labs\id*", false)]
    [InlineData(@"D:\ProgramData\AutomatedLab\Labs\lab1", false)]              // other drive
    [InlineData(@"\\?\C:\ProgramData\AutomatedLab\Labs\lab1", false)]
    [InlineData(@"\\server\share\Labs\lab1", false)]
    [InlineData(@"ProgramData\AutomatedLab\Labs\lab1", false)]                 // relative
    [InlineData(@"C:Labs\lab1", false)]                                         // drive-relative
    [InlineData("", false)]
    public void LabFolder(string path, bool allowed) => Assert.Equal(allowed, Roots.IsLabFolder(path));

    [Theory]
    [InlineData(@"D:\AutomatedLab-VMs\a\a.vhdx", true)]
    [InlineData(@"D:\AutomatedLab-VMs\a\a.AVHDX", true)]
    [InlineData(@"D:\AutomatedLab-VMs\a\a.txt", false)]
    [InlineData(@"D:\AutomatedLab-VMs\a\a.vhdx.exe", false)]
    [InlineData(@"D:\AutomatedLab-VMs\a.vhdx", true)]
    [InlineData(@"D:\AutomatedLab-VMs\..\a.vhdx", false)]
    [InlineData(@"D:\AutomatedLab-VMs\a\..\..\b.vhdx", false)]
    [InlineData(@"D:\AutomatedLab-VMsX\a.vhdx", false)]
    [InlineData(@"C:\AutomatedLab-VMs\a.vhdx", false)]
    [InlineData(@"D:\a.vhdx", false)]
    [InlineData(@"D:\AutomatedLab-VMs", false)]
    public void DiskFile(string path, bool allowed) => Assert.Equal(allowed, Roots.IsDiskFile(path));

    [Theory]
    [InlineData(@"C:\ProgramData\LabManager\Jobs\a.ndjson", true)]
    [InlineData(@"C:\ProgramData\LabManager\worker.lock", true)]
    [InlineData(@"C:\ProgramData\LabManager\..\x.ndjson", false)]
    [InlineData(@"C:\ProgramData\LabManagerOther\x", false)]
    [InlineData(@"C:\ProgramData\LabManager", false)]
    [InlineData(@"D:\ProgramData\LabManager\x", false)]
    public void StateFile(string path, bool allowed) => Assert.Equal(allowed, Roots.IsStateFile(path));

    [Fact]
    public void DriveRootIsNeverAcceptedAsAVmFolder()
    {
        var roots = new CleanupRoots(@"C:\Labs", [@"D:\", @"E:\VMs"], @"C:\State");
        Assert.False(roots.IsDiskFile(@"D:\x.vhdx"));
        Assert.True(roots.IsDiskFile(@"E:\VMs\x.vhdx"));
    }

    [Fact]
    public void TrailingDotsAndSpacesDoNotEscape()
    {
        Assert.False(Roots.IsLabFolder(@"C:\ProgramData\AutomatedLab\Labs\.."));
        Assert.False(Roots.IsLabFolder(@"C:\ProgramData\AutomatedLab\Labs\ ..\x"));
    }
}

public class CleanupExecutorTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "labman-cleanup-" + Guid.NewGuid().ToString("N"));
    private readonly string _store, _vms, _state, _logs;
    private readonly CleanupRoots _roots;
    private readonly FakeHyperV _hyperV = new();

    public CleanupExecutorTests()
    {
        _store = Path.Combine(_temp, "Labs");
        _vms = Path.Combine(_temp, "VMs");
        _state = Path.Combine(_temp, "State");
        _logs = Path.Combine(_state, "Cleanup");
        Directory.CreateDirectory(_store); Directory.CreateDirectory(_vms); Directory.CreateDirectory(_state);
        _roots = new CleanupRoots(_store, [_vms], _state);
    }

    public void Dispose() { try { Directory.Delete(_temp, true); } catch (IOException) { } }

    /// <summary>A temp-dir stand-in for the App's secure writer (unique name, CreateNew).</summary>
    private string? WriteLog(string text)
    {
        Directory.CreateDirectory(_logs);
        var path = Path.Combine(_logs, $"20261202-103000-{Guid.NewGuid():N}.log");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
        return path;
    }

    private CleanupExecutor Executor(params (CapabilityArea Area, AccessLevel Level)[] levels) =>
        new(_roots, _hyperV, WriteLog, MemoryAccessStore.Policy(levels), () => new DateTime(2026, 12, 2, 10, 30, 0));

    private static Dictionary<string, string> Typed(params CleanupAction[] actions) =>
        actions.ToDictionary(a => a.Id, a => a.ConfirmationName);

    private CleanupAction LabFolder(string name, bool destructive = true)
    {
        var dir = Path.Combine(_store, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Lab.xml"), "x");
        File.WriteAllText(Path.Combine(dir, "Machines.xml"), "x");
        return new CleanupAction { Kind = CleanupActionKind.DeleteLabFolder, Target = dir, Description = "d", Destructive = destructive };
    }

    [Fact]
    public async Task DryRun_ListsEveryFile_AndChangesNothing()
    {
        var action = LabFolder("backup");

        var entry = Assert.Single(Executor().DryRun([action]));

        Assert.Null(entry.BlockedReason);
        Assert.Contains(entry.Touches, t => t.EndsWith("Lab.xml"));
        Assert.Contains(entry.Touches, t => t.EndsWith("Machines.xml"));
        Assert.True(Directory.Exists(action.Target));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Destructive_WithoutCorrectTypedName_IsNotRun()
    {
        var action = LabFolder("backup");

        var none = await Executor().ExecuteAsync([action], new Dictionary<string, string>());
        var wrong = await Executor().ExecuteAsync([action], new Dictionary<string, string> { [action.Id] = "Backup" });

        Assert.False(none.Results.Single().Success);
        Assert.False(wrong.Results.Single().Success);
        Assert.True(Directory.Exists(action.Target));
    }

    [Fact]
    public async Task Confirmed_DeletesFolder_LogsIt_AndSecondRunIsHarmless()
    {
        var action = LabFolder("backup");

        var report = await Executor().ExecuteAsync([action], Typed(action));
        Assert.True(report.Results.Single().Success);
        Assert.False(Directory.Exists(action.Target));
        Assert.Matches(@"20261202-103000-[0-9a-f]{32}.log$", report.LogPath);
        Assert.Contains("OK", File.ReadAllText(report.LogPath!));
        Assert.Contains("backup", File.ReadAllText(report.LogPath!));

        var again = await Executor().ExecuteAsync([action], Typed(action));
        Assert.True(again.Results.Single().Success);
    }

    [Fact]
    public async Task NonDestructiveAction_RunsWithoutConfirmation()
    {
        var action = LabFolder("empty", destructive: false);
        var report = await Executor().ExecuteAsync([action], new Dictionary<string, string>());
        Assert.True(report.Results.Single().Success);
    }

    [Fact]
    public async Task PathsOutsideTheRoots_AreRefusedAtExecutionTime_EvenWhenConfirmed()
    {
        var outside = Path.Combine(_temp, "Outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.vhdx"), "x");
        var traversal = Path.Combine(_store, "..", "Outside");

        var actions = new[]
        {
            new CleanupAction { Kind = CleanupActionKind.DeleteLabFolder, Target = traversal, Description = "d", Destructive = true },
            new CleanupAction { Kind = CleanupActionKind.DeleteLabFolder, Target = _store, Description = "d", Destructive = true },
            new CleanupAction { Kind = CleanupActionKind.DeleteDiskFile, Target = Path.Combine(outside, "keep.vhdx"), Description = "d", Destructive = true },
            new CleanupAction { Kind = CleanupActionKind.DeleteStateFile, Target = Path.Combine(_vms, "x.vhdx"), Description = "d" },
        };

        var report = await Executor().ExecuteAsync(actions, Typed(actions));

        Assert.All(report.Results, r => Assert.False(r.Success));
        Assert.True(File.Exists(Path.Combine(outside, "keep.vhdx")));
        Assert.True(Directory.Exists(_store));
    }

    [Fact]
    public async Task LinkInsideALabFolder_IsRefused_AndItsTargetSurvives()
    {
        var action = LabFolder("linked");
        var precious = Path.Combine(_temp, "Precious");
        Directory.CreateDirectory(precious);
        File.WriteAllText(Path.Combine(precious, "data.txt"), "x");
        if (!TryMakeJunction(Path.Combine(action.Target, "j"), precious)) return; // junctions unavailable here

        var report = await Executor().ExecuteAsync([action], Typed(action));

        Assert.False(report.Results.Single().Success);
        Assert.True(File.Exists(Path.Combine(precious, "data.txt")));
        Assert.True(Directory.Exists(action.Target));
    }

    [Fact]
    public async Task LinkedLabFolderItself_IsRefused()
    {
        var precious = Path.Combine(_temp, "Precious2");
        Directory.CreateDirectory(precious);
        File.WriteAllText(Path.Combine(precious, "data.txt"), "x");
        var link = Path.Combine(_store, "linklab");
        if (!TryMakeJunction(link, precious)) return;

        var action = new CleanupAction { Kind = CleanupActionKind.DeleteLabFolder, Target = link, Description = "d", Destructive = true };
        var report = await Executor().ExecuteAsync([action], Typed(action));

        Assert.False(report.Results.Single().Success);
        Assert.True(File.Exists(Path.Combine(precious, "data.txt")));
    }

    [Fact]
    public async Task DiskAndStateFiles_AreDeleted_AndHyperVActionsAreRouted()
    {
        var disk = Path.Combine(_vms, "old", "old.vhdx");
        Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
        File.WriteAllText(disk, "x");
        var log = Path.Combine(_state, "Jobs", "a.ndjson");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, "x");

        var actions = new[]
        {
            new CleanupAction { Kind = CleanupActionKind.DeleteDiskFile, Target = disk, Description = "d", Destructive = true },
            new CleanupAction { Kind = CleanupActionKind.DeleteStateFile, Target = log, Description = "d" },
            new CleanupAction { Kind = CleanupActionKind.RemoveVm, Target = "scratch", Description = "d", Destructive = true, DeleteDisks = true },
            new CleanupAction { Kind = CleanupActionKind.RemoveSwitch, Target = "net", Description = "d" },
            new CleanupAction { Kind = CleanupActionKind.ConnectNic, Target = "vm1", AdapterName = "Network Adapter", SwitchName = "sw", Description = "d" },
        };

        var report = await Executor().ExecuteAsync(actions, Typed(actions));

        Assert.All(report.Results, r => Assert.True(r.Success, r.Message));
        Assert.False(File.Exists(disk));
        Assert.False(File.Exists(log));
        Assert.Equal(["connect vm1/Network Adapter/sw", "removevm scratch True", "removeswitch net"], _hyperV.Calls);
    }

    [Fact]
    public async Task OneFailure_DoesNotStopTheRest_AndIsReported()
    {
        _hyperV.Fail = true;
        var vm = new CleanupAction { Kind = CleanupActionKind.RemoveVm, Target = "scratch", Description = "d", Destructive = true };
        var state = Path.Combine(_state, "worker.lock");
        File.WriteAllText(state, "x");
        var lockAction = new CleanupAction { Kind = CleanupActionKind.DeleteStateFile, Target = state, Description = "d" };

        var report = await Executor().ExecuteAsync([vm, lockAction], Typed(vm));

        Assert.False(report.Results.Single(r => r.Action.Kind == CleanupActionKind.RemoveVm).Success);
        Assert.True(report.Results.Single(r => r.Action.Kind == CleanupActionKind.DeleteStateFile).Success);
        Assert.Contains("FAIL", File.ReadAllText(report.LogPath!));
    }

    [Fact]
    public async Task ADiskThatIsStillThere_IsNamedInTheResult()
    {
        _hyperV.Kept.Add(@"D:\vms\scratch.vhdx (Could not be deleted: it is in use.)");
        var vm = new CleanupAction { Kind = CleanupActionKind.RemoveVm, Target = "scratch", Description = "d", Destructive = true, DeleteDisks = true };

        var result = Assert.Single((await Executor().ExecuteAsync([vm], Typed(vm))).Results);

        Assert.True(result.Success);
        Assert.Equal(@"VM removed. Kept: D:\vms\scratch.vhdx (Could not be deleted: it is in use.)", result.Message);
    }

    [Fact]
    public async Task UnavailableHyperV_FailsWithAClearMessage()
    {
        var executor = new CleanupExecutor(_roots, new UnavailableCleanupHyperV(), WriteLog, MemoryAccessStore.Policy());
        var action = new CleanupAction { Kind = CleanupActionKind.RemoveSwitch, Target = "net", Description = "d" };

        var report = await executor.ExecuteAsync([action], new Dictionary<string, string>());

        Assert.False(report.Results.Single().Success);
        Assert.Contains("not connected", report.Results.Single().Message);
    }

    [Fact]
    public async Task AnAction_NeedsCleanupAndTheAreaOfWhatItRemoves()
    {
        var folder = LabFolder("backup");
        var vm = new CleanupAction { Kind = CleanupActionKind.RemoveVm, Target = "scratch", Description = "d", Destructive = true };
        var net = new CleanupAction { Kind = CleanupActionKind.RemoveSwitch, Target = "net", Description = "d" };
        CleanupAction[] all = [folder, vm, net];

        async Task<IEnumerable<string>> Done(CleanupExecutor executor) =>
            (await executor.ExecuteAsync(all, Typed(all))).Results.Where(r => r.Success).Select(r => r.Action.Target);

        // The review says so before anything is typed.
        Assert.All(Executor((CapabilityArea.Cleanup, AccessLevel.View)).DryRun(all), e => Assert.Contains("Cleanup", e.BlockedReason));
        Assert.Empty(await Done(Executor((CapabilityArea.Cleanup, AccessLevel.View))));
        Assert.True(Directory.Exists(folder.Target));

        Assert.Equal(["net"], await Done(Executor((CapabilityArea.Labs, AccessLevel.View), (CapabilityArea.Machines, AccessLevel.Off))));
        Assert.True(Directory.Exists(folder.Target));
    }

    [Fact]
    public async Task DuplicateActions_RunOnce()
    {
        var action = new CleanupAction { Kind = CleanupActionKind.RemoveSwitch, Target = "net", Description = "d" };
        await Executor().ExecuteAsync([action, action], new Dictionary<string, string>());
        Assert.Single(_hyperV.Calls);
    }

    private static bool TryMakeJunction(string link, string target)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            p.WaitForExit();
            return p.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception) { return false; }
    }

    private sealed class FakeHyperV : ICleanupHyperV
    {
        public List<string> Calls { get; } = [];
        public List<string> Kept { get; } = [];
        public bool Fail { get; set; }

        private Task Record(string call)
        {
            if (Fail) throw new InvalidOperationException("boom");
            Calls.Add(call);
            return Task.CompletedTask;
        }

        public async Task<IReadOnlyList<string>> RemoveVmAsync(string name, bool deleteDisks, CancellationToken ct = default)
        {
            await Record($"removevm {name} {deleteDisks}");
            return Kept;
        }

        public Task RemoveSwitchAsync(string name, CancellationToken ct = default) => Record($"removeswitch {name}");
        public Task ConnectNicAsync(string vm, string adapter, string sw, CancellationToken ct = default) => Record($"connect {vm}/{adapter}/{sw}");
    }
}
