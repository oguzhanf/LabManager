using LabManager.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>A link in a list: what each end says about it, the traffic, and its state.</summary>
public sealed partial class LinkRow : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(LinkItem), typeof(LinkRow), new PropertyMetadata(null));

    public LinkRow() => InitializeComponent();

    public LinkItem? Item { get => (LinkItem?)GetValue(ItemProperty); set => SetValue(ItemProperty, value); }
}
