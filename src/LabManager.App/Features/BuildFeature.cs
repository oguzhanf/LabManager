using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Features;

/// <summary>The lab builder. Owned by the Azure labs work.</summary>
public sealed class BuildFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "NewLab", Title = "New lab", PageType = typeof(NewLabPage),
            Section = NavigationSection.Build, Area = CapabilityArea.Labs, Glyph = "\uE710",
            Description = "Compose a lab and deploy it",
        },
        new()
        {
            Tag = "ModifyLab", Title = "Modify lab", PageType = typeof(ModifyLabPage),
            Section = NavigationSection.Build, Area = CapabilityArea.Labs, OpenedFrom = "Labs",
        },
    ];

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) =>
        BuiltInTools.AddProposeLab(registry, new AppLabDrafts());
}
