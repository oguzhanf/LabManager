using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using LabManager.Core.Folders;

namespace LabManager.Automation.Tests;

/// <summary>
/// A job runs as administrator, so it only uses folders that nobody else can change. The folders of a test belong to
/// whoever runs it, and that account stands in for Administrators.
/// </summary>
public sealed class WorkerFolderTests : IClassFixture<WorkerFunctions>, IDisposable
{
    private const string Users = "S-1-5-32-545";

    /// <summary>A deployment to Hyper-V, with the folders that the app names in every request.</summary>
    private const string Deploy = """
        $folders = [pscustomobject]@{ labSources = "$env:ProgramData\LabSources"; machines = "$env:ProgramData\Machines" }
        $deploy = @{
            labName = 'lab1'; installationPassword = 'Example-Passw0rd'; folders = $folders
            script = "New-LabDefinition -Name 'lab1' -DefaultVirtualizationEngine HyperV`nAdd-LabMachineDefinition -Name 'lab1-DC1' -HostType HyperV"
        }

        """;

    private readonly WorkerFunctions _worker;
    private readonly string _programData = Path.Combine(Path.GetTempPath(), "labfolders-" + Guid.NewGuid().ToString("N"));

    public WorkerFolderTests(WorkerFunctions worker)
    {
        _worker = worker;
        Directory.CreateDirectory(_programData);
    }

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

    private string Write(string path, string text = "x")
    {
        var full = Path.Combine(_programData, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private void WriteLab(string name, string machine) =>
        Write($@"AutomatedLab\Labs\{name}\Machines.xml", $"<Machines><Machine><Name>{machine}</Name></Machine></Machines>");

    [SupportedOSPlatform("windows")]
    private void Allow(string path, FileSystemRights rights)
    {
        var full = Path.Combine(_programData, path);
        FileSystemAccessRule Rule(InheritanceFlags passedOn) => new(new SecurityIdentifier(Users), rights, passedOn, PropagationFlags.None, AccessControlType.Allow);

        if (File.Exists(full))
        {
            var file = new FileInfo(full);
            var security = file.GetAccessControl();
            security.AddAccessRule(Rule(InheritanceFlags.None));
            file.SetAccessControl(security);
        }
        else
        {
            var folder = new DirectoryInfo(full);
            var security = folder.GetAccessControl();
            security.AddAccessRule(Rule(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit));
            folder.SetAccessControl(security);
        }
    }

    /// <summary>Otherwise a job could refuse a folder that the app shows as protected, and nobody would know what to do.</summary>
    [Fact]
    public async Task TheJobsAndTheApp_JudgeRightsTheSameWay()
    {
        if (!OperatingSystem.IsWindows()) return;

        const string full = "(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
        string[] rights =
        [
            $"O:BAG:BAD:P{full}", $"O:SYG:SYD:{full}", "O:BAG:BAD:P", "O:BAG:BAD:NO_ACCESS_CONTROL",
            $"O:S-1-5-21-1-2-3-1001G:BAD:P{full}", // belongs to a person
            $"O:BAG:BAD:P{full}(A;OICI;0x1200a9;;;BU)", // everybody may read
            $"O:BAG:BAD:P{full}(A;OICI;0x1301bf;;;AU)(A;;FA;;;S-1-5-21-1-2-3-1001)", // everybody may change it, and a person
            $"O:BAG:BAD:P{full}(A;CI;DCLCRPCR;;;BU)", // everybody may add something
            $"O:BAG:BAD:P{full}(A;OICIIO;GA;;;CO)", // whoever makes a new item
            $"O:BAG:BAD:P{full}(A;OICIIO;SDGXGWGR;;;AU)", // only passed on
            $"O:BAG:BAD:P{full}(D;OICI;FA;;;AU)", // refused, not allowed
            $"O:BAG:BAD:P{full}(A;;FA;;;S-1-5-83-1-1-2-3-4)(A;;FA;;;S-1-5-32-578)(A;;FA;;;S-1-15-2-1)", // Hyper-V, and an app in a sandbox
        ];

        var account = WindowsIdentity.GetCurrent().User!.Value;
        var answers = await _worker.RunAsync(_programData, $$"""
            foreach ($kind in 'Definitions', 'Sources', 'Machines') {
                "$kind $($script:FolderRights[$kind])"
                foreach ($item in {{string.Join(", ", rights.Select(r => $"'{r}'"))}}) {
                    foreach ($directory in $true, $false) { "$kind $directory $item $((Get-OthersWhoCanChange -Sddl $item -Kind $kind -Directory:$directory) -join ' ')" }
                }
            }
            """);

        var expected = new List<string>();
        foreach (var kind in Enum.GetValues<LabFolderKind>())
        {
            var rules = new FolderRules(kind, account);
            expected.Add($"{kind} {rules.NewFolder}");
            foreach (var item in rights)
                foreach (var directory in new[] { true, false })
                    expected.Add($"{kind} {directory} {item} {string.Join(' ', rules.OthersWhoCanChange(new RawSecurityDescriptor(item), directory))}".Trim());
        }

        Assert.Equal(expected, answers);
        Assert.Contains(answers, a => a.EndsWith(" S-1-5-11 S-1-5-21-1-2-3-1001", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANewLab_GetsFoldersThatOnlyAdministratorsCanChange()
    {
        if (!OperatingSystem.IsWindows()) return;

        Write(@"LabSources\Tools\WinSAT.exe");
        var output = await RunAsync(Deploy + "Invoke-Job 'DeployLab' $deploy");

        Assert.Contains(output, l => l.StartsWith("DONE ", StringComparison.Ordinal));
        Assert.Contains($"CALL setting VmPath = {Path.Combine(_programData, "Machines")}", output);
        Assert.Contains("CALL Install-Lab VMs", output);

        foreach (var (folder, kind) in new[]
                 {
                     ("AutomatedLab", LabFolderKind.Definitions), (@"AutomatedLab\Labs", LabFolderKind.Definitions),
                     (@"AutomatedLab\Labs\lab1", LabFolderKind.Definitions), ("Machines", LabFolderKind.Machines),
                 })
        {
            var rights = new RawSecurityDescriptor(new DirectoryInfo(Path.Combine(_programData, folder)).GetAccessControl().GetSecurityDescriptorBinaryForm(), 0);
            var rules = new FolderRules(kind, WindowsIdentity.GetCurrent().User!.Value);

            Assert.True(rights.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected), folder);
            Assert.Empty(rules.OthersWhoCanChange(rights, isDirectory: true));
            Assert.Empty(rules.OthersWhoCanLook(rights));
        }
    }

    [Theory]
    [InlineData("LabSources", "'Lab sources', to protect the folder")]
    [InlineData(@"LabSources\Tools\WinSAT.exe", "'Lab sources', to protect the folder")]
    [InlineData("Machines", "'Machine folder', to protect the folder")]
    [InlineData(@"Machines\BASE_Server.vhdx", "'Machine folder', to protect the folder")]
    [InlineData("AutomatedLab", "so no job uses these labs")]
    public async Task AFolderThatEverybodyCanChange_StopsANewLab(string open, string because)
    {
        if (!OperatingSystem.IsWindows()) return;

        Write(@"LabSources\Tools\WinSAT.exe");
        Write(@"Machines\BASE_Server.vhdx");
        Directory.CreateDirectory(Path.Combine(_programData, "AutomatedLab", "Labs"));
        Allow(open, FileSystemRights.Modify);

        var output = await RunAsync(Deploy + "Invoke-Job 'DeployLab' $deploy");

        var end = Assert.Single(output, l => l.StartsWith("FAILED ", StringComparison.Ordinal));
        Assert.Contains($"{open}' can be changed by every user of this computer", end.Replace("', can be", "' can be"));
        Assert.Contains(because, end);
        Assert.DoesNotContain(output, l => l.StartsWith("CALL Install-Lab", StringComparison.Ordinal) || l == "CALL Export-LabDefinition");
        Assert.False(Directory.Exists(Path.Combine(_programData, "AutomatedLab", "Labs", "lab1")));
    }

    [Fact]
    public async Task WithoutLabSources_NothingIsDeployed_AndAutomatedLabDownloadsNothing()
    {
        if (!OperatingSystem.IsWindows()) return;

        var output = await RunAsync(Deploy + "Invoke-Job 'DeployLab' $deploy; $folders.labSources = $null; Invoke-Job 'DeployLab' $deploy");

        Assert.Equal(2, output.Count(l => l.StartsWith("FAILED There is no LabSources folder", StringComparison.Ordinal)));
        Assert.DoesNotContain("CALL New-LabDefinition lab1", output);
    }

    /// <summary>AutomatedLab reads more than the files that the app knows. A certificate says what is removed with the lab.</summary>
    [Theory]
    [InlineData("Lab.xml")]
    [InlineData(@"Certificates\x.cer")]
    public async Task ALabThatEverybodyCanChange_IsUsedByNoJob(string file)
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "lab1-DC1");
        Write($@"AutomatedLab\Labs\lab1\{file}", "<Lab />");
        Allow($@"AutomatedLab\Labs\lab1\{file}", FileSystemRights.Write);

        var output = await RunAsync("""
            foreach ($command in $script:LongCommands | Where-Object { $_ -notin 'RunScript', 'UpdateAutomatedLab' }) { Invoke-Job $command @{ labName = 'lab1' } }
            """);

        Assert.Equal(16, output.Length); // and none of them called AutomatedLab
        Assert.All(output, line =>
        {
            Assert.StartsWith("FAILED The lab 'lab1' is not used", line);
            Assert.Contains($@"\lab1\{file}' can be changed by every user of this computer", line);
        });
    }

    /// <summary>These are the rights that a lab store gets from Windows. Nobody can change a lab with them.</summary>
    [Fact]
    public async Task ALabInAFolderWhereEverybodyMayAddSomething_StillWorks()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "lab1-DC1");
        var folder = new DirectoryInfo(Path.Combine(_programData, "AutomatedLab"));
        var security = folder.GetAccessControl();
        security.AddAccessRule(new(new SecurityIdentifier(Users), FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes,
            InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
        Allow("AutomatedLab", FileSystemRights.ReadAndExecute);

        var output = await RunAsync("Invoke-Job 'StartLab' @{ labName = 'lab1' }");

        Assert.Contains(output, l => l.StartsWith("DONE ", StringComparison.Ordinal));
        Assert.Contains(output, l => l.StartsWith("CALL Start-LabVM", StringComparison.Ordinal));
    }

    /// <summary>Windows does not keep the programs of one user apart. Capabilities shows it, and a job goes on.</summary>
    [Fact]
    public async Task WhatOnlyTheSameUserCanChange_StopsAJobOnlyInADefinition()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "lab1-DC1");
        Write(@"LabSources\Tools\WinSAT.exe");
        Write(@"Machines\BASE_Server.vhdx");

        var output = await RunAsync("""
            $script:Administrators = @($script:Administrators | Where-Object { $_ -ne $testAccount })
            Set-LabFolders @{ folders = [pscustomobject]@{ labSources = "$env:ProgramData\LabSources"; machines = "$env:ProgramData\Machines" } }
            Assert-LabSources; 'LabSources is used'
            Assert-MachineFolder -Path $script:Folders.machines; 'the machine folder is used'
            try { Assert-TrustedLab -LabName 'lab1' } catch { "$_" }
            """);

        string[] answers = [.. output.Where(l => !l.StartsWith("CALL ", StringComparison.Ordinal))];
        Assert.Equal(["LabSources is used", "the machine folder is used"], answers[..2]);
        Assert.StartsWith("The lab 'lab1' is not used, because somebody besides administrators can change what it does.", answers[2]);
    }

    [Fact]
    public async Task ALink_IsNotFollowed()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "lab1-DC1");
        Write(@"elsewhere\x.txt");

        var output = await RunAsync("""
            $null = New-Item -ItemType Junction -Path "$env:ProgramData\AutomatedLab\Labs\lab1\Certificates" -Target "$env:ProgramData\elsewhere"
            Invoke-Job 'StartLab' @{ labName = 'lab1' }
            """);

        Assert.Contains(@"\lab1\Certificates' is a link to another place", Assert.Single(output));
    }

    [Fact]
    public async Task ALabOfSomebodyElse_DoesNotStopTheRemovalOfAnother()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "lab1-DC1");
        WriteLab("copy", "lab1-DC1");
        const string script = """
            try { Assert-LabCanBeRemoved -LabName 'lab1'; 'can be removed' } catch { "$_" }
            """;

        Assert.StartsWith("Refusing to remove 'lab1'", Assert.Single(await RunAsync(script)));
        Allow(@"AutomatedLab\Labs\copy\Machines.xml", FileSystemRights.Write);

        var output = await RunAsync(script);
        Assert.Equal("can be removed", output[^1]);
        Assert.Contains("is ignored", output[0]); // the log says why
    }

    /// <summary>AutomatedLab deletes the whole folder that holds the first disk of a machine.</summary>
    [Fact]
    public async Task AMachineWithoutAFolderOfItsOwn_StopsTheRemovalOfItsLab()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "lab1-DC1");
        var output = await RunAsync("""
            function global:Get-VM { [CmdletBinding()] param($Name) [pscustomobject]@{ Name = $Name } }
            function global:Get-VMHardDiskDrive { param($VM) [pscustomobject]@{ Path = "D:\Disks\$($VM.Name).vhdx" } }
            Invoke-Job 'RemoveLab' @{ labName = 'lab1' }
            """);

        Assert.StartsWith(@"FAILED Refusing to remove 'lab1-DC1': its disk is in 'D:\Disks'", Assert.Single(output, l => l.StartsWith("FAILED ", StringComparison.Ordinal)));
        Assert.True(Directory.Exists(Path.Combine(_programData, "AutomatedLab", "Labs", "lab1")));
    }

    [Fact]
    public async Task ALabWithAPartOnVMware_IsNotLoaded()
    {
        if (!OperatingSystem.IsWindows()) return;

        Write(@"AutomatedLab\Labs\lab1\Lab.xml", "<Lab><VMWareSettings /></Lab>");
        var output = await RunAsync("Invoke-Job 'StartLab' @{ labName = 'lab1' }; Invoke-Job 'InstallAzureLab' @{ labName = 'lab1' }");

        Assert.Equal(2, output.Length);
        Assert.All(output, line => Assert.Contains("has a part on VMware", line));
    }
}
