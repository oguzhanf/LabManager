using System.Text.Json.Nodes;
using Azure.ResourceManager;
using LabManager.Core.Plans;

namespace LabManager.Azure.Arm;

/// <summary>
/// Applies plans made with <see cref="ArmPlanBuilder"/>.
///
/// It never trusts what the plan remembers about Azure. Each step reads the resource and finds one of three
/// things: it is as wanted, and there is nothing to do; it is as it was at the review, and the change is made; it is
/// anything else, and the plan is out of date.
/// </summary>
public sealed class ArmPlanExecutor : IPlanExecutor
{
    public const string Kind = "azure.resources";

    /// <summary>How often a change is tried again when someone else changed the resource at the same moment.</summary>
    private const int OverwriteAttempts = 3;

    private readonly IAzureSession _session;
    private readonly Func<ArmClient, ArmApi> _createApi;
    private readonly HashSet<string> _created = new(StringComparer.Ordinal);

    private ArmApi? _api;
    private Dictionary<string, ArmChange> _changes = [];

    public ArmPlanExecutor(IAzureSession session) : this(session, client => new ArmApi(client)) { }

    internal ArmPlanExecutor(IAzureSession session, Func<ArmClient, ArmApi> createApi)
    {
        _session = session;
        _createApi = createApi;
    }

    private ArmApi Api => _api ?? throw new InvalidOperationException("The plan was not prepared.");

    public async Task PrepareAsync(PlanContext context, CancellationToken cancellationToken)
    {
        var payload = context.GetPayload<ArmPlanPayload>();
        await ConnectAsync(_session, payload.TenantId, payload.TenantName, cancellationToken);
        _api = _createApi(_session.GetArmClient());
        _changes = payload.Changes.ToDictionary(c => c.StepId, StringComparer.Ordinal);
    }

    /// <summary>Brings the sign-in back without a window, and makes sure that it is the one the plan was made with.</summary>
    public static async Task ConnectAsync(IAzureSession session, string tenantId, string tenantName, CancellationToken cancellationToken)
    {
        if (!session.Current.IsSignedIn) await session.TryRestoreAsync(cancellationToken);

        var current = session.Current;
        if (!current.IsSignedIn) throw new AzureNotSignedInException(current);
        if (!ArmId.Same(current.Tenant?.TenantId, tenantId))
            throw new InvalidOperationException(
                $"This plan is for the directory {tenantName}, and you are signed in to {current.Tenant?.DisplayName}. Nothing was changed.");
    }

    public async Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken)
    {
        var change = _changes[step.Id];
        if (change.Prepares is { } next && context.Plan.Steps.FirstOrDefault(s => s.Id == next) is { } prepared
            && (await CheckAsync(prepared, context, cancellationToken)).State == StepCheckState.Applied)
            return StepCheck.Applied("Not needed: the change it was for is in place.", change.ResourceId);

        if (change.Operation == ArmOperation.Power) return await CheckPowerAsync(change, cancellationToken);

        var live = await Api.GetAsync(change.ResourceId, cancellationToken);
        var check = change.Operation switch
        {
            ArmOperation.Register => CheckRegistration(live),
            ArmOperation.Create => CheckCreate(step, change, live),
            ArmOperation.Update => CheckUpdate(step, change, live),
            ArmOperation.Sync => CheckSync(step, change, live),
            _ => CheckDelete(step, change, live),
        };

        if (change.Contents is { } reviewed && check.State == StepCheckState.NotApplied) await RequireSameContentsAsync(change.ResourceId, reviewed, cancellationToken);
        return check;
    }

    private async Task RequireSameContentsAsync(string groupId, IReadOnlyList<string> reviewed, CancellationToken cancellationToken)
    {
        var now = await Api.ListAsync($"{groupId}/resources", ArmTypes.Get(ArmTypes.ResourceGroups).ApiVersion, cancellationToken);
        if (now.FirstOrDefault(r => !reviewed.Contains(r.Id(), StringComparer.OrdinalIgnoreCase)) is { } added)
            throw new PlanOutOfDateException($"'{added.Name()}' came into the resource group '{ArmId.NameOf(groupId)}' after you reviewed the plan.");
    }

    private StepCheck CheckCreate(ChangeStep step, ArmChange change, JsonObject? live)
    {
        // A peering whose other side was deleted has every value that is wanted and never works again.
        if (live is null || live.Text("properties.peeringState") == "Disconnected") return StepCheck.NotApplied();

        var difference = ArmJson.FindDifference(change.Body, live);
        if (difference is not null && !_created.Contains(step.Id))
            throw new PlanOutOfDateException(
                $"{step.Resource.Kind} '{step.Resource.Name}' exists by now, with another {Readable(difference)} than planned.");

        return FromState(live, change.ResourceId,
            difference is null ? "" : $"Azure shows {Readable(difference)} differently from what was sent.");
    }

    private static StepCheck CheckUpdate(ChangeStep step, ArmChange change, JsonObject? live)
    {
        if (live is null) throw new PlanOutOfDateException($"{step.Resource.Kind} '{step.Resource.Name}' does not exist any more.");
        if (ArmJson.Has(live, change.Body)) return FromState(live, change.ResourceId);

        return ArmJson.FindConflict(change.Body!, change.AtReview, live) is { } conflict
            ? throw new PlanOutOfDateException(
                $"{Capital(Readable(conflict))} of '{step.Resource.Name}' was changed after you reviewed the plan.")
            : StepCheck.NotApplied();
    }

    private static StepCheck CheckDelete(ChangeStep step, ArmChange change, JsonObject? live)
    {
        if (live is null) return StepCheck.Applied();
        if (ArmApi.StateOf(live) == "Deleting") return StepCheck.InProgress("Azure is deleting it.", change.ResourceId);

        return change.AtReview is { } atReview && !ArmJson.Has(live, atReview)
            ? throw new PlanOutOfDateException($"'{step.Resource.Name}' is not the {step.Resource.Kind.ToLowerInvariant()} you reviewed.")
            : StepCheck.NotApplied();
    }

    private static StepCheck CheckSync(ChangeStep step, ArmChange change, JsonObject? live) =>
        live is null ? throw new PlanOutOfDateException($"The peering '{step.Resource.Name}' does not exist any more.")
        : HasOldRanges(live) ? StepCheck.NotApplied()
        : FromState(live, change.ResourceId);

    /// <summary>
    /// True when a side of a peering still uses address ranges the other network does not have any more. Azure keeps
    /// both lists on it: the ranges that are connected, and those the other network has now.
    /// </summary>
    internal static bool HasOldRanges(JsonNode? peering)
    {
        var used = peering.Texts("properties.remoteAddressSpace.addressPrefixes");
        var current = peering.Texts("properties.remoteVirtualNetworkAddressSpace.addressPrefixes");
        return used.Count > 0 && current.Count > 0
            ? !used.Order(StringComparer.Ordinal).SequenceEqual(current.Order(StringComparer.Ordinal))
            : peering.Text("properties.peeringSyncLevel") is "LocalNotInSync" or "LocalAndRemoteNotInSync"; // "local" is this side
    }

    private static StepCheck CheckRegistration(JsonObject? provider) => provider.Text("registrationState").ToLowerInvariant() switch
    {
        "registered" => StepCheck.Applied(),
        "registering" => StepCheck.InProgress("Azure is registering it."),
        _ => StepCheck.NotApplied(),
    };

    private async Task<StepCheck> CheckPowerAsync(ArmChange change, CancellationToken cancellationToken)
    {
        var view = await Api.GetAsync(change.ResourceId, cancellationToken, "/instanceView")
            ?? throw new PlanOutOfDateException($"The virtual machine '{ArmId.NameOf(change.ResourceId)}' does not exist any more.");

        var state = PowerState(view);
        return state == (change.Start ? "running" : "deallocated")
            ? StepCheck.Applied(resourceId: change.ResourceId)
            : StepCheck.NotApplied($"The machine is {state}.");
    }

    /// <summary>"running", "deallocated", "stopped" and so on, from a machine's instance view.</summary>
    internal static string PowerState(JsonNode? view)
    {
        const string prefix = "PowerState/";
        return view.Items("statuses").Select(s => s.Text("code"))
            .FirstOrDefault(c => c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..].ToLowerInvariant() ?? "";
    }

    /// <summary>The values are as wanted. Whether Azure has finished with them is another question.</summary>
    private static StepCheck FromState(JsonObject live, string resourceId, string note = "")
    {
        var state = ArmApi.StateOf(live);
        return ArmApi.HasFailed(state) ? StepCheck.NotApplied($"An earlier attempt ended with the state {state}.")
            : ArmApi.IsChanging(state) ? StepCheck.InProgress($"Azure is still working on it: {state}.", resourceId)
            : StepCheck.Applied(note, resourceId);
    }

    public async Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken cancellationToken)
    {
        var change = _changes[step.Id];

        if (check.State == StepCheckState.InProgress)
        {
            await (change.Operation switch
            {
                ArmOperation.Delete => Api.WaitUntilGoneAsync(change.ResourceId, cancellationToken, context.ReportProgress),
                ArmOperation.Register => Api.WaitUntilRegisteredAsync(change.ResourceId, cancellationToken, context.ReportProgress),
                _ => Api.WaitUntilReadyAsync(change.ResourceId, cancellationToken, context.ReportProgress),
            });
            return;
        }

        switch (change.Operation)
        {
            case ArmOperation.Create:
                await Api.PutAsync(change.ResourceId, change.Body!, cancellationToken, onProgress: context.ReportProgress);
                _created.Add(step.Id);
                break;

            case ArmOperation.Update:
                await UpdateAsync(step, change, context, cancellationToken);
                break;

            case ArmOperation.Delete:
                await Api.DeleteAsync(change.ResourceId, cancellationToken, context.ReportProgress);
                break;

            case ArmOperation.Power:
                await Api.PostAsync(change.ResourceId, change.Start ? "start" : "deallocate", cancellationToken, onProgress: context.ReportProgress);
                break;

            case ArmOperation.Sync:
                var peering = await Api.GetAsync(change.ResourceId, cancellationToken)
                    ?? throw new PlanOutOfDateException($"The peering '{step.Resource.Name}' does not exist any more.");
                await Api.PutAsync(change.ResourceId, ForUpdate(peering, ArmTypes.Find(change.ResourceId)), cancellationToken,
                    onProgress: context.ReportProgress, query: "syncRemoteAddressSpace=true");
                break;

            case ArmOperation.Register:
                await Api.PostAsync(change.ResourceId, "register", cancellationToken);
                await Api.WaitUntilRegisteredAsync(change.ResourceId, cancellationToken, context.ReportProgress);
                break;
        }
    }

    /// <summary>
    /// Changes the resource as it is now, not as it was read before: whatever the plan does not mention stays. The
    /// ETag makes Azure refuse when somebody else was faster, and then the resource is read again.
    /// </summary>
    private async Task UpdateAsync(ChangeStep step, ArmChange change, PlanContext context, CancellationToken cancellationToken)
    {
        var type = ArmTypes.Find(change.ResourceId);

        for (var attempt = 1; ; attempt++)
        {
            var live = await Api.GetAsync(change.ResourceId, cancellationToken);
            if (CheckUpdate(step, change, live).State == StepCheckState.Applied) return;
            var etag = live.Text("etag") is { Length: > 0 } tag ? tag : null;

            try
            {
                if (type?.UpdatesWithPatch == true)
                    await Api.PatchAsync(change.ResourceId, change.Body!, cancellationToken, etag, context.ReportProgress);
                else
                    await Api.PutAsync(change.ResourceId, ForUpdate(ArmJson.Merge(live!, change.Body!), type), cancellationToken, etag, context.ReportProgress);
                return;
            }
            catch (ArmException ex) when (ex.IsOverwrite && attempt < OverwriteAttempts)
            {
                context.Log($"'{step.Resource.Name}' was changed by someone else at the same moment. Checking it again.");
            }
        }
    }

    /// <summary>The resource without what Azure only reports, and without the lists it must keep as they are.</summary>
    private static JsonObject ForUpdate(JsonObject resource, ArmType? type)
    {
        resource.Remove("etag");
        if (resource["properties"] is JsonObject properties)
            foreach (var name in (type?.LeftOut ?? []).Append("provisioningState")) properties.Remove(name);
        return resource;
    }

    /// <summary>"properties.addressSpace.addressPrefixes" is "address space address prefixes".</summary>
    private static string Readable(string path)
    {
        var words = path.Replace("properties.", "").Replace('.', ' ');
        return string.Concat(words.Select((c, i) => char.IsUpper(c) && i > 0 && char.IsLower(words[i - 1]) ? $" {char.ToLowerInvariant(c)}" : c.ToString()));
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
