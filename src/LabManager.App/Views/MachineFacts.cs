using LabManager.App.Design;
using LabManager.Azure.Arm;
using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.App.Views;

/// <summary>What is known about a machine, in words.</summary>
internal static class MachineFacts
{
    /// <summary>"2 vCPU, 4 GB", or "Standard_D2s_v5" in Azure: as it is when the machine is there, otherwise as defined.</summary>
    public static string SizeOf(MachineOverview machine) =>
        machine.Host is { } host ? Size(host.ProcessorCount, host.MemoryStartupBytes)
        : machine.Azure is { Size.Length: > 0 } azure ? azure.Size
        : machine.Definition is { } defined ? DefinedSizeOf(defined)
        : "";

    private static string Size(int processors, long memory) => $"{processors} vCPU, {Format.Bytes(memory)}";

    /// <summary>A lab in Azure can name a size. Otherwise AutomatedLab takes one with these processors and this memory.</summary>
    private static string DefinedSizeOf(LabMachine machine) =>
        machine.AzureProperties.GetValueOrDefault("RoleSize") is { Length: > 0 } size ? size : Size(machine.ProcessorCount, machine.MemoryBytes);

    /// <summary>The virtual switches of a machine here, or its virtual network in Azure with the subnet.</summary>
    private static string NetworksOf(MachineOverview machine)
    {
        if (machine.Platform == LabPlatform.HyperV) return string.Join(", ", machine.SwitchNames);

        return machine.Azure?.SubnetId is { Length: > 0 } subnet ? $"{ArmId.NameOf(ArmId.ParentOf(subnet))}, subnet {ArmId.NameOf(subnet)}"
            : string.Join(", ", machine.Definition!.NetworkAdapters.Select(a => a.SwitchName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
    }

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

        }

        // Without a size in the definition, any size in Azure is as defined.
        var (size, defined) = (SizeOf(machine), machine.Definition is { } planned ? DefinedSizeOf(planned) : "");
        facts.Add(new Fact(machine.IsDeployed ? "Size" : "Defined size", size));
        if (machine.IsDeployed && defined.Length > 0 && defined != size && (machine.Host is not null || machine.Definition!.AzureProperties.ContainsKey("RoleSize")))
            facts.Add(new Fact("Defined size", defined));

        if (NetworksOf(machine) is { Length: > 0 } networks) facts.Add(new Fact("Networks", networks));

        var generation = machine.Host?.Generation ?? machine.Azure?.Generation ?? machine.Definition?.VmGeneration ?? 0;
        if (generation > 0) facts.Add(new Fact("Generation", generation.ToString()));

        if (machine.Azure is { } azure)
        {
            if (azure.PublicAddress is { } address) facts.Add(new Fact("Public address", address, IsCode: true));
            if (azure.Shutdown is { IsEnabled: true } shutdown) facts.Add(new Fact("Stops every day", $"at {shutdown.Time:HH\\:mm}"));
            facts.Add(new Fact("Resource group", $"{azure.ResourceGroup}, {azure.Location}"));
        }

        if (machine.Host is { } live) facts.Add(new Fact("Hyper-V id", live.Id, IsCode: true));

        return facts;
    }

    /// <summary>What is unusual about the machine and what it means.</summary>
    public static IEnumerable<string> NotesOn(MachineOverview machine)
    {
        var distrust = App.Host.FindLab(machine.LabName) is { Health: LabHealth.NotTrusted } lab ? lab.HealthDetail : null;
        if (distrust is not null) yield return distrust;

        if (machine.HostStateUnknown)
            yield return machine.Platform switch
            {
                LabPlatform.HyperV => "Hyper-V could not be asked, so it is not known whether this machine exists on the host.",
                LabPlatform.Azure => "The subscription of this lab has not been read, so it is not known whether this machine exists.",
                _ => "Lab Manager does not know this platform, so it is not known whether this machine exists.",
            };

        if (machine.HostNameCollision)
            yield return "More than one machine on this host has this name. The lab definition is matched to one of them, " +
                         "which may not be the one you mean. Rename one of them.";

        if (machine.IsMissing)
            yield return $"{machine.LabName} defines this machine, but it does not exist {Places.Of(machine.Platform)}."
                + (distrust is null ? " Install what remains of the lab to create it." : "");

        if (machine.Azure?.IsBilledWhileOff == true)
            yield return "It was shut down from inside, so it keeps its hardware and Azure bills it as if it were running. Stop it here to give that back.";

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
    /// <summary>"5 machines, 4 running, 1 not deployed".</summary>
    public static string CountsOf(LabOverview lab)
    {
        if (lab.Machines.Count == 0) return "No machines";

        var missing = lab.Machines.Count(m => m.IsMissing);
        return Format.Count(lab.Machines.Count, "machine") + (
            lab.Machines.All(m => m.HostStateUnknown) ? ", state not known"
            : missing == lab.Machines.Count ? ", none deployed"
            : $", {lab.RunningCount} running" + (missing > 0 ? $", {missing} not deployed" : ""));
    }

    /// <summary>Its virtual switches, and its virtual networks in Azure.</summary>
    public static IReadOnlyList<string> NetworksOf(LabOverview lab) =>
        lab.SwitchNames.Concat(lab.Definition.Networks.Where(n => n.Platform != LabPlatform.HyperV).Select(n => n.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>What is wrong with a lab, and why it has fewer actions than others. Empty when there is nothing to say.</summary>
    public static string ProblemOf(LabOverview lab) =>
        string.Join(" ", new[] { lab.HealthDetail, Places.WhyNotManaged(lab.Definition) }.Where(t => !string.IsNullOrEmpty(t)));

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
        Add("Networks", NetworksOf(lab));
        if (lab.Definition.Azure is { } azure)
        {
            Add("Resource group", [azure.ResourceGroup, azure.Location]);
            Add("Subscription", [azure.SubscriptionName.Length > 0 ? azure.SubscriptionName : azure.SubscriptionId]);
        }
        Add("Definition", [lab.Definition.DirectoryPath], isCode: true);
        Add("Machine files", [lab.Definition.VmPath], isCode: true);
        return facts;
    }
}
