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
            Section = NavigationSection.Network, Area = CapabilityArea.Network, Order = 10, Glyph = "\uE968",
            Description = "Switches, NAT, adapters, routes and names of this host",
            Keywords = ["virtual switch", "port mapping", "DNS", "DHCP", "VLAN", "IP address"],
        },
        new()
        {
            Tag = "AddressPlan", Title = "Address plan", PageType = typeof(AddressPlanPage),
            Section = NavigationSection.Network, Area = CapabilityArea.Network, Order = 20, Glyph = "\uF0E2",
            Description = "Which addresses are in use, where they collide, and the next free network",
            Keywords = ["subnet", "range", "prefix", "conflict", "overlap"],
        },
        new()
        {
            Tag = "NetworkHealth", Title = "Network health", PageType = typeof(NetworkHealthPage),
            Section = NavigationSection.Network, Area = CapabilityArea.Network, Order = 30, Glyph = "\uE95E",
            Description = "Problems with the networks of this host, and the changes that fix them",
            Keywords = ["diagnose", "repair", "troubleshoot"],
        },
    ];

    public override IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() => NetworkCapabilities.Create();

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) => NetworkTools.Add(registry);

    public override IReadOnlyList<IGraphContributor> CreateGraphContributors() => [new Map()];

    public override IEnumerable<PaletteItem> GetPaletteItems()
    {
        var view = NetworkMonitor.Shared.Current?.Overview;

        return
        [
            .. (view?.Network.Switches ?? []).Select(s => new PaletteItem(s.Name, "Virtual switch", "\uE968", () => App.NavigateTo("Networks", s.Name))
            {
                Area = CapabilityArea.Network, Detail = $"{s.Type}, {Format.Count(view!.MachinesOn(s).Count, "machine")}",
            }),
            .. (view?.Network.NatNetworks ?? []).Select(n => new PaletteItem(n.Name, "NAT network", "\uE8AB", () => App.NavigateTo("Networks", $"nat:{n.Name}"))
            {
                Area = CapabilityArea.Network, Detail = n.Range?.ToString() ?? "",
            }),
            New("Create a network", "network", "\uE710", "A switch with an address of this host, and NAT", "subnet"),
            New("Create a virtual switch", "switch", "\uE968", "Also for a physical network"),
            New("Map a port to a machine", "port", "\uE71B", "Others reach it through this host", "port mapping", "forward", "NAT"),
            New("Add a route", "route", "\uE8F0", "The way to a network behind a machine", "routing"),
            New("Resolve the names of a lab", "name", "\uE8EC", "This host asks the DNS servers of the lab for them", "DNS", "NRPT", "name rule"),
        ];

        // Opens the same form as the button on the page.
        static PaletteItem New(string title, string kind, string glyph, string detail, params string[] keywords) =>
            new(title, "Action", glyph, () => App.NavigateTo("Networks", $"new:{kind}"))
            {
                Area = CapabilityArea.Network, IsChange = true, Detail = detail, Keywords = keywords,
            };
    }

    public override IEnumerable<AttentionItem> GetAttentionItems() =>
        (NetworkMonitor.Shared.Look()?.Findings ?? [])
            .Where(f => f.Severity is FindingSeverity.Problem or FindingSeverity.Warning)
            .Select(f => new AttentionItem(
                f.Severity == FindingSeverity.Problem ? AttentionLevel.Problem : AttentionLevel.Warning,
                f.Title, f.Detail, f.Repairs.Count > 0 ? "Fix" : "Open", "NetworkHealth", f.Id));

    public override IReadOnlyList<PlanExecutorRegistration> PlanExecutors =>
        [new(HostNetworkPlan.Kind, () => new HostNetworkPlanExecutor(NetworkBackend.StepServices))];

    /// <summary>The gateways of this host as they were last seen. The map asks again after each reading.</summary>
    private sealed class Map : IGraphContributor
    {
        public CapabilityArea Area => CapabilityArea.Network;

        public event Action? Changed
        {
            add => NetworkMonitor.Shared.Changed += value;
            remove => NetworkMonitor.Shared.Changed -= value;
        }

        public Task<GraphContribution> ContributeAsync(HostOverview overview, CancellationToken cancellationToken) =>
            Task.FromResult(NetworkMonitor.Shared.Look() is { } state ? NetworkMap.Build(state.Overview, overview) : GraphContribution.Empty);
    }
}
