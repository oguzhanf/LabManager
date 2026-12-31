using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LabManager.Core.PowerShell;
using LabManager.HyperV.Guest;

namespace LabManager.HyperV;

/// <summary>One prepared operation: constant script text plus its parameters as JSON.</summary>
public sealed record HyperVInvocation(string Operation, string Script, string ParametersJson, TimeSpan Timeout)
{
    /// <summary>True for a script that installs modules. It gets a profile of its own, see <see cref="CleanProfile"/>.</summary>
    public bool NeedsCleanProfile { get; init; }
}

/// <summary>What a short-lived powershell.exe produced.</summary>
public sealed record HyperVProcessOutput(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    /// <summary>False when the process ended before the script did.</summary>
    public bool HasResult => StdOut.Contains(HyperVScripts.ResultMarker, StringComparison.Ordinal);
}

/// <summary>Runs one invocation. Replaceable so tests can assert on the invocation without running it.</summary>
public interface IHyperVProcessRunner
{
    Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken);
}

/// <summary>
/// Outcome of a Hyper-V operation. Never throws for a failed operation: the
/// failure is data, so the UI can show it in an InfoBar.
/// </summary>
public sealed record HyperVOperationResult
{
    public required string Operation { get; init; }
    public bool Success { get; init; }

    /// <summary>Short message from Hyper-V. Null on success.</summary>
    public string? Error { get; init; }

    /// <summary>Full PowerShell error record text. Null on success.</summary>
    public string? ErrorDetail { get; init; }

    public bool TimedOut { get; init; }
    public bool Cancelled { get; init; }

    /// <summary>The structured data the operation returned, as JSON. Null when there is none.</summary>
    public string? DataJson { get; init; }

    public T? GetData<T>() =>
        DataJson is null ? default : JsonSerializer.Deserialize<T>(DataJson, HyperVOperations.JsonOptions);

    internal static HyperVOperationResult FromOutput(string operation, HyperVProcessOutput output)
    {
        if (output.TimedOut)
        {
            return new HyperVOperationResult
            {
                Operation = operation,
                TimedOut = true,
                Error = $"{operation} timed out. The operation may still complete in Hyper-V; refresh to see.",
            };
        }

        var line = output.StdOut
            .Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .LastOrDefault(l => l.StartsWith(HyperVScripts.ResultMarker, StringComparison.Ordinal));

        if (line is null)
        {
            var text = (output.StdErr.Length > 0 ? output.StdErr : output.StdOut).Trim();

            return new HyperVOperationResult
            {
                Operation = operation,
                Error = text.Length > 0
                    ? $"PowerShell exited with code {output.ExitCode}: {text}"
                    : $"PowerShell exited with code {output.ExitCode} and returned no result.",
                ErrorDetail = text,
            };
        }

        try
        {
            using var doc = JsonDocument.Parse(line[HyperVScripts.ResultMarker.Length..]);
            var root = doc.RootElement;

            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                var data = root.TryGetProperty("data", out var d) && d.ValueKind != JsonValueKind.Null
                    ? d.GetRawText()
                    : null;

                return new HyperVOperationResult { Operation = operation, Success = true, DataJson = data };
            }

            return new HyperVOperationResult
            {
                Operation = operation,
                Error = root.TryGetProperty("error", out var e) ? e.GetString() : "Unknown error.",
                ErrorDetail = root.TryGetProperty("detail", out var det) ? det.GetString() : null,
            };
        }
        catch (JsonException ex)
        {
            return new HyperVOperationResult
            {
                Operation = operation,
                Error = $"The result of {operation} could not be read: {ex.Message}",
                ErrorDetail = line,
            };
        }
    }
}

/// <summary>
/// Runs a script in a fresh <c>powershell.exe -NoProfile</c>.
///
/// The script travels as -EncodedCommand (constant text); the parameters travel on
/// stdin as JSON. Nothing the caller supplies is ever part of the command line or
/// script text. The JSON is ASCII-only (the default encoder escapes everything
/// else), so the console code page cannot corrupt a name.
/// </summary>
/// <param name="stateDirectory">Where the profiles for installations go. Null for the state folder of the app.</param>
public sealed class PowerShellProcessRunner(string? stateDirectory = null) : IHyperVProcessRunner
{
    private readonly string _stateDirectory = stateDirectory
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LabManager");

    public async Task<HyperVProcessOutput> RunAsync(
        HyperVInvocation invocation, CancellationToken cancellationToken)
    {
        var exe = Path.Combine(
            Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };

        using var profile = invocation.NeedsCleanProfile ? ProfileFolder.Create(_stateDirectory) : null;
        if (profile is null) ModuleFolders.Restrict(psi);
        else CleanProfile.Apply(psi, profile.Path);

        // Without the format, messages come as XML, and the user would see that when the script does not get to its end.
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-NoLogo", "-OutputFormat", "Text", "-ExecutionPolicy", "Bypass", "-EncodedCommand" })
            psi.ArgumentList.Add(arg);

        psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(invocation.Script)));

        using var process = new Process { StartInfo = psi };
        process.Start();

        using var timeout = new CancellationTokenSource(invocation.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        var stdout = process.StandardOutput.ReadToEndAsync(linked.Token);
        var stderr = process.StandardError.ReadToEndAsync(linked.Token);

        try
        {
            await process.StandardInput.WriteAsync(invocation.ParametersJson.AsMemory(), linked.Token);
            process.StandardInput.Close();

            await process.WaitForExitAsync(linked.Token);

            return new HyperVProcessOutput(process.ExitCode, await stdout, await stderr, false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }

            if (cancellationToken.IsCancellationRequested) throw;

            return new HyperVProcessOutput(-1, "", "", TimedOut: true);
        }
    }

    /// <summary>The folder of a <see cref="CleanProfile"/>. Only administrators can open it, and it is deleted afterwards.</summary>
    private sealed class ProfileFolder : IDisposable
    {
        private ProfileFolder(string path) => Path = path;

        public string Path { get; }

        public static ProfileFolder Create(string stateDirectory)
        {
            var all = System.IO.Path.Combine(stateDirectory, CleanProfile.FolderName);
            SecureStateRootCheck.Ensure(stateDirectory);
            SecureStateRootCheck.Ensure(all);

            // From an installation that was stopped. Only one runs at a time.
            foreach (var old in Directory.GetDirectories(all).Where(d => System.IO.Path.GetFileName(d) != CleanProfile.TemporaryFolderName)) TryDelete(old);

            // Nobody can guess the name, and it is short because some modules have long paths.
            var path = System.IO.Path.Combine(all, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
            new DirectoryInfo(path).Create(KeyAcl.NewDirectorySecurity());
            return new ProfileFolder(path);
        }

        public void Dispose() => TryDelete(Path);

        /// <summary>A virus scanner can still have a file open. What stays is deleted before the next installation.</summary>
        private static void TryDelete(string path)
        {
            for (var tries = 0; tries < 5; tries++)
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(200);
                }
            }
        }
    }
}
