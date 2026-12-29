using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Features;

public sealed class MachinesFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Machines", Title = "Machines", PageType = typeof(MachinesPage),
            Section = NavigationSection.Machines, Area = CapabilityArea.Machines, Glyph = "\uE977",
            Description = "Every virtual machine on this host",
        },
    ];

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host) =>
        BuiltInTools.AddMachineTools(registry, host, new AppVmActions());
}
