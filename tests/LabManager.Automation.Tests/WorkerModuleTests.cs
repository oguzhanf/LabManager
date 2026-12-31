using LabManager.Core.PowerShell;

namespace LabManager.Automation.Tests;

/// <summary>
/// AutomatedLab gets modules on this computer for some roles. The calls here are its own. They come from a module, and what
/// answers them are functions of a script, as in the worker.
/// </summary>
public sealed class WorkerModuleTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("lm-commands-").FullName;
    private readonly WorkerFunctions _worker = new();

    public void Dispose()
    {
        _worker.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    /// <param name="answer">What the app answers.</param>
    /// <returns>The output with the log of the job at its end, and how the app was started.</returns>
    private async Task<(string[] Output, string[] Asked)> RunAsync(
        string commands, string answer = """{"source":"https://modules.contoso.com/nuget","modules":[{"name":"Common","version":"3.1.0"}]}""")
    {
        var asked = Path.Combine(_folder, "asked.txt");
        File.WriteAllLines(Path.Combine(_folder, "app.cmd"), [$"@echo %*>> \"{asked}\"", $"@echo {answer}"]);

        var output = await _worker.RunAsync(_folder, $$"""
            $names = 'Invoke-App', 'Get-ModuleFromApp', 'Set-ModuleCommands'
            $functions = $names | ForEach-Object { "function $_ { $((Get-Command $_).Definition) }" }
            $names | ForEach-Object { Remove-Item "function:$_" }
            Set-Content "$env:ProgramData\job.ps1" ($functions + @'
            function Send-Log { param($Message) $script:Log += @($Message) }
            $script:Log = @()
            Set-ModuleCommands -AppPath "$PSScriptRoot\app.cmd"
            $null = New-Module -Name AutomatedLabCore { function Install-Role { {{commands}} } }
            Install-Role
            $script:Log
            '@)
            & "$env:ProgramData\job.ps1"
            """);
        return (output, File.Exists(asked) ? File.ReadAllLines(asked) : []);
    }

    [Fact]
    public async Task ModulesForARole_ComeFromTheApp_AndTheJobSaysFromWhere()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (output, asked) = await RunAsync("""
            $mod = Find-Module -Name RDWebClientManagement -Repository PSGallery
            $mod | Save-Module -Name RDWebClientManagement -Path "$env:ProgramData\Software Packages" -AcceptLicense
            "found $($mod.Version)"
            Install-PackageProvider -Name NuGet -Force | Out-Null
            Install-Module -Name 'xPSDesiredStateConfiguration', 'xWebAdministration' -Force
            Install-Module -Force -Name Az.RecoveryServices -Repository PSGallery -MinimumVersion 5.3.0 -ErrorAction Stop
            Save-Module -Path 'C:\' -Name xWebAdministration -RequiredVersion 9.1.0 -Repository PSGallery -Force -AllowPrerelease
            (Get-PSRepository -Name PSGallery).PublishLocation
            """);

        Assert.Equal(
        [
            "\"--modules\" \"RDWebClientManagement\"",
            $"\"--modules\" \"RDWebClientManagement\" \"{_folder}\\Software Packages\" \"[, ]\"",
            $"\"--modules\" \"xPSDesiredStateConfiguration,xWebAdministration\" \"{ModuleFolders.AllUsers}\" \"[, ]\"",
            $"\"--modules\" \"Az.RecoveryServices\" \"{ModuleFolders.AllUsers}\" \"[5.3.0, ]\"",
            "\"--modules\" \"xWebAdministration\" \"C:\\\\\" \"[9.1.0]\"",
            "\"--modules\"",
        ], asked);
        Assert.All(asked, line => Assert.True(ModuleCommand.TryParse(line.Trim('"').Split("\" \""), out _)));
        Assert.Equal(["found 3.1.0", "https://modules.contoso.com/nuget/package/", .. Enumerable.Repeat("The module Common 3.1.0 comes from https://modules.contoso.com/nuget.", 4)], output);
    }

    [Fact]
    public async Task WhyTheAppHasNoModule_IsWhatTheJobSays()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (output, _) = await RunAsync("""try { Install-Module -Name Common -Force } catch { "$_" }""", """{"error":"There is no gallery."}""");

        Assert.Equal(["There is no gallery."], output);
    }

    /// <summary>Any other command would load the modules with the real commands, and these would answer from then on.</summary>
    [Fact]
    public async Task TheOtherPackageCommands_DoNothing()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (output, asked) = await RunAsync("""
            $global:PSModuleAutoLoadingPreference = 'All'
            Get-PackageProvider -Name NuGet -ListAvailable -ErrorAction SilentlyContinue -ErrorVariable problem
            "$problem"
            try { Update-Module } catch { "$_" }
            "loaded: $(@(Get-Module PackageManagement, PowerShellGet).Count)"
            """);

        const string instead = "does not work in the jobs of Lab Manager. Find-Module, Save-Module and Install-Module do.";
        Assert.Equal([$"Get-PackageProvider {instead}", $"Update-Module {instead}", "loaded: 0"], output);
        Assert.Empty(asked);
    }
}
