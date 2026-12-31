using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.Core.Builder;

/// <summary>What happens to an existing machine's new size.</summary>
public enum ResizeDisposition
{
    /// <summary>
    /// The size is applied, and the lab definition is updated. A machine on this host is off. One in Azure can be on:
    /// it is stopped for the change and started again.
    /// </summary>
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
    /// <summary>For a machine in Azure: its size now and the new one. They decide processors and memory.</summary>
    public string FromAzureSize { get; init; } = "";
    public string ToAzureSize { get; init; } = "";

    public bool IsPending => Disposition == ResizeDisposition.PendingUntilOff;

    public string Describe()
    {
        var parts = new List<string>();
        if (ToAzureSize.Length > 0) parts.Add(FromAzureSize.Length > 0 ? $"{FromAzureSize} to {ToAzureSize}" : ToAzureSize);
        else if (FromProcessors != ToProcessors) parts.Add($"{FromProcessors} to {ToProcessors} vCPU");
        if (ToAzureSize.Length == 0 && FromMemoryMb != ToMemoryMb) parts.Add($"{FromMemoryMb} MB to {ToMemoryMb} MB memory");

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

    /// <summary>True when the lab is neither on this host alone nor in Azure alone. This plan could not change every part, or see it.</summary>
    public bool HasPartsElsewhere { get; init; }

    /// <summary>
    /// True when nobody knows which machines exist: Hyper-V or Azure did not answer. A machine that is there would
    /// then look as if only its definition had to change.
    /// </summary>
    public bool IsStateUnknown { get; init; }

    /// <summary>Every IPv4 address the lab's guests report, so a new machine never takes one that is in use.</summary>
    public IReadOnlyCollection<string> LiveAddresses { get; init; } = [];

    public static ModifyContext From(LabOverview lab) => new()
    {
        IsDuplicateOfAnotherLab = lab.IsDuplicateOfAnotherLab,
        DuplicateOf = lab.DuplicateOf,
        SharedMachines = lab.Machines.Where(m => m.IsSharedAcrossLabs).Select(m => m.Name).ToList(),
        CollidingMachines = lab.Machines.Where(m => m.HostNameCollision).Select(m => m.Name).ToList(),
        HasPartsElsewhere = !lab.Definition.IsHyperVOnly && !lab.Definition.IsAzureOnly,
        IsStateUnknown = lab.Health == LabHealth.Unknown,
        LiveAddresses = lab.Machines
            .SelectMany(m => m.Host?.GuestIpAddresses ?? (m.Azure?.PrivateAddress is { } address ? [address] : []))
            .Where(IpAddressRules.IsUsableIpv4)
            .Distinct()
            .ToList(),
    };
}

/// <summary>The computed difference between a lab and its edited draft.</summary>
public sealed record LabModifyPlan
{
    public required string LabName { get; init; }

    /// <summary>The lab before the change, with the networks that new machines join.</summary>
    public required LabDraft Lab { get; init; }

    /// <summary>New machines, with every automatic address on an existing network made explicit.</summary>
    public IReadOnlyList<MachineDraft> Add { get; init; } = [];

    /// <summary>The ISOs the new machines' roles are installed from. See <see cref="LabDraft.Media"/>.</summary>
    public IReadOnlyDictionary<string, MediaFile> Media { get; init; } = new Dictionary<string, MediaFile>();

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

    /// <summary>
    /// How the names of roles begin that AutomatedLab sets up on all machines of a lab together. It restarts these machines,
    /// also those that have had the role before.
    /// </summary>
    private static readonly string[] RolesSetUpTogether =
        ["Routing", "HyperV", "FailoverNode", "SQLServer", "SharePoint", "Scom", "Dynamics", "ConfigurationManager", "Tfs20", "AzDevOps", "VisualStudio2015"];

    public static LabModifyPlan Plan(LabDraft baseline, LabDraft draft, HostCapacity host, ModifyContext context)
    {
        var issues = new List<ValidationIssue>();
        void Error(string message, string? subject = null) => issues.Add(new(IssueSeverity.Error, message, subject));
        void Warn(string message, string? subject = null) => issues.Add(new(IssueSeverity.Warning, message, subject));

        if (context.IsDuplicateOfAnotherLab)
            Error($"'{baseline.Name}' is a copy of {string.Join(", ", context.DuplicateOf)}: its machines belong to that lab. " +
                  "Modify the original lab instead.", "lab");

        if (context.HasPartsElsewhere)
            Error($"'{baseline.Name}' has parts that are neither on this host nor in one resource group in Azure, so it cannot be modified here.", "lab");

        if (context.IsStateUnknown)
            Error(baseline.Azure is not null && host.AzureGap is { } gap
                ? $"{gap}, so it is not known which machines of '{baseline.Name}' exist."
                : $"It is not known which machines of '{baseline.Name}' exist. {(baseline.Azure is null ? "Hyper-V did not answer." : "Read Azure again first.")}", "lab");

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

            var inAzure = baseline.Azure is not null;
            if (inAzure ? machine.AzureSize.Equals(original.AzureSize, StringComparison.OrdinalIgnoreCase)
                : machine.Processors == original.Processors && machine.MemoryMb == original.MemoryMb) continue;

            if (inAzure && machine.AzureSize.Length == 0)
            {
                Error($"'{original.ExistingName}' has no size. Choose one.", original.ExistingName);
                continue;
            }

            resize.Add(new PlannedResize(
                original.ExistingName, original.Processors, machine.Processors, original.MemoryMb, machine.MemoryMb,
                !original.IsDeployed ? ResizeDisposition.DefinitionOnly
                : inAzure || original.HostState == VmState.Off ? ResizeDisposition.ApplyNow
                : ResizeDisposition.PendingUntilOff)
            {
                FromAzureSize = inAzure ? original.AzureSize : "", ToAzureSize = inAzure ? machine.AzureSize : "",
            });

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

        var added = draft.Machines.Where(m => !m.IsExisting).ToList();
        foreach (var machine in added)
        {
            var together = RolesSetUpTogether.Where(role => HasRoleLike(machine, role)).ToList();
            var restarted = kept.Where(m => m.IsDeployed && together.Any(role => HasRoleLike(m, role))).Select(m => m.Name).ToList();
            if (restarted.Count > 0)
                Warn($"{machine.Name}: AutomatedLab also restarts {string.Join(", ", restarted)}, because it sets up all machines with the same role together.", machine.Name);
        }

        // Validator, with the resize increase counted as new load.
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

        // Explicit addresses last: needs the validated networks, and works on copies so the draft stays as edited.
        var addClones = DraftAddresses.Assign(draft, added, baseline.Machines.Concat(kept), context.LiveAddresses, all);

        return new LabModifyPlan
        {
            LabName = baseline.Name,
            Lab = baseline,
            Add = addClones,
            Media = draft.Media,
            Remove = remove,
            Resize = resize,
            Issues = all,
            Validation = validation,
        };
    }

    private static bool HasRoleLike(MachineDraft machine, string start) => machine.Roles.Any(r => r.Name.StartsWith(start, StringComparison.OrdinalIgnoreCase));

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

    /// <summary>One line per change, for the confirmation dialog and the job log.</summary>
    public static IReadOnlyList<string> Describe(LabModifyPlan plan)
    {
        var lines = new List<string>();

        foreach (var m in plan.Add)
            lines.Add((m.AzureSize.Length > 0 ? $"Add {m.Name}: {m.Os}, {m.AzureSize}" : FormattableString.Invariant($"Add {m.Name}: {m.Os}, {m.Processors} vCPU, {m.MemoryMb} MB"))
                + (m.Roles.Count > 0 ? $", roles {string.Join("/", m.Roles.Select(r => r.Name))}" : ""));

        foreach (var r in plan.Remove)
            lines.Add(r.HasVm
                ? $"Remove {r.Name}: deletes the virtual machine and its disks"
                : $"Remove {r.Name}: not deployed, only its definition is removed");

        foreach (var r in plan.Resize) lines.Add("Resize " + r.Describe());

        return lines;
    }
}
