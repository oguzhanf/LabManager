using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.ResourceManager;
using Azure.ResourceManager.Compute;
using Azure.ResourceManager.Compute.Models;
using LabManager.Core.Networking;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Cloud;

/// <summary>
/// Reads and changes conditional forwarders on DNS servers in Azure, with the same scripts as in the lab. Azure's
/// Run Command runs them, which needs neither a credential nor a way to reach the machine.
/// </summary>
internal sealed class AzureMachines(ArmClient client)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private sealed record ForwarderReply(List<string> Servers);

    public async Task<IReadOnlyList<string>> ReadForwarderAsync(string machineId, string zone, CancellationToken ct) =>
        (await RunAsync(machineId, MachineScripts.ReadForwarder, new { zone }, ct)).Deserialize<ForwarderReply>(Json)?.Servers ?? [];

    public Task SetForwarderAsync(string machineId, string zone, IReadOnlyList<Ipv4Address> servers, CancellationToken ct) =>
        RunAsync(machineId, MachineScripts.SetForwarder, new { zone, servers = servers.Select(s => s.ToString()) }, ct);

    public Task RemoveForwarderAsync(string machineId, string zone, CancellationToken ct) =>
        RunAsync(machineId, MachineScripts.RemoveForwarder, new { zone }, ct);

    public async Task<bool> ExistsAsync(string machineId, CancellationToken ct)
    {
        try
        {
            await client.GetVirtualMachineResource(new ResourceIdentifier(machineId)).GetAsync(cancellationToken: ct);
            return true;
        }
        catch (RequestFailedException ex) when (ArmJson.MeansAbsent(ex))
        {
            return false;
        }
    }

    private async Task<JsonElement> RunAsync(string machineId, string script, object parameters, CancellationToken ct)
    {
        var input = new RunCommandInput("RunPowerShellScript");
        foreach (var line in MachineScripts.ForRunCommand(script).Split('\n')) input.Script.Add(line);
        input.Parameters.Add(new RunCommandInputParameter("Data", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(parameters))));

        var machine = client.GetVirtualMachineResource(new ResourceIdentifier(machineId));
        var output = (await machine.RunCommandAsync(WaitUntil.Completed, input, ct)).Value.Value;

        string[] LinesOf(string stream) => output
            .Where(o => o.Code?.Contains(stream, StringComparison.OrdinalIgnoreCase) == true)
            .SelectMany(o => (o.Message ?? "").Split('\n')).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();

        return ScriptResult.Find(LinesOf("StdOut"))
            ?? throw new AzureOperationException($"'{ResourceIds.NameOf(machineId)}' in Azure: {LinesOf("StdErr").FirstOrDefault() ?? "The script reported no result."}");
    }
}
