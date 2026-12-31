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
            foreach ($folder in 'D:\LabSources', '') {
                Set-LabFolders -Parameters @{ folders = @{ labSources = $folder; machines = '' } }
                "used: '$(Get-PSFConfigValue -FullName AutomatedLab.LabSourcesLocation)'"
            }
            """);

        Assert.Equal(["loaded: 5.61.0", @"used: 'D:\LabSources'", "used: ''"], answers);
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
