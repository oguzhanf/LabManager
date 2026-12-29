namespace LabManager.Core.Capabilities;

/// <summary>
/// Checks the registered capabilities and keeps the latest result of each.
///
/// Dependencies are checked first. A capability whose dependency does not work is reported as Blocked and
/// names it, instead of adding an error of its own that only repeats the cause. A check that throws or
/// takes too long is Unknown: nothing is called Ready unless a check said so.
/// </summary>
public sealed class CapabilityService : IDisposable
{
    public static readonly TimeSpan DefaultCheckTimeout = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, ICapabilityProvider> _byId = new(StringComparer.Ordinal);
    private readonly List<ICapabilityProvider> _dependenciesFirst = [];
    private readonly IAccessPolicy _access;
    private readonly TimeProvider _time;
    private readonly TimeSpan _checkTimeout;

    private readonly object _gate = new();
    private readonly Dictionary<string, CapabilityStatus> _current = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _oneCheckAtATime = new(1, 1);

    /// <exception cref="ArgumentException">Two capabilities share an id, or they depend on each other in a circle.</exception>
    public CapabilityService(
        IEnumerable<ICapabilityProvider> providers,
        IAccessPolicy access,
        TimeProvider? time = null,
        TimeSpan? checkTimeout = null)
    {
        _access = access;
        _time = time ?? TimeProvider.System;
        _checkTimeout = checkTimeout ?? DefaultCheckTimeout;

        foreach (var provider in providers)
        {
            if (!_byId.TryAdd(provider.Definition.Id, provider))
                throw new ArgumentException($"Capability '{provider.Definition.Id}' is registered twice.", nameof(providers));
        }

        SortDependenciesFirst();

        foreach (var provider in _byId.Values)
            _current[provider.Definition.Id] = NotChecked(provider.Definition);

        _access.Changed += OnAccessChanged;
    }

    /// <summary>
    /// Raised with the new status whenever one changes, on whichever thread found it. Handlers must not throw.
    /// </summary>
    public event EventHandler<CapabilityStatus>? StatusChanged;

    /// <summary>The latest status of every capability, ordered by area and then by its place in the area.</summary>
    public IReadOnlyList<CapabilityStatus> Current
    {
        get
        {
            lock (_gate) return Sort(_current.Values);
        }
    }

    /// <summary>
    /// What the user should know about without looking for it: something that does not work until it is set up,
    /// in an area the user lets the app manage. What is only blocked by it is left out.
    /// </summary>
    public IReadOnlyList<CapabilityStatus> NeedAttention =>
        Current.Where(s => s.State == ReadinessState.NeedsSetup && !s.Definition.IsOptional && _access.CanManage(s.Definition.Area)).ToList();

    /// <summary>The latest status of one capability, or null when none has this id.</summary>
    public CapabilityStatus? Find(string id)
    {
        lock (_gate) return _current.GetValueOrDefault(id);
    }

    public Task<IReadOnlyList<CapabilityStatus>> CheckAllAsync(CancellationToken cancellationToken = default) =>
        CheckAsync(_dependenciesFirst, cancellationToken);

    /// <summary>
    /// Checks one capability again together with everything it depends on and everything that depends on it.
    /// Use after a fix, which often changes more than the capability it was offered for.
    /// </summary>
    public async Task<CapabilityStatus> CheckAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!_byId.ContainsKey(id)) throw new ArgumentException($"No capability has the id '{id}'.", nameof(id));

        var related = RelatedTo(id);
        await CheckAsync(_dependenciesFirst.Where(p => related.Contains(p.Definition.Id)).ToList(), cancellationToken);
        return Find(id)!;
    }

    public void Dispose() => _access.Changed -= OnAccessChanged;

    private async Task<IReadOnlyList<CapabilityStatus>> CheckAsync(
        IReadOnlyList<ICapabilityProvider> dependenciesFirst, CancellationToken cancellationToken)
    {
        // Overlapping runs could store an older result over a newer one.
        await _oneCheckAtATime.WaitAsync(cancellationToken);
        try
        {
            var running = new Dictionary<string, Task<CapabilityStatus>>(StringComparer.Ordinal);

            foreach (var provider in dependenciesFirst)
                running[provider.Definition.Id] = EvaluateAsync(
                    provider,
                    provider.Definition.DependsOn.Where(running.ContainsKey).Select(d => running[d]).ToList(),
                    cancellationToken);

            return Sort(await Task.WhenAll(running.Values));
        }
        finally
        {
            _oneCheckAtATime.Release();
        }
    }

    private async Task<CapabilityStatus> EvaluateAsync(
        ICapabilityProvider provider, IReadOnlyList<Task<CapabilityStatus>> dependencies, CancellationToken cancellationToken)
    {
        await Task.WhenAll(dependencies);

        var definition = provider.Definition;
        CapabilityStatus status;

        if (_access.GetLevel(definition.Area) == AccessLevel.Off)
        {
            status = TurnedOff(definition);
        }
        else if (FindBlockers(definition) is { Count: > 0 } blockers)
        {
            status = new CapabilityStatus
            {
                Definition = definition,
                BlockedBy = blockers.Select(b => b.Id).ToList(),
                Report = new CapabilityReport
                {
                    State = ReadinessState.Blocked,
                    Summary = $"Needs {string.Join(" and ", blockers.Select(b => b.Evidence.Label))} first.",
                    Evidence = blockers.Select(b => b.Evidence).ToList(),
                },
            };
        }
        else
        {
            status = new CapabilityStatus
            {
                Definition = definition,
                Report = await RunCheckAsync(provider, cancellationToken),
            };
        }

        return Store(status with { CheckedAt = _time.GetUtcNow() });
    }

    private async Task<CapabilityReport> RunCheckAsync(ICapabilityProvider provider, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            // Task.Run: a check can block in WMI before its first await, which must not hold up the caller
            // or the other checks. WaitAsync: it may also ignore the token.
            return await Task.Run(() => provider.CheckAsync(stop.Token), cancellationToken)
                       .WaitAsync(_checkTimeout, _time, cancellationToken)
                   ?? CapabilityReport.Unknown("The check returned no result.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return ex is TimeoutException
                ? CapabilityReport.Unknown($"The check did not finish within {_checkTimeout.TotalSeconds:0} seconds.")
                : CapabilityReport.Unknown("The check failed.",
                    new CapabilityEvidence("Error", ex.Message, EvidenceOutcome.Fail));
        }
        finally
        {
            await stop.CancelAsync();
        }
    }

    /// <summary>
    /// The dependencies that stop this capability. A dependency that is only Unknown does not: its own check
    /// failed, but this one may still get a clear answer.
    /// </summary>
    private List<(string Id, CapabilityEvidence Evidence)> FindBlockers(CapabilityDefinition definition)
    {
        var blockers = new List<(string, CapabilityEvidence)>();

        foreach (var id in definition.DependsOn)
        {
            var dependency = Find(id);

            if (dependency is null)
                blockers.Add((id, new CapabilityEvidence($"'{id}'", "This capability is not part of this build.", EvidenceOutcome.Fail)));
            else if (dependency.State is ReadinessState.NeedsSetup or ReadinessState.Blocked
                     or ReadinessState.Unsupported or ReadinessState.Off)
                blockers.Add((id, new CapabilityEvidence(
                    dependency.Definition.Title, dependency.Report.Summary, EvidenceOutcome.Fail)));
        }

        return blockers;
    }

    private CapabilityStatus Store(CapabilityStatus status)
    {
        // The area may have been turned off while its check ran: that result must not replace Off.
        if (status.State != ReadinessState.Off && _access.GetLevel(status.Definition.Area) == AccessLevel.Off)
            status = TurnedOff(status.Definition) with { CheckedAt = status.CheckedAt };

        lock (_gate) _current[status.Definition.Id] = status;
        StatusChanged?.Invoke(this, status);
        return status;
    }

    /// <summary>Keeps <see cref="Current"/> true between checks when an area is turned off or on.</summary>
    private void OnAccessChanged(object? sender, AccessLevelChangedEventArgs e)
    {
        if (e.OldLevel != AccessLevel.Off && e.NewLevel != AccessLevel.Off) return;

        foreach (var definition in _byId.Values.Select(p => p.Definition).Where(d => d.Area == e.Area))
            Store(e.NewLevel == AccessLevel.Off ? TurnedOff(definition) : NotChecked(definition));
    }

    private static CapabilityStatus NotChecked(CapabilityDefinition definition) => new()
    {
        Definition = definition,
        Report = CapabilityReport.Unknown("Not checked yet."),
    };

    private static CapabilityStatus TurnedOff(CapabilityDefinition definition) => new()
    {
        Definition = definition,
        Report = new CapabilityReport
        {
            State = ReadinessState.Off,
            Summary = $"Not checked, because {AreaCatalog.Get(definition.Area).Title} is set to Off.",
        },
    };

    private static List<CapabilityStatus> Sort(IEnumerable<CapabilityStatus> statuses) =>
        statuses
            .OrderBy(s => s.Definition.Area)
            .ThenBy(s => s.Definition.Order)
            .ThenBy(s => s.Definition.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private HashSet<string> RelatedTo(string id)
    {
        var related = new HashSet<string>(StringComparer.Ordinal) { id };

        void AddDependencies(string from)
        {
            foreach (var dependency in _byId[from].Definition.DependsOn.Where(_byId.ContainsKey))
                if (related.Add(dependency)) AddDependencies(dependency);
        }

        AddDependencies(id);

        // The list is in dependency order, so one pass finds every direct and indirect dependent.
        var dependents = new HashSet<string>(StringComparer.Ordinal) { id };
        foreach (var definition in _dependenciesFirst.Select(p => p.Definition))
            if (definition.DependsOn.Any(dependents.Contains)) dependents.Add(definition.Id);

        related.UnionWith(dependents);
        return related;
    }

    private void SortDependenciesFirst()
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();

        void Visit(ICapabilityProvider provider)
        {
            var id = provider.Definition.Id;
            if (done.Contains(id)) return;

            if (path.Contains(id))
                throw new ArgumentException(
                    $"Capabilities depend on each other in a circle: {string.Join(" -> ", path.SkipWhile(p => p != id).Append(id))}.");

            path.Add(id);
            foreach (var dependency in provider.Definition.DependsOn)
                if (_byId.TryGetValue(dependency, out var next)) Visit(next);
            path.RemoveAt(path.Count - 1);

            done.Add(id);
            _dependenciesFirst.Add(provider);
        }

        foreach (var provider in _byId.Values) Visit(provider);
    }
}
