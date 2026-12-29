using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace LabManager.App.Design;

/// <summary>
/// The top of every page: title, one line of summary, and the page's own actions on the right (the content of
/// the element). A page opened from another page also gets a link back.
/// </summary>
[ContentProperty(Name = nameof(Actions))]
public sealed partial class PageHeader : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(PageHeader), new PropertyMetadata(""));

    public static readonly DependencyProperty SummaryProperty = DependencyProperty.Register(
        nameof(Summary), typeof(string), typeof(PageHeader), new PropertyMetadata(""));

    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status), typeof(object), typeof(PageHeader), new PropertyMetadata(null));

    public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(
        nameof(Actions), typeof(object), typeof(PageHeader), new PropertyMetadata(null));

    public static readonly DependencyProperty IsBusyProperty = DependencyProperty.Register(
        nameof(IsBusy), typeof(bool), typeof(PageHeader), new PropertyMetadata(false));

    public static readonly DependencyProperty BackTextProperty = DependencyProperty.Register(
        nameof(BackText), typeof(string), typeof(PageHeader), new PropertyMetadata(""));

    public PageHeader() => InitializeComponent();

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    /// <summary>What there is, in one line: "4 labs, 1 needs attention".</summary>
    public string Summary { get => (string)GetValue(SummaryProperty); set => SetValue(SummaryProperty, value); }

    /// <summary>Beside the title, usually a <see cref="StatusPill"/>.</summary>
    public object? Status { get => GetValue(StatusProperty); set => SetValue(StatusProperty, value); }

    public object? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }

    /// <summary>Shows a ring beside the title while the page loads.</summary>
    public bool IsBusy { get => (bool)GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }

    /// <summary>The name of the page the link goes back to. Empty: no link.</summary>
    public string BackText { get => (string)GetValue(BackTextProperty); set => SetValue(BackTextProperty, value); }

    /// <summary>The tag of the page the link opens, and what to pass to it.</summary>
    public string BackPage { get; set; } = "";
    public object? BackParameter { get; set; }

    private void OnBackClick(object sender, RoutedEventArgs e) => App.NavigateTo(BackPage, BackParameter);
}
