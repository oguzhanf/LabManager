using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Features;

/// <summary>
/// Opens Modify lab with a new machine filled in: App.NavigateTo("ModifyLab", request). The user still reviews and
/// applies it.
/// </summary>
/// <param name="Lab">The name of the lab.</param>
/// <param name="Role">What the machine is for: "Routing".</param>
/// <param name="Networks">
/// The networks it is on, one adapter each. The lab has to have them already. Without any, it joins the lab's only one.
/// </param>
public sealed record ModifyLabRequest(string Lab, string Role, params IReadOnlyList<string> Networks);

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
