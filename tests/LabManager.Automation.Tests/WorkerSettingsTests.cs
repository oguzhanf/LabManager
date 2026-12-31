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
            Import-JobModules -Command 'RunScript' -Parameters @{ script = '& $command' }
            "loaded before the script: $(@(Get-Module AutomatedLab).Count)"
            Import-Module AutomatedLab
            Get-UsedSettings
            """);

        Assert.Equal(["loaded before the script: 0", "none"], answers);
    }

    /// <summary>PowerShell would load it at the first command, and nobody would look first at the folder that it writes to.</summary>
    [Theory]
    [InlineData("Get-LabVM | Start-VM", 1)]
    [InlineData("Restart-Service vmms", 0)]
    public async Task AScriptThatCallsAutomatedLab_FindsItLoaded(string script, int loaded)
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Equal([$"{loaded}"], await RunAsync($$"""
            Import-JobModules -Command 'RunScript' -Parameters @{ script = '{{script}}' }
            @(Get-Module AutomatedLab).Count
            """));
    }

    /// <summary>It writes product keys while it is loaded, as administrator. A link would lead it to another file.</summary>
    [Theory]
    [InlineData("$null = New-Item -ItemType Junction -Path $store\\Stores -Target $other", "Stores' is a link to another place.")]
    [InlineData("$null = icacls $store /grant '*S-1-5-32-545:(OI)(CI)M'", "AutomatedLab', can be changed by every user of this computer.")]
    [InlineData("Set-Content $store\\Assets\\x.xml x; $null = icacls $store\\Assets\\x.xml /grant '*S-1-5-32-545:M'", @"Assets\x.xml' can be changed by every user of this computer.")]
    [InlineData("$null = icacls $store\\Assets /grant '*S-1-5-32-545:(WD)'", @"Assets\ProductKeys.xml' does not exist, and can be created by every user of this computer.")]
    [InlineData("$null = New-Item -ItemType Directory $store\\Labs\\lab2; $null = icacls $store\\Labs\\lab2 /grant '*S-1-5-32-545:(OI)(CI)M'", null)] // no job uses it
    public async Task WhenOthersCanChangeWhereAutomatedLabWrites_ItIsNotLoaded(string change, string? because)
    {
        if (!OperatingSystem.IsWindows()) return;

        var answers = await RunAsync($$"""
            $store = "$folder\AutomatedLab"; $other = "$folder\elsewhere"
            $null = New-Item -ItemType Directory $store\Assets, $other
            {{change}}
            try { Import-AutomatedLab } catch { "$_" }
            "loaded: $(@(Get-Module AutomatedLab).Count)"
            if (Test-Path $store\Stores) { if ((Get-Item $store\Stores).LinkType) { [System.IO.Directory]::Delete("$store\Stores") } }
            """);

        Assert.Equal(because is null ? "loaded: 1" : "loaded: 0", answers[^1]);
        if (because is not null) Assert.Contains(because, Assert.Single(answers[..^1]));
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
