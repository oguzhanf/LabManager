using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.Core.Builder;

/// <summary>
/// Turns a lab as the inventory knows it (AutomatedLab's definition joined to live Hyper-V
/// state) into a <see cref="LabDraft"/>, so the lab builder can edit it.
///
/// Every machine the lab defines becomes an <see cref="MachineDraft.IsExisting"/> machine.
/// For a deployed machine the draft shows what the VM really has (processors, memory); for
/// one that is defined but not deployed it shows what the definition says.
/// Networks come from the lab's own network definitions and are marked existing:
/// modify mode never creates, changes or deletes a switch.
/// </summary>
public static class LabDraftFromDefinition
{
    private const long Mb = 1024L * 1024;

    public static LabDraft Create(LabOverview lab)
    {
        var definition = lab.Definition;

        var draft = new LabDraft
        {
            Name = lab.Name,
            VmPath = definition.VmPath,
            AdminUser = lab.Machines
                .Select(m => m.Definition?.InstallationUserName)
                .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)) ?? "Administrator",
        };

        foreach (var name in definition.DomainNames) draft.Domains.Add(name);

        foreach (var network in definition.Networks)
        {
            draft.Networks.Add(new NetworkDraft
            {
                Name = network.Name,
                IsExisting = true,
                SwitchType = ParseSwitchType(network.SwitchType),
                AdapterName = network.AdapterName,
                AddressSpace = network.AddressSpace.Length > 0
                    ? network.AddressSpace
                    : network.Subnets.FirstOrDefault() ?? "",
            });
        }

        // A switch a machine uses but the network list lacks (a definition that leaves it out).
        foreach (var switchName in lab.SwitchNames)
            if (draft.FindNetwork(switchName) is null)
                draft.Networks.Add(new NetworkDraft { Name = switchName, IsExisting = true });

        foreach (var machine in lab.Machines.Where(m => m.Definition is not null))
            draft.Machines.Add(ToDraft(machine));

        return draft;
    }

    private static MachineDraft ToDraft(MachineOverview overview)
    {
        var def = overview.Definition!;
        var host = overview.Host;

        var processors = host is { ProcessorCount: > 0 } ? host.ProcessorCount : def.ProcessorCount;
        var memoryBytes = host is { MemoryStartupBytes: > 0 } ? host.MemoryStartupBytes : def.MemoryBytes;

        var dynamic = host?.DynamicMemoryEnabled ?? (def.MinMemoryBytes > 0 && def.MaxMemoryBytes > 0);
        var minBytes = host is not null ? host.MemoryMinimumBytes : def.MinMemoryBytes;
        var maxBytes = host is not null ? host.MemoryMaximumBytes : def.MaxMemoryBytes;

        var machine = new MachineDraft
        {
            Name = def.Name,
            ExistingName = def.Name,
            IsExisting = true,
            IsDeployed = overview.IsDeployed,
            HostState = overview.State,
            Os = def.OperatingSystem?.OperatingSystemName ?? "",
            Processors = Math.Max(processors, 1),
            MemoryMb = (int)Math.Max(memoryBytes / Mb, 1),
            DynamicMemory = dynamic,
            MinMemoryMb = dynamic ? (int)Math.Max(minBytes / Mb, 1) : 512,
            MaxMemoryMb = dynamic ? (int)Math.Max(maxBytes / Mb, 1) : (int)Math.Max(memoryBytes / Mb * 2, 1),
            DomainName = def.DomainName,
        };

        foreach (var role in def.Roles)
        {
            machine.Roles.Add(new RoleDraft
            {
                Name = role.Name,
                // Role properties can carry secrets (SQL passwords, product keys); the draft never holds them.
                Properties = role.Properties
                    .Where(p => !RoleDefaults.IsSecretProperty(p.Key))
                    .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            });
        }

        foreach (var adapter in def.NetworkAdapters)
        {
            machine.Nics.Add(new NicDraft
            {
                Network = adapter.SwitchName,
                Addressing = adapter.UseDhcp ? NicAddressing.Dhcp
                    : adapter.Ipv4AddressWithPrefix.Length > 0 ? NicAddressing.Static
                    : NicAddressing.Auto,
                Ipv4 = adapter.Ipv4AddressWithPrefix,
                Gateway = adapter.Ipv4Gateway,
                Dns = string.Join(",", adapter.Ipv4DnsServers),
            });
        }

        return machine;
    }

    private static DraftSwitchType ParseSwitchType(string text) =>
        Enum.TryParse<DraftSwitchType>(text, ignoreCase: true, out var type) ? type : DraftSwitchType.Internal;
}
