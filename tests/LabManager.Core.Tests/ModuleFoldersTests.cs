using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LabManager.Core.PowerShell;

namespace LabManager.Core.Tests;

public sealed class ModuleFoldersTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("lm-modules-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Asks the function that Windows PowerShell itself uses, because a test cannot change the settings of a computer.</summary>
    [Fact]
    public async Task PowerShellKeepsTheValue_WhateverIsSetForTheComputerAndTheUser()
    {
        var plain = string.Join(';', ModuleFolders.Trusted);
        (string? Computer, string? User)[] settings =
        [
            (null, null), ($"{ModuleFolders.AllUsers};{ModuleFolders.Windows}", @"C:\Tools"),
            (plain.ToUpperInvariant(), null), (plain, plain + ";"), (null, plain), (ModuleFolders.AllUsers, ModuleFolders.Windows), // PowerShell joins the last two
        ];
        var values = settings.Select(s => ModuleFolders.ValueFor(s.Computer, s.User)).ToList();

        // The last one is what the value would be without a look at the settings.
        var asked = settings.Select((s, i) => new[] { values[i], s.Computer, s.User }).Append([plain, plain, null]);
        var answers = await RunAsync($$"""
            $get = [psobject].Assembly.GetType('System.Management.Automation.ModuleIntrinsics').GetMethod('GetModulePath', [Reflection.BindingFlags]'NonPublic, Public, Static', $null, @([string], [string], [string]), $null)
            foreach ($case in (ConvertFrom-Json '{{JsonSerializer.Serialize(asked)}}')) { $get.Invoke($null, @($case[0], $case[1], $case[2])) }
            """);

        Assert.Equal(values, answers[..^1]);
        Assert.NotEqual(plain, answers[^1]);
    }

    /// <summary>
    /// The module is in a folder that the environment of the app names. A test cannot put one into the Documents folder
    /// of whoever runs it, so it also compares the whole list of folders.
    /// </summary>
    [Fact]
    public async Task AModuleOfTheUser_IsNotFound_NeitherByAScriptNorByAJobThatTheScriptStarts()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "UserModule"));
        await File.WriteAllTextAsync(Path.Combine(_folder, "UserModule", "UserModule.psm1"), "");

        const string script = """
            $look = { "$env:PSModulePath|$(@(Get-Module -ListAvailable -Name UserModule).Count)" }
            & $look
            [powershell]::Create().AddScript($look).Invoke() # a runspace of its own
            Start-Job $look | Receive-Job -Wait
            """;
        var (free, restricted) = (RunAsync(script), RunAsync(script, ModuleFolders.Restrict));

        Assert.All(await free, answer => Assert.EndsWith("|1", answer)); // otherwise the rest proves nothing
        Assert.Equal(3, (await restricted).Length);
        Assert.All(await restricted, answer =>
        {
            var (folders, found) = (answer.Split('|')[0], answer.Split('|')[1]);
            Assert.Equal(ModuleFolders.Trusted, folders.Split(';', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            Assert.Equal("0", found);
        });
    }

    /// <summary>What Windows PowerShell answers in an environment that names the folder of the test.</summary>
    private async Task<string[]> RunAsync(string script, Action<ProcessStartInfo>? prepare = null)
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
        start.Environment["PSModulePath"] = $"{_folder};{ModuleFolders.Windows}";
        prepare?.Invoke(start);

        using var process = Process.Start(start)!;
        return (await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(2)))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    [Fact]
    public void AModule_IsFoundInItsNewestVersion_AlsoWithoutAFolderForTheVersion()
    {
        foreach (var name in new[] { "5.9.0", "5.61.0", "en-US" }) Directory.CreateDirectory(Path.Combine(_folder, "LabModule", name));
        Directory.CreateDirectory(Path.Combine(_folder, "Copied"));
        File.WriteAllText(Path.Combine(_folder, "Copied", "Copied.psd1"), "@{\r\n    # ModuleVersion = '9.9'\r\n    ModuleVersion     = '1.2.3'\r\n}");

        Assert.Equal(new InstalledModule(new Version(5, 61, 0), Path.Combine(_folder, "LabModule", "5.61.0")), ModuleFolders.FindIn("LabModule", [_folder]));
        Assert.Equal(new Version(1, 2, 3), ModuleFolders.FindIn("Copied", [_folder])?.Version);
        Assert.Null(ModuleFolders.FindIn("Missing", [_folder, Path.Combine(_folder, "missing")]));
    }
}
