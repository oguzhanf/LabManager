using LabManager.Core.Capabilities;
using LabManager.Core.Plans;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>
/// The one way to change something with a plan: work out the plan, show it, and apply it as a job when the user
/// agrees.
///
/// <code>
/// if (await PlanFlow.ReviewAndApplyAsync(XamlRoot, "Create a network", ct => _planner.BuildAsync(wanted, ct)) is { } jobId)
///     Progress.JobId = jobId;   // a JobProgress on the page
/// </code>
/// </summary>
public static class PlanFlow
{
    private const double Width = 780;

    /// <summary>
    /// Builds the plan while a dialog says so, then shows it for review. Returns the id of the job that applies
    /// it, or null when the user did not apply it. Building must only read. If it fails, the dialog shows why.
    /// </summary>
    /// <param name="start">Starts the work and returns its job id, for a plan that no executor applies. Null for all others.</param>
    public static async Task<string?> ReviewAndApplyAsync(
        XamlRoot root, string title, Func<CancellationToken, Task<ChangePlan>> build, Func<PlanReview, Task<string>>? start = null)
    {
        using var closed = new CancellationTokenSource();
        string? jobId = null;
        PlanReview? review = null;
        CapabilityArea? wantedLevel = null;
        var starting = false;

        var body = new Grid();
        var width = Math.Clamp(root.Size.Width - 120, 320, Width);

        // Below the part that scrolls, next to the buttons, so both are seen wherever the user has scrolled to.
        var needed = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
        var failure = new InfoBar { IsClosable = false, IsOpen = false, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(needed, 1);
        Grid.SetRow(failure, 2);

        var content = new Grid
        {
            Width = width,
            RowDefinitions =
            {
                new RowDefinition(), new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto },
            },
            Children =
            {
                new ScrollViewer { Content = body, Padding = new Thickness(0, 0, 16, 0), HorizontalScrollMode = ScrollMode.Disabled },
                needed,
                failure,
            },
        };

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = content,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            IsPrimaryButtonEnabled = false,
        };
        dialog.Resources["ContentDialogMaxWidth"] = width + 60;
        dialog.Resources["ContentDialogMaxHeight"] = Math.Max(400, root.Size.Height - 80);

        void Update()
        {
            dialog.IsPrimaryButtonEnabled = review?.CanApply == true;
            needed.Text = review?.StillNeeded ?? "";
            needed.Visibility = Show.IfText(needed.Text);
        }

        dialog.Opened += async (_, _) =>
        {
            var waiting = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                Children =
                {
                    new ProgressRing { Width = 20, Height = 20, IsActive = true },
                    new TextBlock { Text = "Working out what has to change", VerticalAlignment = VerticalAlignment.Center },
                },
            };
            body.Children.Add(waiting);

            try
            {
                var plan = await Task.Run(() => build(closed.Token), closed.Token);

                review = new PlanReview(plan);
                if (start is not null) review.StepsNote = "AutomatedLab does this, in an order of its own.";
                review.InputChanged += Update;
                review.LevelRequested += area =>
                {
                    wantedLevel = area;
                    dialog.Hide();
                };

                dialog.Title = plan.Title;
                body.Children.Add(review);
                Update();

                // Apply never answers to Enter: a plan can cost money even when it destroys nothing.
                if (plan.IsDestructive) dialog.DefaultButton = ContentDialogButton.Close;
                else dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested)
            {
                // The user closed the dialog before the plan was ready.
            }
            catch (Exception ex)
            {
                App.Log($"Building the plan '{title}' failed: {ex}");
                failure.Message(InfoBarSeverity.Error, "The plan could not be built", ex.Message);
            }
            finally
            {
                body.Children.Remove(waiting);
            }
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (review is null) return;

            // Keeps the dialog open until the job runs, so a refusal is shown here and the input is not lost.
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            starting = true;
            try
            {
                jobId = start is null ? await App.Automation.StartPlanJobAsync(review.Plan, review.Approval, review.Secrets) : await start(review);
            }
            catch (Exception ex)
            {
                App.Log($"Starting '{review.Plan.Title}' failed: {ex.Message}");
                failure.Message(InfoBarSeverity.Error, "The plan was not started", ex.Message);
                args.Cancel = true;
                Update();
            }
            finally
            {
                starting = false;
                deferral.Complete();
            }
        };

        // A job that is being started cannot be called back: wait for it, or the page would never hear of it.
        dialog.Closing += (_, args) => args.Cancel = starting;

        await dialog.ShowAsync();
        closed.Cancel();

        if (wantedLevel is { } level) App.NavigateTo("Capabilities", level.ToString());
        return jobId;
    }

    /// <summary>The same for a plan that is already there.</summary>
    public static Task<string?> ReviewAndApplyAsync(XamlRoot root, ChangePlan plan) =>
        ReviewAndApplyAsync(root, plan.Title, _ => Task.FromResult(plan));
}
