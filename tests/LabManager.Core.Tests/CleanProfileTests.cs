using System.Diagnostics;
using System.Text;
using LabManager.Core.PowerShell;

namespace LabManager.Core.Tests;

/// <summary>Asks Windows PowerShell itself where it would look, because it decides that in several ways.</summary>
public sealed class CleanProfileTests : IDisposable
{
    // Not in the folder for temporary files, whose path can have a short name in it.
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"profile-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* a virus scanner */ }
    }

    private async Task<string[]> RunAsync(string script)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            ArgumentList =
            {
                "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference = 'SilentlyContinue'\n" + script)),
            },
        };

        // What a program of the user can set for everything that the user starts.
        foreach (var name in new[] { "PATH", "PSModulePath", "ProgramFiles", "NUGET_PLUGIN_PATHS", "COR_PROFILER_PATH" }) start.Environment[name] = @"C:\Elsewhere";

        CleanProfile.Apply(start, _folder);
        using var process = Process.Start(start)!;
        return (await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(2)))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    [Fact]
    public async Task NothingOfTheUser_ReachesAnInstallation()
    {
        var answers = await RunAsync($$"""
            $HOME, $env:LOCALAPPDATA, $env:APPDATA, $env:TEMP, [IO.Path]::GetTempPath(), [Environment]::GetFolderPath('LocalApplicationData')
            @(Get-ChildItem env: | Where-Object Value -like '*Elsewhere*').Count
            {{CleanProfile.Check}}
            'checked'
            """);

        Assert.Equal(["0", "checked"], answers[^2..]);
        Assert.Equal(6, answers[..^2].Length);
        Assert.All(answers[..^2], path => Assert.StartsWith(_folder, path));
    }

    [Theory]
    [InlineData("$env:LOCALAPPDATA = 'C:\\Elsewhere'", "User Shell Folders")]
    [InlineData("$null = New-Item -Path $key -Force; Set-ItemProperty -Path $key -Name 1 -Value 'C:\\Elsewhere\\provider.dll'", @"SOFTWARE\Microsoft\PackageManagement")]
    public async Task AnInstallation_Stops_WhereWindowsPowerShellWouldStillLoadAProgramOfTheUser(string change, string named)
    {
        // Another key, so that the test does not change what PowerShell loads on this computer.
        const string real = @"HKCU:\SOFTWARE\Microsoft\PackageManagement";
        Assert.Contains(real, CleanProfile.Check);

        var answers = await RunAsync($$"""
            $key = 'HKCU:\SOFTWARE\LabManager.Tests.{{Guid.NewGuid():N}}'
            {{change}}
            try {
            {{CleanProfile.Check.Replace($"'{real}'", "$key")}}
            }
            catch { "$_" }
            finally { Remove-Item -Path $key -Recurse -ErrorAction SilentlyContinue }
            """);

        Assert.Contains(named, Assert.Single(answers));
    }
}
