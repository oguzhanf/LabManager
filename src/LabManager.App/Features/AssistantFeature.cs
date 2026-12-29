using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Features;

public sealed class AssistantFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Assistant", Title = "Assistant", PageType = typeof(AssistantPage),
            Section = NavigationSection.Assistant, Area = CapabilityArea.Assistant, Glyph = "\uE8BD",
            Description = "Chat with the model you configured; it drives the app through tools",
        },
    ];
}
