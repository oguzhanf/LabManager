using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>A labelled value.</summary>
/// <param name="IsCode">True for an address, an id or a path: shown in a fixed-width font.</param>
public sealed record Fact(string Label, string Value, bool IsCode = false);

/// <summary>Labelled values below each other. Values can be selected and copied.</summary>
public sealed partial class FactList : UserControl
{
    public static readonly DependencyProperty FactsProperty = DependencyProperty.Register(
        nameof(Facts), typeof(IReadOnlyList<Fact>), typeof(FactList), new PropertyMetadata(null));

    public FactList() => InitializeComponent();

    public IReadOnlyList<Fact>? Facts { get => (IReadOnlyList<Fact>?)GetValue(FactsProperty); set => SetValue(FactsProperty, value); }
}
