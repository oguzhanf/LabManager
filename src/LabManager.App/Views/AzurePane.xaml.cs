using LabManager.App.Design;
using LabManager.App.ViewModels;
using LabManager.Azure.Networking;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>Everything about one Azure resource: what is wrong with it, what it is, and its parts.</summary>
public sealed partial class AzurePane : UserControl
{
    public AzurePane() => InitializeComponent();

    public event EventHandler? CloseRequested;

    private AzureEntry? _shown;

    internal void Show(AzureEntry entry)
    {
        // Azure is read again every few minutes. Building the same again would close a menu that is open, and take the
        // focus from somebody who works with the keyboard.
        if (entry.LooksLike(_shown)) return;
        _shown = entry;

        Pane.Title = entry.Title;
        Pane.Subtitle = entry.Subtitle.Length > 0 ? $"{entry.Kind}  ·  {entry.Subtitle}" : entry.Kind;
        StatePill.Look = entry.Look;
        StatePill.Visibility = Design.Show.IfAny(entry.Look);

        // A repair has its button below, next to what it repairs. It is then the main one.
        var repairable = entry.Findings.FirstOrDefault(f => f.Repair is not null);
        Actions.IsMainAccent = repairable is null;
        Actions.Actions = entry.Actions with { Main = (repairable is null ? entry.Actions.Main : null) ?? entry.Actions.More.FirstOrDefault(a => !a.StartsGroup) };
        Actions.Visibility = Design.Show.If(entry.Actions.Main is not null || entry.Actions.More.Count > 0);

        HintBar.Message = entry.Hint;
        HintBar.IsOpen = entry.Hint.Length > 0;
        HintBar.Visibility = Design.Show.IfText(entry.Hint);

        FindingList.Children.Clear();
        foreach (var finding in entry.Findings) FindingList.Children.Add(BarFor(finding, isMain: finding == repairable));
        FindingList.Visibility = Design.Show.If(entry.Findings.Count > 0);

        Facts.Facts = entry.Facts;

        SectionList.Children.Clear();
        foreach (var section in entry.Sections) SectionList.Children.Add(PartFor(section));
    }

    private InfoBar BarFor(AzureFinding finding, bool isMain)
    {
        var bar = new InfoBar
        {
            IsClosable = false,
            IsOpen = true,
            Severity = finding.Severity switch
            {
                FindingSeverity.Problem => InfoBarSeverity.Error,
                FindingSeverity.Warning => InfoBarSeverity.Warning,
                _ => InfoBarSeverity.Informational,
            },
            Title = finding.Title,
            Message = finding.ManualAction is { } manual ? $"{finding.Detail} {manual}" : finding.Detail,
        };

        if (AzureNetworkActions.RepairOf(finding, () => XamlRoot) is { } repair)
            bar.Content = new ActionButtons { IsMainAccent = isMain, Actions = new ResourceActions(repair, []), Margin = new Thickness(0, 0, 0, 12), HorizontalAlignment = HorizontalAlignment.Left };
        return bar;
    }

    private static StackPanel PartFor(AzureSection section)
    {
        var header = new SectionHeader { Title = section.Title };
        if (section.Add is { } add) header.Actions = new ActionButtons { Actions = new ResourceActions(add, []) };

        return new StackPanel { Spacing = 8, Children = { header, new CardList { Empty = section.Empty, Items = section.Cards } } };
    }

    private void OnCloseRequested(object? sender, EventArgs e) => CloseRequested?.Invoke(this, e);
}
