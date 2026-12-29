using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;
using LabManager.Hybrid;
using LabManager.Hybrid.Plans;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace LabManager.App.Views;

/// <summary>
/// What can be done to a link, the same on every page. Every change is a plan that the user reviews, and it runs as a job.
/// </summary>
internal static class LinkActions
{
    public const string FormPage = "NewLink";
    public const string ChangePage = "ChangeLink";

    // ---- Jobs ----

    /// <summary>The link of each plan job, or null for a job about something else. A plan never changes, so it is read once.</summary>
    private static readonly Dictionary<string, Guid?> LinkOfJob = [];

    public static bool IsAboutALink(JobSnapshot job) => LinkOf(job) is not null;

    public static bool IsAbout(JobSnapshot job, Guid linkId) => LinkOf(job) == linkId;

    /// <summary>The job that is working on the link right now, or null.</summary>
    public static JobSnapshot? RunningOn(Guid linkId) => App.Jobs.Running.FirstOrDefault(j => IsAbout(j, linkId));

    private static (Guid Link, DateTimeOffset At)? _started;

    /// <summary>Opens the page of a link whose first plan was just started. The job list learns of it a moment later.</summary>
    public static void OpenNew(Guid linkId)
    {
        _started = (linkId, DateTimeOffset.UtcNow);
        App.NavigateTo(LinkMap.PageTag, linkId.ToString());
    }

    public static bool IsStarting(Guid linkId) => _started is { } started && started.Link == linkId && DateTimeOffset.UtcNow - started.At < TimeSpan.FromSeconds(30);

    private static Guid? LinkOf(JobSnapshot job)
    {
        if (!job.IsPlan || !job.Scope.StartsWith("hybrid:", StringComparison.Ordinal)) return null;
        if (LinkOfJob.TryGetValue(job.JobId, out var known)) return known;

        // The log of a job that has just started can still be without its plan.
        if (App.Automation.GetPlanJob(job.JobId)?.Plan is not { } plan) return null;

        return LinkOfJob[job.JobId] = plan is { Kind: LinkPlanner.Kind, Payload: { } payload } ? PlanJson.FromElement<LinkPlanPayload>(payload).Link.Id : null;
    }

    // ---- How the states look ----

    public static StatusLook LookOf(LinkEntry entry) =>
        RunningOn(entry.Link.Id) is { } job ? new(StatusKind.Progress, job.LatestProgress is { StageCount: > 0 } at ? $"Step {at.StageIndex} of {at.StageCount}" : "Working")
        : entry switch
        {
            { IsLeaving: true } => new(StatusKind.Caution, entry.StatusText),
            { IsUp: true } => new(StatusKind.Success, entry.StatusText),
            { IsUnfinished: true, Gateway.State: "Updating" } => new(StatusKind.Progress, "Azure is working"),
            { IsUnfinished: true } => new(StatusKind.Caution, entry.StatusText),
            { IsUp: null } => new(StatusKind.Neutral, entry.StatusText),
            { StatusText: "Connecting" } => new(StatusKind.Progress, entry.StatusText),
            _ => new(StatusKind.Critical, entry.StatusText),
        };

    public static StatusLook AzureLookOf(LinkEntry entry) => entry switch
    {
        { Problem: not null } => new(StatusKind.Neutral, "Not known"),
        { Connection: null } => new(StatusKind.Neutral, entry.IsLeaving ? "Connection removed" : "No connection yet"),
        { Connection.IsConnected: true } => new(StatusKind.Success, "Connected"),
        { Connection.Status: "Connecting" } => new(StatusKind.Progress, "Connecting"),
        _ => new(StatusKind.Critical, "Not connected"),
    };

    public static StatusLook HyperVLookOf(LinkEntry entry) => entry switch
    {
        { Link.HyperV.Gateway: null } => new(StatusKind.Neutral, entry.IsOurs ? "Your own router" : "Not on this host"),
        { Tunnel: null } => new(StatusKind.Progress, "Looking"),
        { Tunnel.Problem: not null } => new(StatusKind.Neutral, "Not known"),
        { Tunnel.Value: null } => new(entry is { IsOurs: true, IsUnfinished: false, IsLeaving: false } ? StatusKind.Critical : StatusKind.Neutral, "No VPN interface"),
        { Tunnel.Value.IsConnected: true } => new(StatusKind.Success, "Connected"),
        { Tunnel.Value.State: "Connecting" } => new(StatusKind.Progress, "Connecting"),
        _ => new(StatusKind.Critical, "Not connected"),
    };

    // ---- Actions ----

    /// <param name="isOpen">True on the page of the link, which needs no action that opens it.</param>
    public static ResourceActions For(LinkEntry entry, Func<XamlRoot?> root, bool isOpen = false)
    {
        var link = entry.Link;
        var open = ResourceAction.Open("Open", "\uE8A7", () => App.NavigateTo(LinkMap.PageTag, link.Id.ToString()));
        if (!entry.IsOurs) return new ResourceActions(isOpen ? null : open, []);

        var idle = RunningOn(link.Id) is null;
        ResourceAction Change(string text, string glyph, Func<Task> run, string hint) => new(text, glyph, run, CapabilityArea.Hybrid) { IsEnabled = idle, Hint = hint };

        // Removing takes the same plan each time, so what an interrupted one left behind goes with the next.
        Task Remove() => ReviewAsync(root, $"Remove '{link.Name}'", ct => HybridFeature.Links.PlanRemovalAsync(entry, null, ct));
        if (entry.IsLeaving) return new ResourceActions(Change("Finish removal…", "\uE74D", Remove, "Plans the removal of what is left"), isOpen ? [] : [open]);

        var finish = Change("Finish…", "\uE768", () => ReviewAsync(root, $"Finish '{link.Name}'", ct => HybridFeature.Links.PlanFinishAsync(entry, null, ct)), "Plans what is still missing");
        var repair = Change("Repair…", "\uE90F", () => RepairAsync(entry, root), "Looks at both ends and plans what puts the link right");

        var more = new List<ResourceAction>();
        if (!isOpen) more.Add(open);
        more.Add(entry.IsUnfinished ? finish : repair);
        more.Add(Change("Change…", "\uE70F", () =>
        {
            App.NavigateTo(ChangePage, link.Id.ToString());
            return Task.CompletedTask;
        }, "Other labs, another machine or address, names") with { StartsGroup = true });
        more.Add(Change("New shared key…", "\uE8D7", () => ReplaceKeyAsync(entry, root), "Gives both ends a new key"));

        if (link.HyperV.Gateway is null)
        {
            more.Add(new ResourceAction("Settings for your router…", "\uE74E", () => ExportAsync(entry, root)) { StartsGroup = true, Hint = "Everything your router needs, except the key" });
            more.Add(Change("Copy the shared key", "\uE8C8", () => CopyKeyAsync(entry), "It does not go into the clipboard history"));
        }

        more.Add(Change("Remove link…", "\uE74D", Remove, "Deletes what belongs to the link and nothing else") with { StartsGroup = true });

        var main = !idle ? (isOpen ? null : open) : entry.IsUnfinished ? finish : entry.IsUp == false ? repair : isOpen ? null : open;
        return new ResourceActions(main, [.. more.Where(a => a.Text != main?.Text)]);
    }

    /// <param name="aspects">What to put right, or null for every problem that is found.</param>
    public static Task RepairAsync(LinkEntry entry, Func<XamlRoot?> root, LinkAspects? aspects = null) =>
        ReviewAsync(root, $"Repair '{entry.Link.Name}'", ct => HybridFeature.Links.PlanRepairAsync(entry, aspects, KeySource.Generated, null, ct));

    private static Task ReviewAsync(Func<XamlRoot?> root, string title, Func<CancellationToken, Task<ChangePlan>> build) =>
        root() is { } xamlRoot ? PlanFlow.ReviewAndApplyAsync(xamlRoot, title, build) : Task.CompletedTask;

    private static async Task ReplaceKeyAsync(LinkEntry entry, Func<XamlRoot?> root)
    {
        if (root() is not { } xamlRoot) return;

        var random = new RadioButton { Content = "A random key, which nobody has to know", IsChecked = true };
        var content = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
                    Text = entry.Link.HyperV.Gateway is null
                        ? "The link is down until your router has the new key too. Copy it from the menu of the link."
                        : "The link is down for a moment while both ends get the new key.",
                },
                random,
                new RadioButton { Content = "A key that I enter in the review" },
            },
        };

        if (!await Dialogs.ConfirmAsync(xamlRoot, "New shared key", content, "Continue")) return;

        var source = random.IsChecked == true ? KeySource.Generated : KeySource.Entered;
        await ReviewAsync(root, $"New shared key for '{entry.Link.Name}'", ct => HybridFeature.Links.PlanRepairAsync(entry, LinkAspects.Key, source, null, ct));
    }

    private static async Task CopyKeyAsync(LinkEntry entry)
    {
        var data = new DataPackage();
        data.SetText(await HybridFeature.Links.GetSharedKeyAsync(entry.Link, CancellationToken.None));

        // Not into the clipboard history, and not to other computers of this user.
        Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
        App.Notify(InfoBarSeverity.Success, "The shared key was copied", "Clear the clipboard when your router has it.");
    }

    private static async Task ExportAsync(LinkEntry entry, Func<XamlRoot?> root)
    {
        if (root() is not { } xamlRoot) return;

        var text = await HybridFeature.Links.ExportAsync(entry, CancellationToken.None);
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot, Title = "Settings for your router", PrimaryButtonText = "Save…", SecondaryButtonText = "Copy", CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            Content = new TextBox
            {
                Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12, MaxHeight = 420, Width = 640,
            },
        };
        dialog.Resources["ContentDialogMaxWidth"] = 720.0;

        switch (await dialog.ShowAsync())
        {
            case ContentDialogResult.Primary:
                Backend.RequireRealMachine();
                var picker = new FileSavePicker(xamlRoot.ContentIslandEnvironment.AppWindowId)
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = $"VPN settings for {string.Concat(entry.Link.Name.Split(Path.GetInvalidFileNameChars()))}",
                };
                picker.FileTypeChoices.Add("Markdown", [".md"]);
                if (await picker.PickSaveFileAsync() is { } file) await File.WriteAllTextAsync(file.Path, text);
                break;

            case ContentDialogResult.Secondary:
                var data = new DataPackage();
                data.SetText(text);
                Clipboard.SetContent(data);
                App.Notify(InfoBarSeverity.Success, "The settings were copied", "");
                break;
        }
    }
}
