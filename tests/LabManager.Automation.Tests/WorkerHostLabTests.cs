namespace LabManager.Automation.Tests;

/// <summary>What a job finishes for a lab on this host, because AutomatedLab leaves something behind.</summary>
public sealed class WorkerHostLabTests : IClassFixture<WorkerFunctions>, IDisposable
{
    private readonly WorkerFunctions _worker;
    private readonly string _programData = Path.Combine(Path.GetTempPath(), "hostlabs-" + Guid.NewGuid().ToString("N"));

    public WorkerHostLabTests(WorkerFunctions worker)
    {
        _worker = worker;
        Directory.CreateDirectory(Path.Combine(_programData, "LabSources", "Tools"));
    }

    private string Lab => Path.Combine(_programData, "AutomatedLab", "Labs", "lab1");

    public void Dispose() => Directory.Delete(_programData, recursive: true);

    private Task<string[]> RunAsync(string script)
    {
        var standIns = Path.Combine(AppContext.BaseDirectory, "StandIns", "FakeAutomatedLab.ps1").Replace("'", "''");
        return _worker.RunAsync(_programData, $"""
            . '{standIns}'
            {script}
            Show-Calls
            """);
    }

    /// <summary>Removes a lab with one machine and two networks. It made only one of the switches itself, and has a note about that.</summary>
    private Task<string[]> RemoveAsync(string trouble = "")
    {
        Directory.CreateDirectory(Lab);
        File.WriteAllText(Path.Combine(Lab, "Lab.xml"), "<Lab />");
        File.WriteAllText(Path.Combine(Lab, "Machines.xml"), "<Machines><Machine><Name>lab1-DC1</Name></Machine></Machines>");
        File.WriteAllText(Path.Combine(Lab, "Network_LabNet.xml"), "<note />");

        return RunAsync($$"""
            $global:Vms = @('lab1-DC1', 'other'); $global:Switches = @('LabNet', 'lab-net')
            function global:Get-VM { [CmdletBinding()] param($Name) $global:Vms | Where-Object { $_ -eq $Name } | ForEach-Object { [pscustomobject]@{ Name = $_ } } }
            function global:Get-VMHardDiskDrive { param($VM) [pscustomobject]@{ Path = "D:\Machines\$($VM.Name)\$($VM.Name).vhdx" } }
            function global:Get-VMSwitch { [CmdletBinding()] param($Name) $global:Switches | Where-Object { $_ -eq $Name } | ForEach-Object { [pscustomobject]@{ Name = $_ } } }
            $global:PreparedLab = New-FakeLab -Name 'lab1' -Engine 'HyperV'
            $global:PreparedLab.VirtualNetworks = @($global:Switches | ForEach-Object { [pscustomobject]@{ Name = $_; ResourceName = $_ } })
            {{trouble}}
            Invoke-Job 'RemoveLab' @{ labName = 'lab1' }
            """);
    }

    /// <summary>Remove-Lab reports errors on its way, and goes on. A job that stops at the first one leaves half of the lab.</summary>
    [Fact]
    public async Task NothingIsLeftOfALabThatWasRemoved()
    {
        if (!OperatingSystem.IsWindows()) return;

        var output = await RemoveAsync();

        Assert.Single(output, l => l.StartsWith("DONE ", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Lab), "Its folder is still there, so the app would show a lab that was never finished.");
        Assert.Contains(output, l => l.Contains("lab-net", StringComparison.Ordinal) && l.Contains("stays: this lab did not make it", StringComparison.Ordinal));
        Assert.DoesNotContain(output, l => l.Contains("\"Warning\"", StringComparison.Ordinal) || l.Contains("\"Error\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMachineThatCouldNotBeRemoved_IsNamed()
    {
        if (!OperatingSystem.IsWindows()) return;

        var output = await RemoveAsync("$global:Fail['machine'] = 'The machine is locked.'");

        Assert.Contains("FAILED These machines of 'lab1' are still there: lab1-DC1. AutomatedLab says: The machine is locked.", output);
    }

    /// <summary>A lab with one machine, and a function that adds others to it.</summary>
    private const string Deployed = """
        $folders = [pscustomobject]@{ labSources = "$env:ProgramData\LabSources"; machines = "$env:ProgramData\Machines" }
        Invoke-Job 'DeployLab' @{
            labName = 'lab1'; installationPassword = 'Example-Passw0rd'; folders = $folders
            script = "New-LabDefinition -Name 'lab1' -DefaultVirtualizationEngine HyperV`nAdd-LabMachineDefinition -Name 'lab1-DC1' -HostType HyperV -Role RootDC"
        }

        function global:Import-LabDefinition { param($Name) $global:Definition = New-FakeLab -Name $Name -Engine 'HyperV' -VmPath "$env:ProgramData\Machines" }
        function global:Get-VM { }
        Set-Content "$env:ProgramData\AutomatedLab\Labs\lab1\Machines.xml" '<Machines><Machine><Name>lab1-DC1</Name></Machine></Machines>'
        function Add-Machines([string[]]$Machines) {
            Invoke-Job 'ModifyLab' @{ labName = 'lab1'; folders = $folders; addScript = ($Machines | ForEach-Object { "Add-LabMachineDefinition -HostType HyperV -Name $_" }) -join "`n" }
        }

        """;

    /// <summary>The password of the administrator is in it, and everybody who signs in to the machine can read it.</summary>
    [Fact]
    public async Task TheAnswerFileOfTheSetup_IsRemovedFromNewMachines()
    {
        if (!OperatingSystem.IsWindows()) return;

        var output = await RunAsync(Deployed + "Add-Machines 'lab1-SRV1'");

        Assert.DoesNotContain(output, l => l.StartsWith("FAILED ", StringComparison.Ordinal));
        Assert.Equal(["CALL in lab1-DC1", "CALL in lab1-SRV1"], output.Where(l => l.Contains("Unattend.xml", StringComparison.Ordinal)).Select(l => l.Split(':')[0]));
    }

    /// <summary>For AutomatedLab, a machine has the role SQLServer2022, and the phase for it is SQLServers. A router belongs to the phase of the domains.</summary>
    [Fact]
    public async Task MachinesThatAreAdded_GetWhatTheirRolesNeed()
    {
        if (!OperatingSystem.IsWindows()) return;

        var output = await RunAsync(Deployed + """
            $global:Calls.Clear(); Add-Machines 'lab1-SRV1'; Note 'the second change'
            Add-Machines 'lab1-SQL1 -Role SQLServer2022', 'lab1-RTR1 -Role Routing', 'lab1-DC2 -Role DC'
            """);

        Assert.DoesNotContain(output, l => l.StartsWith("FAILED ", StringComparison.Ordinal));
        string[] calls = [.. output.Where(l => l.StartsWith("CALL ", StringComparison.Ordinal)).Select(l => l["CALL ".Length..])];
        var second = Array.IndexOf(calls, "the second change");
        IEnumerable<string> Phases(string[] of) => of.Where(c => c.StartsWith("Install-Lab ", StringComparison.Ordinal)).Select(c => c["Install-Lab ".Length..]);

        Assert.Equal(["NetworkSwitches", "BaseImages", "VMs"], Phases(calls[..second]));
        Assert.Equal(["NetworkSwitches", "BaseImages", "VMs", "AdTrusts, DHCP, Domains, Routing", "SQLServers"], Phases(calls[second..]));

        // Otherwise nobody can sign in with the password of the lab after six weeks. A domain controller has no account of its own.
        Assert.Contains(calls, c => c.StartsWith("in lab1-SQL1, lab1-RTR1: ", StringComparison.Ordinal) && c.Contains("PasswordExpires = $false", StringComparison.Ordinal));
    }
}
