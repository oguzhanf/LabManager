using LabManager.App.Design;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;

namespace LabManager.App.ViewModels;

/// <summary>A problem on the Network health page. Updated in place, so an open one stays open.</summary>
public sealed class FindingItem : ObservableItem
{
    private readonly NetworkActions _actions;
    private bool _isOpen;

    internal FindingItem(NetworkFinding finding, NetworkActions actions) => (Finding, _actions) = (finding, actions);

    internal NetworkFinding Finding { get; private set; }

    public string Title => Finding.Title;
    public string Detail => Finding.Detail;
    public StatusLook Look => LookOf(Finding.Severity);
    public string ManualAction => Finding.ManualAction ?? "";
    public ResourceActions Repairs => _actions.For(Finding);

    public IReadOnlyList<EvidenceItem> Evidence => Finding.Evidence
        .Select(e => new EvidenceItem(e.Outcome switch
        {
            EvidenceOutcome.Pass => new(StatusKind.Success, ""),
            EvidenceOutcome.Warning => new(StatusKind.Caution, ""),
            EvidenceOutcome.Fail => new(StatusKind.Critical, ""),
            _ => new(StatusKind.Neutral, ""),
        }, e.Label, e.Value, e.Source ?? ""))
        .ToList();

    /// <summary>What it is about on the Networks page. Null for a network of another feature.</summary>
    internal string? Item => Finding.About.FirstOrDefault(key => NetworkEntries.Keys.Contains(key.Split(':')[0]));

    public Visibility ItemVisibility => Show.IfAny(Item);

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            _isOpen = value;
            Raise(nameof(IsOpen));
        }
    }

    internal static StatusLook LookOf(FindingSeverity severity) => severity switch
    {
        FindingSeverity.Problem => new(StatusKind.Critical, "Problem"),
        FindingSeverity.Warning => new(StatusKind.Caution, "Warning"),
        FindingSeverity.Suggestion => new(StatusKind.Info, "Suggestion"),
        _ => new(StatusKind.Neutral, "Not checked"),
    };

    internal void Update(NetworkFinding finding)
    {
        Finding = finding;
        RaiseAll();
    }

    public override string ToString() => $"{Look.Text}: {Title}";
}