using System.Text.Json;
using LabManager.Automation;
using LabManager.Automation.Protocol;
using Xunit.Abstractions;

namespace LabManager.Automation.Tests;

/// <summary>
/// End-to-end tests against a real AutomatedLab worker.
///
/// They start Windows PowerShell 5.1, import AutomatedLab and talk over a real
/// named pipe, so they need Windows, AutomatedLab and elevation. All commands
/// exercised here are read-only. Gated behind LABMANAGER_LIVE_TESTS=1.
/// </summary>
[Collection("Worker")]
public class WorkerLiveTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _stateDirectory =
        Path.Combine(Path.GetTempPath(), "labman-worker-tests", Guid.NewGuid().ToString("N"));

    private WorkerHost? _host;

    private WorkerHost CreateHost()
    {
        SecureStateRoot.Ensure(_stateDirectory);
        // The worker script sits next to the Automation assembly, which the test
        // project copies into its own output.
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "Worker", "worker.ps1");
        return _host = new WorkerHost(_stateDirectory, scriptPath);
    }

    public void Dispose()
    {
        try { _host?.StopWorker(); } catch (Exception) { /* best effort */ }
        try { Directory.Delete(_stateDirectory, recursive: true); } catch (IOException) { }
    }

    [LiveHostFact]
    public void WorkerScript_IsCopiedBesideTheAssembly()
    {
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "Worker", "worker.ps1");
        Assert.True(File.Exists(scriptPath), $"Worker script missing at {scriptPath}");
    }

    [LiveHostFact]
    public void WindowsPowerShell51_IsPresent() =>
        Assert.True(File.Exists(WorkerHost.WindowsPowerShellPath),
            $"Windows PowerShell 5.1 not found at {WorkerHost.WindowsPowerShellPath}");

    [LiveHostFact]
    public void StartWorker_WritesALockFileAndStaysAlive()
    {
        var host = CreateHost();

        var workerLock = host.StartWorker();

        output.WriteLine($"worker pid {workerLock.Pid} on pipe {workerLock.PipeName}");

        Assert.True(workerLock.Pid > 0);
        Assert.StartsWith("LabManager.Worker.", workerLock.PipeName);
        Assert.True(host.IsWorkerAlive(workerLock));
        Assert.True(File.Exists(host.LockFilePath));
    }

    [LiveHostFact]
    public async Task Ping_ReportsAnElevatedPowerShell51WithAutomatedLabLoaded()
    {
        var host = CreateHost();
        var workerLock = host.StartWorker();

        await using var client = await WorkerClient.ConnectAsync(workerLock.PipeName);

        var record = await client.SendAsync("Ping");

        Assert.Equal(WorkerRecordType.Result, record.Type);
        Assert.NotNull(record.Data);

        var data = record.Data.Value;
        var powerShellVersion = data.GetProperty("powerShellVersion").GetString();
        var automatedLabVersion = data.GetProperty("automatedLabVersion").GetString();

        output.WriteLine($"PowerShell {powerShellVersion}, AutomatedLab {automatedLabVersion}");

        // AutomatedLab is a .NET Framework module: it must be 5.1, not 7.
        Assert.StartsWith("5.1", powerShellVersion);
        Assert.False(string.IsNullOrWhiteSpace(automatedLabVersion));
        Assert.True(data.GetProperty("isElevated").GetBoolean(), "Worker is not elevated.");
        Assert.Equal(workerLock.Pid, data.GetProperty("pid").GetInt32());
    }

    [LiveHostFact]
    public async Task GetHostVirtualSwitches_ReturnsTheRealSwitches()
    {
        var host = CreateHost();
        var workerLock = host.StartWorker();

        await using var client = await WorkerClient.ConnectAsync(workerLock.PipeName);

        var record = await client.SendAsync("GetHostVirtualSwitches");

        Assert.Equal(WorkerRecordType.Result, record.Type);
        var switches = record.Data!.Value.EnumerateArray().ToList();

        output.WriteLine($"switches: {string.Join(", ", switches.Select(s => s.GetProperty("name").GetString()))}");

        Assert.NotEmpty(switches);
        Assert.All(switches, s =>
            Assert.False(string.IsNullOrWhiteSpace(s.GetProperty("name").GetString())));
    }

    [LiveHostFact]
    public async Task GetLabSources_ReportsTheIsosOnDisk()
    {
        var host = CreateHost();
        var workerLock = host.StartWorker();

        await using var client = await WorkerClient.ConnectAsync(workerLock.PipeName);

        var record = await client.SendAsync("GetLabSources");
        Assert.Equal(WorkerRecordType.Result, record.Type);

        var data = record.Data!.Value;
        if (!data.GetProperty("exists").GetBoolean())
        {
            output.WriteLine("No LabSources folder on this host; nothing to assert.");
            return;
        }

        var isos = data.GetProperty("isos").EnumerateArray().ToList();
        output.WriteLine($"LabSources at {data.GetProperty("path").GetString()}, {isos.Count} ISOs");

        Assert.All(isos, iso =>
        {
            Assert.EndsWith(".iso", iso.GetProperty("path").GetString()!, StringComparison.OrdinalIgnoreCase);
            Assert.True(iso.GetProperty("sizeBytes").GetInt64() > 0);
        });
    }

    [LiveHostFact]
    public async Task GetModuleInfo_ReportsTheInstalledAutomatedLabVersion()
    {
        var host = CreateHost();
        var workerLock = host.StartWorker();

        await using var client = await WorkerClient.ConnectAsync(workerLock.PipeName);

        var record = await client.SendAsync("GetModuleInfo");
        Assert.Equal(WorkerRecordType.Result, record.Type);

        var data = record.Data!.Value;
        var installed = data.GetProperty("installedVersion").GetString();

        output.WriteLine($"installed {installed}, loaded {data.GetProperty("loadedVersion")}");

        Assert.False(string.IsNullOrWhiteSpace(installed));
    }

    [LiveHostFact]
    public async Task UnknownCommand_ReturnsAnErrorRecordRatherThanHanging()
    {
        var host = CreateHost();
        var workerLock = host.StartWorker();

        await using var client = await WorkerClient.ConnectAsync(workerLock.PipeName);

        var record = await client.SendAsync("NoSuchCommand");

        Assert.Equal(WorkerRecordType.Error, record.Type);
        Assert.Contains("NoSuchCommand", record.Message);
    }

    [LiveHostFact]
    public async Task Worker_SurvivesTheClientDisconnectingAndAcceptsANewConnection()
    {
        // This is the reattach path: closing the app must not kill the worker.
        var host = CreateHost();
        var workerLock = host.StartWorker();

        await using (var first = await WorkerClient.ConnectAsync(workerLock.PipeName))
        {
            var record = await first.SendAsync("Ping");
            Assert.Equal(WorkerRecordType.Result, record.Type);
        }

        Assert.True(host.IsWorkerAlive(workerLock), "Worker died when the client disconnected.");

        await using var second = await WorkerClient.ConnectAsync(workerLock.PipeName);
        var again = await second.SendAsync("Ping");

        Assert.Equal(WorkerRecordType.Result, again.Type);
        Assert.Equal(workerLock.Pid, again.Data!.Value.GetProperty("pid").GetInt32());
    }

    [LiveHostFact]
    public async Task EnsureWorker_ReusesTheWarmWorkerInsteadOfStartingAnother()
    {
        // Import-Module AutomatedLab costs 7-8 seconds, so reuse matters.
        var host = CreateHost();
        var first = host.StartWorker();

        var second = host.EnsureWorker();

        Assert.Equal(first.Pid, second.Pid);
        Assert.Equal(first.PipeName, second.PipeName);

        await using var client = await WorkerClient.ConnectAsync(second.PipeName);
        Assert.Equal(WorkerRecordType.Result, (await client.SendAsync("Ping")).Type);
    }

    [LiveHostFact]
    public void EnsureWorker_StartsAFreshWorkerWhenTheLockFileIsStale()
    {
        var host = CreateHost();
        Directory.CreateDirectory(_stateDirectory);

        // A worker that died without cleaning up leaves a lock file behind.
        File.WriteAllText(host.LockFilePath, JsonSerializer.Serialize(new
        {
            pid = 999_999,
            pipeName = "LabManager.Worker.stale",
            startedAt = DateTimeOffset.UtcNow,
        }));

        var workerLock = host.EnsureWorker();

        Assert.NotEqual(999_999, workerLock.Pid);
        Assert.True(host.IsWorkerAlive(workerLock));
    }

    [LiveHostFact]
    public void StopWorker_TerminatesTheProcessAndRemovesTheLockFile()
    {
        var host = CreateHost();
        var workerLock = host.StartWorker();

        host.StopWorker();

        Assert.False(host.IsWorkerAlive(workerLock));
        Assert.False(File.Exists(host.LockFilePath));
    }
}

/// <summary>Workers are heavyweight and touch shared state, so they run one at a time.</summary>
[CollectionDefinition("Worker", DisableParallelization = true)]
public class WorkerCollection;
