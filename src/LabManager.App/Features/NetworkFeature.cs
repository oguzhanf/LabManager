using LabManager.Agent.Tools;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Features;

/// <summary>Host networking. Owned by the network management work.</summary>
public sealed class NetworkFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Networks", Title = "Networks", PageType = typeof(NetworksPage),
            Section = NavigationSection.Network, Area = CapabilityArea.Network, Glyph = "\uE968",
            Description = "Virtual switches and lab networks",
        },
    ];

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) =>
        BuiltInTools.AddNetworkTools(registry, host);
}
