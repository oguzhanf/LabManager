using System.Diagnostics;
using System.Text.Json;

namespace LabManager.Automation.Tests;

public sealed class ProcessEnvironmentTests
{
    private const string Elsewhere = @"C:\Elsewhere";

    /// <summary>In a process of its own, because the other tests run with the variables of this one.</summary>
    [Fact]
    public async Task NoVariableOfTheUser_LoadsCode_OrTakesThePlaceOfOneOfTheComputer()
    {
        string[] loading =
        [
            "COR_PROFILER_PATH", "CORECLR_PROFILER_PATH", "COMPlus_InstallRoot", "COREHOST_TRACEFILE", "DOTNET_SHARED_STORE", "APPDOMAIN_MANAGER_ASM",
            "PSFramework_Settings", "PSF_Settings", "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", "SSH_ASKPASS", "OPENSSL_CONF",
        ];
        string[] ofTheComputer = ["PATH", "PATHEXT", "ComSpec", "windir", "SystemRoot", "ProgramData"];
        string[] ofTheUser = ["LABMANAGER_OWN", "TEMP"];

        var start = new ProcessStartInfo(PlanJobTests.DotnetPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add(Program.EnvironmentSwitch);
        foreach (var name in (string[])[.. loading, .. ofTheComputer, .. ofTheUser]) start.Environment[name] = Elsewhere;

        using var process = Process.Start(start)!;
        var printed = (await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1))).Split(Environment.NewLine);
        var variables = JsonSerializer.Deserialize<Dictionary<string, string>>(printed[0])!
            .ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(ofTheUser.Order(), variables.Where(v => v.Value.Contains(Elsewhere, StringComparison.OrdinalIgnoreCase)).Select(v => v.Key).Order());
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.Windows), variables["SystemRoot"], ignoreCase: true);
        Assert.Contains(Environment.SystemDirectory, variables["PATH"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Environment.UserName, variables["USERNAME"], ignoreCase: true);
        Assert.Equal(Environment.SystemDirectory, printed[1], ignoreCase: true);
    }
}
