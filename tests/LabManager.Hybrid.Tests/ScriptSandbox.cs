using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LabManager.HyperV.Guest;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Tests;

/// <summary>
/// Runs the scripts for machines in Windows PowerShell on this computer, without anything they could change here:
/// modules do not load, no program is on the path, and Windows' own folder is an empty one. A test brings a stand-in
/// for every command the script needs, and a command it forgot fails the script.
/// </summary>
internal sealed class ScriptSandbox : IGuestRunner, IDisposable
{
    private const string Bootstrap = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::InputEncoding = New-Object System.Text.UTF8Encoding $false
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
        $sandboxInput = [Console]::In.ReadToEnd() | ConvertFrom-Json
        Import-Module Microsoft.PowerShell.Utility
        Import-Module Microsoft.PowerShell.Management -Cmdlet Join-Path, Test-Path, Get-Content, Set-Content, Remove-Item
        $PSModuleAutoLoadingPreference = 'None'
        $env:PSModulePath = ''; $env:PATH = ''
        $env:windir = $sandboxInput.folder; $env:TEMP = $sandboxInput.folder

        function Record([string]$text) { [Console]::Out.WriteLine('CALL ' + $text) }
        function Start-Sleep { }
        function Import-Module { }
        function Get-Item { }
        function netsh.exe { }
        function Get-ItemProperty { [pscustomobject]@{ VirtualMachineId = $sandboxInput.ownId } }

        try {
            . ([scriptblock]::Create($sandboxInput.standIns))
            $Params = $sandboxInput.parameters
            & ([scriptblock]::Create($sandboxInput.script)) | ForEach-Object { [Console]::Out.WriteLine([string]$_) }
        }
        catch { [Console]::Out.WriteLine('FAIL ' + $_.Exception.Message) }
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("labmanager-sandbox-").FullName;

    /// <summary>The machine the scripts find themselves in.</summary>
    public static MachineRef Machine { get; } = new(Guid.Parse("6f1c8a52-0c1b-4b6e-9f1e-0a5d6c1f0001"), "lab1-GW1", "lab1");

    /// <summary>Functions that take the place of Windows' commands.</summary>
    public string StandIns { get; set; } = "";

    /// <summary>What the stand-ins recorded.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Everything that went into PowerShell, to check that no key was in it.</summary>
    public StringBuilder Input { get; } = new();

    public string PhoneBook => Path.Combine(_folder, "System32", "ras", "router.pbk");

    public async Task<JsonElement> RunAsync(
        MachineRef machine, string script, IReadOnlyDictionary<string, object?> parameters, TimeSpan limit, CancellationToken ct)
    {
        var input = JsonSerializer.Serialize(new
        {
            script,
            parameters = new Dictionary<string, object?>(parameters) { ["machineId"] = machine.Id.ToString("D") },
            standIns = StandIns,
            folder = _folder,
            ownId = Machine.Id.ToString("D").ToUpperInvariant(),
        });
        Input.Append(input);

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand" })
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(Bootstrap)));

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.StandardInput.WriteAsync(input.AsMemory(), ct);
        process.StandardInput.Close();
        await process.WaitForExitAsync(ct);

        var lines = (await output).Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Calls.AddRange(lines.Where(l => l.StartsWith("CALL ", StringComparison.Ordinal)).Select(l => l["CALL ".Length..]));

        if (lines.FirstOrDefault(l => l.StartsWith("FAIL ", StringComparison.Ordinal)) is { } failure)
            throw new GuestException(GuestErrorCode.ScriptFailed, failure["FAIL ".Length..]);

        return ScriptResult.Find(lines) ?? throw new InvalidOperationException($"No result.\n{string.Join('\n', lines)}\n{await errors}");
    }

    public void WritePhoneBook(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PhoneBook)!);
        File.WriteAllText(PhoneBook, text);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
