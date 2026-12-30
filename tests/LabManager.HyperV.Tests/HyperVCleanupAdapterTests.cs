using System.Text.Json;
using LabManager.Core.Capabilities;
using LabManager.Core.Models;

namespace LabManager.HyperV.Tests;

/// <summary>Runs the adapter over a fake process runner. Nothing here touches Hyper-V.</summary>
public class HyperVCleanupAdapterTests
{
    private const string VmId = "02308452-92FB-432B-A339-39845DE5123C";
    private const string SwitchId = "0A1B5A75-A539-485E-8897-2C419875132C";

    private sealed class Runner(Func<string, string> reply) : IHyperVProcessRunner
    {
        public List<HyperVInvocation> Calls { get; } = [];

        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken ct)
        {
            Calls.Add(invocation);
            return Task.FromResult(new HyperVProcessOutput(0, reply(invocation.Operation), "", false));
        }
    }

    private static string Ok(object? data = null) => "@@LM@@" + JsonSerializer.Serialize(new { ok = true, data });

    private static HostVirtualMachine Vm(string name, string id = VmId) =>
        new() { Id = id, Name = name, NetworkAdapters = [new HostNetworkAdapter { Id = "Microsoft:nic1", Name = "Network Adapter" }] };

    private static HostVirtualSwitch Switch(string name, string id = SwitchId) => new() { Id = id, Name = name };

    private static HyperVCleanupAdapter Adapter(Runner runner, params HostVirtualMachine[] vms) =>
        new(new HyperVOperations(new FixedAccess(AccessLevel.Manage), runner), () => vms, () => [Switch("lab-net")]);

    [Fact]
    public async Task RemoveVm_ResolvesTheNameToAnId_AndKeepsDisksUnlessAsked()
    {
        var runner = new Runner(_ => Ok());
        await Adapter(runner, Vm("old-vm")).RemoveVmAsync("OLD-VM", deleteDisks: false);

        var call = Assert.Single(runner.Calls);
        Assert.Equal("RemoveVm", call.Operation);
        Assert.Contains(VmId, call.ParametersJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"VhdPaths\":[]", call.ParametersJson);
    }

    [Fact]
    public async Task RemoveVm_WithDisks_DeletesOnlyDisksNoOtherVmUses()
    {
        var plan = new
        {
            name = "old-vm",
            disks = new object[]
            {
                new { path = @"D:\vm\own.vhdx", sharedWithOtherVm = false },
                new { path = @"D:\vm\shared.vhdx", sharedWithOtherVm = true },
            },
        };
        var runner = new Runner(op => op == "GetRemovalPlan" ? Ok(plan) : Ok(new { FreeVhds = Array.Empty<string>(), SkippedVhds = new[] { new { Path = @"D:\vm\own.vhdx", Reason = "Still used by another VM." } } }));

        var kept = await Adapter(runner, Vm("old-vm")).RemoveVmAsync("old-vm", deleteDisks: true);

        Assert.Equal([@"D:\vm\own.vhdx (Still used by another VM.)"], kept); // the script looks again

        Assert.Equal(["GetRemovalPlan", "RemoveVm"], runner.Calls.Select(c => c.Operation));
        Assert.Contains("own.vhdx", runner.Calls[1].ParametersJson);
        Assert.DoesNotContain("shared.vhdx", runner.Calls[1].ParametersJson);
    }

    [Fact]
    public async Task AnAmbiguousOrMissingName_IsRefused_WithoutRunningAnything()
    {
        var runner = new Runner(_ => Ok());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Adapter(runner, Vm("twin", "1"), Vm("twin", "2")).RemoveVmAsync("twin", false));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Adapter(runner).RemoveSwitchAsync("nope"));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task ConnectNic_UsesTheAdapterAndSwitchIds()
    {
        var runner = new Runner(_ => Ok());
        await Adapter(runner, Vm("vm1")).ConnectNicAsync("vm1", "Network Adapter", "lab-net");

        var call = Assert.Single(runner.Calls);
        Assert.Equal("ConnectNic", call.Operation);
        Assert.Contains("Microsoft:nic1", call.ParametersJson);
        Assert.Contains(SwitchId, call.ParametersJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AFailedOperation_ThrowsWithTheHyperVMessage()
    {
        var runner = new Runner(_ => "@@LM@@" + JsonSerializer.Serialize(new { ok = false, error = "The VM is running." }));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Adapter(runner, Vm("vm1")).RemoveVmAsync("vm1", false));

        Assert.Contains("running", ex.Message);
    }
}
