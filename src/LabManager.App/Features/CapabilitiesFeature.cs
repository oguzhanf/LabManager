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
            Section = NavigationSection.Capabilities, Glyph = "\uE9D9",
            Description = "What works on this computer, and what the app may do",
            Keywords = ["access level", "permissions", "readiness", "requirements", "setup"],
        },
    ];
}
