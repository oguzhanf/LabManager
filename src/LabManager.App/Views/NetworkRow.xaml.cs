using LabManager.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>A switch, a route or another item in the list of the Networks page.</summary>
public sealed partial class NetworkRow : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(NetworkItem), typeof(NetworkRow), new PropertyMetadata(null));

    public NetworkRow() => InitializeComponent();

    public NetworkItem? Item { get => (NetworkItem?)GetValue(ItemProperty); set => SetValue(ItemProperty, value); }
}