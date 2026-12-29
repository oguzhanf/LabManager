using LabManager.Agent.Tools;
using LabManager.App.Design;
using LabManager.App.Shell;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Features;

public sealed class LabsFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Labs", Title = "Labs", PageType = typeof(LabsPage),
            Section = NavigationSection.Labs, Area = CapabilityArea.Labs, Glyph = "\uE821",
            Description = "Every lab, its machines and its health",
        },
        new()
        {
            Tag = "LabDetail", Title = "Lab", PageType = typeof(LabDetailPage),
            Section = NavigationSection.Labs, Area = CapabilityArea.Labs, OpenedFrom = "Labs",
        },
    ];

    public override IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() => LabCapabilities.Create();

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) =>
        BuiltInTools.AddLabTools(registry, host);

    public override IEnumerable<PaletteItem> GetPaletteItems() =>
        (App.Host.Current?.Labs ?? []).Select(lab =>
            new PaletteItem(lab.Name, "Lab", "\uE821", () => App.NavigateTo("LabDetail", lab.Name))
            {
                Area = CapabilityArea.Labs,
                Detail = $"{Format.Count(lab.Machines.Count, "machine")}, {Status.Of(lab.Health).Text.ToLowerInvariant()}",
            });
}
