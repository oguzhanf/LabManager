using System.Text.Json.Serialization;
using LabManager.Core.Networking;

namespace LabManager.Core.Builder;

/// <summary>How a draft network relates to the host's Hyper-V switches.</summary>
public enum DraftSwitchType
{
    Internal,
    Private,
    External,
}

/// <summary>How a NIC gets its IPv4 address.</summary>
public enum NicAddressing
{
    /// <summary>No address given: AutomatedLab hands out the next free one from the network's address space.</summary>
    Auto,

    /// <summary>A fixed address in CIDR form, e.g. 192.168.90.10/24.</summary>
    Static,

    Dhcp,
}

/// <summary>A virtual network in the draft: either new, or an existing host switch.</summary>
public sealed class NetworkDraft
{
    public string Name { get; set; } = "";

    /// <summary>True when the switch already exists on the host. AutomatedLab then reuses it unchanged.</summary>
    public bool IsExisting { get; set; }

    public DraftSwitchType SwitchType { get; set; } = DraftSwitchType.Internal;

    /// <summary>
    /// Physical adapter name. AutomatedLab insists on one for any external switch, even an
    /// existing one that it will not touch.
    /// </summary>
    public string AdapterName { get; set; } = "";

    /// <summary>CIDR, e.g. 192.168.90.0/24. Empty for an existing switch lets AutomatedLab read it from the host.</summary>
    public string AddressSpace { get; set; } = "";

    /// <summary>
    /// For a subnet of an existing Azure lab: the virtual network it is in. Empty means the network of the lab's own
    /// name, which is the only one a new lab gets.
    /// </summary>
    public string VirtualNetwork { get; set; } = "";
}

public sealed class RoleDraft
{
    public string Name { get; set; } = "";

    /// <summary>Role properties, all string values as AutomatedLab expects them.</summary>
    public Dictionary<string, string> Properties { get; set; } = new(StringComparer.Ordinal);
}

public sealed class NicDraft
{
    /// <summary>Name of the <see cref="NetworkDraft"/> this NIC is attached to. Empty when unattached.</summary>
    public string Network { get; set; } = "";

    public NicAddressing Addressing { get; set; } = NicAddressing.Auto;

    /// <summary>CIDR address, used when <see cref="Addressing"/> is Static.</summary>
    public string Ipv4 { get; set; } = "";

    public string Gateway { get; set; } = "";

    /// <summary>One or more DNS servers separated by commas.</summary>
    public string Dns { get; set; } = "";
}

public sealed class MachineDraft
{
    /// <summary>Stable identity for the UI; names can be edited, this cannot.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    /// <summary>The OperatingSystemName from the ISO catalogue.</summary>
    public string Os { get; set; } = "";

    /// <summary>Set only when several catalogue entries share the same name.</summary>
    public string OsVersion { get; set; } = "";

    public int Processors { get; set; } = 2;

    /// <summary>Startup memory.</summary>
    public int MemoryMb { get; set; } = 2048;

    public bool DynamicMemory { get; set; }
    public int MinMemoryMb { get; set; } = 512;
    public int MaxMemoryMb { get; set; } = 4096;

    /// <summary>
    /// The size of a machine in Azure: "Standard_D2s_v5". It decides processors and memory, which then only show what
    /// the size has.
    /// </summary>
    public string AzureSize { get; set; } = "";

    /// <summary>
    /// Size of an extra data disk in GB, 0 for none. AutomatedLab sizes the OS disk for the
    /// whole lab, not per machine; see <see cref="LabDraft.OsDiskGb"/>.
    /// </summary>
    public int DiskGb { get; set; }

    public string DomainName { get; set; } = "";

    public List<RoleDraft> Roles { get; set; } = [];
    public List<NicDraft> Nics { get; set; } = [];

    /// <summary>Position on the canvas when the machine is not inside a network box.</summary>
    public double X { get; set; }
    public double Y { get; set; }

    /// <summary>
    /// True for a machine the lab already defines (modify mode). Its name, operating system,
    /// domain, roles and network connections are locked; processors and memory can change.
    /// </summary>
    public bool IsExisting { get; set; }

    /// <summary>For an existing machine: the name it had when loaded. The lock is checked against it.</summary>
    public string ExistingName { get; set; } = "";

    /// <summary>For an existing machine: true when its virtual machine exists, on the host or in Azure.</summary>
    public bool IsDeployed { get; set; }

    /// <summary>For an existing, deployed machine: the VM's power state when loaded.</summary>
    public Models.VmState HostState { get; set; } = Models.VmState.Unknown;

    public bool HasRole(string role) =>
        Roles.Any(r => r.Name.Equals(role, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Everything the builder collects, in a form the script generator and validator read.
/// Holds no password: the deployment job supplies it.
/// </summary>
public sealed class LabDraft
{
    public string Name { get; set; } = "";

    /// <summary>Set for a lab in Azure, null for one on this host.</summary>
    public AzureDraft? Azure { get; set; }

    /// <summary>Where VMs are stored. Empty lets AutomatedLab choose.</summary>
    public string VmPath { get; set; } = "";

    public string AdminUser { get; set; } = "Administrator";

    /// <summary>Size of the OS disk of every machine (AutomatedLab's reference disk size).</summary>
    public int OsDiskGb { get; set; } = 50;

    public List<string> Domains { get; set; } = [];
    public List<NetworkDraft> Networks { get; set; } = [];
    public List<MachineDraft> Machines { get; set; } = [];

    /// <summary>
    /// The networks of this host, of its labs and in Azure. New networks stay clear of them. Null while nobody has looked.
    /// </summary>
    [JsonIgnore]
    public AddressPlan? Addresses { get; set; }

    /// <summary>The switches of this host, for the networks of the lab that are one of them. Empty while nobody has looked.</summary>
    [JsonIgnore]
    public IReadOnlyList<SwitchFacts> Switches { get; private set; } = [];

    /// <summary>The ISO each role is installed from, by the name <see cref="RoleMedia.NameFor"/> gives it.</summary>
    public Dictionary<string, MediaFile> Media { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The ISOs that new machines need, by the same names. SQL Server in Azure needs none while it comes with the image.
    /// </summary>
    public IEnumerable<string> NeededMedia(IEnumerable<MachineDraft> machines) => machines.Where(m => !m.IsExisting)
        .SelectMany(m => m.Roles.Where(r => Azure is null || AzureImages.SqlRoleOf(m) != r.Name)).Select(r => RoleMedia.NameFor(r.Name))
        .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Chooses an ISO for each role without one. What was chosen before stays while the file is there.</summary>
    public void ChooseMedia(IReadOnlyCollection<MediaFile> available)
    {
        var needed = NeededMedia(Machines).ToList();
        foreach (var name in Media.Keys.Where(k => !needed.Contains(k, StringComparer.OrdinalIgnoreCase) || !available.Contains(Media[k])).ToList()) Media.Remove(name);
        foreach (var name in needed)
            if (!Media.ContainsKey(name) && RoleMedia.Find(name, available) is { } file) Media[name] = file;
    }

    public NetworkDraft? FindNetwork(string name) =>
        Networks.FirstOrDefault(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public MachineDraft? FindMachine(Guid id) => Machines.FirstOrDefault(m => m.Id == id);

    // ---- Editing operations the canvas uses. Kept here so they are testable without a window. ----

    public NetworkDraft AddNetwork(string? name = null, string addressSpace = "")
    {
        name = string.IsNullOrWhiteSpace(name) ? NextNetworkName() : name.Trim();
        var network = new NetworkDraft
        {
            Name = name,
            AddressSpace = addressSpace.Length > 0 ? addressSpace : NextAddressSpace(),
        };
        Networks.Add(network);
        return network;
    }

    /// <summary>Takes note of what is in use, and gives every new network without addresses some that are free.</summary>
    public void UseAddresses(AddressPlan addresses)
    {
        Addresses = addresses;
        if (Azure is { AddressSpace.Length: 0 }) Azure.AddressSpace = AzureDraft.FindAddressSpace(addresses);
        foreach (var network in Networks.Where(n => !n.IsExisting && n.AddressSpace.Length == 0)) network.AddressSpace = NextAddressSpace();
    }

    /// <summary>Takes note of the switches of this host. A network that is one of them gets the addresses that are there.</summary>
    public void UseSwitches(IReadOnlyList<SwitchFacts> switches)
    {
        Switches = switches;
        foreach (var network in Networks.Where(n => n.AddressSpace.Length == 0)) network.AddressSpace = FindSwitch(network.Name)?.Range?.ToString() ?? "";
    }

    /// <summary>What is known about the switch that a network of the lab is, or null.</summary>
    public SwitchFacts? FindSwitch(string network) => Azure is null && FindNetwork(network) is { IsExisting: true }
        ? Switches.FirstOrDefault(s => s.Name.Equals(network, StringComparison.OrdinalIgnoreCase)) : null;

    /// <summary>
    /// The way of an adapter to other networks: the gateway that the user chose, or this host when it has NAT for the network.
    /// A machine has only one such way, and a router of the lab comes before this host.
    /// </summary>
    public string GatewayOf(MachineDraft machine, NicDraft nic)
    {
        bool IsOutside(NicDraft other) => FindNetwork(other.Network) is { SwitchType: DraftSwitchType.External };

        if (machine.Nics.Any(n => n.Gateway.Length > 0 || n.Addressing == NicAddressing.Dhcp || IsOutside(n))
            || Machines.Any(m => m.HasRole("Routing") && m.Nics.Any(IsOutside))) return nic.Gateway;

        var first = machine.Nics.FirstOrDefault(n => FindSwitch(n.Network)?.Gateway is not null);
        return ReferenceEquals(first, nic) ? $"{FindSwitch(nic.Network)!.Gateway}" : "";
    }

    /// <summary>Adds a network that is an existing host switch. Returns the existing entry when already present.</summary>
    public NetworkDraft AddExistingNetwork(string name, DraftSwitchType type, string adapterName = "")
    {
        var existing = FindNetwork(name);
        if (existing is not null) return existing;

        var network = new NetworkDraft
        {
            Name = name,
            IsExisting = true,
            SwitchType = type,
            AdapterName = adapterName,
        };
        Networks.Add(network);
        UseSwitches(Switches);
        return network;
    }

    /// <summary>Renames a network and repoints every NIC that used the old name.</summary>
    public void RenameNetwork(NetworkDraft network, string newName)
    {
        var old = network.Name;
        network.Name = newName;
        foreach (var nic in Machines.SelectMany(m => m.Nics).Where(n => n.Network.Equals(old, StringComparison.OrdinalIgnoreCase)))
            nic.Network = newName;
    }

    public void RemoveNetwork(NetworkDraft network)
    {
        Networks.Remove(network);
        foreach (var nic in Machines.SelectMany(m => m.Nics).Where(n => n.Network.Equals(network.Name, StringComparison.OrdinalIgnoreCase)))
        {
            nic.Network = "";
            nic.Ipv4 = "";
            nic.Addressing = NicAddressing.Auto;
        }
    }

    /// <summary>
    /// Adds a machine. A machine added to a lab with exactly one network joins it, so the
    /// common single-network lab needs no extra gesture.
    /// </summary>
    public MachineDraft AddMachine(string os, string? roleName = null, IEnumerable<string>? reservedNames = null)
    {
        var machine = new MachineDraft { Os = os };
        var (cpu, mem) = RoleDefaults.Sizing(roleName is null ? [] : [roleName]);
        machine.Processors = cpu;
        machine.MemoryMb = mem;
        machine.MinMemoryMb = Math.Min(512, mem);
        machine.MaxMemoryMb = mem * 2;
        machine.Name = DraftNaming.NextMachineName(this, roleName, reservedNames, DraftPlatform.IsClient(os));

        if (roleName is not null) machine.Roles.Add(new RoleDraft { Name = roleName });
        if (Networks.Count == 1) machine.Nics.Add(Connect(new NicDraft(), Networks[0].Name));

        Machines.Add(machine);
        return machine;
    }

    /// <summary>Gives the machine a role. Returns false when it already has it. Raises sizing to the role's needs.</summary>
    public bool AddRole(MachineDraft machine, string roleName)
    {
        if (machine.HasRole(roleName)) return false;

        machine.Roles.Add(new RoleDraft { Name = roleName });

        var (cpu, mem) = RoleDefaults.Sizing(machine.Roles.Select(r => r.Name));
        machine.Processors = Math.Max(machine.Processors, cpu);
        if (mem > machine.MemoryMb)
        {
            machine.MemoryMb = mem;
            machine.MaxMemoryMb = Math.Max(machine.MaxMemoryMb, mem * 2);
        }

        return true;
    }

    public void RemoveRole(MachineDraft machine, string roleName) =>
        machine.Roles.RemoveAll(r => r.Name.Equals(roleName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Puts a machine on a network. An unattached NIC is used first; a machine with exactly
    /// one NIC is moved; a machine with several gets one more. Returns the NIC.
    /// </summary>
    public NicDraft AttachToNetwork(MachineDraft machine, string networkName)
    {
        var already = machine.Nics.FirstOrDefault(n => n.Network.Equals(networkName, StringComparison.OrdinalIgnoreCase));
        if (already is not null) return already;

        var target = machine.Nics.FirstOrDefault(n => n.Network.Length == 0)
            ?? (machine.Nics.Count == 1 ? machine.Nics[0] : null);

        if (target is null)
        {
            target = new NicDraft();
            machine.Nics.Add(target);
        }

        return Connect(target, networkName);
    }

    /// <summary>Puts an adapter on a network. An address that belongs to another network is of no use there.</summary>
    /// <param name="network">The name of a network of the lab, or empty.</param>
    public NicDraft Connect(NicDraft nic, string network)
    {
        nic.Network = network;
        nic.Addressing = FindNetwork(network) is { SwitchType: DraftSwitchType.External } || FindSwitch(network) is { GivesAddresses: true } ? NicAddressing.Dhcp : NicAddressing.Auto;
        (nic.Ipv4, nic.Gateway) = ("", "");
        return nic;
    }

    public void DetachFromNetwork(MachineDraft machine, string networkName) =>
        machine.Nics.RemoveAll(n => n.Network.Equals(networkName, StringComparison.OrdinalIgnoreCase));

    public void RemoveMachines(IEnumerable<MachineDraft> machines)
    {
        var doomed = machines.ToHashSet();
        Machines.RemoveAll(doomed.Contains);
    }

    /// <summary>
    /// Stamps copies of a machine with fresh names. Static addresses are not copied
    /// (they would collide) and a copied root or child domain controller becomes an
    /// additional domain controller, since a forest has exactly one root.
    /// </summary>
    public IReadOnlyList<MachineDraft> Duplicate(MachineDraft source, int copies, IEnumerable<string>? reservedNames = null)
    {
        var made = new List<MachineDraft>();
        var reserved = reservedNames?.ToList() ?? [];

        for (var i = 0; i < copies; i++)
        {
            var copy = new MachineDraft
            {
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
                X = source.X + 24 * (i + 1),
                Y = source.Y + 24 * (i + 1),
            };

            foreach (var role in source.Roles)
            {
                var name = role.Name is "RootDC" or "FirstChildDC" ? "DC" : role.Name;
                if (copy.HasRole(name)) continue;

                copy.Roles.Add(new RoleDraft
                {
                    Name = name,
                    Properties = role.Name == name
                        ? new Dictionary<string, string>(role.Properties, StringComparer.Ordinal)
                        : new Dictionary<string, string>(StringComparer.Ordinal),
                });
            }

            foreach (var nic in source.Nics)
            {
                copy.Nics.Add(new NicDraft
                {
                    Network = nic.Network,
                    Addressing = nic.Addressing == NicAddressing.Static ? NicAddressing.Auto : nic.Addressing,
                    Gateway = nic.Gateway,
                    Dns = nic.Dns,
                });
            }

            copy.Name = DraftNaming.NextMachineName(this, copy.Roles.FirstOrDefault()?.Name, reserved, DraftPlatform.IsClient(copy.Os));
            Machines.Add(copy);
            made.Add(copy);
        }

        return made;
    }

    private string NextNetworkName()
    {
        for (var i = 1; ; i++)
        {
            var candidate = Azure is not null ? $"subnet{i}" : i == 1 ? "LabNet" : $"LabNet{i}";
            if (FindNetwork(candidate) is null) return candidate;
        }
    }

    /// <summary>
    /// Free addresses for a network, or an empty text when there are none. In Azure they are a part of the virtual
    /// network: a /24, or a quarter of a small one.
    /// </summary>
    private string NextAddressSpace()
    {
        var used = Networks.Select(n => Ipv4Prefix.TryParse(n.AddressSpace, out var range) ? range : (Ipv4Prefix?)null).OfType<Ipv4Prefix>();
        if (Azure is null) return (Addresses ?? new AddressPlan([])).FindFreeOnHost(24, withNat: false, also: used)?.ToString() ?? "";

        return Ipv4Prefix.TryParse(Azure.AddressSpace, out var space) ? Ipv4Space.FindFree(Math.Clamp(space.Length + 2, 24, 29), space, used)?.ToString() ?? "" : "";
    }
}
