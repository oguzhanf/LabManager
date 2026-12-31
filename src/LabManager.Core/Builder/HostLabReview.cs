using System.Globalization;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Core.Builder;

/// <summary>
/// What AutomatedLab will do to a lab on this host, as a plan the user reviews before the job starts. AutomatedLab does the
/// work, so no executor applies it.
/// </summary>
public static class HostLabReview
{
    private const string Here = "This host";

    /// <param name="machineFolder">Where the machines go. Empty when that is not known.</param>
    public static ChangePlan Deploy(LabDraft lab, ValidationResult validation, DateTimeOffset now, string machineFolder = "")
    {
        var steps = new List<ChangeStep>
        {
            Step(ChangeAction.Create, new PlanResource("Lab definition", lab.Name, null, Here), "Write the definition of the lab",
                [.. DraftFacts.OfLab(lab), new("System disks", null, $"{lab.OsDiskGb} GB each")], "It is deleted with the lab."),
        };
        foreach (var network in lab.Networks)
        {
            var place = new PlanResource("Virtual switch", network.Name, null, Here);
            if (network.IsExisting) steps.Add(ChangeStep.Unchanged($"switch:{network.Name}", place,
                $"Use the virtual switch '{network.Name}' as it is{(network.AddressSpace.Length > 0 ? $", with the addresses {network.AddressSpace}" : "")}"));
            else steps.Add(Step(ChangeAction.Create, place, $"Create the virtual switch '{network.Name}'",
            [
                new("Type", null, network.SwitchType.ToString()),
                .. network.SwitchType == DraftSwitchType.External ? [new PropertyChange("Physical adapter", null, LabScriptGenerator.AdapterOf(network))] : Array.Empty<PropertyChange>(),
                .. network.AddressSpace.Length > 0 ? [new PropertyChange("Addresses", null, network.AddressSpace)] : Array.Empty<PropertyChange>(),
            ], "It is deleted with the lab."));
        }

        steps.AddRange(LabScriptGenerator.ResolveAddresses(lab).Select(m => Create(m, lab, lab.Machines)));
        AddRoles(steps, lab, lab.Machines, lab.Media);

        return ToPlan(lab.Name, $"Deploy '{lab.Name}' to this host",
            $"AutomatedLab creates the machines from the ISO files{(machineFolder.Length > 0 ? $" in '{machineFolder}'" : "")}, joins them to their domain and installs the roles. That takes from ten minutes to some hours, and goes on when you close Lab Manager.",
            steps, validation.Warnings, validation.Errors, now);
    }

    /// <param name="undeployed">
    /// Machines the lab defines and this host does not have. AutomatedLab creates every one of them when it adds machines.
    /// </param>
    public static ChangePlan Modify(LabModifyPlan change, IReadOnlyCollection<string> undeployed, DateTimeOffset now)
    {
        var steps = new List<ChangeStep>();
        foreach (var gone in change.Remove)
            steps.Add(gone.HasVm
                ? Step(ChangeAction.Delete, new PlanResource("Virtual machine", gone.Name, null, Here), $"Delete '{gone.Name}' with its disks", [], "Everything on it is lost.", isLoss: true)
                : Step(ChangeAction.Delete, new PlanResource("Lab definition", gone.Name, null, Here), $"Take '{gone.Name}' out of the lab. It has no virtual machine.", [], "Add it again to get a new one."));

        foreach (var resize in change.RunnableResize)
        {
            List<PropertyChange> shown = [];
            if (resize.FromProcessors != resize.ToProcessors) shown.Add(new("Processors", $"{resize.FromProcessors}", $"{resize.ToProcessors}"));
            if (resize.FromMemoryMb != resize.ToMemoryMb) shown.Add(new("Memory", Gb(resize.FromMemoryMb), Gb(resize.ToMemoryMb)));
            steps.Add(Step(ChangeAction.Update, new PlanResource(resize.Disposition == ResizeDisposition.DefinitionOnly ? "Lab definition" : "Virtual machine", resize.Name, null, Here),
                $"Change the size of '{resize.Name}'", shown, "The old size can be set again."));
        }

        steps.AddRange(change.Add.Select(m => Create(m, change.Lab, [.. change.Lab.Machines, .. change.Add])));
        if (change.Add.Count > 0)
            steps.AddRange(undeployed.Where(n => change.Remove.All(r => !r.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).Select(n => Step(
                ChangeAction.Create, new PlanResource("Virtual machine", n, null, Here), $"Create '{n}', which the lab defines and this host does not have", [], "Remove it from the lab to undo it.")));
        AddRoles(steps, change.Lab, change.Add, change.Media);

        var waiting = change.Resize.Where(r => r.IsPending)
            .Select(r => new ValidationIssue(IssueSeverity.Warning, $"'{r.Name}' keeps its size, because it is not off. Stop it and change the size again."));
        return ToPlan(change.LabName, $"Change '{change.LabName}'", "A copy of the lab definition is saved first.", steps, change.Warnings.Concat(waiting), change.Errors, now);
    }

    /// <param name="all">Every machine that the lab has then.</param>
    private static ChangeStep Create(MachineDraft machine, LabDraft lab, IReadOnlyCollection<MachineDraft> all)
    {
        List<PropertyChange> shown =
        [
            new("System", null, DraftFacts.SystemOf(machine)),
            new("Size", null, $"{machine.Processors} processors, {(machine.DynamicMemory ? $"{Gb(machine.MinMemoryMb)} to {Gb(machine.MaxMemoryMb)} of memory, {Gb(machine.MemoryMb)} at the start" : $"{Gb(machine.MemoryMb)} of memory")}"),
        ];
        if (machine.DiskGb > 0) shown.Add(new("Data disk", null, $"{machine.DiskGb} GB"));
        if (machine.DomainName.Length > 0) shown.Add(new("Domain", null, machine.DomainName));
        shown.AddRange(machine.Nics.Where(n => n.Network.Length > 0).Select(n => new PropertyChange("Network", null,
            $"{n.Network}{(n.Addressing switch { NicAddressing.Dhcp => ", address from DHCP", NicAddressing.Static => $", {n.Ipv4}", _ => "" })}{DraftFacts.WayOutOf(machine, n, lab, all)}")));

        return Step(ChangeAction.Create, new PlanResource("Virtual machine", machine.Name, null, Here), $"Create '{machine.Name}'", shown, "It is deleted with the lab.");
    }

    private static void AddRoles(List<ChangeStep> steps, LabDraft lab, IReadOnlyCollection<MachineDraft> machines, IReadOnlyDictionary<string, MediaFile> media)
    {
        var roles = DraftFacts.OfRoles(machines);
        if (roles.Count == 0) return;

        var files = lab.NeededMedia(machines).Where(media.ContainsKey).Select(name => new PropertyChange($"ISO for {RoleDefaults.TitleOf(name)}", null, media[name].Path));
        steps.Add(Step(ChangeAction.Create, new PlanResource("Lab", lab.Name, null, Here), "Install the roles of the machines", [.. roles, .. files], "Remove the machines to undo it."));
    }

    private static ChangeStep Step(ChangeAction action, PlanResource resource, string title, IReadOnlyList<PropertyChange> shown, string note, bool isLoss = false) => new()
    {
        Id = $"{action}:{resource.Kind}:{resource.Name}".ToLowerInvariant(),
        Action = action, Resource = resource, Title = title, Changes = shown, IsDestructive = isLoss, IsReversible = !isLoss, ReversalNote = note,
    };

    private static ChangePlan ToPlan(string lab, string title, string summary, IReadOnlyList<ChangeStep> steps,
        IEnumerable<ValidationIssue> warnings, IEnumerable<ValidationIssue> errors, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), Kind = "automatedlab.host", Areas = [CapabilityArea.Labs], Scope = $"lab:{lab}".ToLowerInvariant(),
        Title = title, Summary = summary, Steps = steps,
        Warnings = [.. warnings.Select(w => w.Message)], Blockers = [.. errors.Select(e => e.Message)],
        ConfirmationName = steps.Any(s => s.IsDestructive) ? lab : null,
        CreatedAt = now,
    };

    private static string Gb(int megabytes) => string.Create(CultureInfo.CurrentCulture, $"{megabytes / 1024.0:0.##} GB");
}
