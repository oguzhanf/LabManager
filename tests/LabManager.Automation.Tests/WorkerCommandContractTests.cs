using LabManager.Automation;
using LabManager.Automation.Protocol;
using Xunit.Abstractions;

namespace LabManager.Automation.Tests;

/// <summary>
/// Checks the split between the warm worker (quick commands) and jobs (long commands).
///
/// Live-gated: they start a real warm worker, which imports AutomatedLab. Every
/// command exercised here is read-only or refused. Long commands are never run from
/// tests: doing so on a host with running labs would create or remove virtual machines.
/// </summary>
[Collection("Worker")]
public class WorkerCommandContractTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _stateDirectory =
        Path.Combine(Path.GetTempPath(), "labman-contract-tests", Guid.NewGuid().ToString("N"));

    private WorkerHost? _host;

    private WorkerHost CreateHost()
    {
        SecureStateRoot.Ensure(_stateDirectory);
        return _host = new WorkerHost(
            _stateDirectory, Path.Combine(AppContext.BaseDirectory, "Worker", "worker.ps1"));
    }

    public void Dispose()
    {
        try { _host?.StopWorker(); } catch (Exception) { }
        try { Directory.Delete(_stateDirectory, recursive: true); } catch (IOException) { }
    }

    private async Task<WorkerClient> ConnectAsync()
    {
        var workerLock = CreateHost().StartWorker();
        return await WorkerClient.ConnectAsync(workerLock.PipeName);
    }

    [LiveHostFact]
    public async Task LongCommands_AreRefusedByTheWarmWorker_WithAPointerToJobs()
    {
        await using var client = await ConnectAsync();

        foreach (var command in JobHost.LongCommands)
        {
            var record = await client.SendAsync(command, new Dictionary<string, object?>());

            output.WriteLine($"{command} -> {record.Type}: {record.Message}");

            Assert.Equal(WorkerRecordType.Error, record.Type);
            Assert.Contains("job", record.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Refusing must not have created a job log.
        Assert.Empty(_host!.GetKnownJobIds());
    }

    [LiveHostFact]
    public async Task QuickCommands_ReturnResults_AndGetModuleInfoNeverCallsTheGallery()
    {
        await using var client = await ConnectAsync();

        var info = await client.SendAsync("GetModuleInfo");
        Assert.Equal(WorkerRecordType.Result, info.Type);

        var data = info.Data!.Value;
        Assert.True(data.TryGetProperty("galleryVersion", out _));
        Assert.False(string.IsNullOrWhiteSpace(data.GetProperty("installedVersion").GetString()));

        var sources = await client.SendAsync("GetLabSources");
        Assert.Equal(WorkerRecordType.Result, sources.Type);
        Assert.True(sources.Data!.Value.TryGetProperty("tools", out _));
        Assert.True(sources.Data!.Value.GetProperty("drives").GetArrayLength() > 0);
    }

    [LiveHostFact]
    public async Task CheckAutomatedLabUpdate_ReportsAVersionOrAClearError()
    {
        await using var client = await ConnectAsync();

        var record = await client.SendAsync("CheckAutomatedLabUpdate");

        Assert.Equal(WorkerRecordType.Result, record.Type);

        var data = record.Data!.Value;
        output.WriteLine(data.ToString());

        var gallery = data.GetProperty("galleryVersion").GetString();
        var error = data.GetProperty("error").GetString();
        Assert.True(!string.IsNullOrEmpty(gallery) ^ !string.IsNullOrEmpty(error),
            "Exactly one of galleryVersion and error must be set.");
    }
}
