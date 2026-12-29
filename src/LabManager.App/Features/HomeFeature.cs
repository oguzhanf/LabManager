using LabManager.Agent.Tools;
using LabManager.App.Views;
using LabManager.Core.Features;

namespace LabManager.App.Features;

public sealed class HomeFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Overview", Title = "Overview", PageType = typeof(OverviewPage),
            Section = NavigationSection.Home, Glyph = "\uE8A9",
            Description = "Graph of every lab and machine",
        },
    ];

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) =>
        BuiltInTools.AddHostTools(registry, host);
}
