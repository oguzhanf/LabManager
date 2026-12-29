using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>
/// A state as a small box with a glyph and a word: <c>&lt;design:StatusPill Look="{x:Bind Look}" /&gt;</c>.
/// Set <see cref="IsQuiet"/> to leave out the box, for table cells.
/// </summary>
public sealed partial class StatusPill : UserControl
{
    public static readonly DependencyProperty LookProperty = DependencyProperty.Register(
        nameof(Look), typeof(StatusLook), typeof(StatusPill), new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(StatusKind), typeof(StatusPill), new PropertyMetadata(StatusKind.Neutral, OnChanged));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(StatusPill), new PropertyMetadata("", OnChanged));

    public static readonly DependencyProperty IsQuietProperty = DependencyProperty.Register(
        nameof(IsQuiet), typeof(bool), typeof(StatusPill), new PropertyMetadata(false, OnChanged));

    public StatusPill()
    {
        InitializeComponent();
        Render();
    }

    /// <summary>Kind and text together, from <see cref="Status"/>. Wins over <see cref="Kind"/> and <see cref="Text"/>.</summary>
    public StatusLook? Look { get => (StatusLook?)GetValue(LookProperty); set => SetValue(LookProperty, value); }

    public StatusKind Kind { get => (StatusKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public bool IsQuiet { get => (bool)GetValue(IsQuietProperty); set => SetValue(IsQuietProperty, value); }

    private static void OnChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e) => ((StatusPill)sender).Render();

    private void Render()
    {
        var kind = Look?.Kind ?? Kind;
        var text = Look?.Text ?? Text;

        Icon.Glyph = Look?.Glyph ?? Status.GlyphOf(kind);
        Icon.Visibility = Show.IfNot(kind == StatusKind.Progress);
        Ring.IsActive = kind == StatusKind.Progress;
        Label.Text = text;
        Box.Visibility = Show.IfNot(IsQuiet);
        Body.Margin = IsQuiet ? new Thickness(0) : new Thickness(8, 2, 10, 3);

        VisualStateManager.GoToState(this, kind.ToString(), useTransitions: false);
        AutomationProperties.SetName(this, text);
    }
}
