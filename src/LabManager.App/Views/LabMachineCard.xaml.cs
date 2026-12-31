using LabManager.App.Design;
using LabManager.App.ViewModels;
using LabManager.Core.Builder;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace LabManager.App.Views;

/// <summary>A machine of the lab that is being built. A click selects it, and it can be dragged into a network.</summary>
public sealed partial class LabMachineCard : UserControl
{
    private const int MostTags = 2;

    /// <summary>The width of all tags together.</summary>
    private const double TagRoom = 172;

    internal LabMachineCard(NewLabViewModel model, MachineDraft machine, bool isCompact)
    {
        InitializeComponent();
        Machine = machine;

        var issues = model.Issues.Where(i => i.Subject == machine.Name).ToList();
        var isLocked = model.IsLocked(machine);

        KindIcon.Glyph = DraftPlatform.IsClient(machine.Os) ? "\uE7F8" : "\uE977";
        NameText.Text = machine.Name.Length > 0 ? machine.Name : "No name";
        SystemText.Text = machine.Os.Length > 0 ? DraftPlatform.Split(machine.Os).Title : "No operating system";
        SizeText.Text = DescribeSize(machine, model);
        Details.Visibility = Show.IfNot(isCompact);

        // The state of what exists, or that something is wrong with it. What is new has no state yet.
        var look = issues.Any(i => i.Severity == IssueSeverity.Error) ? new StatusLook(StatusKind.Critical, "")
            : issues.Count > 0 ? new StatusLook(StatusKind.Caution, "")
            : isLocked ? Status.Of(machine.HostState, model.IsMissing(machine)) with { Text = "" } : null;
        IssuePill.Look = look;
        IssuePill.Visibility = Show.IfAny(look);
        if (issues.Count > 0) ToolTipService.SetToolTip(this, string.Join(Environment.NewLine, issues.Select(i => i.Message)));

        var room = machine.Roles.Count switch { <= 1 => TagRoom, 2 => TagRoom / 2, _ => TagRoom / 2 - 16 };
        foreach (var role in machine.Roles.Take(MostTags)) Tags.Children.Add(TagFor(RoleDefaults.ShortTitleOf(role.Name), room));
        if (machine.Roles.Count > MostTags) Tags.Children.Add(TagFor($"+{machine.Roles.Count - MostTags}", TagRoom));

        AutomationProperties.SetName(this, $"{NameText.Text}, {SystemText.Text}, {SizeText.Text}{(issues.Count > 0 ? $", {issues[0].Message}" : "")}");
    }

    internal MachineDraft Machine { get; }

    public bool IsSelected
    {
        set
        {
            Frame.Style = (Style)Resources[value ? "SelectedFrameStyle" : "FrameStyle"];
            AutomationProperties.SetItemStatus(this, value ? "Selected" : "");
        }
    }

    /// <summary>What can be dropped on it.</summary>
    internal DropSite? Site { set => Frame.Tag = value; }

    /// <summary>The user selected it with the keyboard.</summary>
    public event Action? Chosen;

    public event Action? RemoveRequested;

    private static Border TagFor(string text, double room) => new()
    {
        Style = (Style)Application.Current.Resources["LmTagStyle"],
        MaxWidth = room,
        Child = new TextBlock { Text = text, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis },
    };

    private static string DescribeSize(MachineDraft machine, NewLabViewModel model)
    {
        var parts = new List<string>();
        if (!model.IsAzure) parts.Add($"{machine.Processors} CPU · {machine.MemoryMb / 1024.0:0.##} GB");
        else
        {
            parts.Add(machine.AzureSize.Length > 0 ? machine.AzureSize.Replace("Standard_", "") : "No size yet");
            if (model.SizeOf(machine) is { } size) parts.Add($"{size.Cpus} CPU · {size.MemoryGb:0.##} GB");
        }

        if (machine.DiskGb > 0) parts.Add($"+{machine.DiskGb} GB");
        return string.Join(" · ", parts);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>Makes it a button for a screen reader, which it is for everybody else.</summary>
    private sealed partial class Peer(LabMachineCard card) : FrameworkElementAutomationPeer(card), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

        protected override object? GetPatternCore(PatternInterface patternInterface) => patternInterface == PatternInterface.Invoke ? this : base.GetPatternCore(patternInterface);

        public void Invoke() => card.DispatcherQueue.TryEnqueue(() => card.Chosen?.Invoke());
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Space or VirtualKey.Delete)) return;
        e.Handled = true;
        if (e.Key == VirtualKey.Delete) RemoveRequested?.Invoke();
        else Chosen?.Invoke();
    }
}
