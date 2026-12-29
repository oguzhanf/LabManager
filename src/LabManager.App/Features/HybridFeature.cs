using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.App.Shell;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid;
using LabManager.Hybrid.Plans;

namespace LabManager.App.Features;

/// <summary>Links between Hyper-V networks and Azure. Owned by the hybrid links work.</summary>
public sealed class HybridFeature : FeatureModule, IAddressPlanFeature
{
    /// <summary>Where a plan gets the prices of gateways from. The Azure part of the app can put its lookup here.</summary>
    public static ILinkPrices Prices { get; set; } = new ListPrices();

    private static readonly Lazy<LinkService> LazyLinks = new(() => new LinkService(HybridBackend.Sources, HybridBackend.Store, () => Prices));

    /// <summary>Reads links and plans changes to them. The pages, the map and the assistant share it.</summary>
    public static LinkService Links => LazyLinks.Value;

    private LinkTools? _tools;

    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Links", Title = "Hybrid links", PageType = typeof(LinksPage), Section = NavigationSection.Hybrid, Area = CapabilityArea.Hybrid, Glyph = "\uE71B",
            Description = "VPN tunnels between labs on this host and Azure", Keywords = ["VPN", "site-to-site", "S2S", "tunnel", "gateway", "Azure"],
        },
        new() { Tag = LinkMap.PageTag, Title = "Hybrid link", PageType = typeof(LinkDetailPage), Section = NavigationSection.Hybrid, Area = CapabilityArea.Hybrid, OpenedFrom = "Links" },
        new() { Tag = LinkActions.FormPage, Title = "New link", PageType = typeof(LinkFormPage), Section = NavigationSection.Hybrid, Area = CapabilityArea.Hybrid, OpenedFrom = "Links" },
        new() { Tag = LinkActions.ChangePage, Title = "Change link", PageType = typeof(LinkFormPage), Section = NavigationSection.Hybrid, Area = CapabilityArea.Hybrid, OpenedFrom = "Links" },
    ];

    public override IEnumerable<PaletteItem> GetPaletteItems() =>
    [
        .. Links.Latest.Links.Where(l => l.IsOurs).Select(l => new PaletteItem(l.Link.Name, "Hybrid link", "\uE71B", () => App.NavigateTo(LinkMap.PageTag, l.Link.Id.ToString()))
        {
            Area = CapabilityArea.Hybrid, Detail = l.StatusText, Keywords = ["VPN", "tunnel", .. l.Link.Labs],
        }),
        new PaletteItem("New hybrid link", "Action", "\uE710", () => App.NavigateTo(LinkActions.FormPage))
        {
            Area = CapabilityArea.Hybrid, IsChange = true, Detail = "Connect a lab with a virtual network in Azure", Keywords = ["VPN", "site-to-site", "S2S", "tunnel"],
        },
    ];

    public override IEnumerable<AttentionItem> GetAttentionItems()
    {
        // Home shows what is known. What is read here appears when it draws the next time.
        if (AppServices.Access.CanView(CapabilityArea.Hybrid)) Links.RefreshInBackground(TimeSpan.FromMinutes(5));
        return LinkAttention.Find(Links.Latest, link => LinkActions.RunningOn(link.Link.Id) is not null);
    }

    public override IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() => LinkCapabilities.Create(Links, HybridBackend.Sources);

    public override IReadOnlyList<IGraphContributor> CreateGraphContributors() => [new LinkMap(Links)];

    public IReadOnlyList<IAddressPlanContributor> CreateAddressPlanContributors() => [new LinkAddresses(HybridBackend.Store, Links)];

    // The tools remember the plans they made until the user approves one, so the object lasts longer than a message.
    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) =>
        (_tools ??= new LinkTools(Links, (plan, approval, ct) => App.Automation.StartPlanJobAsync(plan, approval, null, ct))).Add(registry);

    public override IReadOnlyList<PlanExecutorRegistration> PlanExecutors =>
        [new(LinkPlanner.Kind, () => new LinkPlanExecutor(HybridBackend.PlanServices))];
}