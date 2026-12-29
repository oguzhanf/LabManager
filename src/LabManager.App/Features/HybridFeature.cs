using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Plans;
using LabManager.Hybrid;
using LabManager.Hybrid.Plans;

namespace LabManager.App.Features;

/// <summary>Links between Hyper-V networks and Azure. Owned by the hybrid links work.</summary>
public sealed class HybridFeature : FeatureModule
{
    /// <summary>Where a plan gets the prices of gateways from. The Azure part of the app can put its lookup here.</summary>
    public static ILinkPrices Prices { get; set; } = new ListPrices();

    private static readonly Lazy<LinkService> LazyLinks = new(() => new LinkService(HybridBackend.Sources, HybridBackend.Store, () => Prices));

    /// <summary>Reads links and plans changes to them. The pages, the map and the assistant share it.</summary>
    public static LinkService Links => LazyLinks.Value;

    private LinkTools? _tools;

    public override IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() => LinkCapabilities.Create(Links, HybridBackend.Sources);

    public override IReadOnlyList<IGraphContributor> CreateGraphContributors() => [new LinkMap(Links)];

    // The tools remember the plans they made until the user approves one, so the object lasts longer than a message.
    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) =>
        (_tools ??= new LinkTools(Links, (plan, approval, ct) => App.Automation.StartPlanJobAsync(plan, approval, null, ct))).Add(registry);

    public override IReadOnlyList<PlanExecutorRegistration> PlanExecutors =>
        [new(LinkPlanner.Kind, () => new LinkPlanExecutor(HybridBackend.PlanServices))];
}