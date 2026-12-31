using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Inventory;

/// <summary>
/// A machine as the user sees it: its lab definition, its live Hyper-V state, or
/// both. Either side may be missing, and which side is missing is the interesting
/// part.
/// </summary>
public sealed record MachineOverview
{
    /// <summary>The AutomatedLab definition. Null for a VM AutomatedLab did not create.</summary>
    public LabMachine? Definition { get; init; }

    /// <summary>The live VM. Null when the lab defines a machine that is not on the host.</summary>
    public HostVirtualMachine? Host { get; init; }

    /// <summary>The machine in Azure. Null for a Hyper-V machine, and for one that is not there or was not read.</summary>
    public AzureMachine? Azure { get; init; }

    /// <summary>The lab this machine belongs to. Empty for unmanaged VMs.</summary>
    public string LabName { get; init; } = "";

    /// <summary>
    /// Other labs whose definitions also name this machine.
    ///
    /// AutomatedLab allows an "extension" lab that reuses machines from another —
    /// for example, 'lab1ext' can redefine two of 'lab1's machines. One
    /// physical VM is then described by several labs, so the graph must draw it
    /// once while both labs still list it.
    /// </summary>
    public IReadOnlyList<string> SharedWithLabs { get; init; } = [];

    /// <summary>True when more than one lab definition names this machine.</summary>
    public bool IsSharedAcrossLabs => SharedWithLabs.Count > 0;

    /// <summary>
    /// True when the platform the machine is on has not answered, so "not on the host" cannot be concluded:
    /// Hyper-V could not be queried, or the machine is in Azure and Azure has not been read. Such a machine is
    /// neither deployed nor missing: its state is unknown.
    /// </summary>
    public bool HostStateUnknown { get; init; }

    /// <summary>
    /// True when more than one VM on the host carries this machine's name. Hyper-V
    /// permits that; AutomatedLab matches by name, so which VM a definition means
    /// is ambiguous and the user should know.
    /// </summary>
    public bool HostNameCollision { get; init; }

    /// <summary>Where the machine lives. A VM no lab defines is on this host.</summary>
    public LabPlatform Platform => Definition?.Platform ?? LabPlatform.HyperV;

    /// <summary>What makes the name unique beyond this host, see <see cref="Lab.ScopeOf"/>. Empty for Hyper-V.</summary>
    public string Scope { get; init; } = "";

    /// <summary>
    /// Identifies the physical machine. Uses the Hyper-V id when deployed so the
    /// graph can collapse the same VM claimed by several labs into one node. A
    /// machine that is not on the host is keyed by name and scope: several labs can
    /// define the same absent machine, and it must still be drawn once.
    ///
    /// A machine in Azure has the id of its node on the map, whether Azure was read
    /// or not: "azure:" and the resource id in lower case.
    /// </summary>
    public string IdentityKey => Host?.Id ?? Platform switch
    {
        LabPlatform.HyperV => $"defined:{Definition?.ResourceName ?? Name}",
        LabPlatform.Azure => $"azure:{Scope}/providers/microsoft.compute/virtualmachines/{Definition!.ResourceName}".ToLowerInvariant(),
        _ => $"defined:{Scope}/{Name}",
    };

    public string Name => Definition?.Name ?? Host?.Name ?? "";

    /// <summary>True when AutomatedLab defines this machine.</summary>
    public bool IsLabManaged => Definition is not null;

    /// <summary>True when the machine exists: on the Hyper-V host, or in Azure.</summary>
    public bool IsDeployed => Host is not null || Azure is not null;

    /// <summary>Defined by a lab but absent from the host, or from Azure when it belongs there.</summary>
    public bool IsMissing => IsLabManaged && !IsDeployed && !HostStateUnknown;

    /// <summary>Present on the host but not part of any lab.</summary>
    public bool IsUnmanaged => !IsLabManaged && IsDeployed;

    public VmState State => Host?.State ?? Azure?.State ?? VmState.Unknown;

    public IReadOnlyList<string> RoleNames =>
        Definition?.RoleNames.ToList() ?? [];

    /// <summary>
    /// The address to show. Prefers what the guest actually reports; falls back to
    /// the address AutomatedLab planned so a stopped machine still shows something.
    /// </summary>
    public string? DisplayIpAddress =>
        Host?.PrimaryIpv4Address ?? Azure?.PrivateAddress ?? Definition?.PlannedIpv4Address;

    /// <summary>True when any NIC's live address differs from its planned one (per NIC, see <see cref="AddressDrift"/>).</summary>
    public bool HasAddressDrift => AddressDrift.HasDrift(Definition, Host);

    /// <summary>
    /// Virtual switches this machine is attached to, from whichever source knows. Empty for a machine in Azure:
    /// its networks are not on this host, whatever their names.
    /// </summary>
    public IReadOnlyList<string> SwitchNames
    {
        get
        {
            if (Platform != LabPlatform.HyperV) return [];

            var live = Host?.NetworkAdapters
                .Where(a => a.IsConnected)
                .Select(a => a.SwitchName) ?? [];

            var planned = Definition?.NetworkAdapters
                .Select(a => a.SwitchName)
                .Where(n => n.Length > 0) ?? [];

            return live.Concat(planned).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}

/// <summary>A lab joined to what is actually on the host.</summary>
public sealed record LabOverview
{
    public required Lab Definition { get; init; }
    public required IReadOnlyList<MachineOverview> Machines { get; init; }

    public string Name => Definition.Name;

    public LabHealth Health { get; init; }

    /// <summary>Plain-language explanation of the health state, empty when healthy.</summary>
    public string HealthDetail { get; init; } = "";

    /// <summary>Labs whose definitions cover every machine of this one. See <see cref="IsDuplicateOfAnotherLab"/>.</summary>
    public IReadOnlyList<string> DuplicateOf { get; init; } = [];

    public int DeployedCount => Machines.Count(m => m.IsDeployed);
    public int RunningCount => Machines.Count(m => m.State == VmState.Running);
    public int DefinedCount => Machines.Count(m => m.IsLabManaged);

    public IEnumerable<string> SwitchNames =>
        Machines.SelectMany(m => m.SwitchNames).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when another lab defines every machine this one does, and is the better
    /// candidate for the original (see <see cref="LabInventoryBuilder"/>).
    ///
    /// A lab like this owns nothing of its own — it is a copy, typically a backup
    /// directory left behind. Its machines really do exist on the host, so a naive
    /// check calls it healthy; saying so would be accurate and useless.
    /// </summary>
    public bool IsDuplicateOfAnotherLab => DuplicateOf.Count > 0;
}

/// <summary>Everything on the host: labs, unmanaged VMs and switches.</summary>
public sealed record HostOverview
{
    public IReadOnlyList<LabOverview> Labs { get; init; } = [];

    /// <summary>VMs on the host that belong to no lab.</summary>
    public IReadOnlyList<MachineOverview> UnmanagedMachines { get; init; } = [];

    public IReadOnlyList<HostVirtualSwitch> Switches { get; init; } = [];

    public HyperVHostInfo? Host { get; init; }

    /// <summary>Where new labs put their machines. Null when that is not known.</summary>
    public string? MachineFolder { get; init; }

    /// <summary>
    /// False when Hyper-V could not be queried. Machines then have unknown state
    /// rather than being absent.
    /// </summary>
    public bool HostStateKnown { get; init; } = true;

    public int TotalMachineCount => Labs.Sum(l => l.Machines.Count) + UnmanagedMachines.Count;

    /// <summary>
    /// Every machine, collapsed to one entry per physical VM. A machine claimed by
    /// several labs appears once, which is what the graph draws.
    /// </summary>
    public IReadOnlyList<MachineOverview> DistinctMachines
    {
        get
        {
            // The copy kept for a shared machine decides its primary lab. Prefer a lab
            // that nobody else can change, then one that is not itself a backup copy, then
            // keep lab order (OrderBy is stable), so the choice is deterministic rather
            // than "whichever came first".
            return Labs
                .OrderBy(l => l.Definition.TrustProblem is null ? 0 : 1)
                .ThenBy(l => l.IsDuplicateOfAnotherLab ? 1 : 0)
                .SelectMany(l => l.Machines)
                .Concat(UnmanagedMachines)
                .GroupBy(m => m.IdentityKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }
    }
}

/// <summary>
/// Joins AutomatedLab's on-disk definitions to live Hyper-V state.
///
/// The two sources disagree in ways worth surfacing: a lab can define machines
/// that were never deployed, a deployed VM can be missing from every lab, and the
/// address a guest reports can differ from the one AutomatedLab planned.
/// </summary>
public static class LabInventoryBuilder
{
    /// <summary>
    /// Builds the joined view. Hyper-V machines are matched to VMs by the name
    /// AutomatedLab gives them on the host. A machine on another platform is never
    /// matched: a VM here with the same name is a different machine.
    /// </summary>
    /// <param name="hostStateKnown">
    /// False when Hyper-V could not be queried. <paramref name="hostMachines"/> is then
    /// ignored and every defined machine has unknown state, never "not deployed".
    /// </param>
    /// <param name="azure">What was last read from Azure. Without it, machines there have unknown state.</param>
    public static HostOverview Build(
        IReadOnlyList<Lab> labs,
        IReadOnlyList<HostVirtualMachine> hostMachines,
        IReadOnlyList<HostVirtualSwitch>? switches = null,
        HyperVHostInfo? hostInfo = null,
        bool hostStateKnown = true,
        AzureMachineView? azure = null)
    {
        if (!hostStateKnown) hostMachines = [];

        var azureById = (azure?.Machines ?? []).GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Hyper-V allows several VMs with one name. Keep all of them in a stable
        // order; the first is the one a definition binds to, the rest surface as
        // unmanaged machines and everything involved is flagged.
        var hostByName = hostMachines
            .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(m => m.Id, StringComparer.Ordinal).ToList(),
                StringComparer.OrdinalIgnoreCase);

        // Which labs define each machine. An extension lab legitimately reuses
        // machines from another, so a machine can belong to more than one lab.
        var labsByMachine = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var lab in labs)
        {
            foreach (var machine in lab.Machines)
            {
                var key = MachineKey(lab, machine);
                if (!labsByMachine.TryGetValue(key, out var owners))
                    labsByMachine[key] = owners = [];

                owners.Add(lab.Name);
            }
        }

        var duplicateOf = FindDuplicates(labs);

        var claimedIds = new HashSet<string>(StringComparer.Ordinal);
        var labOverviews = new List<LabOverview>();

        foreach (var lab in labs)
        {
            var machines = lab.Machines.Select(definition =>
            {
                HostVirtualMachine? host = null;
                var collision = false;
                var onThisHost = definition.Platform == LabPlatform.HyperV;

                if (onThisHost && hostByName.TryGetValue(definition.ResourceName, out var candidates))
                {
                    host = candidates[0];
                    collision = candidates.Count > 1;
                    claimedIds.Add(host.Id);
                }

                var shared = labsByMachine[MachineKey(lab, definition)]
                    .Where(n => !string.Equals(n, lab.Name, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var scope = lab.ScopeOf(definition);

                return new MachineOverview
                {
                    Definition = definition,
                    Host = host,
                    Azure = definition.Platform == LabPlatform.Azure
                        ? azureById.GetValueOrDefault($"{scope}/providers/Microsoft.Compute/virtualMachines/{definition.ResourceName}")
                        : null,
                    LabName = lab.Name,
                    SharedWithLabs = shared,
                    Scope = scope,
                    HostStateUnknown = definition.Platform switch
                    {
                        LabPlatform.HyperV => !hostStateKnown,
                        LabPlatform.Azure => !Covers(azure, lab),
                        _ => true,
                    },
                    HostNameCollision = collision,
                };
            }).ToList();

            duplicateOf.TryGetValue(lab.Name, out var duplicates);

            var (health, detail) = AssessHealth(lab, machines, azure, duplicates ?? []);

            labOverviews.Add(new LabOverview
            {
                Definition = lab,
                Machines = machines,
                Health = health,
                HealthDetail = detail,
                DuplicateOf = duplicates ?? [],
            });
        }

        var unmanaged = hostMachines
            .Where(m => !claimedIds.Contains(m.Id))
            .Select(m => new MachineOverview
            {
                Host = m,
                HostNameCollision = hostByName[m.Name].Count > 1,
            })
            .ToList();

        return new HostOverview
        {
            Labs = labOverviews,
            UnmanagedMachines = unmanaged,
            Switches = switches ?? [],
            Host = hostInfo,
            HostStateKnown = hostStateKnown,
        };
    }

    /// <summary>The same for two definitions only when they mean the same machine.</summary>
    private static string MachineKey(Lab lab, LabMachine machine) => $"{lab.ScopeOf(machine)}/{machine.ResourceName}";

    /// <summary>
    /// Finds labs whose machines are all defined by another lab.
    ///
    /// The relation is symmetric for identical copies (lab1 and lab1-backup-1 name
    /// the same machines), so one of them must win as "the original", otherwise both
    /// are called duplicates and the user cannot tell which to keep. A strict superset
    /// always wins; between identical sets the lab that does not look like a backup,
    /// then the shorter name, then the name in ordinal order wins.
    ///
    /// A lab that others can change is never the original of one that they cannot.
    /// </summary>
    private static Dictionary<string, IReadOnlyList<string>> FindDuplicates(IReadOnlyList<Lab> labs)
    {
        var sets = labs
            .Where(l => l.ParseError is null && l.Machines.Count > 0)
            .ToDictionary(
                l => l.Name,
                l => l.Machines.Select(m => MachineKey(l, m)).ToHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);

        var trusted = labs.Where(l => l.TrustProblem is null).Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, mine) in sets)
        {
            var originals = sets
                .Where(other => !string.Equals(other.Key, name, StringComparison.OrdinalIgnoreCase)
                                && mine.IsSubsetOf(other.Value)
                                && (trusted.Contains(other.Key) != trusted.Contains(name)
                                    ? trusted.Contains(other.Key)
                                    : other.Value.Count > mine.Count || PreferredOriginal(other.Key, name)))
                .Select(other => other.Key)
                .OrderBy(n => n, Comparer<string>.Create(CompareOriginals))
                .ToList();

            if (originals.Count > 0) result[name] = originals;
        }

        return result;
    }

    private static bool LooksLikeBackup(string name) =>
        BackupHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] BackupHints = ["backup", "bak", "copy", "old"];

    private static int CompareOriginals(string a, string b)
    {
        var byBackup = LooksLikeBackup(a).CompareTo(LooksLikeBackup(b));
        if (byBackup != 0) return byBackup;

        var byLength = a.Length.CompareTo(b.Length);
        return byLength != 0 ? byLength : string.CompareOrdinal(a, b);
    }

    /// <summary>True when <paramref name="candidate"/> ranks ahead of <paramref name="other"/> as the original.</summary>
    private static bool PreferredOriginal(string candidate, string other) =>
        CompareOriginals(candidate, other) < 0;

    /// <summary>True when the lab's subscription was read, so that a machine that was not found does not exist.</summary>
    private static bool Covers(AzureMachineView? azure, Lab lab) =>
        azure is not null && lab.Azure is { SubscriptionId.Length: > 0 } settings
        && settings.SubscriptionId.Equals(azure.SubscriptionId, StringComparison.OrdinalIgnoreCase);

    private static string WhyNotRead(AzureMachineView? azure, Lab lab)
    {
        if (lab.Azure is not { SubscriptionId.Length: > 0 } settings)
            return "The definition of this lab does not say which Azure subscription it is in, so it is not known which machines exist. " +
                $"Look for a resource group with the tag 'AutomatedLab: {lab.Name}' in the Azure portal before you delete the definition.";

        return azure is null
            ? "This lab is in Azure, which has not been read, so it is not known which machines exist. The Azure page shows what is missing."
            : $"This lab is in the Azure subscription '{(settings.SubscriptionName.Length > 0 ? settings.SubscriptionName : settings.SubscriptionId)}', and another one is selected. " +
              "Choose it on the Azure page to see which machines exist.";
    }

    private static bool UsesOtherPlatform(Lab lab) =>
        lab.Platform == LabPlatform.Other || lab.Machines.Any(m => m.Platform == LabPlatform.Other)
        || lab.Networks.Any(n => n.Platform == LabPlatform.Other);

    private static (LabHealth Health, string Detail) AssessHealth(
        Lab lab, IReadOnlyList<MachineOverview> machines, AzureMachineView? azure,
        IReadOnlyList<string> duplicateOf)
    {
        // Whatever else such a definition says about the lab, nobody has to believe it.
        if (TrustedDefinition.WhyNot(lab) is { } distrust) return (LabHealth.NotTrusted, distrust);

        if (lab.ParseError is not null)
            return (LabHealth.Unreadable, $"The lab definition could not be read: {lab.ParseError}");

        // Before the machine count: an Azure lab without machines can still have networks there.
        if (!lab.IsHyperVOnly)
        {
            if (UsesOtherPlatform(lab))
                return (LabHealth.Unknown, "This lab uses a platform Lab Manager does not manage, so it is not known which machines exist.");

            if (!Covers(azure, lab)) return (LabHealth.Unknown, WhyNotRead(azure, lab));

            if (machines.Count == 0)
                return azure!.ResourceGroups.Contains(lab.Azure!.ResourceGroup, StringComparer.OrdinalIgnoreCase)
                    ? (LabHealth.Healthy, "This lab has networks in Azure and no machines.")
                    : (LabHealth.NotDeployed, $"This lab defines no machines, and its resource group '{lab.Azure.ResourceGroup}' does not exist in Azure.");
        }

        if (machines.Count == 0)
        {
            if (lab.IsAbandonedCreation)
            {
                var created = string.Join(", ", lab.CreatedSwitches.Select(s => s.SwitchName));
                var when = lab.CreatedSwitches.FirstOrDefault()?.CreationTime;
                var suffix = string.IsNullOrWhiteSpace(when) ? "" : $" on {when}";

                return (LabHealth.NoMachinesDefined,
                    $"Lab creation was started{suffix} and created the virtual switch '{created}', " +
                    "but no machines were ever defined. The lab folder can be deleted, " +
                    "and the switch removed on the Networks page if nothing else uses it.");
            }

            return (LabHealth.NoMachinesDefined, "This lab defines no machines.");
        }

        if (machines.Any(m => m.HostStateUnknown))
            return (LabHealth.Unknown,
                "Hyper-V could not be queried, so it is not known which machines exist. " +
                "Nothing is reported as missing until the host answers.");

        if (duplicateOf.Count > 0)
        {
            var originals = string.Join(", ", duplicateOf.Take(3).Select(n => $"'{n}'"));

            return (LabHealth.DuplicateOfAnotherLab,
                $"Every machine is also defined by {originals}; this looks like a backup copy. " +
                "Remove is blocked because it would delete the virtual machines that lab uses. " +
                "Use \"Delete definition only\" to remove just this lab's folder.");
        }

        var deployed = machines.Count(m => m.IsDeployed);
        var place = lab.IsHyperVOnly ? "this host" : machines.All(m => m.Platform == LabPlatform.Azure) ? "Azure" : "this host or Azure";

        if (deployed == 0)
            return (LabHealth.NotDeployed,
                (machines.Count == 1 ? "Its machine is" : $"All {machines.Count} machines are") + $" missing from {place}. " +
                "The lab was removed, or was defined but never installed. " +
                "Install it again, or delete the definition if it is no longer wanted.");

        if (deployed < machines.Count)
        {
            var missing = machines.Where(m => m.IsMissing).Select(m => m.Name).ToList();
            var named = string.Join(", ", missing.Take(5));
            var more = missing.Count > 5 ? $" and {missing.Count - 5} more" : "";

            return (LabHealth.PartiallyDeployed,
                $"{missing.Count} of {machines.Count} machines {(missing.Count == 1 ? "is" : "are")} missing from {place}: {named}{more}. " +
                "Use \"Install remaining\" to create them.");
        }

        return (LabHealth.Healthy, "");
    }
}
