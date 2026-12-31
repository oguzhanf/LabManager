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

    public void Dispose()
    {
        // A folder with a junction in it cannot be deleted at once.
        foreach (var link in Directory.EnumerateDirectories(_programData, "*", SearchOption.AllDirectories).Where(d => new DirectoryInfo(d).LinkTarget is not null).ToList()) Directory.Delete(link);
        Directory.Delete(_programData, recursive: true);
    }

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

    /// <summary>Gives every user rights on a file, or on a folder and what is in it.</summary>
    [SupportedOSPlatform("windows")]
    private void Allow(string path, FileSystemRights rights, bool onlyHere = false)
    {
        var full = Path.Combine(_programData, path);
        FileSystemAccessRule Rule(InheritanceFlags passedOn) => new(new SecurityIdentifier(Users), rights, onlyHere ? InheritanceFlags.None : passedOn, PropagationFlags.None, AccessControlType.Allow);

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
                    foreach ($drive in $true, $false) { foreach ($missing in $true, $false) { "$kind above $drive $missing $item $((Get-OthersWhoCanReplace -Sddl $item -Kind $kind -Drive:$drive -Missing:$missing) -join ' ')" } }
                }
            }
            """);

        var expected = new List<string>();
        foreach (var kind in Enum.GetValues<LabFolderKind>())
        {
            var rules = new FolderRules(kind, account);
            expected.Add($"{kind} {rules.NewFolder}");
            foreach (var item in rights)
            {
                foreach (var directory in new[] { true, false })
                    expected.Add($"{kind} {directory} {item} {string.Join(' ', rules.OthersWhoCanChange(new RawSecurityDescriptor(item), directory))}".Trim());
                foreach (var drive in new[] { true, false })
                    foreach (var missing in new[] { true, false })
                        expected.Add($"{kind} above {drive} {missing} {item} {string.Join(' ', rules.OthersWhoCanReplace(new RawSecurityDescriptor(item), drive, missing))}".Trim());
            }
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
                     (@"AutomatedLab\Assets", LabFolderKind.Definitions), (@"AutomatedLab\Stores", LabFolderKind.Definitions),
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

    /// <summary>Whoever can rename a folder above can put another one in its place while the job runs.</summary>
    [Theory]
    [InlineData("labSources", "So '", "'Lab sources', to see what can be done")]
    [InlineData("machines", "So no machine is created in '", "'Machine folder', to see what can be done")]
    public async Task AFolderBelowOneThatEverybodyCanRename_StopsANewLab(string folder, string because, string help)
    {
        if (!OperatingSystem.IsWindows()) return;

        Write(@"LabSources\Tools\WinSAT.exe");
        Write(@"Shared\Labs\labSources\Tools\WinSAT.exe");
        Allow("Shared", FileSystemRights.Delete, onlyHere: true);

        var output = await RunAsync(Deploy + $$"""
            $folders.{{folder}} = "$env:ProgramData\Shared\Labs\{{folder}}"
            Invoke-Job 'DeployLab' $deploy
            """);

        var end = Assert.Single(output, l => l.StartsWith("FAILED ", StringComparison.Ordinal));
        Assert.StartsWith($"FAILED '{Path.Combine(_programData, "Shared")}' can be renamed by every user of this computer", end);
        Assert.Contains(because, end);
        Assert.Contains(help, end);
        Assert.DoesNotContain(output, l => l.StartsWith("CALL Install-Lab", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(_programData, "Shared", "Labs", "machines")));
    }

    /// <summary>AutomatedLab puts the disks of a machine into this folder when it is there, and they get its rights.</summary>
    [Fact]
    public async Task AFolderThatIsThereForANewMachine_StopsTheLab_WhenEverybodyCanChangeIt()
    {
        if (!OperatingSystem.IsWindows()) return;

        Write(@"LabSources\Tools\WinSAT.exe");
        Directory.CreateDirectory(Path.Combine(_programData, "Machines", "lab1-DC1"));
        Allow(@"Machines\lab1-DC1", FileSystemRights.Modify);

        var output = await RunAsync(Deploy + """
            function global:Get-VM { }
            Invoke-Job 'DeployLab' $deploy
            function global:Get-VM { [pscustomobject]@{ Name = 'lab1-DC1' } }
            Assert-MachineFolder -Path $folders.machines -Machines 'lab1-DC1'; 'the machine exists, so its folder is not used'
            """);

        Assert.StartsWith("FAILED The folder for the new machine 'lab1-DC1' is there already.", Assert.Single(output, l => l.StartsWith("FAILED ", StringComparison.Ordinal)));
        Assert.DoesNotContain(output, l => l.StartsWith("CALL Install-Lab", StringComparison.Ordinal));
        Assert.Contains("the machine exists, so its folder is not used", output);
    }

    /// <summary>With the rights of Windows, everybody may add something to the lab store, also while a job runs.</summary>
    [Theory]
    [InlineData("$deploy.script += \"`nOpen-Lab\"", false)] // the folder, before AutomatedLab writes passwords into it
    [InlineData("$export = ${function:Export-LabDefinition}; function global:Export-LabDefinition { param([switch]$Force, [switch]$ExportDefaultUnattendedXml) & $export; Open-Lab }", true)]
    public async Task WhatSomebodyPutsInPlaceDuringADeployment_IsNotUsed(string meanwhile, bool isExported)
    {
        if (!OperatingSystem.IsWindows()) return;

        Write(@"LabSources\Tools\WinSAT.exe");
        var output = await RunAsync(Deploy + $$"""
            function global:Open-Lab {
                $lab = New-Item -ItemType Directory -Force "$env:ProgramData\AutomatedLab\Labs\lab1"
                $rights = $lab.GetAccessControl()
                $rights.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier '{{Users}}'), 'Modify', 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
                $lab.SetAccessControl($rights)
            }
            {{meanwhile}}
            Invoke-Job 'DeployLab' $deploy
            """);

        var end = Assert.Single(output, l => l.StartsWith("FAILED ", StringComparison.Ordinal));
        Assert.StartsWith("FAILED The lab 'lab1' is not used, because somebody besides administrators can change what it does.", end);
        Assert.DoesNotContain("Nothing was changed", end);
        Assert.Equal(isExported, output.Contains("CALL Export-LabDefinition"));
        Assert.DoesNotContain(output, l => l.StartsWith("CALL Install-Lab", StringComparison.Ordinal));
    }

    /// <summary>
    /// A definition keeps full paths. So a lab can use another LabSources folder than the one in Settings, and AutomatedLab
    /// runs the scripts of custom roles from there on this computer.
    /// </summary>
    [Theory]
    [InlineData(@"Other\LabSources\CustomRoles\Demo\HostStart.ps1", FileSystemRights.Write, "can be changed by every user")]
    [InlineData(@"Other\LabSources\ISOs\server.iso", FileSystemRights.Write, "can be changed by every user")]
    [InlineData("Other", FileSystemRights.Delete, "can be renamed by every user")]
    [InlineData(@"Other\LabSources\CustomRoles", FileSystemRights.CreateDirectories, "Demo' does not exist, and can be created by every user", @"Other\LabSources\CustomRoles\Demo")]
    public async Task ALabWithScriptsFromAnotherFolder_IsOnlyInstalled_WhenNobodyElseCanChangeThem(string open, FileSystemRights rights, string because, string? gone = null)
    {
        if (!OperatingSystem.IsWindows()) return;

        Write(@"LabSources\Tools\WinSAT.exe");
        Write(@"Other\LabSources\CustomRoles\Demo\HostStart.ps1");
        Write(@"Other\LabSources\ISOs\server.iso");
        var other = Path.Combine(_programData, "Other", "LabSources");
        Write(@"AutomatedLab\Labs\lab1\Lab.xml", $@"<Lab><Sources><ISOs><IsoImage><Path>{other}\ISOs\old.iso</Path></IsoImage></ISOs></Sources></Lab>"); // an ISO that is gone stops nothing
        Write(@"AutomatedLab\Labs\lab1\Machines.xml", $"""
            <Machines><Machine>
              <Name>lab1-WEB1</Name>
              <OperatingSystem><IsoPath>{other}\ISOs\server.iso</IsoPath></OperatingSystem>
              <PostInstallation><DependencyFolder Path="{other}/CustomRoles/Demo" /><IsCustomRole>true</IsCustomRole></PostInstallation>
            </Machine></Machines>
            """);

        const string request = """
            $request = @{
                labName = 'lab1'; phases = @('PostInstallations'); addScript = "Add-LabMachineDefinition -Name 'lab1-WEB2'"
                folders = [pscustomobject]@{ labSources = "$env:ProgramData\LabSources"; machines = "$env:ProgramData\Machines" }
            }

            """;
        var output = await RunAsync(request + "Invoke-Job 'InstallLab' $request");
        Assert.Contains(output, l => l.StartsWith("DONE ", StringComparison.Ordinal));
        Assert.Contains("CALL Install-Lab PostInstallations", output);

        if (gone is not null) Directory.Delete(Path.Combine(_programData, gone), recursive: true);
        Allow(open, rights, onlyHere: true);

        output = await RunAsync(request + "foreach ($command in 'InstallLab', 'ModifyLab', 'InstallAzureLab', 'ModifyAzureLab') { Invoke-Job $command $request }");
        var ends = output.Where(l => l.StartsWith("FAILED ", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, ends.Count);
        Assert.All(ends, end =>
        {
            Assert.StartsWith("FAILED The lab 'lab1' uses '", end);
            Assert.Contains(because, end);
        });
        Assert.DoesNotContain(output, l => l.StartsWith("CALL Install-Lab", StringComparison.Ordinal) || l.StartsWith("CALL connect", StringComparison.Ordinal));
    }

    /// <summary>Nobody can tell from here who may change a file on a server. That only matters for what runs on this computer.</summary>
    [Fact]
    public async Task WhatIsOnAnotherComputer_OnlyStopsALab_WhenItRunsHere()
    {
        if (!OperatingSystem.IsWindows()) return;

        const string iso = @"<OperatingSystem><IsoPath>\\nas\isos\server.iso</IsoPath></OperatingSystem>";
        const string role = @"<PostInstallation><DependencyFolder Path=""\\nas\roles\Demo"" /></PostInstallation>";
        const string azure = @"<PostInstallation><DependencyFolder Path=""\\automatedlabsourcesabcde.file.core.windows.net\labsources\CustomRoles\Demo"" /></PostInstallation>";

        async Task<string[]> CheckAsync(string content)
        {
            Write(@"AutomatedLab\Labs\lab1\Machines.xml", $"<Machines><Machine>{content}</Machine></Machines>");
            return await RunAsync("try { Assert-NamedSources -LabName 'lab1'; 'fine' } catch { \"$_\" }");
        }

        Assert.Equal(["fine"], await CheckAsync(azure)); // a storage account of the user
        var warned = await CheckAsync(iso);
        Assert.Contains("is on another computer", warned[0]);
        Assert.Equal("fine", warned[1]);
        Assert.StartsWith(@"The lab 'lab1' uses '\\nas\roles\Demo'", Assert.Single(await CheckAsync(role)));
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
            foreach ($command in $script:LongCommands | Where-Object { $_ -ne 'RunScript' }) { Invoke-Job $command @{ labName = 'lab1' } }
            """);

        Assert.Equal(16, output.Length); // and none of them called AutomatedLab
        Assert.All(output, line =>
        {
            Assert.StartsWith("FAILED The lab 'lab1' is not used", line);
            Assert.Contains($@"\lab1\{file}' can be changed by every user of this computer", line);
        });
    }

    /// <summary>AutomatedLab would work with the machines of the original, and the app shows those of the copy.</summary>
    [Fact]
    public async Task ACopyOfALab_IsNotUsed_BecauseItNamesTheFilesOfTheOriginal()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "lab1-DC1");
        foreach (var name in new[] { "lab1", "copy" })
            Write($@"AutomatedLab\Labs\{name}\Lab.xml", $"""<Lab><MachineDefinitionFiles><MachineDefinitionFile Path="{_programData}/AutomatedLab/Labs/lab1/Machines.xml" /></MachineDefinitionFiles></Lab>""");

        var output = await RunAsync("Invoke-Job 'StartLab' @{ labName = 'copy' }; Invoke-Job 'StartLab' @{ labName = 'lab1' }");

        Assert.StartsWith("FAILED The lab 'copy' is not used, because its definition names '", output[0]);
        Assert.Contains("which is not in its own folder", output[0]);
        Assert.Contains(output, l => l.StartsWith("DONE ", StringComparison.Ordinal) && l.Contains("lab1", StringComparison.Ordinal));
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

    /// <summary>The other programs of the user run without administrator rights, so they must not decide what a job does.</summary>
    [Fact]
    public async Task WhatOnlyTheSameUserCanChange_StopsAJob()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "lab1-DC1");
        Write(@"LabSources\Tools\WinSAT.exe");
        Write(@"Machines\BASE_Server.vhdx");

        var output = await RunAsync("""
            $script:Administrators = @($script:Administrators | Where-Object { $_ -ne $testAccount })
            Set-LabFolders @{ folders = [pscustomobject]@{ labSources = "$env:ProgramData\LabSources"; machines = "$env:ProgramData\Machines" } }
            foreach ($check in { Find-ProblemInFolder -Path $script:Folders.labSources -Kind 'Sources' }, { Assert-LabSources }, { Assert-MachineFolder -Path $script:Folders.machines },
                { Assert-TrustedLab -LabName 'lab1' }, { Find-ProblemAt -Path "$env:ProgramData\new.ps1" -Kind 'Sources' }) {
                try { & $check } catch { "$_" }
            }
            """);

        string[] answers = [.. output.Where(l => !l.StartsWith("CALL ", StringComparison.Ordinal))];
        Assert.Equal(5, answers.Length);
        Assert.StartsWith($"'{Path.Combine(_programData, "LabSources")}' can be changed by programs that you run without administrator rights.", answers[0]);
        Assert.All(answers[1..3], answer => Assert.StartsWith($"'{_programData}' can be renamed by programs that you run", answer));
        Assert.StartsWith("The folder with the labs, '", answers[3]);
        Assert.Contains("can be created by programs that you run", answers[4]);
    }

    /// <summary>Windows itself has such links, and LinkType is empty for them, as for a file that is no link.</summary>
    [Fact]
    public async Task ALinkThatCannotBeRead_IsNoFolder()
    {
        if (!OperatingSystem.IsWindows()) return;

        Write(@"elsewhere\x.txt");
        Write(@"LabSources\Tools\WinSAT.exe");

        var output = await RunAsync("""
            $link = "$env:ProgramData\LabSources\ISOs"
            $null = New-Item -ItemType Junction -Path $link -Target "$env:ProgramData\elsewhere"
            Find-ProblemInFolder -Path "$env:ProgramData\LabSources" -Kind 'Sources'
            $null = icacls $link /deny '*S-1-1-0:(RD)' /l
            try { Find-ProblemInFolder -Path "$env:ProgramData\LabSources" -Kind 'Sources' } finally { [System.IO.Directory]::Delete($link) }
            """);

        Assert.Equal(2, output.Length);
        Assert.EndsWith(@"\LabSources\ISOs' is a link to another place.", output[0]);
        Assert.Contains(@"\LabSources\ISOs' cannot be checked (", output[1]);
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

    /// <summary>Everybody can add such a folder to a lab store with the rights of Windows.</summary>
    [Fact]
    public async Task ALabThatNobodyMayLookAt_DoesNotStopTheRemovalOfAnother()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteLab("lab1", "lab1-DC1");
        var closed = Directory.CreateDirectory(Path.Combine(_programData, "AutomatedLab", "Labs", "closed"));
        var rights = new DirectorySecurity();
        rights.SetSecurityDescriptorSddlForm("D:P(A;;0x100080;;;OW)", AccessControlSections.Access); // not even its owner may read the rights
        closed.SetAccessControl(rights);

        try
        {
            var output = await RunAsync("Assert-LabCanBeRemoved -LabName 'lab1'; 'can be removed'; Find-ProblemInFolder -Path (Get-LabStorePath 'closed') -Kind 'Definitions'");

            Assert.Contains("is ignored", output[0]);
            Assert.Equal("can be removed", output[1]);
            Assert.Contains(@"\closed' cannot be checked (", output[2]);
        }
        finally { closed.Delete(); } // Dispose could not look into it
    }

    [Fact]
    public async Task AFileThatIsGoneSince_IsNoProblem()
    {
        if (!OperatingSystem.IsWindows()) return;

        Write(@"LabSources\download.tmp");
        var output = await RunAsync("""
            $file = Get-Item "$env:ProgramData\LabSources\download.tmp"; Remove-Item $file.FullName
            "problem: $(Find-FolderProblem -Item $file -Kind 'Sources')"
            """);

        Assert.Equal("problem:", Assert.Single(output));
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

    /// <summary>
    /// AutomatedLab deletes these folders by their path, as administrator. Whoever can change one could put a link to other
    /// files in its place.
    /// </summary>
    [Theory]
    [InlineData(@"Machines\lab1-DC1", FileSystemRights.Modify, "can be changed by every user")]
    [InlineData(@"Machines\lab1-DC1\lab1-DC1.vhdx", FileSystemRights.Write, "can be changed by every user")]
    [InlineData("Machines", FileSystemRights.DeleteSubdirectoriesAndFiles, "can be renamed by every user")]
    [InlineData(@"Machines\Disks", FileSystemRights.Modify, "can be changed by every user", true)] // for additional disks, which only go with the lab
    public async Task WhatOthersCanChange_IsNotDeletedWithAMachineOrALab(string open, FileSystemRights rights, string because, bool onlyWithLab = false)
    {
        if (!OperatingSystem.IsWindows()) return;

        var disk = Write(@"Machines\lab1-DC1\lab1-DC1.vhdx");
        Write(@"Machines\Disks\data.vhdx");
        WriteLab("lab1", "lab1-DC1");
        Write(@"AutomatedLab\Labs\lab1\Lab.xml", $"""<Lab><Target Path="{_programData}\Machines" /></Lab>""");
        Allow(open, rights, onlyHere: true);

        var output = await RunAsync($$"""
            function global:Get-VM { [CmdletBinding()] param($Name) [pscustomobject]@{ Name = 'lab1-DC1' } }
            function global:Get-VMHardDiskDrive { param($VM) [pscustomobject]@{ Path = '{{disk}}' } }
            function global:Remove-Lab { [CmdletBinding(SupportsShouldProcess)] param($Name) Note "remove $Name" }
            function global:Remove-LabVM { [CmdletBinding()] param($ComputerName) Note "remove $ComputerName" }
            $null = $global:Machines.Add([pscustomobject]@{ Name = 'lab1-DC1'; ResourceName = 'lab1-DC1'; Roles = @() })
            Invoke-Job 'RemoveLab' @{ labName = 'lab1' }
            Invoke-Job 'ModifyLab' @{ labName = 'lab1'; removeMachines = @('lab1-DC1') }
            """);

        var ends = output.Where(l => l.StartsWith("FAILED Refusing to remove '", StringComparison.Ordinal)).ToList();
        Assert.Equal(onlyWithLab ? 1 : 2, ends.Count);
        Assert.All(ends, end =>
        {
            Assert.Contains($"'{Path.Combine(_programData, open)}' {because}", end);
            Assert.Contains("'Machine folder', to protect the folder", end);
        });
        Assert.DoesNotContain("CALL remove lab1", output);
        Assert.Equal(onlyWithLab, output.Contains("CALL remove lab1-DC1"));
    }

    [Fact]
    public async Task ALabInFoldersThatOnlyAdministratorsCanChange_IsRemoved()
    {
        if (!OperatingSystem.IsWindows()) return;

        var disk = Write(@"Machines\lab1-DC1\lab1-DC1.vhdx");
        WriteLab("lab1", "lab1-DC1");
        Write(@"AutomatedLab\Labs\lab1\Lab.xml", $"""<Lab><Target Path="{_programData}/Machines" /></Lab>""");

        var output = await RunAsync($$"""
            function global:Get-VM { [CmdletBinding()] param($Name) [pscustomobject]@{ Name = 'lab1-DC1' } }
            function global:Get-VMHardDiskDrive { param($VM) [pscustomobject]@{ Path = '{{disk}}' } }
            function global:Remove-Lab {
                [CmdletBinding(SupportsShouldProcess)] param($Name)
                if (-not $global:Definition) { [System.Collections.Generic.List[object]]::new().AddRange($null) } # the real one does this as well
                Note "remove $Name"
            }
            Invoke-Job 'RemoveLab' @{ labName = 'lab1' }
            """);

        Assert.Contains("CALL remove lab1", output);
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
