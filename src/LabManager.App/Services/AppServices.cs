using LabManager.App.Features;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using LabManager.Core.Graph;
using LabManager.Core.Plans;
using LabManager.Core.PowerShell;

namespace LabManager.App.Services;

/// <summary>
/// What every feature shares, assembled from <see cref="FeatureModules"/>. Each part is created on first use,
/// so the process of a plan job creates no more than it needs.
/// </summary>
public static class AppServices
{
    private static readonly Lazy<AccessPolicy> LazyAccess = new(() => new AccessPolicy(Backend.AccessLevels));

    private static readonly Lazy<ModuleSources> LazyModuleSources = new(() => new ModuleSources(Backend.ModuleSourceStore, Backend.ReadRegisteredSources));

    private static readonly Lazy<FeatureCatalog> LazyCatalog = new(() => new FeatureCatalog(
        FeatureModules.All.SelectMany(m => m.Pages), FeatureModules.All.SelectMany(m => m.SettingsSections)));

    private static readonly Lazy<CapabilityService> LazyCapabilities = new(() => new CapabilityService(
        FeatureModules.All.SelectMany(m => m.CreateCapabilityProviders()), Access));

    private static readonly Lazy<GraphComposer> LazyMap = new(() => new GraphComposer(
        FeatureModules.All.SelectMany(m => m.CreateGraphContributors()).ToList(), Access));

    private static readonly Lazy<PlanExecutorRegistry> LazyPlanExecutors = new(() => new PlanExecutorRegistry(
        FeatureModules.All.SelectMany(m => m.PlanExecutors)));

    /// <summary>
    /// The access level of each area. First used after <see cref="SecureStateRoot.Ensure"/> ran at start-up: the
    /// levels are in the state folder, and a folder that is not secured yet limits every area to View.
    /// </summary>
    public static AccessPolicy Access => LazyAccess.Value;

    /// <summary>Where PowerShell modules are installed from.</summary>
    public static ModuleSources ModuleSources => LazyModuleSources.Value;

    /// <summary>Pages and settings blocks.</summary>
    public static FeatureCatalog Catalog => LazyCatalog.Value;

    /// <summary>Live readiness of every capability.</summary>
    public static CapabilityService Capabilities => LazyCapabilities.Value;

    /// <summary>Builds the overview map with what the features add to it.</summary>
    public static GraphComposer Map => LazyMap.Value;

    /// <summary>Applies change plans. To run one as a job, use <see cref="AutomationService.StartPlanJobAsync"/>.</summary>
    public static PlanExecutorRegistry PlanExecutors => LazyPlanExecutors.Value;
}
