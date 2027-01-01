using LabManager.Azure;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV.Networking;
using LabManager.Hybrid.Cloud;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>What the executor of link plans works with. Tests replace the parts.</summary>
public sealed record LinkPlanServices
{
    public required IAzureSession Azure { get; init; }
    public required ILinkStore Links { get; init; }
    public required IGuestRunner Guests { get; init; }

    /// <summary>For NAT, routes and name rules of this host, and for the network adapter of the gateway machine.</summary>
    public required NetworkStepServices HostNetwork { get; init; }

    public PublicAddressService PublicAddress { get; init; } = new();

    /// <summary>How to wait between two looks. Tests do not wait.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
}

/// <summary>
/// Applies a link plan. Every step first looks at the live state and does what is left to do, so a second run after an
/// interruption finishes the work. The shared key is only in memory: it is read from Azure when a later run needs it.
/// </summary>
public sealed partial class LinkPlanExecutor : IPlanExecutor
{
    private readonly LinkPlanServices _services;
    private readonly LinkMachines _machines;

    private LinkPlanPayload _payload = new() { Link = null! };
    private NetworkStepExecutor? _network;
    private AzureReader? _reader;
    private AzureWriter? _writer;
    private AzureMachines? _azureMachines;
    private Action<string> _report = _ => { };

    // What this run knows and the live state does not show.

    private string? _key;
    private SecretRedactor _redactor = new(null);

    /// <summary>True when this run set a new key in Azure. The other end then needs it, whatever its state.</summary>
    private bool _isKeyNew;

    /// <summary>True when this run set the interface. Windows does not show its key, and not every version its encryption.</summary>
    private bool _isInterfaceSet;

    /// <summary>True when the tunnel has to be dialled again for changed settings to count.</summary>
    private bool _mustReconnect;

    /// <summary>True when this run has set up Routing and Remote Access.</summary>
    private bool _isVpnSetUp;

    /// <summary>Forwarders in Azure that were already there as wanted. They were not made for the link, so they stay when it goes.</summary>
    private readonly HashSet<SetAzureForwarder> _wasThere = [];

    /// <summary>Steps for this host itself that no longer fitted, with the reason.</summary>
    private readonly Dictionary<string, string> _leftForLater = new(StringComparer.Ordinal);

    public LinkPlanExecutor(LinkPlanServices services)
    {
        _services = services;
        _machines = new LinkMachines(services.Guests);
    }

    private AzureReader Reader => _reader ?? throw new InvalidOperationException("The plan has no steps in Azure.");
    private AzureWriter Writer => _writer ?? throw new InvalidOperationException("The plan has no steps in Azure.");
    private AzureMachines AzureGuests => _azureMachines ?? throw new InvalidOperationException("The plan has no steps in Azure.");

    /// <summary>
    /// Everything that can fail is tried before the first change: the sign-in, the entered key, every machine that a
    /// script runs in, and the public address that is about to be written into Azure.
    /// </summary>
    public Task PrepareAsync(PlanContext context, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        _payload = context.GetPayload<LinkPlanPayload>();
        _network = new NetworkStepExecutor(_payload.Network, _services.HostNetwork);

        if (context.Plan.Secrets.Any(s => s.Name == SharedKeys.SecretName)
            && SharedKeys.FindProblem(context.GetSecret(SharedKeys.SecretName)) is { } problem)
            throw new InvalidOperationException(problem);

        // The interface is told the address of the gateway, so that needs Azure too.
        if (_payload.Operations.Values.Any(o => o is AzureOperation or SetVpnInterface))
        {
            await _services.Azure.TryRestoreAsync(cancellationToken);
            var client = _services.Azure.GetArmClient();
            _reader = new AzureReader(client);
            _writer = new AzureWriter(client, _services.Delay);
            _azureMachines = new AzureMachines(client);
        }

        // The review may have promised to undo a change of this host's network. If that could not work, stop here.
        await _network.PrepareAsync(cancellationToken);

        var machines = _payload.Operations.Values.OfType<GuestOperation>().Select(o => o.Machine).DistinctBy(m => m.Id).ToList();
        if (machines.Count > 0) context.ReportProgress("Checking that the machines can be reached");
        await Parallel.ForEachAsync(machines, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (machine, ct) => await _machines.AnswerAsync(machine, ct));

        foreach (var forwarder in _payload.Operations.Values.OfType<SetAzureForwarder>())
        {
            context.ReportProgress($"Looking at the forwarders of '{ResourceIds.NameOf(forwarder.MachineId)}' in Azure");
            if ((await CheckForwarderAsync(forwarder, cancellationToken)).State == StepCheckState.Applied && forwarder.Replaces is null) _wasThere.Add(forwarder);
        }

        if (_payload is { SeenAddress: { } planned, Link.HyperV.Gateway: { } gateway })
        {
            context.ReportProgress("Checking the public address");
            var (seen, reason) = await _machines.FindPublicAddressAsync(gateway, _services.PublicAddress, cancellationToken);
            if (seen is null) throw new PlanOutOfDateException($"'{gateway.Name}' no longer reaches the internet. Nothing was changed.{PublicAddressService.Explain(reason)}");
            EnsureAddress(gateway, seen, planned);
        }

        return true;
    });

    public Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken) => GuardAsync(() =>
        _network?.Handles(step) == true ? CheckHostStepAsync(_network, step, cancellationToken)
            : OutliveRestartAsync(OperationOf(step), context, () => CheckAsync(OperationOf(step), cancellationToken), cancellationToken));

    public Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (_network?.Handles(step) == true)
        {
            await ApplyHostStepAsync(_network, step, context, cancellationToken);
            return true;
        }

        _report = text => context.ReportProgress(_redactor.Redact(text));
        var operation = OperationOf(step);

        // An earlier run started it, or someone else is changing the same resource.
        if (check is { State: StepCheckState.InProgress, ResourceId: { } id })
        {
            await (operation is DeleteAzureResource
                ? Writer.WaitUntilGoneAsync(id, _report, cancellationToken, GatewayLimit)
                : Writer.WaitUntilReadyAsync(id, _report, cancellationToken, GatewayLimit));
            if ((await CheckAsync(operation, cancellationToken)).State == StepCheckState.Applied) return true;
        }

        return await OutliveRestartAsync(operation, context, async () =>
        {
            await ApplyAsync(operation, context, cancellationToken);
            return true;
        }, cancellationToken);
    });

    // --- The network of this host ---------------------------------------------------------------

    /// <summary>
    /// The host's own way to Azure is an extra: the link works without it. It comes last, often an hour after the review.
    /// By then a connection can stand against it that was opened since, or nobody is there any more to notice a loss.
    /// </summary>
    private bool IsExtra(ChangeStep step) => _payload.Network[step.Id] is RouteChange { After: not null } or NameRuleChange { After: not null };

    private async Task<StepCheck> CheckHostStepAsync(NetworkStepExecutor network, ChangeStep step, CancellationToken ct)
    {
        if (_leftForLater.TryGetValue(step.Id, out var reason)) return StepCheck.Applied($"Still to do. {reason}");

        try
        {
            return await network.CheckAsync(step, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsExtra(step))
        {
            return StepCheck.NotApplied(ex.Message);
        }
    }

    private async Task ApplyHostStepAsync(NetworkStepExecutor network, ChangeStep step, PlanContext context, CancellationToken ct)
    {
        try
        {
            await network.ApplyAsync(step, context, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsExtra(step))
        {
            if (!await IsAsBeforeAsync(_payload.Network[step.Id])) throw;

            _leftForLater[step.Id] = ex.Message;
            context.Log($"The link works, but this is still to do: {step.Title}. {ex.Message} The diagnosis of the link offers it again.", PlanLogLevel.Warning);
        }
    }

    /// <summary>
    /// True when a change that failed has left nothing behind: it was not made, or it was undone again. That it cannot be
    /// told counts as no.
    /// </summary>
    private async Task<bool> IsAsBeforeAsync(NetworkChange change)
    {
        if (change.Reverse() is not { } undone) return false;

        try
        {
            return undone.Check(await _services.HostNetwork.Reader.ReadAsync(undone.GetParts())).State == StepCheckState.Applied;
        }
        catch (PlanOutOfDateException)
        {
            // Something else has set it since the review, so the change was never made.
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private LinkOperation OperationOf(ChangeStep step) =>
        _payload.Operations.TryGetValue(step.Id, out var operation)
            ? operation
            : throw new InvalidOperationException($"The plan does not say how to do this: {step.Title}.");

    private Task<StepCheck> CheckAsync(LinkOperation operation, CancellationToken ct) => operation switch
    {
        SaveLink save => Task.FromResult(CheckSaved(save)),
        ForgetLink forget => Task.FromResult(FindRecord(forget.LinkId) is null ? StepCheck.Applied() : StepCheck.NotApplied()),
        AzureOperation azure => CheckAzureAsync(azure, ct),
        RemoveGatewayAdapter remove => CheckRemovedAdapterAsync(remove, ct),
        GuestOperation guest => CheckMachineAsync(guest, ct),
        _ => throw NotKnown(operation),
    };

    private Task ApplyAsync(LinkOperation operation, PlanContext context, CancellationToken ct)
    {
        switch (operation)
        {
            case SaveLink save:
                _services.Links.Save(RecordOf(save));
                return Task.CompletedTask;
            case ForgetLink forget:
                _services.Links.Delete(forget.LinkId);
                return Task.CompletedTask;
            case AzureOperation azure:
                return ApplyAzureAsync(azure, context, ct);
            case RemoveGatewayAdapter remove:
                return RemoveAdapterAsync(remove, context, ct);
            case GuestOperation guest:
                return ApplyMachineAsync(guest, context, ct);
            default:
                throw NotKnown(operation);
        }
    }

    // --- Lab Manager's own list -------------------------------------------------------------

    private LinkRecord? FindRecord(Guid linkId) => _services.Links.Load().Records.FirstOrDefault(r => r.Link.Id == linkId);

    private LinkRecord RecordOf(SaveLink save) => _wasThere.Count == 0 ? save.Record : save.Record with
    {
        Owned = [.. save.Record.Owned.Where(o => o.Kind != OwnedKind.AzureForwarder || !_wasThere.Any(f => ResourceIds.Same(f.MachineId, o.Id) && f.Zone == o.Value))],
    };

    private StepCheck CheckSaved(SaveLink save)
    {
        var current = FindRecord(save.Record.Link.Id);

        // A plan saves a link when it begins and when it is done. In another run, what was saved at the end covers the beginning.
        var saved = save.Record.IsUnfinished ? _payload.Operations.Values.OfType<SaveLink>().Where(s => s.Record.Link.Id == save.Record.Link.Id) : [save];
        if (current is not null && saved.Any(s => current.HasSameContentAs(RecordOf(s)))) return StepCheck.Applied();

        if (current?.ChangedAt != save.BasedOn)
            throw new PlanOutOfDateException($"The link '{save.Record.Link.Name}' was changed since this plan was made. Make a new one.");
        return StepCheck.NotApplied();
    }

    // --- Shared by all steps ------------------------------------------------------------------

    private static NotSupportedException NotKnown(LinkOperation operation) =>
        new($"This version of Lab Manager cannot apply '{operation.GetType().Name}'.");

    private static void EnsureAddress(MachineRef machine, PublicAddressFacts seen, Ipv4Address? planned)
    {
        if (seen.Single is not { } single)
            throw new PlanOutOfDateException(
                $"The public address of '{machine.Name}' changes from request to request: {string.Join(", ", seen.Addresses)}. A link needs one that stays.");
        if (planned is { } expected && single != expected)
            throw new PlanOutOfDateException(
                $"'{machine.Name}' is seen on the internet as {single}, but the plan was made for {expected}. Make a new plan.");
    }

    /// <summary>
    /// Makes errors readable, and hides the shared key in them. The plan runner only knows a key that the user entered,
    /// not one that this run made or read.
    /// </summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or AccessDeniedException))
        {
            var text = _redactor.Redact(ErrorText.Of(ex));
            throw ex is PlanOutOfDateException ? new PlanOutOfDateException(text) : new InvalidOperationException(text);
        }
    }

    private void Remember(string key)
    {
        _key = key;
        _redactor = new SecretRedactor([key]);
    }

    /// <summary>The key for a connection that gets a new one.</summary>
    private string NewKey(KeySource source, PlanContext context)
    {
        if (!_isKeyNew) Remember(source == KeySource.Entered ? context.GetSecret(SharedKeys.SecretName) : SharedKeys.Generate());
        return _key!;
    }

    /// <summary>The key that a connection has. Azure keeps it, so a second run gets the same one.</summary>
    private async Task<string> KeyOfAsync(string connectionId, CancellationToken ct)
    {
        if (_key is null)
            Remember(await Reader.GetSharedKeyAsync(connectionId, ct) is { Length: > 0 } key
                ? key
                : throw new InvalidOperationException($"The connection '{ResourceIds.NameOf(connectionId)}' has no shared key. Repair the link with a new key."));
        return _key!;
    }

    /// <summary>Tries something that can fail for a moment, for example until Windows shows a new network adapter.</summary>
    private async Task<T> RetryAsync<T>(int attempts, TimeSpan pause, Func<Task<T>> work, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await work();
            }
            catch (GuestException) when (attempt < attempts)
            {
                await _services.Delay(pause, ct);
            }
        }
    }
}
