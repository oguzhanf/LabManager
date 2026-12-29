using LabManager.App.Views;
using LabManager.Core.Features;

namespace LabManager.App.Features;

public sealed class CapabilitiesFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Capabilities", Title = "Capabilities", PageType = typeof(CapabilitiesPage),
            Section = NavigationSection.Capabilities, Glyph = "\uE9CE",
            Description = "Everything this app can do",
        },
    ];
}
