using LabManager.Agent.Tools;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.Shell;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using LabManager.Core.Plans;
using LabManager.HyperV.Readiness;

namespace LabManager.App.Features;

public sealed class MachinesFeature : FeatureModule
{
    /// <summary>The capability everything on this host depends on.</summary>
    public const string HyperV = "machines.hyperv";

    /// <summary>Memory and disk space for another machine.</summary>
    public const string Capacity = "machines.capacity";

    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Machines", Title = "Machines", PageType = typeof(MachinesPage),
            Section = NavigationSection.Machines, Area = CapabilityArea.Machines, Glyph = "\uE977",
            Description = "Every virtual machine on this host",
        },
    ];

    public override IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() =>
    [
        new CapabilityProvider(new()
        {
            Id = HyperV, Title = "Hyper-V", Area = CapabilityArea.Machines, Order = 10,
            Description = "Runs the virtual machines of this computer.",
        }, _ => Task.FromResult(CheckHyperV())),

        new CapabilityProvider(new()
        {
            Id = "machines.change", Title = "Change machines", Area = CapabilityArea.Machines, Order = 20, DependsOn = [HyperV],
            Description = "Power, processors, memory, disks, adapters, firmware and checkpoints.",
        }, _ => Task.FromResult(ComputerCapabilities.ChangeMachines(HostReadiness.Facts(), HostReadiness.Setup))),

        new CapabilityProvider(new()
        {
            Id = "machines.console", Title = "Machine console", Area = CapabilityArea.Machines, Order = 30, DependsOn = [HyperV],
            Description = "Shows the screen of a machine, also while it has no network.",
        }, _ => Task.FromResult(ComputerCapabilities.Console(HostReadiness.Facts(), HostReadiness.Setup))),

        new CapabilityProvider(new()
        {
            Id = Capacity, Title = "Room for machines", Area = CapabilityArea.Machines, Order = 40, DependsOn = [HyperV],
            Description = "Memory and disk space for another machine.",
        }, _ => Task.FromResult(ComputerCapabilities.Capacity(Backend.HyperVInventory.GetHostInfo(), FolderBackend.Folders.Current.Machines))),
    ];

    public override IReadOnlyList<PlanExecutorRegistration> PlanExecutors =>
        [new(HostSetup.PlanKind, () => new HostSetupExecutor(Backend.HyperVRunner, Backend.Modules))];

    private static CapabilityReport CheckHyperV()
    {
        var facts = HostReadiness.Facts();
        HyperVAnswer? answer = null;

        if (facts.HyperVService == ServiceState.Running)
        {
            try
            {
                answer = new HyperVAnswer(
                    Backend.HyperVInventory.GetVirtualMachines().Count, Backend.HyperVInventory.GetVirtualSwitches().Count);
            }
            catch (Exception ex)
            {
                answer = new HyperVAnswer(0, 0, ex.Message);
            }
        }

        return ComputerCapabilities.HyperV(facts, answer, HostReadiness.Setup);
    }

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
