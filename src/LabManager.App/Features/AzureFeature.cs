using LabManager.Agent.Tools;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.Shell;
using LabManager.Azure;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Labs;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Azure.Networking;
using LabManager.Azure.Prices;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV;

namespace LabManager.App.Features;

/// <summary>
/// Azure labs, networks and machines. See docs/azure.md.
///
/// What all pages share is created here, and creating it only stores references: the first use can be before the
/// state folder is secured.
/// </summary>
public sealed class AzureFeature : FeatureModule, IAddressPlanFeature
{
    private static readonly Lazy<AzureMachineOperations> LazyMachines = new(() => new AzureMachineOperations(Session, AppServices.Access));

    /// <summary>The app's one Azure session, with what the Azure page needs to sign in and choose.</summary>
    public static IAzureSignIn SignIn { get; } = AzureBackend.CreateSession();

    /// <summary>The same session for everyone else. Features that need Azure, such as hybrid links, take it from here.</summary>
    public static IAzureSession Session => SignIn;

    /// <summary>What was last read from the subscription.</summary>
    public static AzureInventoryService Inventory { get; } = new(Session);

    /// <summary>Azure's price list.</summary>
    public static AzurePrices Prices { get; } = AzureBackend.CreatePrices();

    /// <summary>What the subscription offers and allows.</summary>
    public static AzureLimits Limits { get; } = new(Session);

    public static AzureMachinePlans MachinePlans { get; } = new(Session, Limits, Prices);

    /// <summary>Starts, stops and restarts machines at once.</summary>
    public static AzureMachineOperations Machines => LazyMachines.Value;

    /// <summary>What AutomatedLab will do to a lab in Azure. <see cref="AzureLabJobs"/> starts the reviewed job.</summary>
    public static AzureLabReviews LabReviews { get; } = new(Session, Limits, Prices, AzureBackend.TrustedLabs, AzureBackend.GetInstallationIdAsync);

    /// <summary>Plans that delete or resize machines of a lab.</summary>
    public static AzureLabPlans LabPlans { get; } = new(Session, Limits, Prices, MachinePlans, AzureBackend.TrustedLabs);

    /// <summary>Finds and removes what labs left behind.</summary>
    public static AzureLeftovers Leftovers { get; } = new(Session, Limits, Prices, MachinePlans, AzureBackend.TrustedLabs, AzureBackend.GetInstallationIdAsync);

    public static AzureNetworkPlans NetworkPlans { get; } = new(Session, Limits, Prices);

    // ---- For other features ----

    /// <summary>What the map shows of Azure at the moment.</summary>
    private static AzureInventory? OnMap => AppServices.Access.CanView(CapabilityArea.Azure) ? Inventory.Current : null;

    /// <summary>
    /// The map node of a virtual network, for a feature that connects something to it. Null while the map does not show
    /// the network, for example after a sign-out. A connection to it would be left out then.
    /// </summary>
    public static string? FindMapNetwork(string networkId) => AzureMap.FindNetwork(OnMap, networkId);

    /// <summary>
    /// The <see cref="GraphNode.Cluster"/> of a resource group, for a feature that puts something into it. For the
    /// group of a lab it is the name of the lab. Null while the group is not on the map.
    /// </summary>
    /// <param name="overview">What the map is built from, as the contributor got it.</param>
    public static string? FindMapCluster(string groupId, HostOverview overview) => AzureMap.FindCluster(OnMap, groupId, overview);

    // ---- What the feature adds ----

    public override IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() => AzureCapabilities.Create();

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) => AzureTools.Add(registry);

    public override IReadOnlyList<IGraphContributor> CreateGraphContributors() => [new Map()];

    public IReadOnlyList<IAddressPlanContributor> CreateAddressPlanContributors() => [new Addresses()];

    public override IEnumerable<PaletteItem> GetPaletteItems()
    {
        if (Inventory.Current is not { } azure) return [];

        PaletteItem Item(string title, string kind, string glyph, string page, string id, string detail) =>
            new(title, kind, glyph, () => App.NavigateTo(page, id)) { Area = CapabilityArea.Azure, Detail = detail };

        return
        [
            .. azure.Networks.Select(n => Item(n.Name, "Virtual network", "\uE968", AzureMap.NetworksPage, n.Id, $"{string.Join(", ", n.AddressSpace)}, {n.Group}")),
            .. azure.SecurityGroups.Select(g => Item(g.Name, "Security group", "\uEA18", AzureMap.NetworksPage, g.Id, $"{Format.Count(g.Rules.Count, "rule")}, {g.Group}")),
            .. azure.PrivateZones.Select(z => Item(z.Name, "Private DNS zone", "\uE774", AzureMap.NetworksPage, z.Id, $"{Format.Count(z.RecordCount, "record")}, {z.Group}")),
            .. azure.Machines.Select(m => Item(m.Name, "Azure machine", "\uE977", AzureMap.MachinesPage, m.Id, $"{Status.Of(m.State, false).Text}, {m.Size}, {m.ResourceGroup}")),
        ];
    }

    public override IEnumerable<AttentionItem> GetAttentionItems()
    {
        AzureMonitor.Watch();

        if (Session.Current.State == AzureSessionState.Expired)
            yield return new AttentionItem(AttentionLevel.Warning, "The Azure sign-in has expired", "Labs and networks in Azure are shown as they were read last.", "Sign in", "Azure");

        foreach (var finding in AzureMonitor.Findings.Where(f => f.Severity is FindingSeverity.Problem or FindingSeverity.Warning))
            yield return new AttentionItem(finding.Severity == FindingSeverity.Problem ? AttentionLevel.Problem : AttentionLevel.Warning,
                finding.Title, finding.Detail, finding.Repair is null ? "Open" : "Fix", AzureMap.NetworksPage, finding.ResourceId);

        foreach (var machine in (Inventory.Current?.Machines ?? []).Where(m => m.IsBilledWhileOff))
            yield return new AttentionItem(AttentionLevel.Warning, $"'{machine.Name}' is off, and Azure still bills it",
                "It was shut down from inside, so it keeps its hardware. Stop it here to give that back.", "Open machine", AzureMap.MachinesPage, machine.Id);

        foreach (var leftover in AzureMonitor.Leftovers.Where(l => l.CanBeRemoved && l.Cost is { MonthlyTotal: > 0 }))
            yield return new AttentionItem(AttentionLevel.Hint,
                leftover.Kind == LeftoverKind.Lab ? $"What is left of '{leftover.Lab}' costs money in Azure" : $"'{leftover.Lab}' pays for something it does not use",
                $"About {Format.Money(leftover.Cost!.MonthlyTotal, leftover.Cost.Currency)} a month. {leftover.Reason}", "Review", "AzureLeftovers", leftover.GroupId);
    }

    /// <summary>Shows what was last read, and has it read again when that is old: an open map asks once a minute.</summary>
    private sealed class Map : IGraphContributor
    {
        public CapabilityArea Area => CapabilityArea.Azure;

        public event Action? Changed
        {
            add => AzureMonitor.Changed += value;
            remove => AzureMonitor.Changed -= value;
        }

        public Task<GraphContribution> ContributeAsync(HostOverview overview, CancellationToken cancellationToken)
        {
            AzureMonitor.Watch();
            return Task.FromResult(Inventory.Current is { } azure ? AzureMap.Build(azure, overview) : GraphContribution.Empty);
        }
    }

    /// <summary>Fails while nobody is signed in. An empty answer would mean that Azure uses no addresses.</summary>
    private sealed class Addresses : IAddressPlanContributor
    {
        public CapabilityArea Area => CapabilityArea.Azure;

        public async Task<AddressContribution> ContributeAsync(CancellationToken cancellationToken) => AzureMap.Addresses(await AzureMonitor.GetAsync(cancellationToken));
    }

    public override IReadOnlyList<PlanExecutorRegistration> PlanExecutors =>
    [
        new(ArmPlanExecutor.Kind, () => new ArmPlanExecutor(Session)),
        new(AzureLabPlanExecutor.Kind, () => new AzureLabPlanExecutor(Session, new LabDefinitionEditor(Backend.LabStore.StorePath, LabTrustChecker.CreateOpener(Backend.LabStore.StorePath)))),
    ];
}
