using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace LabManager.App.Design;

/// <summary>The pane beside a list or a map that shows what is selected. Its content scrolls below a fixed heading.</summary>
[ContentProperty(Name = nameof(Body))]
public sealed partial class DetailPane : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(DetailPane), new PropertyMetadata(""));

    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle), typeof(string), typeof(DetailPane), new PropertyMetadata(""));

    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status), typeof(object), typeof(DetailPane), new PropertyMetadata(null));

    public static readonly DependencyProperty ToolbarProperty = DependencyProperty.Register(
        nameof(Toolbar), typeof(object), typeof(DetailPane), new PropertyMetadata(null, (sender, e) =>
            ((DetailPane)sender).ToolbarHost.Visibility = Show.IfAny(e.NewValue)));

    public static readonly DependencyProperty BodyProperty = DependencyProperty.Register(
        nameof(Body), typeof(object), typeof(DetailPane), new PropertyMetadata(null));

    public static readonly DependencyProperty CanCloseProperty = DependencyProperty.Register(
        nameof(CanClose), typeof(bool), typeof(DetailPane), new PropertyMetadata(true));

    public DetailPane() => InitializeComponent();

    public event EventHandler? CloseRequested;

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public string Subtitle { get => (string)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }

    public object? Status { get => GetValue(StatusProperty); set => SetValue(StatusProperty, value); }

    /// <summary>Buttons and tabs that stay in place while the content scrolls.</summary>
    public object? Toolbar { get => GetValue(ToolbarProperty); set => SetValue(ToolbarProperty, value); }

    public object? Body { get => GetValue(BodyProperty); set => SetValue(BodyProperty, value); }

    /// <summary>False for a pane that is always there.</summary>
    public bool CanClose { get => (bool)GetValue(CanCloseProperty); set => SetValue(CanCloseProperty, value); }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
