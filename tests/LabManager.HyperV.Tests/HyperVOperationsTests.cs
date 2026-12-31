using System.Text.Json;
using LabManager.Core.Capabilities;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Asserts on the generated invocation (script text and JSON parameters) without
/// running PowerShell. Nothing here touches Hyper-V.
/// </summary>
public class HyperVOperationsTests
{
    private const string VmId = "02308452-92FB-432B-A339-39845DE5123C";
    private const string OtherId = "0A1B5A75-A539-485E-8897-2C419875132C";

    /// <summary>Quotes, semicolons, a subexpression, a backtick, a here-string end, and non-ASCII.</summary>
    private const string Hostile = "evil'\"; Remove-VM * -Force; $(calc) `n\n'@ \u00e9\u4e2d";

    private sealed class FakeRunner(string stdout = "", int exitCode = 0, bool timedOut = false, Exception? throws = null)
        : IHyperVProcessRunner
    {
        public List<HyperVInvocation> Invocations { get; } = [];

        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken ct)
        {
            Invocations.Add(invocation);
            if (throws is not null) throw throws;

            return Task.FromResult(new HyperVProcessOutput(exitCode, stdout, "", timedOut));
        }
    }

    private static (HyperVOperations Ops, FakeRunner Runner) Create(FakeRunner? runner = null)
    {
        runner ??= new FakeRunner("@@LM@@{\"ok\":true,\"data\":null}");
        return (new HyperVOperations(new FixedAccess(AccessLevel.Manage), runner), runner);
    }

    private static object[] Op(Func<HyperVOperations, string, Task<HyperVOperationResult>> call) => [call];

    public static IEnumerable<object[]> OperationsTakingAName() =>
    [
        Op((o, n) => o.RenameVmAsync(VmId, n)),
        Op((o, n) => o.CreateCheckpointAsync(VmId, n)),
        Op((o, n) => o.RenameCheckpointAsync(VmId, OtherId, n)),
        Op((o, n) => o.AddNicAsync(VmId, n)),
        Op((o, n) => o.CreateSwitchAsync(n, "Internal")),
        Op((o, n) => o.CreateSwitchAsync("sw", "External", n)),
        Op((o, n) => o.ModifySwitchAsync(OtherId, newName: n)),
        Op((o, n) => o.AttachVhdAsync(VmId, n + ".vhdx")),
        Op((o, n) => o.CreateVhdAsync(n + ".vhdx", 1L << 30)),
        Op((o, n) => o.ResizeVhdAsync(n + ".vhdx", 1L << 30)),
        Op((o, n) => o.InspectVhdAsync(n + ".vhdx")),
        Op((o, n) => o.RemoveVmAsync(VmId, [n + ".vhdx"])),
        Op((o, n) => o.SetIntegrationServiceAsync(VmId, n, true)),
        Op((o, n) => o.RemoveNicAsync(VmId, n)),
        Op((o, n) => o.ConnectNicAsync(VmId, n, OtherId)),
        Op((o, n) => o.DisconnectNicAsync(VmId, n)),
        Op((o, n) => o.SetBootOrderAsync(VmId, [n], generation1: false)),
        Op((o, n) => o.SetSecureBootAsync(VmId, true, n)),
    ];

    [Theory]
    [MemberData(nameof(OperationsTakingAName))]
    public async Task HostileNames_NeverReachTheScriptText(Func<HyperVOperations, string, Task<HyperVOperationResult>> call)
    {
        var (ops, runner) = Create();

        await call(ops, Hostile);

        var invocation = Assert.Single(runner.Invocations);

        // The name is nowhere in the script...
        Assert.DoesNotContain("Remove-VM *", invocation.Script);
        Assert.DoesNotContain("calc", invocation.Script);
        Assert.DoesNotContain("evil", invocation.Script);

        // ...and arrives intact, as data, in the JSON.
        using var json = JsonDocument.Parse(invocation.ParametersJson);
        var values = json.RootElement.EnumerateObject()
            .SelectMany(p => p.Value.ValueKind == JsonValueKind.Array
                ? p.Value.EnumerateArray().ToList()
                : new List<JsonElement> { p.Value })
            .Where(v => v.ValueKind == JsonValueKind.String)
            .Select(v => v.GetString()!)
            .ToList();

        Assert.Contains(values, v => v.Contains(Hostile, StringComparison.Ordinal));

        // The JSON stays ASCII, so the console code page cannot mangle it.
        Assert.All(invocation.ParametersJson, c => Assert.True(c < 128));
    }

    [Fact]
    public async Task Script_IsIdenticalForDifferentParameters()
    {
        var (ops, runner) = Create();

        await ops.RenameVmAsync(VmId, "one");
        await ops.RenameVmAsync(OtherId, Hostile);

        Assert.Equal(runner.Invocations[0].Script, runner.Invocations[1].Script);
        Assert.NotEqual(runner.Invocations[0].ParametersJson, runner.Invocations[1].ParametersJson);
    }

    [Fact]
    public async Task Script_ImportsHyperVAndReadsParametersFromStdin()
    {
        var (ops, runner) = Create();

        await ops.StartVmAsync(VmId);

        var script = runner.Invocations[0].Script;
        Assert.Contains("Import-Module Hyper-V", script);
        Assert.Contains("[Console]::In.ReadToEnd()", script);
        Assert.Contains("Start-VM -VM $vm", script);
        Assert.Contains("@@LM@@", script);
    }

    [Fact]
    public async Task VmsAreAddressedById_NotByName()
    {
        var (ops, runner) = Create();

        await ops.StopVmAsync(VmId);

        using var json = JsonDocument.Parse(runner.Invocations[0].ParametersJson);
        Assert.Equal(VmId, json.RootElement.GetProperty("VmId").GetString(), ignoreCase: true);
        Assert.Contains("Get-VM -Id", runner.Invocations[0].Script);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    [InlineData("'; Remove-VM *")]
    public async Task InvalidVmId_IsRejectedBeforeAnythingRuns(string vmId)
    {
        var (ops, runner) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => ops.StartVmAsync(vmId));

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task PowerOperations_UseTheMatchingCmdlet()
    {
        var (ops, runner) = Create();

        await ops.StartVmAsync(VmId);
        await ops.StopVmAsync(VmId);
        await ops.ShutdownVmAsync(VmId);
        await ops.SaveVmAsync(VmId);
        await ops.SuspendVmAsync(VmId);
        await ops.ResumeVmAsync(VmId);
        await ops.RestartVmAsync(VmId);

        var scripts = runner.Invocations.Select(i => i.Script).ToList();
        Assert.Contains("Start-VM -VM $vm", scripts[0]);
        Assert.Contains("-TurnOff", scripts[1]);
        Assert.DoesNotContain("-TurnOff", scripts[2]); // graceful shutdown must not cut power
        Assert.DoesNotContain("-Force", scripts[2]);
        Assert.Contains("Save-VM", scripts[3]);
        Assert.Contains("Suspend-VM", scripts[4]);
        Assert.Contains("Resume-VM", scripts[5]);
        Assert.Contains("Restart-VM -VM $vm -Type Reset", scripts[6]);
    }

    [Fact]
    public async Task RemoveVm_SendsTheDiskPathsToDelete_AndNothingWhenNoneAreRequested()
    {
        var (ops, runner) = Create();

        await ops.RemoveVmAsync(VmId);
        await ops.RemoveVmAsync(VmId, [@"D:\vm\a.vhdx"]);

        using var first = JsonDocument.Parse(runner.Invocations[0].ParametersJson);
        using var second = JsonDocument.Parse(runner.Invocations[1].ParametersJson);
        Assert.Equal(0, first.RootElement.GetProperty("VhdPaths").GetArrayLength());
        Assert.Equal(@"D:\vm\a.vhdx", second.RootElement.GetProperty("VhdPaths")[0].GetString());

        // The script refuses a running VM, says which disks another VM uses, and deletes no file itself.
        var script = runner.Invocations[0].Script;
        Assert.Contains("must be turned off", script);
        Assert.Contains("Still used by another VM", script);
        Assert.DoesNotContain("Remove-Item", script);
    }

    /// <summary>Whoever can change a folder in the path of a disk must not decide which file is deleted.</summary>
    [Fact]
    public async Task RemoveVm_DeletesADisk_OnlyWhereTheUserHasSeenIt()
    {
        using var folder = new RightsFolder();
        folder.Write(@"elsewhere\b.vhdx");
        folder.Link("linked", "elsewhere");
        var (disk, moved, gone) = (folder.Write(@"vm\a.vhdx"), folder[@"linked\b.vhdx"], folder[@"vm\gone.vhdx"]);
        var answer = new { ok = true, data = new { FreeVhds = new[] { disk, moved, gone }, SkippedVhds = new[] { new { Path = @"D:\base.vhdx", Reason = "Still used by another VM." } } } };

        var result = await Create(new FakeRunner("@@LM@@" + JsonSerializer.Serialize(answer))).Ops.RemoveVmAsync(VmId, [disk, moved, gone, @"D:\base.vhdx"]);

        var outcome = result.GetData<RemoveVmOutcome>()!;
        Assert.Equal([disk, gone], outcome.DeletedVhds);
        Assert.Equal([@"D:\base.vhdx", moved], outcome.SkippedVhds.Select(s => s.Path));
        Assert.Contains("is a link", outcome.SkippedVhds[1].Reason);
        Assert.False(File.Exists(disk));
        Assert.True(File.Exists(folder[@"elsewhere\b.vhdx"]));
    }

    [Fact]
    public async Task RemovalPlan_ListsDisksWithoutChangingAnything()
    {
        var (ops, runner) = Create();

        await ops.GetRemovalPlanAsync(VmId);

        var script = runner.Invocations[0].Script;
        Assert.DoesNotContain("Remove-VM ", script);
        Assert.DoesNotContain("Remove-Item", script);
        Assert.Contains("SharedWithOtherVm", script);
    }

    [Fact]
    public async Task SetMemory_PassesDynamicSettingsAsNumbers()
    {
        var (ops, runner) = Create();

        await ops.SetMemoryAsync(VmId, true, 2L << 30, 1L << 30, 4L << 30);

        using var json = JsonDocument.Parse(runner.Invocations[0].ParametersJson);
        var root = json.RootElement;
        Assert.True(root.GetProperty("Dynamic").GetBoolean());
        Assert.Equal(2L << 30, root.GetProperty("StartupBytes").GetInt64());
        Assert.Equal(1L << 30, root.GetProperty("MinimumBytes").GetInt64());
        Assert.Equal(4L << 30, root.GetProperty("MaximumBytes").GetInt64());
    }

    [Fact]
    public async Task SetMemory_RejectsInconsistentDynamicLimits()
    {
        var (ops, runner) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => ops.SetMemoryAsync(VmId, true, 1L << 30, 2L << 30, 4L << 30));
        await Assert.ThrowsAsync<ArgumentException>(() => ops.SetMemoryAsync(VmId, true, 1L << 30));

        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData("Bogus", "Save")]
    [InlineData("Start", "Explode")]
    [InlineData("Start'; calc", "Save")]
    public async Task AutomaticActions_AreWhitelisted(string start, string stop)
    {
        var (ops, runner) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => ops.SetAutomaticActionsAsync(VmId, start, 0, stop));

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task AutomaticActions_AcceptKnownValues()
    {
        var (ops, runner) = Create();

        await ops.SetAutomaticActionsAsync(VmId, "StartIfRunning", 30, "ShutDown");

        using var json = JsonDocument.Parse(runner.Invocations[0].ParametersJson);
        Assert.Equal("StartIfRunning", json.RootElement.GetProperty("StartAction").GetString());
        Assert.Equal(30, json.RootElement.GetProperty("StartDelaySeconds").GetInt32());
        Assert.Equal("ShutDown", json.RootElement.GetProperty("StopAction").GetString());
    }

    [Theory]
    [InlineData("00:17:FB:00:00:01", "0017FB000001")]
    [InlineData("00-17-fb-00-00-01", "0017fb000001")]
    public async Task StaticMac_IsNormalised(string input, string expected)
    {
        var (ops, runner) = Create();

        await ops.SetNicMacAsync(VmId, "Microsoft:x\\y", input);

        using var json = JsonDocument.Parse(runner.Invocations[0].ParametersJson);
        Assert.Equal(expected, json.RootElement.GetProperty("MacAddress").GetString());
        Assert.False(json.RootElement.GetProperty("Dynamic").GetBoolean());
    }

    [Fact]
    public async Task DynamicMac_IsRequestedWithNull()
    {
        var (ops, runner) = Create();

        await ops.SetNicMacAsync(VmId, "Microsoft:x\\y", null);

        using var json = JsonDocument.Parse(runner.Invocations[0].ParametersJson);
        Assert.True(json.RootElement.GetProperty("Dynamic").GetBoolean());
    }

    [Theory]
    [InlineData("zz:17:FB:00:00:01")]
    [InlineData("0017FB0000")]
    [InlineData("0017FB000001; calc")]
    public async Task BadMac_IsRejected(string mac)
    {
        var (ops, runner) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => ops.SetNicMacAsync(VmId, "n", mac));

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task Vlan_AccessTrunkAndUntagged()
    {
        var (ops, runner) = Create();

        await ops.SetNicVlanAsync(VmId, "nic", 20);
        await ops.SetNicVlanAsync(VmId, "nic", null);
        await ops.SetNicTrunkAsync(VmId, "nic", 5, "10-20,30");

        string Mode(int i) => JsonDocument.Parse(runner.Invocations[i].ParametersJson)
            .RootElement.GetProperty("Mode").GetString()!;

        Assert.Equal("Access", Mode(0));
        Assert.Equal("Untagged", Mode(1));
        Assert.Equal("Trunk", Mode(2));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4095)]
    public async Task VlanOutOfRange_IsRejected(int id)
    {
        var (ops, _) = Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ops.SetNicVlanAsync(VmId, "nic", id));
    }

    [Fact]
    public async Task TrunkList_MustBeAVlanList()
    {
        var (ops, _) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => ops.SetNicTrunkAsync(VmId, "nic", 1, "10; calc"));
    }

    [Fact]
    public async Task BiosBootOrder_AcceptsOnlyKnownDevices()
    {
        var (ops, runner) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => ops.SetBootOrderAsync(VmId, ["CD", "Toaster"], generation1: true));
        await ops.SetBootOrderAsync(VmId, ["CD", "IDE", "LegacyNetworkAdapter", "Floppy"], generation1: true);

        Assert.Single(runner.Invocations);
    }

    [Fact]
    public async Task Vhd_PathMustBeADiskFile()
    {
        var (ops, runner) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => ops.AttachVhdAsync(VmId, @"C:\Windows\notepad.exe"));
        await Assert.ThrowsAsync<ArgumentException>(() => ops.CreateVhdAsync(@"C:\x.txt", 1L << 30));

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task DetachVhd_DeletesTheFileThatTheUserHasSeen_OnlyWhenAsked()
    {
        using var folder = new RightsFolder();
        var disk = folder.Write("a.vhdx");
        folder.Write(@"elsewhere\b.vhdx");
        folder.Link("linked", "elsewhere");
        var (ops, runner) = Create();

        Assert.True((await ops.DetachVhdAsync(VmId, "SCSI", 0, 1)).Success);
        Assert.True(File.Exists(disk));

        Assert.True((await ops.DetachVhdAsync(VmId, "SCSI", 0, 1, disk)).Success);
        Assert.False(File.Exists(disk));

        var moved = await ops.DetachVhdAsync(VmId, "SCSI", 0, 1, folder[@"linked\b.vhdx"]);
        Assert.StartsWith("The disk is detached, but its file is still there.", moved.Error);
        Assert.True(File.Exists(folder[@"elsewhere\b.vhdx"]));

        // The script compares this with the disk that is attached there by then.
        string? Confirmed(int i) => JsonDocument.Parse(runner.Invocations[i].ParametersJson).RootElement.GetProperty("DeletePath").GetString();
        Assert.Null(Confirmed(0));
        Assert.Equal(disk, Confirmed(1));
    }

    [Fact]
    public async Task ExternalSwitch_NeedsAnAdapter()
    {
        var (ops, runner) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() => ops.CreateSwitchAsync("lab", "External"));
        await Assert.ThrowsAsync<ArgumentException>(() => ops.CreateSwitchAsync("lab", "Bridged"));

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task Switches_AreAddressedById()
    {
        var (ops, runner) = Create();

        await ops.RemoveSwitchAsync(OtherId);
        await ops.ModifySwitchAsync(OtherId, allowManagementOs: false);

        Assert.All(runner.Invocations, i => Assert.Contains("Get-VMSwitch -Id", i.Script));
        using var json = JsonDocument.Parse(runner.Invocations[1].ParametersJson);
        Assert.False(json.RootElement.GetProperty("AllowManagementOs").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("NewName").ValueKind);
    }

    [Fact]
    public void Console_UsesVmconnectWithoutAShell()
    {
        var psi = HyperVOperations.BuildConsoleStartInfo(Hostile);

        Assert.Equal(Path.Combine(Environment.SystemDirectory, "vmconnect.exe"), psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.Equal(["localhost", Hostile], psi.ArgumentList);
        Assert.Equal("", psi.Arguments);
    }

    // --- results ----------------------------------------------------------------

    [Fact]
    public async Task Success_ReturnsTheStructuredData()
    {
        var (ops, _) = Create(new FakeRunner(
            "WARNING: noise\r\n@@LM@@{\"ok\":true,\"data\":[{\"Id\":\"a\",\"Name\":\"cp1\"}]}\r\n"));

        var result = await ops.ListCheckpointsAsync(VmId);

        Assert.True(result.Success);
        var items = result.GetData<List<Dictionary<string, string>>>()!;
        Assert.Equal("cp1", items[0]["Name"]);
    }

    [Fact]
    public async Task HyperVError_IsReturnedNotThrown()
    {
        var (ops, _) = Create(new FakeRunner(
            "@@LM@@{\"ok\":false,\"error\":\"The VM is running.\",\"detail\":\"full record\"}", exitCode: 1));

        var result = await ops.StartVmAsync(VmId);

        Assert.False(result.Success);
        Assert.Equal("The VM is running.", result.Error);
        Assert.Equal("full record", result.ErrorDetail);
    }

    [Fact]
    public async Task NoResultLine_IsReportedWithTheExitCode()
    {
        var (ops, _) = Create(new FakeRunner("garbage", exitCode: 5));

        var result = await ops.StartVmAsync(VmId);

        Assert.False(result.Success);
        Assert.Contains("5", result.Error);
    }

    [Fact]
    public async Task Timeout_IsReported()
    {
        var (ops, _) = Create(new FakeRunner(timedOut: true));

        var result = await ops.SaveVmAsync(VmId);

        Assert.True(result.TimedOut);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task Cancellation_IsReportedAsAResult()
    {
        var (ops, _) = Create(new FakeRunner(throws: new OperationCanceledException()));

        var result = await ops.StartVmAsync(VmId);

        Assert.True(result.Cancelled);
    }

    [Fact]
    public async Task SlowOperations_GetLongerTimeoutsThanQuickOnes()
    {
        var (ops, runner) = Create();

        await ops.RenameVmAsync(VmId, "x");
        await ops.CreateVhdAsync(@"D:\x.vhdx", 1L << 30);

        Assert.True(runner.Invocations[1].Timeout > runner.Invocations[0].Timeout);
    }
}
