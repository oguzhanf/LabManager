using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

public sealed record SwitchSettings
{
    public required string Name { get; init; }
    public required SwitchType Type { get; init; }

    /// <summary>The device behind an external switch, as Windows describes it: "Contoso Gigabit Ethernet Adapter".</summary>
    public string? Device { get; init; }

    /// <summary>The host has an adapter on the switch: always on an internal one, never on a private one.</summary>
    public bool HostHasAccess { get; init; }

    public static SwitchSettings From(HostSwitch hostSwitch, HostNetwork network) => new()
    {
        Name = hostSwitch.Name,
        Type = hostSwitch.Type,
        Device = hostSwitch.Uplinks is [var uplink] ? uplink.Description : null,
        HostHasAccess = network.AdaptersOn(hostSwitch).Any(),
    };
}

/// <summary>Creates, changes or deletes a virtual switch.</summary>
public sealed record SwitchChange : NetworkChange
{
    /// <summary>Null for a switch that does not exist yet. Then its name finds it.</summary>
    public string? SwitchId { get; init; }

    public SwitchSettings? Before { get; init; }
    public SwitchSettings? After { get; init; }

    /// <summary>How many adapters of machines were on the switch when it was planned to be deleted.</summary>
    public int MachineAdapters { get; init; }

    public override HostNetworkParts GetParts() =>
        HostNetworkParts.Switches | HostNetworkParts.Adapters | HostNetworkParts.Routes
        | (After is null ? HostNetworkParts.Machines : HostNetworkParts.None);

    /// <summary>The switch this change is about, as it is now.</summary>
    public HostSwitch? Find(HostNetwork now) => Find(now, SwitchId, (After ?? Before)!.Name);

    /// <summary>By id, or by name for a switch that did not exist when the plan was made.</summary>
    /// <exception cref="PlanOutOfDateException">The name fits several switches, which Hyper-V allows.</exception>
    internal static HostSwitch? Find(HostNetwork now, string? id, string name)
    {
        if (id is not null) return now.FindSwitch(id);

        var found = now.Switches.Where(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();

        return found.Count <= 1
            ? found.FirstOrDefault()
            : throw new PlanOutOfDateException($"This host has {found.Count} switches named '{name}'.");
    }

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(GetParts() & ~HostNetworkParts.Routes);

        if (Find(now) is not { } hostSwitch)
            return After is null ? StepCheck.Applied("The switch is gone.")
                : Before is null ? StepCheck.NotApplied()
                : throw new PlanOutOfDateException($"The switch '{Before.Name}' is gone.");

        var live = SwitchSettings.From(hostSwitch, now);

        if (After is null)
        {
            if (live.Name != Before!.Name || live.Type != Before.Type)
                throw new PlanOutOfDateException($"The switch '{Before.Name}' was changed after the plan was made.");

            if (CountMachineAdapters(now, hostSwitch) > MachineAdapters)
                throw new PlanOutOfDateException($"More machines are connected to '{live.Name}' than when the plan was made.");

            return StepCheck.NotApplied();
        }

        // A new switch comes with everything set. Its adapter on the host follows a moment later.
        if (Before is null && (live.Type != After.Type || !SameDevice(live, After)))
            throw new PlanOutOfDateException($"There is a switch '{After.Name}' already, with other settings.");

        if (Before is not null && !(Fits(live.Name, Before.Name, After.Name) && Fits(live.Type, Before.Type, After.Type)
                && (SameDevice(live, Before) || SameDevice(live, After))))
            throw new PlanOutOfDateException($"The switch '{Before.Name}' was changed after the plan was made.");

        return live.Name == After.Name && live.Type == After.Type && SameDevice(live, After) && live.HostHasAccess == After.HostHasAccess
            ? StepCheck.Applied($"The switch '{After.Name}' is {Describe(After.Type)}.", hostSwitch.Id)
            : StepCheck.NotApplied();
    }

    private static bool Fits<T>(T live, T before, T after) => Equals(live, before) || Equals(live, after);

    private static bool SameDevice(SwitchSettings a, SwitchSettings b) =>
        string.Equals(a.Device ?? "", b.Device ?? "", StringComparison.OrdinalIgnoreCase);

    public static int CountMachineAdapters(HostNetwork now, HostSwitch hostSwitch) =>
        now.Machines.Sum(m => m.NetworkAdapters.Count(a => string.Equals(a.SwitchId, hostSwitch.Id, StringComparison.OrdinalIgnoreCase)));

    private static string Describe(SwitchType type) => type.ToString().ToLowerInvariant();

    public override ChangeStep ToStep()
    {
        var action = ActionFor(Before, After);
        var name = (Before ?? After)!.Name;

        static string? Access(SwitchSettings? s) => s is null ? null : s.HostHasAccess ? "Yes" : "No";

        return new ChangeStep
        {
            Id = $"switch:{name}",
            Action = action,
            Resource = new PlanResource("Virtual switch", name, SwitchId, ThisHost),
            Title = action switch
            {
                ChangeAction.Create => $"Create the {Describe(After!.Type)} switch '{name}'",
                ChangeAction.Delete => $"Delete the switch '{name}'",
                _ => $"Change the switch '{name}'",
            },
            Changes = new PropertyChange[]
            {
                new("Name", Before?.Name, After?.Name),
                new("Type", Before?.Type.ToString(), After?.Type.ToString()),
                new("Physical adapter", Before?.Device, After?.Device),
                new("This host is on the switch", Access(Before), Access(After)),
            }.Where(c => c.Before != c.After).ToList(),
            IsDestructive = action == ChangeAction.Delete,
            // A new switch has a new id, so the machines that were on the old one stay disconnected.
            IsReversible = action != ChangeAction.Delete,
            ReversalNote = action switch
            {
                ChangeAction.Create => "Delete the switch.",
                ChangeAction.Delete => "A new switch with the same name does not reconnect the machines.",
                _ => "Set the switch as it was.",
            },
            ExpectedDuration = TimeSpan.FromSeconds(After?.Type == SwitchType.External ? 30 : 10),
        };
    }

    /// <summary>Not for a deleted switch, and not for an external one that had no adapter: Windows cannot take it away again.</summary>
    public override NetworkChange? Reverse() =>
        After is null || Before is { Type: SwitchType.External, Device: null or "" } ? null : this with { Before = After, After = Before };

    /// <summary>
    /// The switch takes over the adapter that connects this host, or it carries that connection already. A new name
    /// alone changes nothing about the connection.
    /// </summary>
    public override IReadOnlyList<CutOffRisk> FindRisks(HostNetwork now)
    {
        if (now.FindConnection() is not { } connection) return [];
        if (Before is not null && After is not null && Before with { Name = After.Name } == After) return [];

        return string.Equals(After?.Device, connection.Description, StringComparison.OrdinalIgnoreCase)
            || (Find(now) is { } hostSwitch && string.Equals(connection.SwitchId, hostSwitch.Id, StringComparison.OrdinalIgnoreCase))
            ? [LosesConnection]
            : [];
    }
}

/// <summary>An adapter that the host has on a virtual switch.</summary>
public sealed record HostAdapterSettings
{
    /// <summary>Its name in Hyper-V. Windows calls it "vEthernet (name)".</summary>
    public required string Name { get; init; }

    /// <summary>The VLAN of its traffic, or null for none.</summary>
    public int? VlanId { get; init; }
}

/// <summary>Adds an adapter of the host to a switch, changes its VLAN, or deletes it.</summary>
public sealed record HostAdapterChange : NetworkChange
{
    public required string SwitchName { get; init; }

    /// <summary>Null when the same plan creates the switch.</summary>
    public string? SwitchId { get; init; }

    public HostAdapterSettings? Before { get; init; }
    public HostAdapterSettings? After { get; init; }

    private string Name => (After ?? Before ?? throw new InvalidOperationException("The change names no adapter.")).Name;

    public override HostNetworkParts GetParts() => HostNetworkParts.Switches | HostNetworkParts.Adapters | HostNetworkParts.Routes;

    public HostSwitch? FindSwitch(HostNetwork now) => SwitchChange.Find(now, SwitchId, SwitchName);

    public HostInterface? Find(HostNetwork now) =>
        FindSwitch(now) is { } hostSwitch
            ? now.AdaptersOn(hostSwitch).FirstOrDefault(i => string.Equals(i.PortName, Name, StringComparison.OrdinalIgnoreCase))
            : null;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Switches | HostNetworkParts.Adapters);

        if (Find(now) is not { } adapter)
            return After is null ? StepCheck.Applied("The adapter is gone.")
                : Before is null && FindSwitch(now) is not null ? StepCheck.NotApplied()
                : throw new PlanOutOfDateException($"The {(Before is null ? "switch" : "adapter")} '{(Before is null ? SwitchName : Name)}' is gone.");

        if (After is null) return StepCheck.NotApplied();
        if (IsVlan(adapter, After.VlanId)) return StepCheck.Applied(resourceId: adapter.Id);

        // A new adapter has no VLAN until the second half of the change.
        return IsVlan(adapter, Before?.VlanId)
            ? StepCheck.NotApplied()
            : throw new PlanOutOfDateException($"The VLAN of '{adapter.Name}' was changed after the plan was made.");
    }

    private static bool IsVlan(HostInterface adapter, int? vlanId) =>
        vlanId is { } id ? adapter.VlanMode == VlanMode.Access && adapter.VlanId == id : adapter.VlanMode == VlanMode.Untagged;

    public override ChangeStep ToStep()
    {
        var action = ActionFor(Before, After);
        static string? Vlan(HostAdapterSettings? s) => s is null ? null : s.VlanId?.ToString() ?? "None";

        return new ChangeStep
        {
            Id = $"adapter:{SwitchName}/{Name}",
            Action = action,
            Resource = new PlanResource("Adapter of this host", $"vEthernet ({Name})", Location: ThisHost),
            Title = action switch
            {
                ChangeAction.Create => $"Add an adapter '{Name}' of this host to the switch '{SwitchName}'",
                ChangeAction.Delete => $"Delete this host's adapter '{Name}' on the switch '{SwitchName}'",
                _ => $"Change the VLAN of this host's adapter '{Name}'",
            },
            Changes = Vlan(Before) == Vlan(After) ? [] : [new("VLAN", Vlan(Before), Vlan(After))],
            IsDestructive = action == ChangeAction.Delete,
            IsReversible = true,
            ReversalNote = action switch
            {
                ChangeAction.Create => "Delete the adapter.",
                ChangeAction.Delete => "Add it again and set its addresses again.",
                _ => "Set the VLAN as it was.",
            },
            ExpectedDuration = TimeSpan.FromSeconds(10),
        };
    }

    /// <summary>Not for a deleted adapter: its addresses are gone with it.</summary>
    public override NetworkChange? Reverse() => After is null ? null : this with { Before = After, After = Before };

    public override IReadOnlyList<CutOffRisk> FindRisks(HostNetwork now) =>
        Find(now) is { } adapter && now.FindConnection()?.Id == adapter.Id ? [LosesConnection] : [];
}

/// <summary>Turns on an adapter of the host that was turned off.</summary>
public sealed record EnableAdapterChange : NetworkChange
{
    public required InterfaceRef Interface { get; init; }

    public override HostNetworkParts GetParts() => HostNetworkParts.Adapters | HostNetworkParts.Switches | HostNetworkParts.Routes;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Adapters);

        return Interface.Find(now) is not { } adapter ? throw new PlanOutOfDateException($"The adapter '{Interface.Name}' is gone.")
            : adapter.IsEnabled ? StepCheck.Applied($"'{adapter.Name}' is on.")
            : StepCheck.NotApplied();
    }

    public override ChangeStep ToStep() => new()
    {
        Id = $"enable:{Interface.Name}",
        Action = ChangeAction.Update,
        Resource = new PlanResource("Adapter of this host", Interface.Name, Location: ThisHost),
        Title = $"Turn on the adapter '{Interface.Name}'",
        Changes = [new("State", "Off", "On")],
        IsDestructive = false,
        IsReversible = true,
        ReversalNote = "Turn the adapter off in the network settings of Windows.",
        ExpectedDuration = TimeSpan.FromSeconds(10),
    };

    public override NetworkChange? Reverse() => null;

    /// <summary>Not for an adapter that belongs to a switch: it cannot bring a router that competes with the one in use.</summary>
    public override IReadOnlyList<CutOffRisk> FindRisks(HostNetwork now) =>
        Interface.Find(now) is { } adapter && !now.IsInternal(adapter)
        && !now.Switches.Any(s => s.Uplinks.Any(u => string.Equals(u.InterfaceId, adapter.Id, StringComparison.OrdinalIgnoreCase)))
            ? [LosesConnection]
            : [];
}

/// <summary>Starts a Windows service that networks of this host need.</summary>
public sealed record StartServiceChange : NetworkChange
{
    public required string Name { get; init; }

    /// <summary>What the review calls it: "Windows NAT".</summary>
    public required string Title { get; init; }

    public override HostNetworkParts GetParts() => HostNetworkParts.Services;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Services);

        return now.FindService(Name) switch
        {
            { State: HostServiceState.Running } => StepCheck.Applied($"{Title} is running."),
            null or { State: HostServiceState.NotInstalled } => throw new PlanOutOfDateException($"This host has no service '{Name}'."),
            _ => StepCheck.NotApplied(),
        };
    }

    public override ChangeStep ToStep() => new()
    {
        Id = $"service:{Name}",
        Action = ChangeAction.Update,
        Resource = new PlanResource("Windows service", Title, Name, ThisHost),
        Title = $"Start the service {Title}",
        Changes = [new("State", "Stopped", "Running")],
        IsDestructive = false,
        IsReversible = true,
        ReversalNote = "Stop the service.",
        ExpectedDuration = TimeSpan.FromSeconds(10),
    };

    public override NetworkChange? Reverse() => null;
}

/// <summary>Sets the VLAN of a machine's adapter. It changes the machine, so the plan also needs that area.</summary>
public sealed record MachineVlanChange : NetworkChange
{
    public required string MachineId { get; init; }
    public required string MachineName { get; init; }

    /// <summary>The id of the adapter in Hyper-V (<see cref="HostNetworkAdapter.Id"/>).</summary>
    public required string AdapterId { get; init; }

    public required string AdapterName { get; init; }

    /// <summary>The access VLAN, or null for none.</summary>
    public int? Before { get; init; }

    public int? After { get; init; }

    public override HostNetworkParts GetParts() => HostNetworkParts.Machines;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.Machines);

        var adapter = now.Machines
            .FirstOrDefault(m => string.Equals(m.Id, MachineId, StringComparison.OrdinalIgnoreCase))
            ?.NetworkAdapters.FirstOrDefault(a => string.Equals(a.Id, AdapterId, StringComparison.OrdinalIgnoreCase))
            ?? throw new PlanOutOfDateException($"The adapter '{AdapterName}' of '{MachineName}' is gone.");

        static bool Is(HostNetworkAdapter adapter, int? vlanId) =>
            vlanId is { } id ? adapter.VlanMode == VlanMode.Access && adapter.VlanId == id : adapter.VlanMode == VlanMode.Untagged;

        return Is(adapter, After) ? StepCheck.Applied()
            : Is(adapter, Before) ? StepCheck.NotApplied()
            : throw new PlanOutOfDateException($"The VLAN of '{MachineName}' was changed after the plan was made.");
    }

    public override ChangeStep ToStep() => new()
    {
        Id = $"vlan:{MachineName}/{AdapterName}",
        Action = ChangeAction.Update,
        Resource = new PlanResource("Adapter of a machine", $"{MachineName}: {AdapterName}", AdapterId, ThisHost),
        Title = $"Set the VLAN of '{MachineName}'",
        Changes = [new("VLAN", Before?.ToString() ?? "None", After?.ToString() ?? "None")],
        IsDestructive = false,
        IsReversible = true,
        ReversalNote = "Set the VLAN as it was.",
        ExpectedDuration = TimeSpan.FromSeconds(10),
    };

    public override NetworkChange Reverse() => this with { Before = After, After = Before };
}
