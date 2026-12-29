using System.Diagnostics;
using System.Text;

namespace LabManager.Automation.Tests;

/// <summary>
/// Runs functions of the worker scripts under Windows PowerShell 5.1 with a made-up lab store and stand-ins for
/// AutomatedLab's commands. Nothing starts a worker, loads AutomatedLab or touches Hyper-V.
/// </summary>
internal static class WorkerFunctions
{
    private static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "Worker", "worker.ps1");

    /// <summary>
    /// Defines the script's functions and then stand-ins: every command named in <paramref name="standIns"/> only
    /// writes "CALL name" to the output.
    /// </summary>
    /// <param name="programData">The folder the functions see as %ProgramData%.</param>
    public static async Task<string[]> RunAsync(string programData, string script, params string[] standIns)
    {
        var names = string.Join(", ", standIns.Select(n => $"'{n}'"));
        var text = $$"""
            $ProgressPreference = 'SilentlyContinue'
            Set-StrictMode -Version Latest
            $ErrorActionPreference = 'Stop'
            $StateDirectory = Join-Path $env:ProgramData 'LabManager'
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{ScriptPath.Replace("'", "''")}}', [ref]$null, [ref]$null)
            foreach ($function in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
                . ([scriptblock]::Create($function.Extent.Text))
            }
            foreach ($name in @({{names}})) {
                Set-Item -Path "function:global:$name" -Value ([scriptblock]::Create("Write-Output 'CALL $name'"))
            }
            {{script}}
            """;

        var start = new ProcessStartInfo
        {
            FileName = WorkerHost.WindowsPowerShellPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList =
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-OutputFormat", "Text",
                "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(text)),
            },
        };
        start.Environment["ProgramData"] = programData;

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.True(process.ExitCode == 0, output + await errors);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
