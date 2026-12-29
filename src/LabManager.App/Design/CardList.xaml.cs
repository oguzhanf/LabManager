using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>One card: a name, a second line, and optionally a state, facts and actions.</summary>
public sealed record CardItem(
    string Title, string Subtitle = "", IReadOnlyList<Fact>? Facts = null, ResourceActions? Actions = null, StatusLook? Look = null)
{
    public bool HasFacts => Facts is { Count: > 0 };

    public bool HasLook => Look is not null;
}

/// <summary>
/// Small cards below each other, for the parts of what is selected: the adapters, disks or checkpoints of a
/// machine, the rules of a security group. For the resources of a page use <see cref="ResourceRow"/>.
/// </summary>
public sealed partial class CardList : UserControl
{
    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items), typeof(IReadOnlyList<CardItem>), typeof(CardList),
        new PropertyMetadata(null, (sender, _) => ((CardList)sender).Render()));

    public CardList() => InitializeComponent();

    public IReadOnlyList<CardItem>? Items { get => (IReadOnlyList<CardItem>?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }

    /// <summary>Shown instead of the cards when there are none.</summary>
    public string Empty { get; set; } = "";

    private void Render()
    {
        Cards.ItemsSource = Items;
        EmptyText.Text = Empty;
        EmptyText.Visibility = Show.If(Items is { Count: 0 } && Empty.Length > 0);
    }
}
