using System.Diagnostics;
using System.Text;
using LabManager.Core.PowerShell;

namespace LabManager.HyperV.Guest;

/// <summary>A process to start: arguments as a list (no shell quoting) and optional stdin text.</summary>
internal sealed record GuestProcessSpec(string FileName, IReadOnlyList<string> Arguments, string? Stdin = null);

internal sealed record GuestProcessResult(int ExitCode, bool TimedOut, bool Cancelled, string Stderr);

/// <summary>Runs a short-lived host process, streaming stdout lines, with timeout and cancellation.</summary>
internal static class GuestProcess
{
    public static async Task<GuestProcessResult> RunAsync(
        GuestProcessSpec spec,
        Action<string>? onStdoutLine,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(spec.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = spec.Stdin is not null,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in spec.Arguments) info.ArgumentList.Add(argument);
        ModuleFolders.Restrict(info); // for PowerShell; the other programs do not know the setting

        using var process = new Process { StartInfo = info };
        var stderr = new StringBuilder();

        process.OutputDataReceived += (_, e) => { if (e.Data is not null) onStdoutLine?.Invoke(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (spec.Stdin is not null)
        {
            try
            {
                await process.StandardInput.WriteAsync(spec.Stdin.AsMemory(), cancellationToken);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The process exited before reading its input; its exit code explains why.
            }
        }

        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

        try
        {
            await process.WaitForExitAsync(linked.Token);
            // Parameterless wait flushes the async output handlers.
            process.WaitForExit();
            return new GuestProcessResult(process.ExitCode, false, false, stderr.ToString());
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            var timedOut = timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            return new GuestProcessResult(-1, timedOut, !timedOut, stderr.ToString());
        }
    }
}
