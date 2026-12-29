using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>One number that matters, with what it means. Clicking it opens the page behind it.</summary>
public sealed partial class MetricCard : UserControl
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(MetricCard), new PropertyMetadata(""));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(MetricCard), new PropertyMetadata("", OnTextChanged));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(string), typeof(MetricCard), new PropertyMetadata("–", OnTextChanged));

    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(
        nameof(Note), typeof(string), typeof(MetricCard), new PropertyMetadata("", OnTextChanged));

    public MetricCard() => InitializeComponent();

    public event RoutedEventHandler? Click;

    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public string Value { get => (string)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public string Note { get => (string)GetValue(NoteProperty); set => SetValue(NoteProperty, value); }

    /// <summary>How much of something is used, from 0 to 1, as a bar. Null: no bar.</summary>
    public double? Used
    {
        set
        {
            Bar.Visibility = Show.IfAny(value);
            Bar.Value = value ?? 0;
            Bar.ShowError = value > 0.95;
            Bar.ShowPaused = value is > 0.85 and <= 0.95;
        }
    }

    private static void OnTextChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var card = (MetricCard)sender;
        AutomationProperties.SetName(card.Card, $"{card.Title}: {card.Value}. {card.Note}");
    }

    private void OnClick(object sender, RoutedEventArgs e) => Click?.Invoke(this, e);
}
