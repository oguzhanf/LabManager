using System.Diagnostics;
using System.Text;
using LabManager.Core.PowerShell;

namespace LabManager.Automation.Tests;

/// <summary>
/// Runs functions of the worker scripts under Windows PowerShell 5.1 with a made-up lab store and stand-ins for
/// AutomatedLab's commands. Nothing starts a worker, loads AutomatedLab or touches Hyper-V.
/// </summary>
/// <remarks>One process serves the tests of a class, because it takes long to start. Each script has a runspace of its own.</remarks>
public sealed class WorkerFunctions : IDisposable
{
    private const string EndMark = "<<<end of script>>>";
    private const string ErrorMark = "<<<error>>>";

    private const string Server = $$"""
        $ErrorActionPreference = 'Stop'
        while ($line = [Console]::In.ReadLine()) {
            $folder, $text = $line.Split(' ') | ForEach-Object { [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($_)) }
            $env:ProgramData = $folder
            $runspace = [runspacefactory]::CreateRunspace(); $runspace.Open()
            $shell = [powershell]::Create(); $shell.Runspace = $runspace
            try {
                foreach ($item in $shell.AddScript($text).Invoke()) { [Console]::WriteLine("$item") }
                foreach ($item in $shell.Streams.Error) { [Console]::WriteLine("{{ErrorMark}}$item $($item.InvocationInfo.PositionMessage)") }
            }
            catch { $e = $_.Exception; while ($e.InnerException) { $e = $e.InnerException }; $at = if ($e.PSObject.Properties['ErrorRecord']) { $e.ErrorRecord.ScriptStackTrace }; [Console]::WriteLine("{{ErrorMark}}$($e.Message) $at") }
            finally { $shell.Dispose(); $runspace.Dispose() }
            [Console]::WriteLine('{{EndMark}}')
        }
        """;

    private readonly Lazy<Process> _process = new(Start);

    private static string Scripts => Path.Combine(AppContext.BaseDirectory, "Worker").Replace("'", "''");

    private static Process Start()
    {
        var start = new ProcessStartInfo
        {
            FileName = WorkerHost.WindowsPowerShellPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList =
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false\n" + Server)),
            },
        };
        ModuleFolders.Restrict(start);
        return Process.Start(start)!;
    }

    public void Dispose()
    {
        if (!_process.IsValueCreated) return;
        using var process = _process.Value;
        process.StandardInput.Close();
        if (!process.WaitForExit(10_000)) process.Kill();
    }

    /// <summary>
    /// Defines the scripts' functions and variables, and then stand-ins: every command named in <paramref name="standIns"/>
    /// only writes "CALL name" to the output. A command that is not defined fails, because no module is loaded for it.
    /// </summary>
    /// <param name="programData">The folder the functions see as %ProgramData%.</param>
    public async Task<string[]> RunAsync(string programData, string script, params string[] standIns)
    {
        var names = string.Join(", ", standIns.Select(n => $"'{n}'"));
        var text = $$"""
            $ProgressPreference = 'SilentlyContinue'
            $PSModuleAutoLoadingPreference = 'None'
            Set-StrictMode -Version Latest
            $ErrorActionPreference = 'Stop'
            $StateDirectory = Join-Path $env:ProgramData 'LabManager'
            foreach ($file in 'worker.ps1', 'folders.ps1', 'azure.ps1', 'images.ps1') {
                $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path '{{Scripts}}' $file), [ref]$null, [ref]$null)
                foreach ($part in $ast.EndBlock.Statements) {
                    $isVariable = $part -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                        $part.Left.Extent.Text -like '$script:*' -and $part.Left.Extent.Text -ne '$script:JobDirectory'
                    if ($isVariable -or $part -is [System.Management.Automation.Language.FunctionDefinitionAst]) { . ([scriptblock]::Create($part.Extent.Text)) }
                }
            }
            # The folders of a test belong to whoever runs it, and that account stands in for Administrators.
            $testAccount = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $script:Administrators += $testAccount
            foreach ($kind in @($script:FolderRights.Keys)) {
                $script:FolderRights[$kind] = $script:FolderRights[$kind].Replace('O:BAG:BA', "O:${testAccount}G:$testAccount").Replace(';;;BA)', ";;;$testAccount)")
            }
            foreach ($name in @({{names}})) {
                Set-Item -Path "function:global:$name" -Value ([scriptblock]::Create("Write-Output 'CALL $name'"))
            }
            {{script}}
            """;

        static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        await _process.Value.StandardInput.WriteLineAsync($"{Encode(programData)} {Encode(text)}");
        await _process.Value.StandardInput.FlushAsync();

        var lines = new List<string>();
        while (await _process.Value.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(3)) is { } line && line != EndMark)
            if (line.Trim() is { Length: > 0 } content) lines.Add(content);

        Assert.DoesNotContain(lines, l => l.StartsWith(ErrorMark, StringComparison.Ordinal));
        return [.. lines];
    }
}