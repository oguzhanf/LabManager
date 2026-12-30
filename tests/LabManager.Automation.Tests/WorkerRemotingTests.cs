namespace LabManager.Automation.Tests;

/// <summary>
/// AutomatedLab asks about PowerShell remoting before it loads a lab, and a job has nobody to answer. So a job finds out
/// first, and leaves the decision to the user.
/// </summary>
public sealed class WorkerRemotingTests : IClassFixture<WorkerFunctions>, IDisposable
{
    private readonly WorkerFunctions _worker;
    private readonly string _programData = Path.Combine(Path.GetTempPath(), "labremoting-" + Guid.NewGuid().ToString("N"));

    public WorkerRemotingTests(WorkerFunctions worker)
    {
        _worker = worker;
        Directory.CreateDirectory(_programData);
    }

    public void Dispose() => Directory.Delete(_programData, recursive: true);

    private Task<string[]> RunAsync(string script)
    {
        var standIns = Path.Combine(AppContext.BaseDirectory, "StandIns", "FakeAutomatedLab.ps1").Replace("'", "''");
        return _worker.RunAsync(_programData, $$"""
            . '{{standIns}}'
            $all = @{
                labName = 'lab1'; machineName = 'DC1'; checkpointName = 'before'; destinationPath = 'C:\Exports'; removeMachines = @('DC1')
                script = "New-LabDefinition -Name 'lab1' -DefaultVirtualizationEngine HyperV"; installationPassword = 'Example-Passw0rd'
            }
            {{script}}
            Show-Calls
            """);
    }

    [Theory]
    [InlineData("$global:Fail['remoting'] = $true")]
    [InlineData("$global:Fail['trusted hosts'] = 'server1, *'")] // AutomatedLab's own test accepts it, and Import-Lab refuses it
    public async Task WithoutTheSetting_EveryLabCommandStops_AndLeavesNoDefinitionBehind(string missing)
    {
        if (!OperatingSystem.IsWindows()) return;

        var output = await RunAsync($$"""
            {{missing}}
            foreach ($command in $script:LongCommands | Where-Object { $_ -notin 'RunScript', 'UpdateAutomatedLab' }) { Invoke-Job $command $all }
            """);

        Assert.Equal(16, output.Length); // twelve for Hyper-V and four for Azure, and none of them called AutomatedLab
        Assert.All(output, line => Assert.StartsWith("FAILED PowerShell remoting to lab machines is not set up on this computer.", line));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_programData));
    }

    [Fact]
    public async Task ACommandThatLoadsNoLab_DoesNotNeedTheSetting()
    {
        if (!OperatingSystem.IsWindows()) return;

        var output = await RunAsync("""
            $global:Fail['remoting'] = $true
            Invoke-Job 'RunScript' @{ script = '1 + 1' }
            """);

        Assert.StartsWith("DONE ", Assert.Single(output));
    }
}
