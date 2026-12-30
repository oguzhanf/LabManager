using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.App.Shell;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Plans;

namespace LabManager.App.Features;

/// <summary>
/// One feature of the app, in one file. Override what the feature adds; everything else stays empty. Register
/// it with one line in <see cref="FeatureModules"/>.
///
/// Members are read when they are needed, so a constructor must do nothing: the process of a plan job creates
/// every module but only reads <see cref="PlanExecutors"/>, and has no window.
/// </summary>
public abstract class FeatureModule
{
    /// <summary>Pages, with their place in the menu.</summary>
    public virtual IReadOnlyList<FeaturePage> Pages => [];

    /// <summary>Blocks on the Settings page.</summary>
    public virtual IReadOnlyList<SettingsSection> SettingsSections => [];

    /// <summary>What the feature needs to work, checked live. Read once, at start-up.</summary>
    public virtual IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() => [];

    /// <summary>
    /// Adds assistant tools. Runs again for every message the user sends, so keep state that has to last in a
    /// field. Name the area of each tool: the agent loop enforces that area's access level.
    /// </summary>
    public virtual void AddAssistantTools(ToolRegistry registry, IAgentHost host) { }

    /// <summary>
    /// What the search box finds besides the pages: resources and actions. Runs on the UI thread for every
    /// letter the user types, so return what is already known and do not load anything.
    /// </summary>
    public virtual IEnumerable<PaletteItem> GetPaletteItems() => [];

    /// <summary>
    /// What the user should know about, for the list at the top of Home: a link that is down, a resource nobody
    /// uses. Runs on the UI thread each time Home draws and once a minute, so return what is already known, and read
    /// again in the background when that is old. <see cref="IGraphContributor.Changed"/> makes Home ask again.
    /// </summary>
    public virtual IEnumerable<AttentionItem> GetAttentionItems() => [];

    /// <summary>What the feature shows on the map. Read once, at start-up.</summary>
    public virtual IReadOnlyList<IGraphContributor> CreateGraphContributors() => [];

    /// <summary>Applies the feature's change plans, in the process of a plan job.</summary>
    public virtual IReadOnlyList<PlanExecutorRegistration> PlanExecutors => [];
}

/// <summary>Every feature in the app. To add one, add its file and one line here.</summary>
public static class FeatureModules
{
    public static IReadOnlyList<FeatureModule> All { get; } =
    [
        new HomeFeature(),
        new LabsFeature(),
        new MachinesFeature(),
        new NetworkFeature(),
        new AzureFeature(),
        new HybridFeature(),
        new BuildFeature(),
        new OperationsFeature(),
        new AssistantFeature(),
        new CapabilitiesFeature(),
        new SettingsFeature(),
        .. Backend.ExtraFeatures,
    ];
}
