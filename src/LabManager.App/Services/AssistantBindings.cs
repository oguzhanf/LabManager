using System.Text;
using System.Text.Json;
using LabManager.Agent.Tools;
using LabManager.App.ViewModels;
using LabManager.Core.Builder;
using LabManager.Core.Cleanup;
using LabManager.Core.Models;
using LabManager.HyperV;

namespace LabManager.App.Services;

/// <summary>
/// Binds the assistant's optional tools to the app's services. Nothing here bypasses the
/// approval gate: the agent loop decides what needs approval from each tool's risk.
/// </summary>
public static class AssistantBindings
{
    public static AgentExtensions Create() => new()
    {
        VmActions = new AppVmActions(),
        LabDrafts = new AppLabDrafts(),
        Cleanup = new AppCleanupAssistant(CleanupService.Shared),
        GuestRunner = new AppGuestRunner(),
        GuestSsh = new AppGuestSsh(),
    };
}

/// <summary>vm_action and get_vm_details over HyperVOperations. Names are resolved to ids on every call.</summary>
public sealed class AppVmActions : IVmActionService
{
    public static readonly IReadOnlyList<string> Actions =
        ["start", "stop", "turn_off", "restart", "pause", "resume", "save"];

    public IReadOnlyList<string> SupportedActions => Actions;

    public async Task<string> InvokeAsync(string vmName, string action, CancellationToken ct)
    {
        var vm = await FindAsync(vmName);
        var ops = HyperVHost.Operations;

        var result = action.ToLowerInvariant() switch
        {
            "start" => await ops.StartVmAsync(vm.Id, ct),
            "stop" => await ops.ShutdownVmAsync(vm.Id, ct),
            "turn_off" => await ops.StopVmAsync(vm.Id, ct),
            "restart" => await ops.RestartVmAsync(vm.Id, ct),
            "pause" => await ops.SuspendVmAsync(vm.Id, ct),
            "resume" => await ops.ResumeVmAsync(vm.Id, ct),
            "save" => await ops.SaveVmAsync(vm.Id, ct),
            _ => throw new ArgumentException($"Unknown VM action '{action}'. Use one of: {string.Join(", ", Actions)}."),
        };

        return result.Success
            ? $"{action} done for '{vm.Name}'."
            : throw new InvalidOperationException(result.Error ?? $"{action} failed for '{vm.Name}'.");
    }

    public async Task<string> GetDetailsAsync(string vmName, CancellationToken ct)
    {
        var vm = await FindAsync(vmName);
        var result = await HyperVHost.Operations.GetVmDetailsAsync(vm.Id, ct);

        return result.Success
            ? result.DataJson ?? "{}"
            : throw new InvalidOperationException(result.Error ?? "Could not read the VM details.");
    }

    private static async Task<HostVirtualMachine> FindAsync(string name)
    {
        var all = await Task.Run(() => HyperVHost.Inventory.GetVirtualMachines());
        var hits = all.Where(v => string.Equals(v.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

        return hits.Count switch
        {
            1 => hits[0],
            0 => throw new InvalidOperationException($"No VM named '{name}'. Use list_machines."),
            _ => throw new InvalidOperationException($"{hits.Count} VMs are named '{name}'; refusing to guess."),
        };
    }
}

/// <summary>propose_lab: parse, validate, open the builder pre-filled. Deploying stays a click in the builder.</summary>
public sealed class AppLabDrafts : ILabDraftSink
{
    public async Task<string> OpenDraftAsync(string draftJson, CancellationToken ct)
    {
        var draft = LabDraftJson.Parse(draftJson); // FormatException goes back to the model

        var vm = new NewLabViewModel();
        vm.SetOperatingSystems(new IsoCatalog().Load());
        vm.SetHost(await App.Inventory.LoadAsync(ct), null);
        vm.LoadDraft(draft);
        vm.Recompute();

        App.NavigateTo("NewLab", draft);

        var issues = vm.Validation.Issues;
        var sb = new StringBuilder("Opened the lab builder with the draft. The user must enter the password and click Deploy; nothing was deployed.");
        sb.Append(issues.Count == 0
            ? " Validation: no problems."
            : $" Validation found {vm.Validation.Errors.Count()} error(s) and {vm.Validation.Warnings.Count()} warning(s):");
        foreach (var issue in issues.Take(25))
            sb.Append($"\n- {issue.Severity}: {issue.Message}");

        return sb.ToString();
    }
}

/// <summary>guest_run over GuestServices.Access. The approval card shows the script.</summary>
public sealed class AppGuestRunner : IGuestRunner
{
    public async Task<string> RunAsync(string vmName, string script, CancellationToken ct)
    {
        var result = await GuestServices.Access.RunAsync(vmName, script, cancellationToken: ct);
        return result.Success
            ? result.Text
            : throw new InvalidOperationException(result.Error!.ToString());
    }
}

/// <summary>guest_enable_ssh over GuestServices.Access, one VM at a time.</summary>
public sealed class AppGuestSsh : IGuestSshEnabler
{
    public async Task<string> EnableAsync(IReadOnlyList<string> vmNames, CancellationToken ct)
    {
        var results = await GuestServices.Access.EnableSshAsync(vmNames, cancellationToken: ct);
        return string.Join("\n", results.Select(r =>
            $"{r.VmName}: {(r.Success ? "enabled" : "failed")}" +
            (r.Changes.Count > 0 ? $" ({string.Join("; ", r.Changes)})" : "") +
            (r.Error is { } e ? $" - {e}" : "")));
    }
}

/// <summary>
/// cleanup_plan and cleanup_apply over the shared <see cref="CleanupService"/>. A plan is the scan
/// result; apply works only on findings of the latest plan, and the executor re-checks every action.
/// </summary>
public sealed class AppCleanupAssistant(CleanupService service) : ICleanupService
{
    private const int MaxFindings = 40;

    private readonly object _gate = new();
    private Dictionary<string, CleanupFinding> _plan = new(StringComparer.OrdinalIgnoreCase);

    public async Task<string> PlanAsync(CancellationToken ct)
    {
        var (findings, hostAvailable) = await service.ScanAsync(ct);
        lock (_gate) _plan = findings.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);

        return JsonSerializer.Serialize(new
        {
            total = findings.Count,
            shown = Math.Min(findings.Count, MaxFindings),
            hostDataAvailable = hostAvailable,
            note = hostAvailable ? null : "Hyper-V could not be read, so VM, disk, switch and adapter checks were skipped.",
            findings = findings.Take(MaxFindings).Select(f => new
            {
                id = f.Id,
                kind = f.Kind.ToString(),
                target = f.Target,
                severity = f.Severity.ToString(),
                reason = f.Reason,
                actions = f.Actions.Select(a => new { a.Description, a.Destructive }),
            }),
        });
    }

    public string? Validate(IReadOnlyList<string> findingIds)
    {
        lock (_gate)
        {
            var unknown = findingIds.Where(id => !_plan.TryGetValue(id, out var f) || f.Actions.Count == 0).ToList();
            return unknown.Count == 0
                ? null
                : $"Not in the latest plan, or nothing to do: {string.Join(", ", unknown)}. Call cleanup_plan again.";
        }
    }

    public string DescribeApply(IReadOnlyList<string> findingIds)
    {
        try
        {
            var dryRun = service.CreateExecutor().DryRun(ActionsFor(findingIds));
            var sb = new StringBuilder();
            foreach (var entry in dryRun)
            {
                sb.AppendLine($"* {entry.Action.Description}");
                if (entry.BlockedReason is not null) sb.AppendLine($"    BLOCKED: {entry.BlockedReason}");
                foreach (var touch in entry.Touches.Take(200)) sb.AppendLine($"    {touch}");
                if (entry.Touches.Count > 200) sb.AppendLine($"    ...and {entry.Touches.Count - 200} more");
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"Could not prepare the dry run: {ex.Message}";
        }
    }

    public async Task<string> ApplyAsync(IReadOnlyList<string> findingIds, CancellationToken ct)
    {
        var actions = ActionsFor(findingIds);

        // The user typed the confirmation for this exact list in the approval card.
        var typed = actions.Where(a => a.Destructive).ToDictionary(a => a.Id, a => a.ConfirmationName);
        var report = await service.CreateExecutor().ExecuteAsync(actions, typed, ct);

        var sb = new StringBuilder($"{report.Results.Count(r => r.Success)} of {report.Results.Count} actions succeeded.");
        foreach (var r in report.Results)
            sb.Append($"\n- {(r.Success ? "OK" : "FAILED")}: {r.Action.Description}: {r.Message}");
        sb.Append(report.LogPath is null ? "\nThe log could not be written." : $"\nLog: {report.LogPath}");
        return sb.ToString();
    }

    private List<CleanupAction> ActionsFor(IReadOnlyList<string> ids)
    {
        lock (_gate)
            return ids.Where(_plan.ContainsKey).SelectMany(id => _plan[id].Actions).ToList();
    }
}
