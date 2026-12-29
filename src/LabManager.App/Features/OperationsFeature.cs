using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Features;

public sealed class OperationsFeature : FeatureModule
{
    /// <summary>Kept between messages: cleanup_apply works only on findings of the latest cleanup_plan.</summary>
    private AppCleanupAssistant? _cleanup;

    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Jobs", Title = "Jobs", PageType = typeof(JobsPage),
            Section = NavigationSection.Operations, Order = 10, Glyph = "\uE9D5",
            Description = "Long operations, running and finished",
            Keywords = ["log", "progress", "history", "cancel"],
        },
        new()
        {
            Tag = "Guest", Title = "Guest access", PageType = typeof(GuestPage),
            Section = NavigationSection.Operations, Area = CapabilityArea.Guests, Order = 20, Glyph = "\uE756",
            Description = "Run scripts in running VMs, enable OpenSSH",
        },
        new()
        {
            Tag = "LabSources", Title = "Lab sources", PageType = typeof(LabSourcesPage),
            Section = NavigationSection.Operations, Area = CapabilityArea.Labs, Order = 30, Glyph = "\uE8B7",
            Description = "ISOs, tools and custom roles that labs are built from",
        },
        new()
        {
            Tag = "Cleanup", Title = "Cleanup", PageType = typeof(CleanupPage),
            Section = NavigationSection.Operations, Area = CapabilityArea.Cleanup, Order = 40, Glyph = "\uE74D",
            Description = "Find and remove stale labs, orphans and broken settings",
        },
    ];

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host)
    {
        BuiltInTools.AddCleanup(registry, _cleanup ??= new AppCleanupAssistant(CleanupService.Shared));
        BuiltInTools.AddGuestRun(registry, new AppGuestRunner());
        BuiltInTools.AddGuestEnableSsh(registry, new AppGuestSsh());
        BuiltInTools.AddHostScriptTools(registry, host);
    }
}
