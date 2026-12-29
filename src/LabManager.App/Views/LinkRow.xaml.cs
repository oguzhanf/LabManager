using LabManager.App.Design;
using LabManager.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>A link in a list: what each end says about it, the traffic, and its state.</summary>
public sealed partial class LinkRow : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(LinkItem), typeof(LinkRow), new PropertyMetadata(null));

    private const double WideEnoughForTraffic = 385;

    /// <summary>The same in every row, so the traffic starts at the same place, whatever the state of the link says.</summary>
    private const double EndsWidth = 225;

    public LinkRow() => InitializeComponent();

    public LinkItem? Item { get => (LinkItem?)GetValue(ItemProperty); set => SetValue(ItemProperty, value); }

    /// <summary>What each end says counts more than the traffic, which the page of the link shows too.</summary>
    private void OnDetailsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var fits = e.NewSize.Width >= WideEnoughForTraffic;
        Traffic.Visibility = Show.If(fits);
        EndsColumn.Width = fits ? new GridLength(EndsWidth) : new GridLength(1, GridUnitType.Star);
        TrafficColumn.Width = fits ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }
}
