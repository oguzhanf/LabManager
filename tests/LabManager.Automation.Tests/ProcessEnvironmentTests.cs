using System.Diagnostics;
using System.Text.Json;

namespace LabManager.Automation.Tests;

public sealed class ProcessEnvironmentTests
{
    private const string Elsewhere = @"C:\Elsewhere";

    /// <summary>In a process of its own, because the other tests run with the variables of this one.</summary>
    [Fact]
    public async Task OnlyNamedVariablesOfTheUser_AreKept_AndNoneTakesThePlaceOfOneOfTheComputer()
    {
        string[] own =
        [
            "LABMANAGER_OWN", "COR_PROFILER_PATH", "DOTNET_SHARED_STORE", "PSF_Settings", "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", "SSH_ASKPASS",
            "PSModuleAnalysisCachePath", "ARM_CLOUD_METADATA_URL",
        ];
        string[] ofTheComputer = ["PATH", "PATHEXT", "ComSpec", "windir", "SystemRoot", "ProgramData"];
        string[] kept = ["HTTPS_PROXY", "TEMP"];

        var start = new ProcessStartInfo(PlanJobTests.DotnetPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add(Program.EnvironmentSwitch);
        foreach (var name in (string[])[.. own, .. ofTheComputer, .. kept]) start.Environment[name] = Elsewhere;

        using var process = Process.Start(start)!;
        var printed = (await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1))).Split(Environment.NewLine);
        var variables = JsonSerializer.Deserialize<Dictionary<string, string>>(printed[0])!
            .ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(kept, variables.Where(v => v.Value.Contains(Elsewhere, StringComparison.OrdinalIgnoreCase)).Select(v => v.Key).Order());
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.Windows), variables["SystemRoot"], ignoreCase: true);
        Assert.Contains(Environment.SystemDirectory, variables["PATH"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Environment.UserName, variables["USERNAME"], ignoreCase: true);
        Assert.Empty(own.Where(name => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine) is null).Intersect(variables.Keys, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(Environment.SystemDirectory, printed[1], ignoreCase: true);
    }
}
