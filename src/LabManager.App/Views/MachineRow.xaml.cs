using LabManager.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>A machine in a list: the same row in a lab and on the Machines page.</summary>
public sealed partial class MachineRow : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(MachineItem), typeof(MachineRow), new PropertyMetadata(null));

    public MachineRow() => InitializeComponent();

    public MachineItem? Item { get => (MachineItem?)GetValue(ItemProperty); set => SetValue(ItemProperty, value); }
}
