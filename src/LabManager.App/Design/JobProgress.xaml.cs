using System.Collections.ObjectModel;
using LabManager.App.ViewModels;
using LabManager.App.Views;
using LabManager.Automation;
using LabManager.Core.Plans;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>
/// One job, live: its state, how far it is, the steps of a change plan, why it failed, and a button to cancel
/// it. Set <see cref="JobId"/> and it does the rest. Takes no room without a job.
/// </summary>
public sealed partial class JobProgress : UserControl
{
    public static readonly DependencyProperty JobIdProperty = DependencyProperty.Register(
        nameof(JobId), typeof(string), typeof(JobProgress),
        new PropertyMetadata(null, (sender, _) => ((JobProgress)sender).OnJobChanged()));

    public static readonly DependencyProperty CanOpenProperty = DependencyProperty.Register(
        nameof(CanOpen), typeof(bool), typeof(JobProgress), new PropertyMetadata(true));

    private const double NarrowWidth = 520;

    private readonly ObservableCollection<JobStepItem> _steps = [];
    private string? _finishedJobId;
    private string? _completePlanJobId;
    private string? _cancellingJobId;
    private string? _cancelError;
    private bool _readingPlan;

    public JobProgress()
    {
        InitializeComponent();
        StepList.ItemsSource = _steps;

        Loaded += (_, _) =>
        {
            App.Jobs.Updated += Render;
            Render();
        };
        Unloaded += (_, _) => App.Jobs.Updated -= Render;
    }

    /// <summary>Raised once for each job, when it is no longer running. Refresh what the job changed.</summary>
    public event EventHandler<JobSnapshot>? Finished;

    public string? JobId { get => (string?)GetValue(JobIdProperty); set => SetValue(JobIdProperty, value); }

    /// <summary>Whether to link to the Jobs page, where the full log is.</summary>
    public bool CanOpen { get => (bool)GetValue(CanOpenProperty); set => SetValue(CanOpenProperty, value); }

    /// <summary>False where only the overall progress of a plan has room.</summary>
    public bool ShowsSteps { set => StepList.Visibility = Show.If(value); }

    private void OnJobChanged()
    {
        _steps.Clear();
        _completePlanJobId = null;
        _cancelError = null;
        ProblemBar.IsOpen = false;

        if (IsLoaded) Render();
    }

    private void Render()
    {
        var job = App.Jobs.Find(JobId);
        Visibility = Show.IfAny(job);
        if (job is null) return;

        TitleText.Text = job.Title;
        StatePill.Look = Status.Of(job.Status);
        TimeText.Text = Times(job);
        OpenButton.Visibility = Show.If(CanOpen);

        var cancelling = _cancellingJobId == job.JobId;
        CancelButton.Visibility = Show.If(job.IsRunning);
        CancelButton.IsEnabled = !cancelling;
        CancelButton.Content = cancelling ? "Cancelling…" : "Cancel";

        RunningPanel.Visibility = Show.If(job.IsRunning);
        if (job.IsRunning && !job.IsPlan) ShowStage(job);

        ShowProblem(job);
        if (job.IsPlan) _ = RenderPlanAsync(job);

        if (job.IsFinished && _finishedJobId != job.JobId)
        {
            _finishedJobId = job.JobId;
            Finished?.Invoke(this, job);
        }
    }

    private static string Times(JobSnapshot job)
    {
        if (job.Started is not { } started) return "";

        var elapsed = job.Elapsed(DateTimeOffset.UtcNow) is { } span ? Format.Duration(span) : "";
        return elapsed.Length == 0 ? $"Started {Format.When(started)}"
            : job.IsRunning ? $"Started {Format.When(started)}, running for {elapsed}"
            : $"Started {Format.When(started)}, ran for {elapsed}";
    }

    /// <summary>A worker job says which stage it is in, not how far that stage is.</summary>
    private void ShowStage(JobSnapshot job)
    {
        var stage = job.LatestProgress;
        var counted = stage is { StageCount: > 0 };

        Bar.IsIndeterminate = !counted;
        if (counted) Bar.Value = Math.Clamp((stage!.StageIndex - 1.0) / stage.StageCount, 0, 1);

        MessageText.Text = stage is null ? "Starting"
            : counted ? $"Stage {stage.StageIndex} of {stage.StageCount}: {stage.Message}"
            : stage.Message;
    }

    private void ShowProblem(JobSnapshot job)
    {
        if (_cancelError is not null)
            ProblemBar.Message(InfoBarSeverity.Error, "The job could not be cancelled", _cancelError);
        else if (job.ErrorMessage is { Length: > 0 } error)
            ProblemBar.Message(InfoBarSeverity.Error, "It failed", error);
        else if (job.Status == JobStatus.Interrupted)
            ProblemBar.Message(InfoBarSeverity.Warning, "It was interrupted",
                "Its process ended without a result, for example because the computer restarted. " +
                "Look at what it left behind before you start it again.");
        else
            ProblemBar.IsOpen = false;
    }

    private async Task RenderPlanAsync(JobSnapshot job)
    {
        if (_readingPlan || _completePlanJobId == job.JobId) return;

        _readingPlan = true;
        PlanJobView? view;
        try
        {
            view = await Task.Run(() => App.Automation.GetPlanJob(job.JobId));
        }
        catch (Exception ex)
        {
            App.Log($"Could not read plan job {job.JobId}: {ex}");
            return;
        }
        finally
        {
            _readingPlan = false;
        }

        // Another job was selected while this one was read.
        if (view is null || JobId != job.JobId) return;
        if (job.IsFinished) _completePlanJobId = job.JobId;

        var steps = view.Plan.Steps.Zip(view.Steps).ToList();
        if (_steps.Count != steps.Count)
        {
            _steps.Clear();
            for (var i = 0; i < steps.Count; i++) _steps.Add(new JobStepItem(i + 1, steps[i].First.Title));
        }

        for (var i = 0; i < steps.Count; i++) _steps[i].Update(steps[i].Second, view.CurrentMessage, view.CurrentFraction);

        Bar.IsIndeterminate = false;
        Bar.Value = view.Fraction;
        var at = view.Steps.ToList().FindIndex(s => s.Status == StepStatus.Running);
        MessageText.Text = at < 0 ? "Preparing" : $"Step {at + 1} of {steps.Count}: {steps[at].First.Title}";
    }

    /// <summary>In a narrow place the buttons go below the progress instead of squeezing the title.</summary>
    private void OnHeadingSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var place = e.NewSize.Width < NarrowWidth ? NarrowPlace : WidePlace;
        if (ReferenceEquals(place.Content, Buttons)) return;

        (place == NarrowPlace ? WidePlace : NarrowPlace).Content = null;
        place.Content = Buttons;
        NarrowPlace.Visibility = Show.If(place == NarrowPlace);
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => App.NavigateTo("Jobs", JobId);

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (App.Jobs.Find(JobId) is not { IsRunning: true } job) return;

        var consequence = job.IsPlan
            ? "The current step is asked to stop and may be left partly done. Steps that are done stay in place. " +
              "To finish the rest later, build the plan again: it continues with what is missing."
            : "The job's process is stopped immediately. Stopping a deployment partway can leave the lab half " +
              "built. Stopping an update partway can leave AutomatedLab damaged.";

        if (!await Dialogs.ConfirmAsync(XamlRoot, $"Cancel '{job.Title}'?", consequence, "Cancel job", "Keep running")) return;

        _cancelError = null;
        _cancellingJobId = job.JobId;
        Render();
        try
        {
            await App.Automation.CancelJobAsync(job.JobId);
            await App.Jobs.RefreshAsync();
        }
        catch (Exception ex)
        {
            App.Log($"Cancelling job {job.JobId} failed: {ex}");
            _cancelError = ex.Message;
        }
        finally
        {
            _cancellingJobId = null;
            Render();
        }
    }
}

/// <summary>One step of a plan that is being applied.</summary>
public sealed class JobStepItem(int number, string title) : ObservableItem
{
    public string Number { get; } = number.ToString();
    public string Title { get; } = title;

    public StatusLook Look { get; private set; } = Status.Of(StepStatus.Pending);

    /// <summary>What a running step is doing, or why a step failed.</summary>
    public string Note { get; private set; } = "";

    public void Update(StepResult result, string? currentMessage, double? currentFraction)
    {
        var look = Status.Of(result.Status);
        var note = "";

        switch (result.Status)
        {
            case StepStatus.Running:
                if (currentFraction is { } fraction) look = look with { Text = $"{look.Text}, {fraction:P0}" };
                note = currentMessage ?? "";
                break;

            case StepStatus.Applied when result.Duration >= TimeSpan.FromSeconds(1):
                look = look with { Text = $"{look.Text}, {Format.Duration(result.Duration)}" };
                break;

            case StepStatus.Failed or StepStatus.Cancelled:
                note = result.Message;
                break;
        }

        if (look == Look && note == Note) return;

        Look = look;
        Note = note;
        RaiseAll();
    }
}
