using LabManager.App.Design;
using LabManager.App.ViewModels;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace LabManager.App.Views;

/// <summary>Everything about one item of the Networks page: what is wrong with it, what it is, and who uses it.</summary>
public sealed partial class NetworkPane : UserControl
{
    public NetworkPane() => InitializeComponent();

    public event EventHandler? CloseRequested;

    internal void Show(NetworkEntry entry, NetworkActions actions)
    {
        Pane.Title = entry.Title;
        Pane.Subtitle = entry.Kind;
        StatePill.Look = entry.Look;
        StatePill.Visibility = Design.Show.IfAny(entry.Look);

        // A repair has its button below, next to what it repairs. It is then the main one.
        var repairable = entry.Findings.FirstOrDefault(f => f.Repairs.Count > 0);
        Actions.IsMainAccent = repairable is null;
        Actions.Actions = entry.Actions with { Main = entry.Actions.More.FirstOrDefault(a => !a.StartsGroup) };
        Actions.Visibility = Design.Show.If(entry.Actions.More.Count > 0);

        LockBar.Message = entry.Lock ?? "";
        LockBar.IsOpen = entry.Lock is not null;
        LockBar.Visibility = Design.Show.IfAny(entry.Lock);

        FindingList.Children.Clear();
        foreach (var finding in entry.Findings) FindingList.Children.Add(BarFor(finding, actions, isMain: finding == repairable));
        FindingList.Visibility = Design.Show.If(entry.Findings.Count > 0);

        Facts.Facts = entry.Facts;
        ShowMachines(entry.Machines);
    }

    private static InfoBar BarFor(NetworkFinding finding, NetworkActions actions, bool isMain)
    {
        var details = new HyperlinkButton { Content = "What was found", VerticalAlignment = VerticalAlignment.Center };
        details.Click += (_, _) => App.NavigateTo("NetworkHealth", finding.Id);

        return new InfoBar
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
            Message = finding.Detail,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 0, 0, 12),
                Children = { new ActionButtons { IsMainAccent = isMain, Actions = actions.For(finding) }, details },
            },
        };
    }

    private void ShowMachines(IReadOnlyList<string> machines)
    {
        MachinePanel.Visibility = Design.Show.If(machines.Count > 0);
        MachineText.Inlines.Clear();

        foreach (var name in machines)
        {
            if (MachineText.Inlines.Count > 0) MachineText.Inlines.Add(new Run { Text = ", " });

            if (!App.CanOpen("Machines"))
            {
                MachineText.Inlines.Add(new Run { Text = name });
                continue;
            }

            var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None, Inlines = { new Run { Text = name } } };
            link.Click += (_, _) => App.NavigateTo("Machines", name);
            MachineText.Inlines.Add(link);
        }
    }

    private void OnCloseRequested(object? sender, EventArgs e) => CloseRequested?.Invoke(this, e);
}