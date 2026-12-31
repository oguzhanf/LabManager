using LabManager.Automation;
using LabManager.Automation.Protocol;
using LabManager.Core.Capabilities;
using LabManager.Core.LabStore;
using LabManager.HyperV.Guest;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// The first start on a computer where an older version was used. live.ps1 -AddStateOf has run that version just before: a job
/// has finished, another one and the worker still run, and there is a key for machines.
/// </summary>
[Collection("Real host")]
public sealed class OldStateLiveTests(ITestOutputHelper output)
{
    [ThrowawayHostFact]
    public async Task WhatAnOlderVersionHasLeft_IsUsed_AndNothingIsMoved()
    {
        var state = WorkerHost.DefaultStateDirectory;
        var before = Directory.GetFileSystemEntries(state, "*", SearchOption.AllDirectories).Order().ToList();
        output.WriteLine(string.Join('\n', before));
        var worker = new WorkerHost();
        var old = worker.ReadLock();
        Assert.True(worker.IsWorkerAlive(old));

        // The first thing that the app does.
        var start = SecureStateRoot.Ensure();
        Assert.Equal((null, 0), (start.QuarantinedPath, start.QuarantinedChildren.Count));
        Assert.Equal(before, Directory.GetFileSystemEntries(state, "*", SearchOption.AllDirectories).Order());
        foreach (var path in before) SecureStateRoot.AssertTrusted(path);

        var jobs = new JobHost(worker, new LabStoreReader());
        var found = jobs.ListSnapshots();
        output.WriteLine($"Jobs: {string.Join(", ", found.Select(j => $"{j.Title} {j.Status}"))}");
        Assert.Equal([JobStatus.Running, JobStatus.Succeeded], found.Select(j => j.Status).Order());

        // The old worker does not know what the app asks now, so it gives way to a new one. The job is not its child.
        var now = worker.EnsureWorker();
        Assert.False(worker.IsWorkerAlive(old));
        await using (var client = await WorkerClient.ConnectAsync(now.PipeName))
            Assert.Equal(WorkerRecordType.Result, (await client.SendAsync("GetModuleInfo")).Type);

        var running = found.Single(j => j.IsRunning).JobId;
        Assert.True(jobs.GetSnapshot(running).IsRunning);
        await jobs.CancelAsync(running);
        Assert.Equal(JobStatus.Cancelled, jobs.GetSnapshot(running).Status);

        var keys = new SshKeyStore();
        keys.VerifyStorage();
        Assert.True(keys.HasKey);
        Assert.True(keys.HasPinnedHostKey("192.168.100.10"));

        var id = await jobs.StartJobAsync("RunScript", new Dictionary<string, object?> { ["description"] = "Live check", ["script"] = "'works'" }, new FixedAccess(AccessLevel.Manage));
        await foreach (var _ in jobs.FollowAsync(id)) { }
        Assert.Equal(JobStatus.Succeeded, jobs.GetSnapshot(id).Status);

        worker.StopWorker();
    }
}
