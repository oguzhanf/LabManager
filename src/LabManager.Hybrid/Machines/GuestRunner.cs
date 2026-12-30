using System.Text.Json;
using LabManager.Core.Capabilities;
using LabManager.HyperV.Guest;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Machines;

/// <summary>A script could not run in a machine, or it failed there. The message is ready to show.</summary>
public sealed class GuestException(GuestErrorCode code, string message) : InvalidOperationException(message)
{
    public GuestErrorCode Code { get; } = code;
}

/// <summary>Runs scripts inside machines on this host.</summary>
public interface IGuestRunner
{
    /// <summary>Runs a script and returns what it reports.</summary>
    /// <exception cref="GuestException">The machine cannot be reached, or the script failed.</exception>
    /// <exception cref="AccessDeniedException">Guest access is not at Manage.</exception>
    Task<JsonElement> RunAsync(
        MachineRef machine, string script, IReadOnlyDictionary<string, object?> parameters, TimeSpan limit, CancellationToken ct);
}

/// <summary>
/// Runs scripts over PowerShell Direct with the credentials stored for guest access. It needs no network, which is
/// what a tool that repairs networks wants.
/// </summary>
public sealed class PowerShellDirectRunner(
    IAccessPolicy access, GuestCredentialStore credentials, GuestSession? session = null, GuestPrerequisites? prerequisites = null)
    : IGuestRunner
{
    private readonly GuestSession _session = session ?? new GuestSession();
    private readonly GuestPrerequisites _prerequisites = prerequisites ?? new GuestPrerequisites();

    public async Task<JsonElement> RunAsync(
        MachineRef machine, string script, IReadOnlyDictionary<string, object?> parameters, TimeSpan limit, CancellationToken ct)
    {
        access.RequireManage(CapabilityArea.Guests, $"Running a script in '{machine.Name}'");

        var credential = credentials.Resolve(machine.Name, machine.Lab)
            ?? throw new GuestException(GuestErrorCode.NoCredential,
                $"No credential is stored for '{machine.Name}', its lab, or as the default. Add one on the Guest access page.");

        var readiness = await _prerequisites.CheckAsync(machine.Name, ct);
        ct.ThrowIfCancellationRequested();
        if (readiness.Blocker is { } blocker) throw new GuestException(blocker.Code, $"'{machine.Name}' cannot be reached. {blocker.Message}");
        if (readiness.VmId != machine.Id)
            throw new GuestException(GuestErrorCode.VmAmbiguous, $"'{machine.Name}' is now the name of another machine.");

        // The script checks the id again inside the machine.
        var all = new Dictionary<string, object?>(parameters) { ["machineId"] = machine.Id.ToString("D") };
        var result = await _session.RunScriptAsync(machine.Name, credential.Credential, script, all, null, limit, ct);

        ct.ThrowIfCancellationRequested();
        return ScriptResult.Read(machine.Name, result);
    }
}

/// <summary>Finds the result line in what a script printed.</summary>
internal static class ScriptResult
{
    public static JsonElement Read(string machineName, GuestRunResult result)
    {
        if (result.Error is { } error) throw new GuestException(error.Code, $"'{machineName}': {error.Message}");

        return Find(result.Lines.Where(l => l.Kind == GuestOutputKind.Output).Select(l => l.Text))
            ?? throw new GuestException(GuestErrorCode.ScriptFailed, FirstError(machineName, result));
    }

    /// <summary>The result among these lines, or null when there is none.</summary>
    public static JsonElement? Find(IEnumerable<string> lines)
    {
        var line = lines.LastOrDefault(l => l.StartsWith(MachineScripts.ResultMarker, StringComparison.Ordinal));
        if (line is null) return null;

        try
        {
            using var document = JsonDocument.Parse(line[MachineScripts.ResultMarker.Length..]);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string FirstError(string machineName, GuestRunResult result) =>
        result.Lines.FirstOrDefault(l => l.Kind == GuestOutputKind.Error) is { } line
            ? $"'{machineName}': {line.Text}"
            : $"'{machineName}' did not report a result.";
}
