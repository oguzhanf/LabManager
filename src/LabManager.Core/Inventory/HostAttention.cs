using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Inventory;

public enum AttentionLevel
{
    /// <summary>Nothing is wrong. Something could be tidied up.</summary>
    Hint,

    /// <summary>Works, but not as it should.</summary>
    Warning,

    /// <summary>Does not work.</summary>
    Problem,
}

/// <summary>Something the user should know about without looking for it. Home lists these first.</summary>
/// <param name="ActionText">The button: "Open lab".</param>
/// <param name="PageTag">The page where it can be dealt with.</param>
/// <param name="PageParameter">What to pass to that page.</param>
public sealed record AttentionItem(
    AttentionLevel Level, string Title, string Message, string ActionText, string PageTag, object? PageParameter = null);

/// <summary>Finds what needs attention among the labs and machines of this host. Pure.</summary>
public static class HostAttention
{
    /// <summary>With more machines than this in the same situation, one entry names them all.</summary>
    private const int MostSeparate = 3;

    public static IReadOnlyList<AttentionItem> Find(HostOverview overview)
    {
        var found = new List<AttentionItem>();

        foreach (var lab in overview.Labs)
        {
            AttentionItem? item = lab.Health switch
            {
                LabHealth.Unreadable => new(AttentionLevel.Problem, $"{lab.Name} cannot be read", lab.HealthDetail, "Open lab", "LabDetail", lab.Name),
                LabHealth.PartiallyDeployed => new(AttentionLevel.Warning, $"{lab.Name} is partly deployed", Missing(lab), "Open lab", "LabDetail", lab.Name),
                LabHealth.NoMachinesDefined => new(AttentionLevel.Warning, $"{lab.Name} has no machines", lab.HealthDetail, "Open lab", "LabDetail", lab.Name),
                _ => null,
            };
            if (item is not null) found.Add(item);
        }

        // One entry for all of them: when others can change the folder of the labs, it is every lab.
        var unused = overview.Labs.Where(l => l.Health == LabHealth.NotTrusted).Select(l => l.Name).ToList();
        if (unused.Count > 0)
            found.Add(new AttentionItem(AttentionLevel.Warning,
                unused.Count == 1 ? $"{unused[0]} is not used" : $"{unused.Count} labs are not used",
                $"Somebody besides administrators can change {(unused.Count == 1 ? "its definition" : $"the definitions of {string.Join(", ", unused)}")}, and a definition names scripts that run on this computer.",
                "See what helps", "Capabilities", TrustedDefinition.Capability));

        var machines = overview.DistinctMachines;

        found.AddRange(PerMachine(machines.Where(m => m.HasAddressDrift).ToList(),
            m => $"{m.Name} has another address than planned",
            m => $"The guest reports {Actual(m)}. Its lab defines {Planned(m)}.",
            count => $"{count} machines have other addresses than planned"));

        found.AddRange(PerMachine(machines.Where(m => m.HostNameCollision).DistinctBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            m => $"More than one machine is called {m.Name}",
            _ => "AutomatedLab finds machines by name, so it may work on the wrong one. Rename one of them.",
            count => $"{count} machine names are used more than once"));

        var leftovers = overview.Labs.Where(l => l.Health is LabHealth.NotDeployed or LabHealth.DuplicateOfAnotherLab && l.Definition.IsHyperVOnly).ToList();
        if (leftovers.Count > 0)
            found.Add(new AttentionItem(AttentionLevel.Hint,
                leftovers.Count == 1 ? $"{leftovers[0].Name} may be a leftover" : $"{leftovers.Count} labs may be leftovers",
                string.Join(" ", leftovers.Select(l => l.Health == LabHealth.NotDeployed
                    ? $"{l.Name} has no machine on this host."
                    : $"{l.Name} is a copy of {l.DuplicateOf[0]}.")),
                "Review", "Cleanup"));

        return found.OrderByDescending(i => i.Level).ToList();
    }

    private static IEnumerable<AttentionItem> PerMachine(
        IReadOnlyList<MachineOverview> machines, Func<MachineOverview, string> title, Func<MachineOverview, string> message,
        Func<int, string> manyTitle) =>
        machines.Count <= MostSeparate
            ? machines.Select(m => new AttentionItem(AttentionLevel.Warning, title(m), message(m), "Open machine", "Machines", m.Name))
            : [new AttentionItem(AttentionLevel.Warning, manyTitle(machines.Count),
                string.Join(", ", machines.Select(m => m.Name)) + ".", "Open machines", "Machines")];

    private static string Missing(LabOverview lab)
    {
        var missing = lab.Machines.Where(m => m.IsMissing).Select(m => m.Name).ToList();
        var place = lab.Definition.IsHyperVOnly ? "on this host" : lab.Definition.IsAzureOnly ? "in Azure" : "there";
        return $"{missing.Count} of {lab.Machines.Count} machines {(missing.Count == 1 ? "is" : "are")} not {place}: {string.Join(", ", missing)}.";
    }

    private static NicAddressComparison Drifted(MachineOverview machine) =>
        AddressDrift.Compare(machine.Definition, machine.Host).First(c => c.HasDrift);

    private static string? Actual(MachineOverview machine) => Drifted(machine).ActualIpv4;

    private static string? Planned(MachineOverview machine) => Drifted(machine).PlannedIpv4;
}
