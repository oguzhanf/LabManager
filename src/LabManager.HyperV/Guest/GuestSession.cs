using System.Text.Json;
using LabManager.Core.PowerShell;

namespace LabManager.HyperV.Guest;

/// <summary>
/// Runs scripts and pushes files into a Windows guest over PowerShell Direct
/// (host to guest over VMBus; no network, firewall or WinRM needed).
///
/// Each call starts one short-lived powershell.exe on the host. The script, its
/// parameters and the credential travel as JSON on stdin; nothing user-supplied is
/// interpolated into code and no secret reaches a command line or a log.
/// </summary>
public sealed class GuestSession(string? powerShellPath = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private readonly string _powerShell = powerShellPath ?? GuestInvocation.DefaultPowerShell;

    /// <summary>
    /// Runs <paramref name="script"/> inside the guest. <paramref name="parameters"/>
    /// are visible to the script as <c>$Params</c>. Output lines are reported through
    /// <paramref name="onLine"/> as they arrive.
    /// </summary>
    public Task<GuestRunResult> RunScriptAsync(
        string vmName,
        GuestCredential credential,
        string script,
        IReadOnlyDictionary<string, object?>? parameters = null,
        Action<GuestOutputLine>? onLine = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(new GuestRequest
        {
            Op = "run",
            VmName = vmName,
            UserName = credential.UserName,
            Password = credential.Password,
            Script = script,
            ParametersJson = parameters is null ? null : JsonSerializer.Serialize(parameters),
        }, onLine, timeout, cancellationToken);

    /// <summary>Copies a host file to a path inside the guest.</summary>
    public Task<GuestRunResult> PushFileAsync(
        string vmName,
        GuestCredential? credential,
        string hostSourcePath,
        string guestDestinationPath,
        GuestCopyMethod method = GuestCopyMethod.PsSession,
        Action<GuestOutputLine>? onLine = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (method == GuestCopyMethod.PsSession && credential is null)
            return Task.FromResult(GuestRunResult.Failure(GuestErrorCode.NoCredential,
                "Copying over a PowerShell Direct session needs a guest credential."));

        return ExecuteAsync(new GuestRequest
        {
            Op = "copy",
            VmName = vmName,
            UserName = credential?.UserName ?? "",
            Password = credential?.Password ?? "x",
            Source = hostSourcePath,
            Destination = guestDestinationPath,
            Method = method.ToString(),
        }, onLine, timeout, cancellationToken);
    }

    private async Task<GuestRunResult> ExecuteAsync(
        GuestRequest request, Action<GuestOutputLine>? onLine, TimeSpan? timeout, CancellationToken ct)
    {
        var spec = GuestInvocation.Build(_powerShell, request);
        var lines = new List<GuestOutputLine>();
        GuestError? failure = null;
        var sawDone = false;
        var gate = new object();

        void OnStdout(string raw)
        {
            lock (gate)
            {
                var before = lines.Count;
                var error = GuestOutput.ParseLine(raw, lines, out var done);
                failure ??= error;
                sawDone |= done;
                for (var i = before; i < lines.Count; i++) onLine?.Invoke(lines[i]);
            }
        }

        GuestProcessResult result;
        try
        {
            result = await GuestProcess.RunAsync(spec, OnStdout, timeout ?? DefaultTimeout, ct);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return GuestRunResult.Failure(GuestErrorCode.HostError, $"Could not start powershell.exe: {ex.Message}");
        }

        lock (gate)
        {
            if (result.Cancelled) return Finish(GuestErrorCode.Cancelled, "Cancelled.");
            if (result.TimedOut) return Finish(GuestErrorCode.Timeout, "The operation timed out.");
            if (failure is not null) return new GuestRunResult { Lines = lines.ToList(), Error = Explain(failure, request) };
            if (!sawDone)
            {
                var detail = PowerShellErrors.Read(result.Stderr) is { Length: > 0 } errors ? errors : $"exit code {result.ExitCode}";
                return Finish(GuestErrorCode.HostError, $"The host process ended without a result: {detail}");
            }

            return new GuestRunResult { Lines = lines.ToList() };
        }

        GuestRunResult Finish(GuestErrorCode code, string message) =>
            new() { Lines = lines.ToList(), Error = new GuestError(code, message) };
    }

    /// <summary>Windows only says that the credential is invalid. How the name is written decides where it looks for the account.</summary>
    internal static GuestError Explain(GuestError error, GuestRequest request) => error.Code != GuestErrorCode.BadCredential ? error : error with
    {
        Message = $@"{request.VmName} does not accept '{request.UserName}' with the stored password. An account of the machine itself is written as .\name, and one of a domain as domain\name.",
    };
}
