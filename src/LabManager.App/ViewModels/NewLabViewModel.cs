using LabManager.App.Services;
using LabManager.Core.Builder;
using LabManager.Core.Models;
using LabManager.Core.Roles;

namespace LabManager.App.ViewModels;

/// <summary>One operating system the palette offers, drawn from the ISO catalogue.</summary>
public sealed record OsChoice(OperatingSystemEntry Entry, bool NameIsAmbiguous)
{
    public string Name => Entry.OperatingSystemName;

    public string Detail => $"{Entry.Version} {Entry.Architecture}  {System.IO.Path.GetFileName(Entry.IsoPath)}".Trim();

    public bool IsClient => Name.Contains("Windows 1", StringComparison.OrdinalIgnoreCase)
                            && !Name.Contains("Server", StringComparison.OrdinalIgnoreCase);
}

/// <summary>An existing host switch the palette offers.</summary>
public sealed record SwitchChoice(string Name, DraftSwitchType Type, string AdapterName)
{
    public string Display => $"{Name} ({Type})";
}

/// <summary>
/// The state behind the lab builder: the draft, what the host has, and the checks and
/// script derived from them. Holds no UI types, so the page only draws and routes events.
/// </summary>
public sealed class NewLabViewModel
{
    public LabDraft Draft { get; private set; } = new();

    /// <summary>Replaces the draft, for example with one the assistant proposed. The password stays empty.</summary>
    public void LoadDraft(LabDraft draft)
    {
        Draft = draft;
        Password = "";
    }

    /// <summary>The lab as it is now, when modifying an existing lab. Null for a new lab.</summary>
    public LabDraft? Baseline { get; private set; }

    public bool IsModify => Baseline is not null;

    private ModifyContext? _modifyContext;

    /// <summary>The change plan, recomputed on every edit. Null for a new lab.</summary>
    public LabModifyPlan? Plan { get; private set; }

    /// <summary>
    /// Starts modifying an existing lab: the draft is the lab's definition, every machine in it
    /// marked as existing, and the baseline is a second copy the plan compares against.
    /// </summary>
    public void LoadModification(Core.Inventory.LabOverview lab)
    {
        Baseline = LabDraftFromDefinition.Create(lab);
        Draft = LabDraftFromDefinition.Create(lab);
        _modifyContext = ModifyContext.From(lab);
        Password = "";
    }

    /// <summary>Throws the edits away and starts again from the lab's definition.</summary>
    public void ResetModification(Core.Inventory.LabOverview lab) => LoadModification(lab);

    /// <summary>The problems to show: the plan's when modifying, otherwise the validator's.</summary>
    public IReadOnlyList<ValidationIssue> Issues => Plan?.Issues ?? Validation.Issues;

    public bool CanSubmit => Plan is { } plan ? plan.CanApply : Validation.CanDeploy;

    /// <summary>Never copied into the draft or the script. Handed to the deploy job only.</summary>
    public string Password { get; set; } = "";

    public IReadOnlyList<OsChoice> OperatingSystems { get; private set; } = [];
    public IReadOnlyList<SwitchChoice> HostSwitches { get; private set; } = [];

    public HostCapacity Host { get; private set; } = new();

    public ValidationResult Validation { get; private set; } = new([], 0, 0, 0);
    public string ScriptPreview { get; private set; } = "";

    /// <summary>Names the host already uses, so generated names avoid them.</summary>
    public IReadOnlyCollection<string> ReservedNames => Host.ExistingVmNames;

    public static string RoleCountText =>
        $"{RoleCatalog.Assignable.Count} assignable roles " +
        $"({RoleCatalog.All.Count} in AutomatedLab's enum, {RoleCatalog.Composites.Count} of them composite masks that are not offered)";

    public void SetOperatingSystems(IEnumerable<OperatingSystemEntry> entries)
    {
        var list = entries.ToList();
        var ambiguousNames = list.GroupBy(e => e.OperatingSystemName)
            .Where(g => g.Select(e => e.Version).Distinct().Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        OperatingSystems = list
            .GroupBy(e => (e.OperatingSystemName, e.Version))
            .Select(g => new OsChoice(g.First(), ambiguousNames.Contains(g.Key.OperatingSystemName)))
            .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void SetHost(InventoryResult inventory, LabSourcesInfo? sources)
    {
        var overview = inventory.Overview;

        HostSwitches = overview.Switches.Select(s => new SwitchChoice(
            s.Name,
            s.SwitchType switch
            {
                Core.Models.SwitchType.External => DraftSwitchType.External,
                Core.Models.SwitchType.Private => DraftSwitchType.Private,
                _ => DraftSwitchType.Internal,
            },
            s.SwitchType == Core.Models.SwitchType.External ? HostFacts.AdapterNameFor(s.NetAdapterDescription) : ""))
            .ToList();

        var vmNames = overview.Labs.SelectMany(l => l.Machines).Select(m => m.Name)
            .Concat(overview.UnmanagedMachines.Select(m => m.Name))
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();


        Host = new HostCapacity
        {
            TotalMemoryBytes = overview.Host?.TotalMemoryBytes > 0 ? overview.Host.TotalMemoryBytes : null,
            // The Hyper-V host report is the source; HostFacts is the fallback when it is missing.
            AvailableMemoryBytes = overview.Host is { AvailableMemoryBytes: > 0 } hostInfo
                ? hostInfo.AvailableMemoryBytes
                : HostFacts.AvailableMemoryBytes(),
            LogicalProcessors = overview.Host?.LogicalProcessorCount > 0 ? overview.Host.LogicalProcessorCount : null,
            FreeBytesByVolume = overview.Host is { Volumes.Count: > 0 } volumeHost
                ? volumeHost.Volumes.ToDictionary(v => v.Name, v => v.FreeBytes, StringComparer.OrdinalIgnoreCase)
                : HostFacts.FreeBytesByVolume(),
            DefaultVmPath = overview.Host?.VirtualMachinePath ?? "",
            ExistingVmNames = vmNames,
            ExistingLabNames = overview.Labs.Select(l => l.Name).ToList(),
            ExistingSwitchNames = HostSwitches.Select(s => s.Name).ToList(),
            OperatingSystems = OperatingSystems.Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            LabSourcesMedia = sources?.Isos.Select(i => new MediaFile(i.Path, i.SizeBytes)).ToList(),
        };
    }

    /// <summary>Re-runs validation and regenerates the preview. Call after every edit.</summary>
    public void Recompute()
    {
        if (Host.LabSourcesMedia is { } media) Draft.ChooseMedia(media);

        if (Baseline is not null && _modifyContext is not null)
        {
            Plan = LabModifyPlanner.Plan(Baseline, Draft, Host, _modifyContext);
            Validation = Plan.Validation ?? new([], Draft.Machines.Count, 0, 0);

            var lines = LabModifyPlanner.Describe(Plan);
            try
            {
                ScriptPreview = Plan.Add.Count > 0
                    ? LabScriptGenerator.GenerateAdd(Plan.Add, Plan.Lab, Plan.Media)
                    : lines.Count > 0 ? string.Join(Environment.NewLine, lines) : "No changes yet. Add or remove a machine, or change a machine's processors or memory.";
            }
            catch (ArgumentException ex)
            {
                ScriptPreview = $"The script cannot be generated yet: {ex.Message}";
            }

            return;
        }

        Validation = LabDraftValidator.Validate(Draft, Host, Password);

        try
        {
            ScriptPreview = Draft.Machines.Count == 0
                ? "Drag an operating system onto the canvas to start. The script appears here."
                : LabScriptGenerator.GeneratePreview(Draft);
        }
        catch (ArgumentException ex)
        {
            ScriptPreview = $"The script cannot be generated yet: {ex.Message}";
        }
    }

    // ---- Palette actions ----

    public MachineDraft AddMachine(OsChoice os, string? role = null, string? networkName = null)
    {
        var machine = Draft.AddMachine(os.Name, role, ReservedNames);
        machine.OsVersion = os.NameIsAmbiguous ? os.Entry.Version : "";

        if (networkName is not null) Draft.AttachToNetwork(machine, networkName);
        if (machine.Roles.Any(r => IsDomainControllerRole(r.Name))) EnsureDomain(machine);
        else if (machine.DomainName.Length == 0 && role is null && Draft.Domains.Count > 0 && !os.IsClient)
            machine.DomainName = Draft.Domains[0];

        return machine;
    }

    public MachineDraft AddFromTemplate(MachineTemplate template, string? networkName = null)
    {
        var os = (template.IsClient
                ? OperatingSystems.FirstOrDefault(o => o.IsClient)
                : OperatingSystems.FirstOrDefault(o => o.Name.Contains("Server", StringComparison.OrdinalIgnoreCase)
                    && o.Name.Contains("Desktop", StringComparison.OrdinalIgnoreCase)))
            ?? OperatingSystems.FirstOrDefault(o => o.Name.Contains("Server", StringComparison.OrdinalIgnoreCase))
            ?? OperatingSystems.FirstOrDefault()
            ?? throw new InvalidOperationException("No operating system is available. The ISO catalogue is empty.");

        return AddMachine(os, template.Role, networkName);
    }

    /// <summary>Adds a server for a role, with the operating system the servers of the lab have if there is an ISO for it.</summary>
    public MachineDraft AddServer(string role, IReadOnlyList<string> networks)
    {
        var inUse = Draft.Machines.Select(m => m.Os).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var machine = OperatingSystems.FirstOrDefault(o => !o.IsClient && inUse.Contains(o.Name)) is { } os
            ? AddMachine(os, role, networks.FirstOrDefault())
            : AddFromTemplate(new MachineTemplate("", "", "", role, false), networks.FirstOrDefault());

        machine.Nics.AddRange(networks.Skip(1).Select(n => new NicDraft { Network = n }));
        return machine;
    }

    public bool AddRole(MachineDraft machine, string role)
    {
        var added = Draft.AddRole(machine, role);
        if (added && IsDomainControllerRole(role)) EnsureDomain(machine);
        return added;
    }

    public NetworkDraft AddHostSwitch(SwitchChoice choice) =>
        Draft.AddExistingNetwork(choice.Name, choice.Type, choice.AdapterName);

    private static bool IsDomainControllerRole(string role) => role is "RootDC" or "FirstChildDC" or "DC";

    /// <summary>A domain controller needs a domain; the lab gets one the first time it is needed.</summary>
    private void EnsureDomain(MachineDraft machine)
    {
        if (machine.DomainName.Length > 0) return;

        if (Draft.Domains.Count == 0)
        {
            var stem = new string(Draft.Name.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
            Draft.Domains.Add($"{(stem.Length > 0 ? stem : "lab")}.local");
        }

        machine.DomainName = Draft.Domains[0];
    }
}
