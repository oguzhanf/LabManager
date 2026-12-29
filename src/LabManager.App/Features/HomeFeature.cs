using LabManager.Agent.Tools;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Features;

public sealed class HomeFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Home", Title = "Home", PageType = typeof(HomePage),
            Section = NavigationSection.Home, Order = 10, Glyph = "\uE80F",
            Description = "What needs attention, what is running, how much room is left",
        },
        new()
        {
            Tag = "Map", Title = "Map", PageType = typeof(MapPage),
            Section = NavigationSection.Home, Area = CapabilityArea.Machines, Order = 20, Glyph = "\uE707",
            Description = "Every lab, machine and network as a picture",
            Keywords = ["overview", "graph", "topology"],
        },
    ];

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) =>
        BuiltInTools.AddHostTools(registry, host);
}
