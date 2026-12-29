using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.Core.Builder;

/// <summary>What happens to an existing machine's new size.</summary>
public enum ResizeDisposition
{
    /// <summary>The VM is off: Hyper-V Set-VM applies the size, and the lab definition is updated.</summary>
    ApplyNow,

    /// <summary>The VM is on (or paused, or saved): Hyper-V refuses a processor or memory change. Nothing is changed until it is off.</summary>
    PendingUntilOff,

    /// <summary>The machine is defined but not deployed: only the lab definition changes.</summary>
    DefinitionOnly,
}

/// <summary>A machine the change deletes. <see cref="HasVm"/> false means only its definition goes.</summary>
public sealed record PlannedRemoval(string Name, bool HasVm);

public sealed record PlannedResize(
    string Name, int FromProcessors, int ToProcessors, int FromMemoryMb, int ToMemoryMb, ResizeDisposition Disposition)
{
    public bool IsPending => Disposition == ResizeDisposition.PendingUntilOff;

    public string Describe()
    {
        var parts = new List<string>();
        if (FromProcessors != ToProcessors) parts.Add($"{FromProcessors} to {ToProcessors} vCPU");
        if (FromMemoryMb != ToMemoryMb) parts.Add($"{FromMemoryMb} MB to {ToMemoryMb} MB memory");

        var text = $"{Name}: {string.Join(", ", parts)}";
        return Disposition switch
        {
            ResizeDisposition.PendingUntilOff => text + " (pending: the VM is not off, so this is not applied now. Turn it off, then apply again)",
            ResizeDisposition.DefinitionOnly => text + " (not deployed: only the lab definition changes)",
            _ => text,
        };
    }
}

/// <summary>What the host and the other labs say about this lab, as plain values.</summary>
public sealed record ModifyContext
{
    /// <summary>True when another lab defines every machine of this one: a copy whose machines belong to the original.</summary>
    public bool IsDuplicateOfAnotherLab { get; init; }

    public IReadOnlyCollection<string> DuplicateOf { get; init; } = [];

    /// <summary>Machines another lab also defines. Deleting one would delete the other lab's VM.</summary>
    public IReadOnlyCollection<string> SharedMachines { get; init; } = [];

    /// <summary>Machines whose name more than one VM on the host carries. Which VM would go is ambiguous.</summary>
    public IReadOnlyCollection<string> CollidingMachines { get; init; } = [];

    /// <summary>True when part of the lab is not on Hyper-V. This plan could not change that part, or see it.</summary>
    public bool HasPartsElsewhere { get; init; }

    /// <summary>Every IPv4 address the lab's guests report, so a new machine never takes one that is in use.</summary>
    public IReadOnlyCollection<string> LiveAddresses { get; init; } = [];

    public static ModifyContext From(LabOverview lab) => new()
    {
        IsDuplicateOfAnotherLab = lab.IsDuplicateOfAnotherLab,
        DuplicateOf = lab.DuplicateOf,
        SharedMachines = lab.Machines.Where(m => m.IsSharedAcrossLabs).Select(m => m.Name).ToList(),
        CollidingMachines = lab.Machines.Where(m => m.HostNameCollision).Select(m => m.Name).ToList(),
        HasPartsElsewhere = !lab.Definition.IsHyperVOnly,
        LiveAddresses = lab.Machines
            .SelectMany(m => m.Host?.GuestIpAddresses ?? [])
            .Where(IpAddressRules.IsUsableIpv4)
            .Distinct()
            .ToList(),
    };
}

/// <summary>The computed difference between a lab and its edited draft.</summary>
public sealed record LabModifyPlan
{
    public required string LabName { get; init; }

    /// <summary>New machines, with every automatic address on an existing network made explicit.</summary>
    public IReadOnlyList<MachineDraft> Add { get; init; } = [];

    public IReadOnlyList<PlannedRemoval> Remove { get; init; } = [];
    public IReadOnlyList<PlannedResize> Resize { get; init; } = [];

    /// <summary>The validator's findings plus the plan's own rules. Errors block applying.</summary>
    public IReadOnlyList<ValidationIssue> Issues { get; init; } = [];

    public ValidationResult? Validation { get; init; }

    public bool HasErrors => Issues.Any(i => i.Severity == IssueSeverity.Error);
    public IEnumerable<ValidationIssue> Errors => Issues.Where(i => i.Severity == IssueSeverity.Error);
    public IEnumerable<ValidationIssue> Warnings => Issues.Where(i => i.Severity == IssueSeverity.Warning);

    /// <summary>Resizes that will actually run. A pending one changes nothing.</summary>
    public IReadOnlyList<PlannedResize> RunnableResize => Resize.Where(r => !r.IsPending).ToList();

    public bool HasChanges => Add.Count > 0 || Remove.Count > 0 || Resize.Count > 0;

    /// <summary>Whether there is anything for the job to do.</summary>
    public bool HasWork => Add.Count > 0 || Remove.Count > 0 || RunnableResize.Count > 0;

    /// <summary>Removing a machine deletes its VM and disks: the user must type the lab name.</summary>
    public bool NeedsTypedConfirmation => Remove.Any(r => r.HasVm);

    public bool CanApply => HasWork && !HasErrors;
}

/// <summary>
/// Compares an edited draft of an existing lab with the draft loaded from its definition
/// and says exactly what would change. All the rules about what a modification may do live
/// here and in <see cref="LabDraftValidator.ValidateModification"/>, so they are tested
/// without a window.
///
/// What a modification can do: add machines to the lab's existing networks, remove
/// machines, and resize existing ones. It cannot rename a machine or change its operating
/// system, domain, roles or network connections, and it cannot add, change or remove a
/// network or a domain. The planner reports each attempt as an error, so the lock does not
/// depend on the interface disabling a field.
/// </summary>
public static class LabModifyPlanner
{
    private static readonly string[] DomainControllerRoles = ["RootDC", "FirstChildDC", "DC"];

    public static LabModifyPlan Plan(LabDraft baseline, LabDraft draft, HostCapacity host, ModifyContext context)
    {
        var issues = new List<ValidationIssue>();
        void Error(string message, string? subject = null) => issues.Add(new(IssueSeverity.Error, message, subject));
        void Warn(string message, string? subject = null) => issues.Add(new(IssueSeverity.Warning, message, subject));

        if (context.IsDuplicateOfAnotherLab)
            Error($"'{baseline.Name}' is a copy of {string.Join(", ", context.DuplicateOf)}: its machines belong to that lab. " +
                  "Modify the original lab instead.", "lab");

        if (context.HasPartsElsewhere)
            Error($"'{baseline.Name}' is not a Hyper-V lab, so it cannot be modified here.", "lab");

        var baselineByName = baseline.Machines.ToDictionary(m => m.ExistingName, StringComparer.OrdinalIgnoreCase);
        var kept = draft.Machines.Where(m => m.IsExisting).ToList();
        var keptNames = new HashSet<string>(kept.Select(m => m.ExistingName), StringComparer.OrdinalIgnoreCase);

        CheckLockedLabParts(baseline, draft, Error);

        // Existing machines: locked fields, resize.
        var resize = new List<PlannedResize>();
        foreach (var machine in kept)
        {
            if (!baselineByName.TryGetValue(machine.ExistingName, out var original))
            {
                Error($"'{machine.Name}' is not a machine of lab '{baseline.Name}'.", machine.Name);
                continue;
            }

            CheckLockedFields(original, machine, Error);

            if (machine.Processors == original.Processors && machine.MemoryMb == original.MemoryMb) continue;

            resize.Add(new PlannedResize(
                original.ExistingName, original.Processors, machine.Processors, original.MemoryMb, machine.MemoryMb,
                !original.IsDeployed ? ResizeDisposition.DefinitionOnly
                : original.HostState == VmState.Off ? ResizeDisposition.ApplyNow
                : ResizeDisposition.PendingUntilOff));

            if (context.SharedMachines.Contains(original.ExistingName, StringComparer.OrdinalIgnoreCase))
                Warn($"'{original.ExistingName}' is also defined by another lab. Resizing it changes the VM that lab uses too.", original.ExistingName);
        }

        // Removals.
        var remove = new List<PlannedRemoval>();
        foreach (var original in baseline.Machines.Where(m => !keptNames.Contains(m.ExistingName)))
        {
            remove.Add(new PlannedRemoval(original.ExistingName, original.IsDeployed));

            if (context.SharedMachines.Contains(original.ExistingName, StringComparer.OrdinalIgnoreCase))
                Error($"'{original.ExistingName}' is also defined by another lab, so deleting it would delete that lab's virtual machine.", original.ExistingName);

            if (context.CollidingMachines.Contains(original.ExistingName, StringComparer.OrdinalIgnoreCase))
                Error($"More than one VM on this host is named '{original.ExistingName}'. Rename one in Hyper-V Manager before removing it, or the wrong one could be deleted.", original.ExistingName);
        }

        CheckDomainsKeepTheirControllers(baseline, draft, remove, Error);

        // Validator, with the resize increase counted as new load.
        var added = draft.Machines.Where(m => !m.IsExisting).ToList();
        var options = new ModifyOptions
        {
            RemovedMachines = remove.Select(r => r.Name).ToList(),
            AdditionalMemoryBytes = resize.Where(r => !r.IsPending && r.ToMemoryMb > r.FromMemoryMb)
                .Sum(r => (long)(r.ToMemoryMb - r.FromMemoryMb) * 1024 * 1024),
            AdditionalProcessors = resize.Where(r => !r.IsPending && r.ToProcessors > r.FromProcessors)
                .Sum(r => r.ToProcessors - r.FromProcessors),
        };

        var validation = LabDraftValidator.ValidateModification(draft, host, options);
        var all = validation.Issues.Concat(issues).ToList();

        // Explicit addresses last: needs the validated networks, and a clone so the draft stays as edited.
        var addClones = added.Select(Clone).ToList();
        AssignAddresses(baseline, draft, addClones, context, all);

        return new LabModifyPlan
        {
            LabName = baseline.Name,
            Add = addClones,
            Remove = remove,
            Resize = resize,
            Issues = all,
            Validation = validation,
        };
    }

    /// <summary>Networks and domains belong to the lab; modify mode leaves them alone.</summary>
    private static void CheckLockedLabParts(LabDraft baseline, LabDraft draft, Action<string, string?> error)
    {
        var baseNets = baseline.Networks.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nets = draft.Networks.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var added in nets.Except(baseNets, StringComparer.OrdinalIgnoreCase))
            error($"Network '{added}' cannot be added to an existing lab here. New machines can join the lab's existing networks.", added);

        foreach (var removed in baseNets.Except(nets, StringComparer.OrdinalIgnoreCase))
            error($"Network '{removed}' belongs to the lab and cannot be removed here.", removed);

        if (!baseline.Domains.OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(draft.Domains.OrderBy(d => d, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            error("The lab's domains cannot be changed here.", "lab");
    }

    private static void CheckLockedFields(MachineDraft original, MachineDraft edited, Action<string, string?> error)
    {
        var name = original.ExistingName;

        if (!edited.Name.Equals(original.ExistingName, StringComparison.Ordinal))
            error($"'{name}' cannot be renamed: its virtual machine already has that name.", name);

        if (!edited.Os.Equals(original.Os, StringComparison.Ordinal))
            error($"'{name}': the operating system of a deployed machine cannot be changed.", name);

        if (!edited.DomainName.Equals(original.DomainName, StringComparison.OrdinalIgnoreCase))
            error($"'{name}': the domain of an existing machine cannot be changed here.", name);

        var originalRoles = original.Roles.Select(r => r.Name).Order(StringComparer.OrdinalIgnoreCase);
        if (!originalRoles.SequenceEqual(edited.Roles.Select(r => r.Name).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            error($"'{name}': the roles of an existing machine cannot be changed here.", name);

        if (!original.Nics.Select(n => n.Network).SequenceEqual(edited.Nics.Select(n => n.Network), StringComparer.OrdinalIgnoreCase))
            error($"'{name}': the network connections of an existing machine cannot be changed here.", name);
    }

    /// <summary>
    /// A domain's controllers may not all be removed while other machines stay in it, and a
    /// root controller may not be removed while a child domain hangs under it.
    /// </summary>
    private static void CheckDomainsKeepTheirControllers(
        LabDraft baseline, LabDraft draft, IReadOnlyList<PlannedRemoval> remove, Action<string, string?> error)
    {
        var removedNames = remove.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (removedNames.Count == 0) return;

        bool IsDc(MachineDraft m) => DomainControllerRoles.Any(m.HasRole);
        var remaining = draft.Machines.ToList();

        foreach (var domain in baseline.Machines.Where(m => IsDc(m) && m.DomainName.Length > 0
                     && removedNames.Contains(m.ExistingName))
                     .Select(m => m.DomainName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var survivingControllers = remaining.Any(m => IsDc(m) && m.DomainName.Equals(domain, StringComparison.OrdinalIgnoreCase));
            var members = remaining.Where(m => !IsDc(m) && m.DomainName.Equals(domain, StringComparison.OrdinalIgnoreCase)).ToList();
            var gone = baseline.Machines
                .Where(m => IsDc(m) && m.DomainName.Equals(domain, StringComparison.OrdinalIgnoreCase) && removedNames.Contains(m.ExistingName))
                .Select(m => m.ExistingName).ToList();

            if (!survivingControllers && members.Count > 0)
                error($"Removing {string.Join(", ", gone)} would leave domain '{domain}' with no domain controller while " +
                      $"{members.Count} machine(s) are still in it: {string.Join(", ", members.Select(m => m.Name))}. " +
                      "Remove those machines too, or keep a domain controller.", gone[0]);

            // A root controller that goes while a child domain is built under it.
            foreach (var root in baseline.Machines.Where(m => m.HasRole("RootDC")
                         && m.DomainName.Equals(domain, StringComparison.OrdinalIgnoreCase) && removedNames.Contains(m.ExistingName)))
            {
                if (remaining.Any(m => m.HasRole("RootDC") && m.DomainName.Equals(domain, StringComparison.OrdinalIgnoreCase))) continue;

                foreach (var child in remaining.Where(m => m.Roles.Any(r => r.Name == "FirstChildDC"
                             && r.Properties.TryGetValue("ParentDomain", out var parent)
                             && parent.Equals(domain, StringComparison.OrdinalIgnoreCase))))
                    error($"Removing the root domain controller {root.ExistingName} would orphan the child domain of {child.Name}.", root.ExistingName);
            }
        }
    }

    // ---- Addresses ----

    /// <summary>
    /// Gives every automatic address of a new machine on a network with an address space an
    /// explicit one, chosen to avoid every address the lab's machines plan or really use.
    /// AutomatedLab's own allocator would normally do this, but it can only avoid addresses it
    /// has recorded as issued, and that record is not always complete in older lab files.
    /// </summary>
    private static void AssignAddresses(
        LabDraft baseline, LabDraft draft, List<MachineDraft> added, ModifyContext context, List<ValidationIssue> issues)
    {
        var used = new HashSet<uint>();

        void Take(string text)
        {
            var slash = text.IndexOf('/');
            if (Cidr.TryParseAddress(slash >= 0 ? text[..slash] : text, out var address)) used.Add(address);
        }

        foreach (var nic in baseline.Machines.Concat(draft.Machines.Where(m => m.IsExisting)).SelectMany(m => m.Nics))
        {
            Take(nic.Ipv4);
            Take(nic.Gateway);
        }

        foreach (var nic in added.SelectMany(m => m.Nics).Where(n => n.Addressing == NicAddressing.Static))
        {
            Take(nic.Ipv4);
            Take(nic.Gateway);
        }

        foreach (var live in context.LiveAddresses) Take(live);

        foreach (var nic in added.SelectMany(m => m.Nics).Where(n => n.Addressing == NicAddressing.Auto))
        {
            var network = draft.FindNetwork(nic.Network);
            if (network is null || network.AddressSpace.Length == 0 || !Cidr.TryParse(network.AddressSpace, out var space)) continue;
            if (space.Prefix > 30) continue;

            // .1 to .3 are left to the host adapter, a router and whatever AutomatedLab reserves.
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

    /// <summary>One line per change, for the confirmation dialog and the job log.</summary>
    public static IReadOnlyList<string> Describe(LabModifyPlan plan)
    {
        var lines = new List<string>();

        foreach (var m in plan.Add)
            lines.Add(FormattableString.Invariant($"Add {m.Name}: {m.Os}, {m.Processors} vCPU, {m.MemoryMb} MB")
                + (m.Roles.Count > 0 ? $", roles {string.Join("/", m.Roles.Select(r => r.Name))}" : ""));

        foreach (var r in plan.Remove)
            lines.Add(r.HasVm
                ? $"Remove {r.Name}: deletes the virtual machine and its disks"
                : $"Remove {r.Name}: not deployed, only its definition is removed");

        foreach (var r in plan.Resize) lines.Add("Resize " + r.Describe());

        return lines;
    }
}
