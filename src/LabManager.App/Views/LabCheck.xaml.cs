using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Azure;
using LabManager.Azure.Prices;
using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <param name="Subject">The machine or network it is about, or "lab".</param>
internal sealed record LabIssueRow(StatusLook Look, string Text, string? Subject)
{
    public override string ToString() => $"{Look.Kind switch { StatusKind.Critical => "Problem", StatusKind.Caution => "Warning", _ => "Note" }}: {Text}";
}

/// <param name="Used">Of what is there, from 0 to 1.</param>
internal sealed record LabNeed(string Title, string Value, double Used)
{
    public bool IsTooMuch => Used > 1;
}

/// <summary>Below the picture of the lab: what is wrong with it, and what it takes.</summary>
public sealed partial class LabCheck : UserControl
{
    public static readonly DependencyProperty NeedsWidthProperty = DependencyProperty.Register(
        nameof(NeedsWidth), typeof(GridLength), typeof(LabCheck), new PropertyMetadata(new GridLength(330)));

    private NewLabViewModel? _model;

    public LabCheck() => InitializeComponent();

    /// <summary>The width of the right part, to line up with the pane above it.</summary>
    public GridLength NeedsWidth { get => (GridLength)GetValue(NeedsWidthProperty); set => SetValue(NeedsWidthProperty, value); }

    internal void Attach(NewLabViewModel model) => _model = model;

    public void Render()
    {
        if (_model is not { } model) return;

        var errors = model.Issues.Count(i => i.Severity == IssueSeverity.Error);
        var warnings = model.Issues.Count - errors;
        IssueTitle.Text = errors + warnings > 0 ? string.Join(", ", new[] { errors > 0 ? Format.Count(errors, "problem") : "", warnings > 0 ? Format.Count(warnings, "warning") : "" }.Where(t => t.Length > 0))
            : model.IsHandedOver ? model.IsModify ? "AutomatedLab has the change now" : "AutomatedLab has the lab now"
            : model.Plan is { HasChanges: false } ? "Nothing has changed yet"
            : model.IsModify ? "The changes can be reviewed" : "The lab can be deployed";

        List<LabIssueRow> rows =
        [
            .. model.Issues.Select(i => new LabIssueRow(new StatusLook(i.Severity == IssueSeverity.Error ? StatusKind.Critical : StatusKind.Caution, ""), i.Message, i.Subject)),

            // A range that is called free can still be in use in a network nobody could look at.
            .. model.IsModify || model.IsHandedOver ? [] : (model.Addresses?.Problems ?? []).Where(p => UsesAzure || !p.StartsWith(AddressPlanner.GapIn(CapabilityArea.Azure), StringComparison.Ordinal))
                .Select(p => Note($"Not compared with the addresses of the lab: {p}")),
            .. model.IsHandedOver && !model.IsModify ? [Note("Give it another name to build a second lab like this one.")] : Array.Empty<LabIssueRow>(),
        ];
        if (IssueList.ItemsSource is not List<LabIssueRow> shown || !shown.SequenceEqual(rows)) IssueList.ItemsSource = rows;

        if (model.IsAzure) ShowAzure(model);
        else ShowHost(model);
    }

    private static LabIssueRow Note(string text) => new(new StatusLook(StatusKind.Info, ""), text, null);

    /// <summary>Whether somebody has signed in to Azure. All others would be told about networks that they do not have.</summary>
    private static bool UsesAzure => AppServices.Access.CanView(CapabilityArea.Azure) && AzureFeature.Session.Current.State != AzureSessionState.SignedOut;

    private void ShowHost(NewLabViewModel model)
    {
        var (host, need) = (model.Host, model.Validation);
        NeedsTitle.Text = model.IsModify ? "What the change takes" : "What the lab takes";
        NeedsNote.Text = model.Plan is { } plan ? plan.Add.Count > 0 ? Format.Count(plan.Add.Count, "new machine") : "No new machine" : Format.Count(model.Draft.Machines.Count, "machine");

        var volume = LabDraftValidator.VolumeOf(model.Draft, host);
        var free = host.FreeBytesByVolume.FirstOrDefault(v => volume is null || v.Key.Equals(volume, StringComparison.OrdinalIgnoreCase));
        NeedList.ItemsSource = new List<LabNeed?>
        {
            host.AvailableMemoryBytes is { } memory ? Need("Memory", need.TotalStartupMemoryBytes, Format.Bytes(need.TotalStartupMemoryBytes), memory, $"{Format.Bytes(memory)} free") : null,
            host.LogicalProcessors is { } cpus ? Need("Processors", need.TotalProcessors, $"{need.TotalProcessors} virtual", cpus, $"{cpus} logical") : null,
            free.Key is { } drive ? Need("Disk, roughly", need.DiskBytes, Format.Bytes(need.DiskBytes), free.Value, $"{Format.Bytes(free.Value)} free on {drive}") : null,
        }.OfType<LabNeed>().ToList();
    }

    private void ShowAzure(NewLabViewModel model)
    {
        static string Money(decimal amount) => $"{amount:N0} {AzurePrices.Currency}";

        NeedsTitle.Text = model.Cost is not { } cost ? "Costs" : $"About {Money(cost.Running.MonthlyTotal)} a month while it runs";
        NeedsNote.Text = model.Cost is not { } known ? model.Host.AzureGap is { } gap ? $"{gap}." : model.Offer is null ? "Known when a region is chosen." : "Looking up the prices"
            : $"{Money(known.WhileOff)} while it is off{(known.Running.IsComplete ? "" : ", and what has no known price")}. {(model.IsModify ? "The whole lab, with your changes." : "The review shows each item.")}";

        // Without a machine that runs, a lab still has disks and an address. An empty one costs nothing yet.
        if (model.Draft.Machines.Count == 0) (NeedsTitle.Text, NeedsNote.Text) = ("Costs", "Add a machine to see what the lab costs.");

        var used = model.Draft.Machines.Where(m => !model.IsLocked(m) || model.IsMissing(m)).Sum(m => m.Processors);
        NeedList.ItemsSource = model.Offer?.AllCpus is { } all ? new List<LabNeed> { Need("Processors", used, $"{used}", all.Free, $"{all.Free} free in {model.RegionTitle}") } : [];
    }

    /// <param name="has">What there is, which is all to say while nothing is needed.</param>
    private static LabNeed Need(string title, double amount, string needs, double free, string has) =>
        new(title, amount > 0 ? $"needs {needs}, {has}" : has, free > 0 ? amount / free : amount > 0 ? 2 : 0);

    private void OnIssueClick(object sender, ItemClickEventArgs e)
    {
        if (_model is not { } model || e.ClickedItem is not LabIssueRow { Subject: { } subject }) return;

        if (model.Draft.Machines.FirstOrDefault(m => m.Name == subject) is { } machine) model.Select(machine);
        else if (model.Draft.FindNetwork(subject) is { } network) model.SelectNetwork(network.Name);
        else model.ClearSelection();
    }
}
