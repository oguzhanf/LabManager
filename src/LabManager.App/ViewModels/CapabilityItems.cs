using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Core.Capabilities;
using Microsoft.UI.Xaml;

namespace LabManager.App.ViewModels;

/// <summary>An area on the Capabilities page: its level, and what works in it.</summary>
public sealed class AreaItem(AreaInfo info) : ObservableItem
{
    public CapabilityArea Area { get; } = info.Area;
    public string Title { get; } = info.Title;
    public string Description { get; } = info.Description;

    public string Glyph { get; } = info.Area switch
    {
        CapabilityArea.Labs => "\uE821",
        CapabilityArea.Machines => "\uE977",
        CapabilityArea.Network => "\uE968",
        CapabilityArea.Azure => "\uE753",
        CapabilityArea.Hybrid => "\uE71B",
        CapabilityArea.Guests => "\uE756",
        CapabilityArea.HostScripts => "\uE943",
        CapabilityArea.Cleanup => "\uE74D",
        _ => "\uE8BD",
    };

    /// <summary>What the level that is set now allows.</summary>
    public string LevelMeans => AppServices.Access.GetLevel(Area) switch
    {
        AccessLevel.Off => "Hidden. Nothing in this area runs.",
        AccessLevel.View => info.ViewMeans,
        _ => info.ManageMeans,
    };

    public ObservableCollection<CapabilityItem> Capabilities { get; } = [];

    /// <summary>What the filter leaves of <see cref="Capabilities"/>.</summary>
    public ObservableCollection<CapabilityItem> Shown { get; } = [];

    public Visibility Visibility { get; private set; }

    public void OnLevelChanged() => Raise(nameof(LevelMeans));

    /// <param name="onlyAttention">Leaves only what does not fully work.</param>
    public void Filter(bool onlyAttention)
    {
        var wanted = Capabilities.Where(c => !onlyAttention || c.NeedsAttention).ToList();
        if (!wanted.SequenceEqual(Shown))
        {
            Shown.Clear();
            foreach (var item in wanted) Shown.Add(item);
        }

        Visibility = Show.If(!onlyAttention || wanted.Count > 0);
        Raise(nameof(Visibility));
    }
}

/// <summary>One observed fact.</summary>
public sealed record EvidenceItem(StatusLook Look, string Label, string Value, string Source);

/// <summary>Something that Lab Manager can do about a capability.</summary>
/// <param name="hasButton">False when it is the only one: its button is in the header.</param>
public sealed class FixItem(CapabilityFix fix, bool hasButton)
{
    internal CapabilityFix Fix { get; } = fix;
    public string Title => Fix.Title;
    public string Description => Fix.Description;
    public Visibility ButtonVisibility { get; } = Show.If(hasButton);
}

/// <summary>A capability with its latest result. Updated in place, so an open one stays open.</summary>
public sealed class CapabilityItem : ObservableItem
{
    private CapabilityStatus _status;

    public CapabilityItem(CapabilityStatus status) => _status = status;

    public string Id => _status.Definition.Id;
    public string Title => _status.Definition.Title;
    public string Description => _status.Definition.Description;
    public string Summary => _status.Report.Summary;

    public StatusLook Look => IsNotChecked ? new StatusLook(StatusKind.Progress, "Checking") : Status.Of(_status.State);

    private bool IsNotChecked => _status is { CheckedAt: null, State: ReadinessState.Unknown };

    public bool NeedsAttention => _status.State is ReadinessState.NeedsSetup or ReadinessState.Limited or ReadinessState.Blocked
        || _status is { State: ReadinessState.Unknown, CheckedAt: not null };

    public IReadOnlyList<EvidenceItem> Evidence => _status.Report.Evidence
        .Select(e => new EvidenceItem(e.Outcome switch
        {
            EvidenceOutcome.Pass => new(StatusKind.Success, ""),
            EvidenceOutcome.Warning => new(StatusKind.Caution, ""),
            EvidenceOutcome.Fail => new(StatusKind.Critical, ""),
            _ => new(StatusKind.Neutral, ""),
        }, e.Label, e.Value, e.Source ?? ""))
        .ToList();

    /// <summary>What it depends on, each with its own state.</summary>
    public IReadOnlyList<StatusLook> Needs => _status.Definition.DependsOn
        .Select(id => AppServices.Capabilities.Find(id) is { } other
            ? Status.Of(other.State) with { Text = other.Definition.Title }
            : new StatusLook(StatusKind.Neutral, id))
        .ToList();

    public Visibility NeedsVisibility => Show.If(_status.Definition.DependsOn.Count > 0);

    public string ManualAction => _status.Report.ManualAction ?? "";

    internal CapabilityLink? Link => _status.Report.Link;
    public string LinkTitle => Link?.Title ?? "";

    /// <summary>The first one, for the header.</summary>
    internal CapabilityFix? Fix => _status.Report.Fixes.FirstOrDefault();
    public string FixTitle => Fix?.Title ?? "";
    public Visibility FixVisibility => Show.IfAny(Fix);

    public IReadOnlyList<FixItem> Fixes => _status.Report.Fixes.Select(f => new FixItem(f, hasButton: _status.Report.Fixes.Count > 1)).ToList();

    public string Checked => _status.CheckedAt is { } at ? $"Checked {Format.When(at)}" : "";

    private bool _isOpen;

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            _isOpen = value;
            Raise(nameof(IsOpen));
        }
    }

    public void Update(CapabilityStatus status)
    {
        _status = status;
        RaiseAll();
    }

    /// <summary>The state of something this one needs has changed.</summary>
    public void OnOtherChanged() => Raise(nameof(Needs));
}
