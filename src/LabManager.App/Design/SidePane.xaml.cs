using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace LabManager.App.Design;

/// <summary>
/// A list or a map with a <see cref="DetailPane"/> beside it. In a window too narrow for both, the open pane
/// takes the place of the list, and closing it brings the list back.
/// </summary>
[ContentProperty(Name = nameof(Main))]
public sealed partial class SidePane : UserControl
{
    private const double Gap = 12;
    private const double NarrowestMain = 380;

    public static readonly DependencyProperty MainProperty = DependencyProperty.Register(
        nameof(Main), typeof(object), typeof(SidePane), new PropertyMetadata(null));

    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(
        nameof(Detail), typeof(object), typeof(SidePane), new PropertyMetadata(null));

    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen), typeof(bool), typeof(SidePane),
        new PropertyMetadata(false, (sender, _) => ((SidePane)sender).Arrange()));

    public SidePane() => InitializeComponent();

    public object? Main { get => GetValue(MainProperty); set => SetValue(MainProperty, value); }

    public object? Detail { get => GetValue(DetailProperty); set => SetValue(DetailProperty, value); }

    public bool IsOpen { get => (bool)GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }

    /// <summary>The width of the pane while both fit.</summary>
    public double DetailWidth { get; set; } = 480;

    /// <summary>True when the pane shows the larger part: the list keeps its width and the pane takes the rest.</summary>
    public bool IsDetailWide { get; set; }

    /// <summary>False when an open pane covers the list.</summary>
    public bool HasRoomForBoth => ActualWidth == 0 || ActualWidth >= NarrowestMain + Gap + DetailWidth;

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Arrange();

    private void Arrange()
    {
        var bothFit = HasRoomForBoth;

        MainHost.Visibility = Show.If(!IsOpen || bothFit);
        MainColumn.Width = MainHost.Visibility != Visibility.Visible ? new GridLength(0)
            : IsDetailWide && IsOpen ? new GridLength(NarrowestMain)
            : new GridLength(1, GridUnitType.Star);

        DetailHost.Visibility = Show.If(IsOpen);
        DetailHost.Margin = new Thickness(bothFit ? Gap : 0, 0, 0, 0);
        DetailColumn.Width = !IsOpen ? new GridLength(0)
            : bothFit && !IsDetailWide ? new GridLength(DetailWidth + Gap)
            : new GridLength(1, GridUnitType.Star);
    }
}
