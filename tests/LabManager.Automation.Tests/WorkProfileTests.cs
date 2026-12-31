using System.Diagnostics;
using LabManager.Core.PowerShell;

namespace LabManager.Automation.Tests;

public sealed class WorkProfileTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("labman-home-").FullName;

    public void Dispose() => Directory.Delete(_state, recursive: true);

    /// <summary>
    /// AutomatedLab and the modules it uses ask for these places in all three ways, and AutomatedLab starts processes of its
    /// own. None of them asks Windows for the folder of the profile itself, which it takes from the account.
    /// </summary>
    [Fact]
    public async Task PowerShellFindsTheWholeProfileInTheFolder_AlsoInTheProcessesThatAScriptStarts()
    {
        var folder = WorkProfileFolder.Prepare(_state, new PlainStateFiles());
        var start = new ProcessStartInfo(WorkerHost.WindowsPowerShellPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in (string[])["-NoProfile", "-NonInteractive", "-Command", """
            $look = {
                $HOME; $env:USERPROFILE; $env:APPDATA; $env:LOCALAPPDATA
                foreach ($name in 'ApplicationData', 'LocalApplicationData') { [Environment]::GetFolderPath($name) }
            }
            & $look
            Start-Job $look | Receive-Job -Wait
            """]) start.ArgumentList.Add(argument);
        WorkProfile.Apply(start, folder);

        using var process = Process.Start(start)!;
        var places = (await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(2))).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Assert.Equal(12, places.Length);
        Assert.All(places, place => Assert.StartsWith(folder, place, StringComparison.OrdinalIgnoreCase));
    }
}
