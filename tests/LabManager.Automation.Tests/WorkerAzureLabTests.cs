namespace LabManager.Automation.Tests;

/// <summary>The worker's Hyper-V commands act on Hyper-V labs only.</summary>
public sealed class WorkerAzureLabTests : IClassFixture<WorkerFunctions>, IDisposable
{
    private static readonly string[] AutomatedLab =
    [
        "Import-Lab", "Import-LabDefinition", "Export-LabDefinition", "Install-Lab", "Start-LabVM", "Stop-LabVM", "Remove-Lab",
        "Remove-LabVM", "Get-LabVM", "Checkpoint-LabVM", "Restore-LabVMSnapshot", "Remove-LabVMSnapshot", "Export-VM",
        "Get-VM", "Set-VM", "New-LabDefinition",
    ];

    private readonly WorkerFunctions _worker;
    private readonly string _programData = Path.Combine(Path.GetTempPath(), "azworker-" + Guid.NewGuid().ToString("N"));

    public WorkerAzureLabTests(WorkerFunctions worker)
    {
        _worker = worker;
        var target = Folder("azlab1");
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "AzureFixtures", "azlab1")))
            File.WriteAllText(Path.Combine(target, Path.GetFileName(file)), File.ReadAllText(file).Replace(@"C:\ProgramData", _programData, StringComparison.Ordinal));
    }

    public void Dispose() => Directory.Delete(_programData, recursive: true);

    private string Folder(string lab) =>
        Directory.CreateDirectory(Path.Combine(_programData, "AutomatedLab", "Labs", lab)).FullName;

    private void WriteLab(string name, string machines)
    {
        File.WriteAllText(Path.Combine(Folder(name), "Lab.xml"),
            "<Lab><DefaultVirtualizationEngine>HyperV</DefaultVirtualizationEngine></Lab>");
        File.WriteAllText(Path.Combine(Folder(name), "Machines.xml"), $"<Machines>{machines}</Machines>");
    }

    [Fact]
    public async Task EveryHyperVCommand_RefusesAnAzureLab_BeforeAnythingRuns()
    {
        if (!OperatingSystem.IsWindows()) return;

        var output = await _worker.RunAsync(_programData, """
            function Assert-LabRemoting { }
            function Set-PSFConfig { }
            $all = @{
                labName = 'azlab1'; machineName = 'azlab1-DC1'; checkpointName = 'before'; destinationPath = 'C:\Exports'
                removeMachines = @('azlab1-WEB1'); script = 'New-LabDefinition'; installationPassword = 'x'
            }
            foreach ($command in 'StartLab', 'StopLab', 'StartLabVM', 'StopLabVM', 'RemoveLab', 'CheckpointLab',
                    'RestoreLabCheckpoint', 'RemoveLabCheckpoint', 'InstallLab', 'ExportLab', 'ModifyLab', 'DeployLab') {
                try { Invoke-LongCommand -Command $command -Parameters $all; "RAN $command" }
                catch { "$command : $($_.Exception.Message)" }
            }
            """, AutomatedLab);

        Assert.Equal(12, output.Length);
        Assert.All(output[..11], line => Assert.Contains("'azlab1' is not a Hyper-V lab: it has parts on Azure", line));
        Assert.Contains("'azlab1' already exists on Azure", output[11]);
    }

    [Fact]
    public async Task ALabWithOnlyANetworkInAzure_IsRefusedAsWell()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "<Machine><Name>lab1-DC1</Name></Machine>");
        File.WriteAllText(Path.Combine(Folder("lab1"), "Lab.xml"),
            """<Lab><DefaultVirtualizationEngine>HyperV</DefaultVirtualizationEngine><VirtualNetworks><VirtualNetwork Name="lab1" HostType="HyperV" /><VirtualNetwork Name="hub" HostType="Azure" /></VirtualNetworks></Lab>""");

        var output = await _worker.RunAsync(_programData, "try { Assert-HyperVLab -LabName 'lab1' -Command 'RemoveLab' } catch { \"$_\" }");

        Assert.Contains("it has parts on Azure", Assert.Single(output));
    }

    [Fact]
    public async Task AHyperVLab_IsStillStarted_AndRemovedBesideAnAzureLabWithTheSameMachines()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "<Machine><Name>azlab1-DC1</Name><HostType>HyperV</HostType></Machine>");

        var output = await _worker.RunAsync(_programData, """
            function Assert-LabRemoting { }
            function Set-PSFConfig { }
            Set-Item function:global:Get-VM { } # the machine is not on this host any more
            Set-Item function:global:Get-Lab { [pscustomobject]@{ VirtualNetworks = @() } }
            Set-Item function:global:Start-LabVM { [Console]::WriteLine('CALL Start-LabVM') }
            Set-Item function:global:Remove-Lab { [Console]::WriteLine('CALL Remove-Lab'); Remove-Item -Recurse "$env:ProgramData\AutomatedLab\Labs\lab1" }
            Invoke-LongCommand -Command 'StartLab' -Parameters @{ labName = 'lab1' }
            Invoke-LongCommand -Command 'RemoveLab' -Parameters @{ labName = 'lab1' }
            """, AutomatedLab);

        Assert.Equal(["CALL Start-LabVM", "CALL Remove-Lab"], output);
    }

    [Fact]
    public async Task ACopiedLab_IsRecognisedByTheNamesOfItsVms()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "<Machine><Name>web1</Name><FriendlyName>lab1-web1</FriendlyName></Machine><Machine><Name>web2</Name></Machine>");
        WriteLab("lab2", "<Machine><Name>lab1-web1</Name></Machine>");

        var output = await _worker.RunAsync(_programData, """
            try { Assert-LabCanBeRemoved -LabName 'lab1' } catch { $_.Exception.Message }
            try { Assert-ModifiableLab -LabName 'lab1' -Remove 'web1' } catch { $_.Exception.Message }
            Assert-ModifiableLab -LabName 'lab1' -Remove 'web2'
            """);

        Assert.Equal(2, output.Length);
        Assert.Contains("lab2", output[0]);
        Assert.Contains("Refusing to remove 'web1'", output[1]);
    }
}
