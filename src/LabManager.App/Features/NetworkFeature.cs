using LabManager.Agent.Tools;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.Shell;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV.Networking;

namespace LabManager.App.Features;

/// <summary>The networks of this host. See docs/networking.md.</summary>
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

    public override IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() => NetworkCapabilities.Create();

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) => NetworkTools.Add(registry);

    public override IReadOnlyList<IGraphContributor> CreateGraphContributors() => [new Map()];

    public override IEnumerable<PaletteItem> GetPaletteItems() =>
        (NetworkMonitor.Shared.Current?.Overview is { } view ? view.Network.Switches : []).Select(s =>
            new PaletteItem(s.Name, "Virtual switch", "\uE968", () => App.NavigateTo("Networks", s.Name))
            {
                Area = CapabilityArea.Network,
                Detail = $"{s.Type}, {Format.Count(NetworkMonitor.Shared.Current!.Overview.MachinesOn(s).Count, "machine")}",
            });

    public override IEnumerable<AttentionItem> GetAttentionItems()
    {
        NetworkMonitor.Shared.Watch();

        return (NetworkMonitor.Shared.Current?.Findings ?? [])
            .Where(f => f.Severity is FindingSeverity.Problem or FindingSeverity.Warning)
            .Select(f => new AttentionItem(
                f.Severity == FindingSeverity.Problem ? AttentionLevel.Problem : AttentionLevel.Warning,
                f.Title, f.Detail, f.Repairs.Count > 0 ? "Fix" : "Open", "Networks", f.Id));
    }

    public override IReadOnlyList<PlanExecutorRegistration> PlanExecutors =>
        [new(HostNetworkPlan.Kind, () => new HostNetworkPlanExecutor(NetworkBackend.StepServices))];

    /// <summary>Shows what was last seen: the map asks every few seconds.</summary>
    private sealed class Map : IGraphContributor
    {
        public CapabilityArea Area => CapabilityArea.Network;

        public Task<GraphContribution> ContributeAsync(HostOverview overview, CancellationToken cancellationToken) =>
            Task.FromResult(NetworkMonitor.Shared.Current is { } state ? NetworkMap.Build(state.Overview, overview) : GraphContribution.Empty);
    }
}
