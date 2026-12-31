namespace LabManager.Automation.Tests;

/// <summary>The settings of AutomatedLab are stored where others can change them, so the worker loads it without them.</summary>
public sealed class WorkerSettingsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("lm-settings-").FullName;
    private readonly WorkerFunctions _worker = new(); // a process for each test, because the stand-ins stay loaded in it

    public void Dispose()
    {
        _worker.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private Task<string[]> RunAsync(string script) => _worker.RunAsync(_folder, $$"""
        $folder = $env:ProgramData
        {{FakeModules.Create}}
        $env:PSModulePath = "$folder;$PSHOME\Modules"
        {{script}}
        """);

    [Fact]
    public async Task AutomatedLab_UsesNoStoredSettings_AlsoInTheProcessesItStarts()
    {
        if (!OperatingSystem.IsWindows()) return;

        var answers = await RunAsync("""
            "loaded plainly: $(Start-Job { Import-Module AutomatedLab; Get-UsedSettings } | Receive-Job -Wait -AutoRemoveJob)"
            Import-AutomatedLab
            "in the worker: $(Get-UsedSettings)"
            "in a process of AutomatedLab: $(Get-SettingsOfAJob)"
            """);

        Assert.Equal(["loaded plainly: stored", "in the worker: none", "in a process of AutomatedLab: none"], answers);
    }

    [Fact]
    public async Task AScriptThatLoadsAutomatedLabItself_UsesNoStoredSettingsEither()
    {
        if (!OperatingSystem.IsWindows()) return;

        var answers = await RunAsync("""
            Import-JobModules -Command 'RunScript' -Parameters @{ script = 'Get-Lab' }
            "loaded before the script: $(@(Get-Module AutomatedLab).Count)"
            Import-Module AutomatedLab
            Get-UsedSettings
            """);

        Assert.Equal(["loaded before the script: 0", "none"], answers);
    }

    [Fact]
    public async Task AComputerWithoutLabSources_LoadsAutomatedLab_AndEachCommandNamesTheFolder()
    {
        if (!OperatingSystem.IsWindows()) return;

        var answers = await RunAsync($$"""
            {{FakeModules.NoLabSources}}
            Import-AutomatedLab
            "loaded: $((Get-Module AutomatedLab).Version)"
            foreach ($request in @{ folders = @{ labSources = 'D:\LabSources'; machines = 'D:\Machines' } }, @{}) {
                Set-LabFolders -Parameters $request
                "used: '$(Get-PSFConfigValue -FullName AutomatedLab.LabSourcesLocation)' and '$(Get-PSFConfigValue -FullName AutomatedLab.VmPath)'"
            }
            """);

        // The app always names both. A request without them is not refused, and the folder for machines then stays.
        Assert.Equal(["loaded: 5.61.0", @"used: 'D:\LabSources' and 'D:\Machines'", @"used: '' and 'D:\Machines'"], answers);
    }

    /// <summary>AutomatedLab tests a deployment with empty lists for roles that the lab does not have. Pester 6 refuses these by itself.</summary>
    [Theory]
    [InlineData("FailOnNullOrEmptyForEach = $true", """{"FailOnNullOrEmptyForEach":false}""")]
    [InlineData("", "{}")] // Pester 5 has no such setting
    public async Task TheTestsOfAutomatedLab_MayHaveEmptyLists(string setting, string used)
    {
        if (!OperatingSystem.IsWindows()) return;

        var answers = await RunAsync($$"""
            foreach ($name in 'Pester', 'AutomatedLabTest') { $null = New-Item -ItemType Directory -Force "$folder\$name" }
            Set-Content "$folder\Pester\Pester.psm1" 'function Invoke-Pester { param($Configuration) ConvertTo-Json $Configuration.Run -Compress }'
            Set-Content "$folder\AutomatedLabTest\AutomatedLabTest.psm1" 'function Invoke-LabPester { Invoke-Pester -Configuration ([pscustomobject]@{ Run = [pscustomobject]@{ {{setting}} } }) }'
            Set-Content "$folder\AutomatedLab\AutomatedLab.psd1" "@{ ModuleVersion = '5.61.0'; RequiredModules = 'AutomatedLabCore', 'PSFramework', 'AutomatedLab.Recipe', 'AutomatedLabTest', 'Pester' }"
            Import-AutomatedLab
            Invoke-LabPester
            """);

        Assert.Equal(used, Assert.Single(answers));
    }

    [Fact]
    public async Task AnAutomatedLabThatCannotBeLoaded_SaysWhereAndWhy()
    {
        if (!OperatingSystem.IsWindows()) return;

        var answers = await RunAsync("""
            Set-Content "$folder\AutomatedLab.Recipe\AutomatedLab.Recipe.psm1" 'throw "A file is missing."'
            try { Import-AutomatedLab } catch { "$_" }
            """);

        Assert.Matches(@"^AutomatedLab could not be loaded\. It stopped at .*AutomatedLab\.Recipe\.psm1: line 1\. A file is missing\.$", Assert.Single(answers));
    }

    [Fact]
    public async Task AVersionThatCannotLeaveThemOut_IsNotLoaded()
    {
        if (!OperatingSystem.IsWindows()) return;

        var answers = await RunAsync("""
            Remove-Item "$folder\PSFramework\1.2.3\bin\PSFramework.dll"
            try { Import-AutomatedLab } catch { "$_" }
            "loaded: $(@(Get-Module AutomatedLab).Count)"
            """);

        Assert.StartsWith("AutomatedLab was not loaded, because PSFramework 1.2.3 would use settings that others can change", answers[0]);
        Assert.Equal("loaded: 0", answers[^1]);
    }
}
