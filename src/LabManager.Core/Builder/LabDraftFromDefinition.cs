using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;

namespace LabManager.Core.Builder;

/// <summary>
/// Turns a lab as the inventory knows it (AutomatedLab's definition joined to live Hyper-V
/// state) into a <see cref="LabDraft"/>, so the lab builder can edit it.
///
/// Every machine the lab defines becomes an <see cref="MachineDraft.IsExisting"/> machine.
/// For a deployed machine the draft shows what the VM really has (processors, memory, or its size in Azure); for
/// one that is defined but not deployed it shows what the definition says.
/// Networks come from the lab's own network definitions and are marked existing:
/// modify mode never creates, changes or deletes a switch. The networks of an Azure lab are its subnets.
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

        if (definition.Platform == LabPlatform.Azure)
        {
            draft.Azure = ToAzure(lab);
            AddSubnets(draft, definition.Networks);
            foreach (var machine in lab.Machines.Where(m => m.Definition is not null)) draft.Machines.Add(ToAzureDraft(machine, draft));
            return draft;
        }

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

    /// <summary>
    /// The draft of a lab that was read again while somebody changes it. New machines stay in it, with the media chosen for
    /// them, unless the lab has a machine of that name by now.
    /// </summary>
    /// <param name="edited">The draft with the changes. Its new machines move to the result.</param>
    /// <param name="before">
    /// The lab as it was before the changes, to keep removals and new sizes too: for when nothing was applied and only more
    /// is known about the lab. Null after a job, which has made those changes or failed.
    /// </param>
    public static LabDraft Refresh(LabOverview lab, LabDraft edited, LabDraft? before = null)
    {
        static MachineDraft? Find(IEnumerable<MachineDraft> machines, MachineDraft wanted) =>
            machines.FirstOrDefault(m => m.IsExisting && m.ExistingName.Equals(wanted.ExistingName, StringComparison.OrdinalIgnoreCase));

        var draft = Create(lab);
        draft.Media = edited.Media;

        foreach (var was in before?.Machines ?? [])
        {
            if (Find(draft.Machines, was) is not { } now) continue;

            if (Find(edited.Machines, was) is not { } changed)
            {
                draft.Machines.Remove(now);
            }
            else if (draft.Azure is not null)
            {
                // Only the size counts. The builder fills in what a size has, and that is no change of the user.
                if (!changed.AzureSize.Equals(was.AzureSize, StringComparison.OrdinalIgnoreCase)) now.AzureSize = changed.AzureSize;
            }
            else if (changed.Processors != was.Processors || changed.MemoryMb != was.MemoryMb)
            {
                (now.Processors, now.MemoryMb) = (changed.Processors, changed.MemoryMb);
            }
        }

        var names = draft.Machines.Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        draft.Machines.AddRange(edited.Machines.Where(m => !m.IsExisting && !names.Contains(m.Name)));
        return draft;
    }

    // ---- Azure ----

    private static AzureDraft ToAzure(LabOverview lab)
    {
        var definition = lab.Definition;
        var settings = definition.Azure ?? new AzureLabSettings();
        var options = definition.Machines.Select(m => m.AzureProperties).ToList();
        var shutdown = lab.Machines.Select(m => m.Azure?.Shutdown).FirstOrDefault(s => s is { IsEnabled: true });

        return new AzureDraft
        {
            SubscriptionId = settings.SubscriptionId,
            SubscriptionName = settings.SubscriptionName,
            Region = settings.Location,
            AddressSpace = definition.Networks.Select(n => n.AddressSpace).FirstOrDefault(a => a.Length > 0) ?? "",
            AllowedAddresses = [.. options.SelectMany(o => o.GetValueOrDefault("LoadBalancerAllowedIp", "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase)],
            DiskType = options.Select(o => o.GetValueOrDefault("StorageSku", "")).FirstOrDefault(s => s.Length > 0) ?? "Standard_LRS",
            ShutdownTime = shutdown?.Time,
            ShutdownTimeZone = shutdown?.TimeZoneId ?? TimeZoneInfo.Local.Id,
            LabId = Guid.TryParse(definition.LabManagerId, out var id) ? id : Guid.Empty,
        };
    }

    private static void AddSubnets(LabDraft draft, IReadOnlyList<VirtualNetworkDefinition> networks)
    {
        foreach (var network in networks)
        {
            // Without subnets of its own, AutomatedLab gives the whole network to one named "default".
            IReadOnlyList<AzureSubnetDefinition> subnets = network.AzureSubnets.Count > 0 ? network.AzureSubnets : [new("default", network.AddressSpace)];
            foreach (var subnet in subnets)
                draft.Networks.Add(new NetworkDraft
                {
                    Name = draft.FindNetwork(subnet.Name) is null ? subnet.Name : $"{network.Name}/{subnet.Name}",
                    IsExisting = true,
                    AddressSpace = subnet.AddressSpace,
                    VirtualNetwork = network.Name,
                });
        }
    }

    private static MachineDraft ToAzureDraft(MachineOverview overview, LabDraft draft)
    {
        var machine = ToDraft(overview);
        machine.AzureSize = overview.Azure?.Size ?? overview.Definition!.AzureProperties.GetValueOrDefault("RoleSize", "");

        // The definition names the virtual network. Which subnet it is follows from the address.
        foreach (var nic in machine.Nics)
            nic.Network = draft.Networks.FirstOrDefault(n => n.VirtualNetwork.Equals(nic.Network, StringComparison.OrdinalIgnoreCase)
                && Ipv4Prefix.TryParse(n.AddressSpace, out var subnet)
                && Ipv4Prefix.TryParseHost(nic.Ipv4, out var address, out _) && subnet.Contains(address))?.Name ?? nic.Network;

        return machine;
    }

    // ---- Machines ----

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
