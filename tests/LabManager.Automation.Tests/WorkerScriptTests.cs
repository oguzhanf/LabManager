using System.Diagnostics;

namespace LabManager.Automation.Tests;

/// <summary>Checks on worker.ps1 that need no AutomatedLab and touch nothing.</summary>
public class WorkerScriptTests(WorkerFunctions worker) : IClassFixture<WorkerFunctions>
{
    private static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "Worker", "worker.ps1");

    private static string RunPowerShell(string command)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = WorkerHost.WindowsPowerShellPath,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", command },
        })!;

        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    [Fact]
    public void TheScript_ParsesUnderWindowsPowerShell51_WithoutErrors()
    {
        if (!OperatingSystem.IsWindows()) return;

        var output = RunPowerShell(
            "$e=$null;$t=$null;[void][System.Management.Automation.Language.Parser]::ParseFile(" +
            $"'{ScriptPath}',[ref]$t,[ref]$e); $e | ForEach-Object {{ $_.Message + ' (line ' + $_.Extent.StartLineNumber + ')' }}");

        Assert.True(string.IsNullOrWhiteSpace(output), $"worker.ps1 has parse errors:{Environment.NewLine}{output}");
    }

    [Fact]
    public async Task TheScript_DoesNotRun_WhenPowerShellAlsoLooksForModulesInTheFolderOfTheUser()
    {
        var state = Path.Combine(Path.GetTempPath(), "labman-start-" + Guid.NewGuid().ToString("N"));
        async Task<int> RunAsync(Action<ProcessStartInfo> change)
        {
            // Whatever it does after that check, it stops at the name of the job at the latest.
            var start = new WorkerHost(state, ScriptPath).CreateStart("-RunJob", "no-id", "-RequestFile", "none");
            change(start);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            return process.ExitCode;
        }

        try
        {
            // Without the setting, PowerShell makes a list of its own, and Documents is the first in it.
            Assert.Equal(WorkerHost.UntrustedModuleFolders, await RunAsync(start => start.Environment.Remove("PSModulePath")));
            Assert.NotEqual(WorkerHost.UntrustedModuleFolders, await RunAsync(_ => { }));
        }
        finally
        {
            if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public async Task AJobWithoutAutomatedLab_SaysWhatToDo()
    {
        var answer = await worker.RunAsync(Path.GetTempPath(), """
            $folders = $env:PSModulePath
            $env:PSModulePath = Join-Path $env:ProgramData 'no-modules'
            try { Import-AutomatedLab } catch { "$_" } finally { $env:PSModulePath = $folders }
            """);

        Assert.Contains("Open Capabilities to install it", Assert.Single(answer));
    }

    /// <summary>Needs administrator rights, because the file belongs to the administrators.</summary>
    [ElevatedFact]
    public async Task AWorkerThatCannotStart_TellsTheAppWhy()
    {
        var folder = Directory.CreateTempSubdirectory("lm-reason-").FullName;
        try
        {
            var host = new WorkerHost(Path.Combine(folder, "LabManager"), ScriptPath);
            SecureStateRoot.Ensure(host.StateDirectory);
            Assert.Null(host.TakeStartError());

            var answer = await worker.RunAsync(folder, """
                function Import-AutomatedLab { throw 'A file is missing.' }
                try { Start-Worker } catch { "ended: $_" }
                """);

            Assert.Equal(["ended: A file is missing."], answer);
            Assert.Equal("A file is missing.", host.TakeStartError());
            Assert.Null(host.TakeStartError());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task ALabFile_ThatRefersToAnotherFile_DoesNotReadThatFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        var folder = Directory.CreateTempSubdirectory("lm-reference-").FullName;
        try
        {
            var other = Path.Combine(folder, "other.txt");
            File.WriteAllText(other, "content-of-another-file");
            File.WriteAllText(Path.Combine(folder, "Machines.xml"),
                $"<!DOCTYPE Machines [<!ENTITY other SYSTEM \"{new Uri(other).AbsoluteUri}\">]><Machines><Machine><Name>&other;</Name></Machine></Machines>");

            var answer = Assert.Single(await worker.RunAsync(folder, """
                try { (Get-MachineNamesFromLabDirectory -Directory $env:ProgramData) -join ', ' } catch { "$_" }
                """));

            Assert.Contains(@"\Machines.xml' cannot be read", answer);
            Assert.DoesNotContain("content-of-another-file", answer);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task OnlyAdministratorsAndTheSystem_CanConnectToTheWorker()
    {
        if (!OperatingSystem.IsWindows()) return;

        var rules = await worker.RunAsync(Path.GetTempPath(), """
            $pipe = New-WorkerPipe -Name ([guid]::NewGuid().ToString('N'))
            try { $pipe.GetAccessControl().GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) | ForEach-Object { "$($_.AccessControlType) $($_.IdentityReference)" } }
            finally { $pipe.Dispose() }
            """);

        Assert.Equal(["Allow S-1-5-18", "Allow S-1-5-32-544"], rules.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryInstallLab51Switch_ThatIsAPhase_AppearsInThePhaseList()
    {
        // The switches of Install-Lab in AutomatedLab 5.61. NoValidation,
        // DelayBetweenComputers and CreateCheckPoints are modifiers, not phases,
        // and InstallRdsCertificates is left out on purpose.
        string[] phases =
        [
            "NetworkSwitches", "BaseImages", "VMs", "Domains", "AdTrusts", "DHCP", "Routing", "PostInstallations",
            "SQLServers", "Orchestrator2012", "WebServers", "SharepointServer", "CA", "ADFS", "DSCPullServer",
            "VisualStudio", "Office2013", "Office2016", "AzureServices", "TeamFoundation", "FailoverStorage",
            "FailoverCluster", "FileServer", "HyperV", "WindowsAdminCenter", "Scvmm", "Scom", "Dynamics",
            "RemoteDesktop", "ConfigurationManager", "StartRemainingMachines",
            "InstallSshKnownHosts", "PostDeploymentTests",
        ];

        var script = File.ReadAllText(ScriptPath);

        foreach (var phase in phases)
            Assert.Contains($"'{phase}'", script);
    }

    [Fact]
    public void StartRemainingMachines_RunsBeforePostInstallations()
    {
        var script = File.ReadAllText(ScriptPath);

        Assert.True(
            script.IndexOf("Name = 'StartRemainingMachines'", StringComparison.Ordinal) <
            script.IndexOf("Name = 'PostInstallations'", StringComparison.Ordinal));
    }

    [Fact]
    public void DomainsRoutingDhcpAndTrusts_AreOneStage()
    {
        var script = File.ReadAllText(ScriptPath);

        Assert.Contains("Switches = @('Domains', 'Routing', 'DHCP', 'AdTrusts')", script);
    }

    private static string ModifyLabBody()
    {
        var script = File.ReadAllText(ScriptPath);
        var start = script.IndexOf("function Invoke-ModifyLabCommand", StringComparison.Ordinal);
        Assert.True(start >= 0, "Invoke-ModifyLabCommand is missing.");

        var end = script.IndexOf("\nfunction ", start + 10, StringComparison.Ordinal);
        return end < 0 ? script[start..] : script[start..end];
    }

    [Fact]
    public void ModifyLab_IsAJobCommand_AndIsDispatched()
    {
        var script = File.ReadAllText(ScriptPath);

        Assert.Contains("'RunScript', 'ModifyLab'", script);
        Assert.Contains("'ModifyLab' { Invoke-ModifyLabCommand", script);
    }

    [Fact]
    public void ModifyLab_LoadsTheLabBeforeRemovingAndExportsOnlyAfterTheRemovals()
    {
        var body = ModifyLabBody();

        int At(string text) => body.IndexOf(text, StringComparison.Ordinal);

        // Import-LabDefinition calls Clear-Lab, which wipes the state Get-Lab reads. So the first
        // Import-LabDefinition (validate, in memory) comes before Import-Lab, and no Import-LabDefinition
        // sits between Import-Lab and Remove-LabVM.
        var firstDefinition = At("Import-LabDefinition -Name");
        var importLab = At("Import-Lab -Name");
        var remove = At("Remove-LabVM -ComputerName");
        var secondDefinition = body.IndexOf("Import-LabDefinition -Name", firstDefinition + 5, StringComparison.Ordinal);

        Assert.True(firstDefinition >= 0 && importLab > firstDefinition, "validate the definition before Import-Lab");
        Assert.True(remove > importLab, "Import-Lab before Remove-LabVM");
        Assert.True(secondDefinition > remove, "the definition is imported again only after the removals");

        // The add script runs (in memory) before anything is deleted, and again when the definition is written.
        Assert.True(At("Invoke-ModifyAddScript -Text $addScript") < remove);

        Assert.True(secondDefinition < At("Export-LabDefinition -Force"));
        Assert.True(At("Export-LabDefinition -Force") < At("Assert-TrustedLab -LabName $labName -Again"));
        Assert.True(At("Assert-TrustedLab -LabName $labName -Again") < At("Import-Lab -Path"));
        Assert.True(At("Import-Lab -Path") < At("Invoke-InstallPhases"));
    }

    [Fact]
    public void ModifyLab_NeverRunsAWholeInstallLabAndSkipsTheStagesThatTouchEveryMachine()
    {
        var body = ModifyLabBody();

        // Only the phases the new machines need; StartRemainingMachines and PostInstallations would
        // start every stopped VM of the lab and rerun post-installation activities.
        Assert.DoesNotContain("Install-Lab ", body.Replace("Invoke-InstallPhases", ""));
        Assert.DoesNotContain("'StartRemainingMachines'", body);
        Assert.DoesNotContain("'PostInstallations'", body);
    }

    [Fact]
    public void ModifyLab_RefusesCopiesSharedMachinesAndForeignVmFolders()
    {
        var script = File.ReadAllText(ScriptPath);
        var body = ModifyLabBody();

        Assert.Contains("Assert-ModifiableLab", body);
        Assert.Contains("is a copy", script);
        Assert.Contains("also defines it", script);
        Assert.Contains("Assert-OwnDiskFolder", body);
        Assert.Contains("not a folder named after the VM", script);
        Assert.Contains("More than one VM is named", body);
    }

    [Fact]
    public void TheScript_NeverPutsASecretOnALogLine()
    {
        var script = File.ReadAllText(ScriptPath);

        // The password is read from the request and set as a variable; it must not
        // be interpolated into any message.
        Assert.DoesNotContain("$password\"", script);
        Assert.DoesNotContain("$($Parameters['installationPassword'])", script);
    }
}
