using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace LabManager.App.Design;

/// <summary>
/// One resource in a list: glyph, name, a second line, then details, status and actions. Give it one main
/// action and put the rest in a menu.
/// </summary>
[ContentProperty(Name = nameof(Details))]
public sealed partial class ResourceRow : UserControl
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(ResourceRow), new PropertyMetadata(""));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(ResourceRow), new PropertyMetadata(""));

    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle), typeof(string), typeof(ResourceRow), new PropertyMetadata(""));

    public static readonly DependencyProperty DetailsProperty = DependencyProperty.Register(
        nameof(Details), typeof(object), typeof(ResourceRow), new PropertyMetadata(null));

    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status), typeof(object), typeof(ResourceRow), new PropertyMetadata(null));

    public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(
        nameof(Actions), typeof(object), typeof(ResourceRow), new PropertyMetadata(null));

    public ResourceRow() => InitializeComponent();

    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public string Subtitle { get => (string)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }

    /// <summary>The wide middle column: tags, addresses, numbers.</summary>
    public object? Details { get => GetValue(DetailsProperty); set => SetValue(DetailsProperty, value); }

    public object? Status { get => GetValue(StatusProperty); set => SetValue(StatusProperty, value); }

    public object? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }
}
