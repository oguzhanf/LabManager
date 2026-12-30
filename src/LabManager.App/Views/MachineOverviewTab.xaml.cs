using LabManager.App.Design;
using LabManager.Core.Inventory;
using LabManager.HyperV;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>What is known about the machine. Its passwords stay hidden until the user asks for them.</summary>
public sealed partial class MachineOverviewTab : UserControl, IMachineTab
{
    private MachineOverview? _machine;
    private bool _isRevealed;

    public MachineOverviewTab() => InitializeComponent();

    void IMachineTab.Show(MachineOverview machine, VmDetails? details)
    {
        _machine = machine;

        NotePanel.Children.Clear();
        foreach (var note in MachineFacts.NotesOn(machine))
            NotePanel.Children.Add(new InfoBar
            {
                Message = note, IsOpen = true, IsClosable = false,
                Severity = machine.HasAddressDrift || machine.HostNameCollision || machine.Azure?.IsBilledWhileOff == true
                    ? InfoBarSeverity.Warning : InfoBarSeverity.Informational,
            });
        NotePanel.Visibility = Show.If(NotePanel.Children.Count > 0);

        RoleList.ItemsSource = machine.RoleNames;
        RoleList.Visibility = Show.If(machine.RoleNames.Count > 0);
        Facts.Facts = MachineFacts.Of(machine);
        ShowSecrets();
    }

    private void ShowSecrets()
    {
        var secrets = MachineFacts.SecretsOf(_machine!);
        SecretPanel.Visibility = Show.If(secrets.Count > 0);
        Secrets.Facts = _isRevealed ? secrets : secrets.Select(s => s with { Value = new string('•', 10) }).ToList();
        RevealButton.Content = _isRevealed ? "Hide" : "Reveal";
    }

    private void OnRevealClick(object sender, RoutedEventArgs e)
    {
        _isRevealed = !_isRevealed;
        ShowSecrets();
    }
}
