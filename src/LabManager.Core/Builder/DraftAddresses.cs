namespace LabManager.Core.Builder;

/// <summary>Turns automatic addresses into fixed ones before a lab is deployed or extended.</summary>
internal static class DraftAddresses
{
    /// <summary>
    /// Copies machines and gives each automatic address on a network with an address space an explicit one that
    /// nothing uses.
    ///
    /// AutomatedLab could do this itself, but on this host it only avoids addresses it has recorded as issued, and
    /// that record is not always complete in older lab files. It knows nothing of other labs on the same switch. In Azure
    /// it counts through the virtual network as a whole and stops when the next address is in no subnet.
    ///
    /// A switch that this lab brings along is empty, so there AutomatedLab chooses.
    /// </summary>
    /// <param name="machines">The machines to copy. Their addresses that are already fixed are kept.</param>
    /// <param name="others">Machines that already are in the networks.</param>
    /// <param name="inUse">More addresses that are taken, in any notation.</param>
    public static List<MachineDraft> Assign(
        LabDraft draft, IReadOnlyCollection<MachineDraft> machines, IEnumerable<MachineDraft> others, IEnumerable<string> inUse, List<ValidationIssue> issues)
    {
        var copies = machines.Select(Clone).ToList();
        var used = new HashSet<uint>();

        void Take(string text)
        {
            var slash = text.IndexOf('/');
            if (Cidr.TryParseAddress(slash >= 0 ? text[..slash] : text, out var address)) used.Add(address);
        }

        foreach (var nic in others.SelectMany(m => m.Nics).Concat(copies.SelectMany(m => m.Nics).Where(n => n.Addressing == NicAddressing.Static)))
        {
            Take(nic.Ipv4);
            Take(nic.Gateway);
        }

        foreach (var address in inUse) Take(address);
        foreach (var address in draft.Networks.SelectMany(n => draft.FindSwitch(n.Name)?.InUse ?? [])) used.Add(address.Value);

        foreach (var nic in copies.SelectMany(m => m.Nics).Where(n => n.Addressing == NicAddressing.Auto))
        {
            var network = draft.FindNetwork(nic.Network);
            if (network is null || network.AddressSpace.Length == 0 || !Cidr.TryParse(network.AddressSpace, out var space)) continue;
            if (draft.Azure is null && !network.IsExisting) continue;
            if (space.Prefix > 30) continue;

            // On this host .1 to .3 are left to the host adapter, a router and whatever AutomatedLab reserves. Azure
            // keeps the same ones for itself.
            var first = space.NetworkAddress + 4;
            uint? chosen = null;
            for (var candidate = first; candidate < space.Broadcast; candidate++)
            {
                if (used.Contains(candidate)) continue;
                chosen = candidate;
                break;
            }

            if (chosen is not { } address)
            {
                issues.Add(new(IssueSeverity.Error, $"Network '{network.Name}' has no free address left for a new machine.", network.Name));
                continue;
            }

            used.Add(address);
            nic.Addressing = NicAddressing.Static;
            nic.Ipv4 = $"{Cidr.Format(address)}/{space.Prefix}";
        }

        return copies;
    }

    private static MachineDraft Clone(MachineDraft source)
    {
        var copy = new MachineDraft
        {
            Name = source.Name,
            Os = source.Os,
            OsVersion = source.OsVersion,
            Processors = source.Processors,
            MemoryMb = source.MemoryMb,
            DynamicMemory = source.DynamicMemory,
            MinMemoryMb = source.MinMemoryMb,
            MaxMemoryMb = source.MaxMemoryMb,
            DiskGb = source.DiskGb,
            DomainName = source.DomainName,
            AzureSize = source.AzureSize,
        };

        foreach (var role in source.Roles)
            copy.Roles.Add(new RoleDraft { Name = role.Name, Properties = new Dictionary<string, string>(role.Properties, StringComparer.Ordinal) });

        foreach (var nic in source.Nics)
            copy.Nics.Add(new NicDraft
            {
                Network = nic.Network, Addressing = nic.Addressing, Ipv4 = nic.Ipv4, Gateway = nic.Gateway, Dns = nic.Dns,
            });

        return copy;
    }
}
