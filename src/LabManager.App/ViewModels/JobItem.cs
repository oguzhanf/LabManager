using LabManager.App.Design;
using LabManager.Automation;

namespace LabManager.App.ViewModels;

/// <summary>A job in a list, summarised from its durable log. Updated in place while it runs.</summary>
public sealed class JobItem : ObservableItem
{
    private JobSnapshot _job;

    internal JobItem(JobSnapshot job) => _job = job;

    public string JobId => _job.JobId;
    public string Title => _job.Title;

    /// <summary>Only the sign: the word is in the second line.</summary>
    public StatusLook Look => Status.Of(_job.Status) with { Text = "" };

    public string Subtitle => string.Join("  ·  ", new[]
    {
        _job.IsRunning ? StageOf(_job) : Status.Of(_job.Status).Text,
        _job.Started is { } started ? Format.When(started) : "",
        _job.Elapsed(DateTimeOffset.UtcNow) is { } elapsed && Format.Duration(elapsed) is { Length: > 0 } duration ? duration : "",
    }.Where(p => p.Length > 0));

    internal void Update(JobSnapshot job)
    {
        var changed = _job.Status != job.Status || job.IsRunning;
        _job = job;
        if (changed) RaiseAll();
    }

    /// <summary>The state in words, with the stage a running job is in: "Running: Creating virtual machines (3/8)".</summary>
    internal static string Describe(JobSnapshot job) =>
        job.IsRunning && job.LatestProgress is not null ? $"Running: {StageOf(job)}" : Status.Of(job.Status).Text;

    private static string StageOf(JobSnapshot job) => job.LatestProgress switch
    {
        null => "Starting",
        { StageCount: > 0 } stage => $"{stage.Message} ({stage.StageIndex}/{stage.StageCount})",
        { } stage => stage.Message,
    };

    public override string ToString() => $"{Title}, {Subtitle}";
}
