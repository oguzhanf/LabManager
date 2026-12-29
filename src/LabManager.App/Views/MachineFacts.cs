using LabManager.App.Design;
using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.App.Views;

/// <summary>What is known about a machine, in words.</summary>
internal static class MachineFacts
{
    /// <summary>"2 vCPU, 4 GB", from the host when the machine is there, otherwise as defined.</summary>
    public static string SizeOf(MachineOverview machine) =>
        machine.Host is { } host ? Size(host.ProcessorCount, host.MemoryStartupBytes)
        : machine.Definition is { } defined ? Size(defined.ProcessorCount, defined.MemoryBytes)
        : "";

    private static string Size(int processors, long memory) => $"{processors} vCPU, {Format.Bytes(memory)}";

    public static IReadOnlyList<Fact> Of(MachineOverview machine)
    {
        var facts = new List<Fact> { new("Address", machine.DisplayIpAddress ?? "Not known", IsCode: machine.DisplayIpAddress is not null) };

        facts.Add(new Fact("Lab", machine.LabName.Length > 0 ? machine.LabName : "Not part of a lab"));
        if (machine.IsSharedAcrossLabs) facts.Add(new Fact("Also defined in", string.Join(", ", machine.SharedWithLabs)));

        if (machine.Definition is { } definition)
        {
            facts.Add(new Fact("Domain", definition.DomainName.Length > 0 ? definition.DomainName : "Workgroup"));
            if (definition.OperatingSystem?.OperatingSystemName is { Length: > 0 } system) facts.Add(new Fact("Operating system", system));
        }

        if (machine.Host is { } host)
        {
            if (host.GuestOperatingSystem.Length > 0 && host.GuestOperatingSystem != machine.Definition?.OperatingSystem?.OperatingSystemName)
                facts.Add(new Fact("Guest reports", host.GuestOperatingSystem));
            if (host.IsRunning) facts.Add(new Fact("Running for", Format.Duration(host.Uptime)));

            var size = Size(host.ProcessorCount, host.MemoryStartupBytes);
            facts.Add(new Fact("Size", size));
            if (machine.Definition is { } planned && Size(planned.ProcessorCount, planned.MemoryBytes) is var defined && defined != size)
                facts.Add(new Fact("Defined size", defined));
        }
        else
        {
            facts.Add(new Fact("Defined size", SizeOf(machine)));
        }

        if (machine.SwitchNames.Count > 0) facts.Add(new Fact("Networks", string.Join(", ", machine.SwitchNames)));

        var generation = machine.Host?.Generation ?? machine.Definition?.VmGeneration ?? 0;
        if (generation > 0) facts.Add(new Fact("Generation", generation.ToString()));
        if (machine.Host is { } live) facts.Add(new Fact("Hyper-V id", live.Id, IsCode: true));

        return facts;
    }

    /// <summary>What is unusual about the machine and what it means.</summary>
    public static IEnumerable<string> NotesOn(MachineOverview machine)
    {
        if (machine.HostStateUnknown)
            yield return "Hyper-V could not be asked, so it is not known whether this machine exists on the host.";

        if (machine.HostNameCollision)
            yield return "More than one machine on this host has this name. The lab definition is matched to one of them, " +
                         "which may not be the one you mean. Rename one of them.";

        if (machine.IsMissing)
            yield return $"{machine.LabName} defines this machine, but it does not exist on this host. Install what remains of the lab to create it.";

        if (machine.IsUnmanaged)
            yield return "AutomatedLab does not manage this machine.";

        foreach (var nic in AddressDrift.Compare(machine.Definition, machine.Host).Where(n => n.HasDrift))
            yield return $"The guest reports {nic.ActualIpv4}, but the lab defines {nic.PlannedIpv4}.";
    }

    /// <summary>
    /// The installation account and the product key. They are in the lab definition in plain text, so they are
    /// shown only when the user asks for them.
    /// </summary>
    public static IReadOnlyList<Fact> SecretsOf(MachineOverview machine) => machine.Definition is not { } definition ? [] :
    [
        .. new Fact[]
        {
            new("Installation user", definition.InstallationUserName, IsCode: true),
            new("Password", definition.InstallationPassword, IsCode: true),
            new("Product key", definition.ProductKey, IsCode: true),
        }.Where(f => f.Value.Length > 0),
    ];
}

/// <summary>What is known about a lab, in words.</summary>
internal static class LabFacts
{
    /// <summary>"5 machines, 4 running, 1 not on this host".</summary>
    public static string CountsOf(LabOverview lab)
    {
        if (lab.Machines.Count == 0) return "No machines";

        var missing = lab.Machines.Count(m => m.IsMissing);
        return Format.Count(lab.Machines.Count, "machine") + (
            lab.Machines.All(m => m.HostStateUnknown) ? ", state not known"
            : missing == lab.Machines.Count ? ", none on this host"
            : $", {lab.RunningCount} running" + (missing > 0 ? $", {missing} not on this host" : ""));
    }

    public static IReadOnlyList<Fact> Of(LabOverview lab)
    {
        var facts = new List<Fact> { new("Machines", CountsOf(lab)) };

        void Add(string label, IEnumerable<string> values, bool isCode = false)
        {
            var text = string.Join(", ", values.Where(v => v.Length > 0));
            if (text.Length > 0) facts.Add(new Fact(label, text, isCode));
        }

        Add("Copy of", lab.DuplicateOf);
        Add("Domains", lab.Definition.DomainNames);
        Add("Networks", lab.SwitchNames);
        Add("Definition", [lab.Definition.DirectoryPath], isCode: true);
        Add("Machine files", [lab.Definition.VmPath], isCode: true);
        return facts;
    }
}
