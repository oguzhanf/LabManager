using LabManager.Agent.Tools;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.Shell;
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

    public override IEnumerable<PaletteItem> GetPaletteItems() =>
        (App.Host.Current?.DistinctMachines ?? []).Select(machine =>
            new PaletteItem(machine.Name, "Machine", "\uE977", () => App.NavigateTo("Machines", machine.Name))
            {
                Area = CapabilityArea.Machines,
                Detail = string.Join(", ", new[]
                {
                    Status.Of(machine.State, machine.IsMissing).Text,
                    machine.LabName.Length > 0 ? machine.LabName : "in no lab",
                    machine.DisplayIpAddress ?? "",
                }.Where(p => p.Length > 0)),
                Keywords = machine.RoleNames,
            });
}
