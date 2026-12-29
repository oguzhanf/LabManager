using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV.Networking;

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

    public override IReadOnlyList<PlanExecutorRegistration> PlanExecutors =>
        [new(HostNetworkPlan.Kind, () => new HostNetworkPlanExecutor(NetworkBackend.StepServices))];
}
