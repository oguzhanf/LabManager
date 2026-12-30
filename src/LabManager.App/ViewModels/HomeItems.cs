using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;

namespace LabManager.App.ViewModels;

/// <summary>An entry of the list at the top of Home. Updated in place, so its button keeps the focus.</summary>
public sealed class AttentionRow : ObservableItem
{
    private AttentionItem _item;

    public AttentionRow(AttentionItem item)
    {
        _item = item;
        Actions = ActionsOf(item);
    }

    public string Title => _item.Title;
    public string Message => _item.Message;

    public StatusLook Look => _item.Level switch
    {
        AttentionLevel.Problem => new(StatusKind.Critical, ""),
        AttentionLevel.Warning => new(StatusKind.Caution, ""),
        _ => new(StatusKind.Info, ""),
    };

    /// <summary>What a screen reader says for the sign in front of the title.</summary>
    public string Level => _item.Level.ToString();

    public ResourceActions Actions { get; private set; }

    /// <summary>Whether an item says the same as this row, perhaps with other details.</summary>
    public static bool IsSame(AttentionRow row, AttentionItem item) =>
        row._item.Title == item.Title && row._item.PageTag == item.PageTag && Equals(row._item.PageParameter, item.PageParameter);

    public void Update(AttentionItem item)
    {
        if (item == _item) return;

        _item = item;
        Actions = ActionsOf(item);
        RaiseAll();
    }

    private static ResourceActions ActionsOf(AttentionItem item) =>
        new(ResourceAction.OpenPage(item.ActionText, "", item.PageTag, item.PageParameter), []);
}

/// <summary>A lab on Home, without its machines.</summary>
public sealed class LabTile(LabOverview lab)
{
    public string Name { get; } = lab.Name;
    public string Glyph { get; } = lab.Definition.IsHyperVOnly ? "\uE821" : "\uE753";
    public string Counts { get; } = LabFacts.CountsOf(lab) + (lab.Definition.IsAzureOnly ? ", in Azure" : "");

    public StatusLook Look { get; } = App.Jobs.RunningOnLab(lab) is { } job
        ? new StatusLook(StatusKind.Progress, job.Title)
        : Status.Of(lab.Health);

    public override string ToString() => $"{Name}, {Counts}, {Look.Text}";
}

/// <summary>A finished job on Home.</summary>
public sealed class JobTile(JobSnapshot job)
{
    public string JobId { get; } = job.JobId;
    public string Title { get; } = job.Title;
    public string When { get; } = job.Ended is { } ended ? Format.When(ended) : "";
    public StatusLook Look { get; } = Status.Of(job.Status) with { Text = "" };

    public override string ToString() => $"{Title}, {Status.Of(job.Status).Text}, {When}";
}

/// <summary>An area on Home: whether it works on this computer, and what the app may do in it.</summary>
public sealed class AreaTile
{
    public AreaTile(AreaInfo area)
    {
        Area = area.Area;
        Title = area.Title;

        var level = AppServices.Access.GetLevel(area.Area);
        Level = level.ToString();

        // The state furthest from ready speaks for the area. What is optional does not count.
        var worst = AppServices.Capabilities.Current
            .Where(s => s.Definition.Area == area.Area && !s.Definition.IsOptional && s.State != ReadinessState.Off)
            .OrderByDescending(s => Severity(s.State))
            .FirstOrDefault();
        Look = level == AccessLevel.Off || worst is null ? new StatusLook(StatusKind.Neutral, "")
            : worst.CheckedAt is null ? new StatusLook(StatusKind.Progress, "")
            : Status.Of(worst.State) with { Text = "" };
        State = level == AccessLevel.Off || worst is null ? "" : worst.CheckedAt is null ? "Checking" : Status.Of(worst.State).Text;
    }

    public CapabilityArea Area { get; }
    public string Title { get; }
    public string Level { get; }
    public StatusLook Look { get; }
    public string State { get; }

    public override string ToString() => State.Length > 0 ? $"{Title}, {State}, {Level}" : $"{Title}, {Level}";

    private static int Severity(ReadinessState state) => state switch
    {
        ReadinessState.NeedsSetup => 5,
        ReadinessState.Blocked => 4,
        ReadinessState.Limited => 3,
        ReadinessState.Unsupported => 2,
        ReadinessState.Unknown => 1,
        _ => 0,
    };
}
