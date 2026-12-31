using LabManager.App.Services;
using LabManager.Azure.Arm;
using LabManager.Azure.Labs;
using LabManager.Azure.Limits;
using LabManager.Core.Builder;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;

namespace LabManager.App.ViewModels;

/// <summary>An operating system to build from: on an ISO of this host, or an image in Azure.</summary>
/// <param name="Version">Only when several systems have this name.</param>
internal sealed record OsChoice(string Name, string Detail, string Version = "")
{
    public bool IsClient => DraftPlatform.IsClient(Name);
}

/// <summary>A virtual switch of this host that a lab can use as it is.</summary>
internal sealed record SwitchChoice(string Name, DraftSwitchType Type, string AdapterName);

/// <summary>
/// What is being built, what is selected, and what this host and Azure have for it. The parts of the builder share one:
/// they change the draft with <see cref="Edit"/> and show it again when <see cref="Changed"/> is raised.
/// </summary>
internal sealed class NewLabViewModel
{
    private static readonly IReadOnlyList<OsChoice> Images = [.. AzureImages.Systems.Select(s => new OsChoice(s, "Azure image"))];

    private readonly HashSet<Guid> _selection = [];

    /// <summary>Machines whose size in Azure the user chose. All others get one that fits.</summary>
    private readonly HashSet<Guid> _ownSizes = [];

    /// <summary>Machines the user named. The names of all others follow the name of the lab.</summary>
    private readonly HashSet<Guid> _ownNames = [];

    private IReadOnlyList<OsChoice> _fromIsos = [];
    private ModifyContext _context = new();

    // ---- What is built ----

    public LabDraft Draft { get; private set; } = new();

    /// <summary>The lab as it is now, when an existing one is changed. Null for a new lab.</summary>
    public LabDraft? Baseline { get; private set; }

    public LabOverview? Lab { get; private set; }

    public bool IsModify => Baseline is not null;

    /// <summary>Whether it is still open which machines of an existing lab there are.</summary>
    public bool IsStateUnknown => _context.IsStateUnknown;

    public bool IsAzure => Draft.Azure is not null;

    /// <summary>What a change adds up to. Null for a new lab.</summary>
    public LabModifyPlan? Plan { get; private set; }

    public ValidationResult Validation { get; private set; } = new([], 0, 0, 0);

    /// <summary>Everything that is wrong, the errors first.</summary>
    public IReadOnlyList<ValidationIssue> Issues { get; private set; } = [];

    /// <summary>
    /// Whether a job makes what is built here, or has made it. The lab appears on this host then, and that it is there is no
    /// problem. Another name makes it another lab.
    /// </summary>
    public bool IsHandedOver { get; set; }

    public bool CanSubmit => !IsHandedOver && !Issues.Any(i => i.Severity == IssueSeverity.Error) && (Plan is { } plan ? plan.CanApply : Validation.CanDeploy);

    /// <summary>Never copied into the draft or the script. It goes to the job only.</summary>
    public string Password { get; set; } = "";

    /// <summary>What the lab costs in Azure. Null on this host, and until the price list has answered.</summary>
    public AzureLabCost? Cost { get; set; }

    // ---- What there is ----

    public IReadOnlyList<OsChoice> OperatingSystems => IsAzure ? Images : _fromIsos;
    public IReadOnlyList<SwitchChoice> HostSwitches { get; private set; } = [];
    public HostCapacity Host { get; private set; } = new();

    /// <summary>Empty until somebody is signed in to Azure.</summary>
    public IReadOnlyList<AzureRegion> Regions { get; private set; } = [];

    /// <summary>What the region of the lab has. Null until Azure has answered.</summary>
    public RegionOffer? Offer { get; private set; }

    public string RegionTitle => Draft.Azure is not { Region.Length: > 0 } azure ? ""
        : Regions.FirstOrDefault(r => ArmId.Same(r.Name, azure.Region))?.Title ?? (azure.RegionTitle.Length > 0 ? azure.RegionTitle : AzureMonitor.TitleOf(azure.Region));

    /// <summary>The networks a new one must stay clear of.</summary>
    public AddressPlan? Addresses { get; private set; }

    /// <summary>The switches of this host with their addresses. Null while nobody has looked.</summary>
    private IReadOnlyList<SwitchFacts>? _switches;

    // ---- Following it ----

    /// <summary>Raised after every change. True when the fields have to be shown again, false while somebody types in one.</summary>
    public event Action<bool>? Changed;

    public event Action? SelectionChanged;

    /// <summary>Changes the draft, or what is known, and checks it again.</summary>
    /// <param name="redraws">False for a field that is being typed in, so that it keeps the focus.</param>
    public void Edit(Action change, bool redraws = true)
    {
        change();
        Recompute();
        Changed?.Invoke(redraws);
    }

    public void Recompute()
    {
        if (Host.LabSourcesMedia is { } media) Draft.ChooseMedia(media);
        FitSizes();

        if (Baseline is not null)
        {
            Plan = LabModifyPlanner.Plan(Baseline, Draft, Host, _context);
            Validation = Plan.Validation ?? new([], Draft.Machines.Count, 0, 0);
        }
        else
        {
            Validation = LabDraftValidator.Validate(Draft, Host, Password);
        }

        Issues = IsHandedOver ? [] : [.. (Plan?.Issues ?? Validation.Issues).Concat(CheckSizes()).OrderByDescending(i => i.Severity)];

        _selection.RemoveWhere(id => Draft.FindMachine(id) is null);
        if (SelectedNetwork is { } name && Draft.FindNetwork(name) is null) SelectedNetwork = null;
    }

    /// <summary>The script that AutomatedLab runs, or why there is none yet.</summary>
    public string DescribeScript()
    {
        try
        {
            return Plan is { } plan
                ? plan.Add.Count > 0 ? LabScriptGenerator.GenerateAdd(plan.Add, plan.Lab, plan.Media)
                    : plan.HasChanges ? string.Join(Environment.NewLine, LabModifyPlanner.Describe(plan)) : "Nothing has changed yet."
                : Draft.Machines.Count == 0 ? "The lab has no machine yet." : LabScriptGenerator.GeneratePreview(Draft, Host.DefaultVmPath);
        }
        catch (ArgumentException ex)
        {
            return $"There is no script yet: {ex.Message}";
        }
    }

    // ---- Beginning ----

    /// <summary>Shows a draft that was made elsewhere, for example by the assistant.</summary>
    public void LoadDraft(LabDraft draft)
    {
        Draft = draft;
        Password = "";
        _ownSizes.UnionWith(draft.Machines.Where(m => m.AzureSize.Length > 0).Select(m => m.Id));
        _ownNames.UnionWith(draft.Machines.Select(m => m.Id));
        if (Addresses is { } addresses) draft.UseAddresses(addresses);
        ShareSwitches();
    }

    /// <summary>Every draft has to know them, because a new machine gets its address and its gateway from there.</summary>
    private void ShareSwitches()
    {
        if (_switches is null) return;
        Draft.UseSwitches(_switches);
        Baseline?.UseSwitches(_switches);
    }

    /// <summary>
    /// Begins to change an existing lab. New machines that are already in the draft stay in it: the lab is read again after a
    /// first part of the change was applied.
    /// </summary>
    /// <param name="keepsAll">Keeps removals and sizes too. For when more is known about the lab and nothing was applied yet.</param>
    public void LoadModification(LabOverview lab, bool keepsAll = false)
    {
        var before = Baseline;
        var selected = SelectedMachines.Where(m => m.IsExisting).Select(m => m.ExistingName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        (Lab, _context) = (lab, ModifyContext.From(lab));
        Baseline = LabDraftFromDefinition.Create(lab);
        Draft = before is null ? LabDraftFromDefinition.Create(lab) : LabDraftFromDefinition.Refresh(lab, Draft, keepsAll ? before : null);
        ShareSwitches();

        // What was selected is the same machine for the user, and another object here.
        _selection.UnionWith(Draft.Machines.Where(m => m.IsExisting && selected.Contains(m.ExistingName)).Select(m => m.Id));
    }

    public void ResetModification()
    {
        if (Lab is null) return;
        Draft = LabDraftFromDefinition.Create(Lab);
        ShareSwitches();
        ClearSelection();
    }

    public void Begin(LabStarter starter)
    {
        if (Draft.Networks.Count == 0) Draft.AddNetwork();
        foreach (var machine in starter.Machines) Add(machine.Role, machine.IsClient, Draft.Networks[0].Name);
    }

    /// <summary>Moves a new lab to Azure or back to this host.</summary>
    /// <param name="region">Where it goes at first. Empty when the user has to choose.</param>
    public void MoveTo(bool azure, string region = "")
    {
        if (azure == IsAzure || IsModify) return;

        Draft.Addresses = Addresses;
        if (azure) DraftPlatform.MoveToAzure(Draft, new AzureDraft { Region = region }, AzureImages.Systems);
        else DraftPlatform.MoveToHost(Draft, [.. _fromIsos.Select(o => o.Name)]);
        _ownSizes.Clear();
        Cost = null;
    }

    // ---- What this host and Azure say ----

    public void SetOperatingSystems(IEnumerable<OperatingSystemEntry> entries)
    {
        var found = new List<OsChoice>();
        foreach (var name in entries.GroupBy(e => e.OperatingSystemName))
        {
            var versions = name.GroupBy(e => e.Version).ToList();
            found.AddRange(versions.Select(v => new OsChoice(name.Key, $"{v.Key} {v.First().Architecture}  {Path.GetFileName(v.First().IsoPath)}".Trim(), versions.Count > 1 ? v.Key : "")));
        }

        _fromIsos = [.. found.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)];
        Host = Host with { OperatingSystems = [.. _fromIsos.Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase)] };
    }

    /// <param name="sources">Null while LabSources was not read.</param>
    public void SetHost(InventoryResult inventory, LabSourcesInfo? sources)
    {
        var overview = inventory.Overview;
        HostSwitches =
        [
            .. overview.Switches.Select(s => new SwitchChoice(
                s.Name,
                TypeOf(s.SwitchType),
                s.SwitchType == SwitchType.External ? HostFacts.AdapterNameFor(s.NetAdapterDescription) : "")),
        ];

        // The report of Hyper-V comes first. HostFacts answers when that is missing.
        var host = overview.Host;
        Host = Host with
        {
            TotalMemoryBytes = host is { TotalMemoryBytes: > 0 } ? host.TotalMemoryBytes : null,
            AvailableMemoryBytes = host is { AvailableMemoryBytes: > 0 } ? host.AvailableMemoryBytes : HostFacts.AvailableMemoryBytes(),
            LogicalProcessors = host is { LogicalProcessorCount: > 0 } ? host.LogicalProcessorCount : null,
            FreeBytesByVolume = host is { Volumes.Count: > 0 } ? host.Volumes.ToDictionary(v => v.Name, v => v.FreeBytes, StringComparer.OrdinalIgnoreCase) : HostFacts.FreeBytesByVolume(),
            DefaultVmPath = sources?.VmPath ?? Host.DefaultVmPath,
            ExistingVmNames = [.. overview.Labs.SelectMany(l => l.Machines).Concat(overview.UnmanagedMachines).Select(m => m.Name).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)],
            ExistingLabNames = [.. overview.Labs.Select(l => l.Name)],
            ExistingSwitchNames = [.. HostSwitches.Select(s => s.Name)],
            LabSourcesMedia = sources?.Isos.Select(i => new MediaFile(i.Path, i.SizeBytes)).ToList() ?? Host.LabSourcesMedia,
        };
    }

    /// <summary>Whether the switches of this host are others by now, or have other addresses.</summary>
    public bool IsNews(NetworkOverview host) => _switches is null || !_switches.SequenceEqual(SwitchFacts.From(host));

    /// <param name="host">The networks of this host.</param>
    /// <param name="addresses">What they and all others use.</param>
    public void SetNetworks(NetworkOverview host, AddressPlan addresses)
    {
        Addresses = addresses;
        var before = _switches;
        _switches = SwitchFacts.From(host);

        // A network of this lab that somebody has made on this host meanwhile is one of its switches now.
        if (before is not null && !IsModify && !IsHandedOver)
            foreach (var made in host.Network.Switches.Where(s => !before.Any(b => b.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase))))
                if (Draft.FindNetwork(made.Name) is { IsExisting: false } network)
                    (network.IsExisting, network.SwitchType, network.AddressSpace) = (true, TypeOf(made.Type), "");

        ShareSwitches();
        if (!IsModify) Draft.UseAddresses(addresses);
    }

    private static DraftSwitchType TypeOf(SwitchType type) => type switch { SwitchType.External => DraftSwitchType.External, SwitchType.Private => DraftSwitchType.Private, _ => DraftSwitchType.Internal };

    /// <param name="gap">Why Azure has not answered, as the beginning of a sentence.</param>
    public void SetAzureGap(string gap) => Host = Host with { AzureGap = gap };

    public void SetAzure(AzureKnowledge known)
    {
        (Regions, Offer) = (known.Regions, known.Offer);
        Host = Host with { ResourceGroups = known.Groups, AzureGap = AzureMonitor.DescribeGap(known.Session) };
        if (Draft.Azure is not { } azure) return;

        // An existing lab stays in its subscription, whichever is selected.
        if (!IsModify) (azure.SubscriptionId, azure.SubscriptionName) = (known.Session.Subscription?.SubscriptionId ?? "", known.Session.Subscription?.DisplayName ?? "");
        azure.RegionTitle = RegionTitle;
    }

    // ---- Selecting ----

    public string? SelectedNetwork { get; private set; }

    public IReadOnlyList<MachineDraft> SelectedMachines => [.. Draft.Machines.Where(IsSelected)];

    public bool IsSelected(MachineDraft machine) => _selection.Contains(machine.Id);

    public void Select(params IEnumerable<MachineDraft> machines) => ChangeSelection([.. machines.Select(m => m.Id)]);

    public void SelectNetwork(string name) => ChangeSelection([], name);

    public void ClearSelection() => ChangeSelection([]);

    public void Toggle(MachineDraft machine) => ChangeSelection(IsSelected(machine) ? [.. _selection.Where(id => id != machine.Id)] : [.. _selection, machine.Id]);

    private void ChangeSelection(IReadOnlyCollection<Guid> machines, string? network = null)
    {
        _selection.Clear();
        _selection.UnionWith(machines);
        SelectedNetwork = network;
        SelectionChanged?.Invoke();
    }

    /// <summary>A machine the lab already has. Only its size can change, and it can go.</summary>
    public bool IsLocked(MachineDraft machine) => IsModify && machine.IsExisting;

    /// <summary>A machine of the lab that does not exist. False as long as nobody knows.</summary>
    public bool IsMissing(MachineDraft machine) => IsLocked(machine) && !machine.IsDeployed && !IsStateUnknown;

    // ---- Names ----

    public void RenameLab(string name)
    {
        var domain = DomainFor(Draft.Name);
        Draft.Name = name;
        IsHandedOver = false;

        var automatic = Draft.Machines.Where(m => !m.IsExisting && !_ownNames.Contains(m.Id)).ToList();
        foreach (var machine in automatic) machine.Name = "";
        foreach (var machine in automatic) machine.Name = DraftNaming.NextMachineName(Draft, machine.Roles.FirstOrDefault()?.Name, Host.ExistingVmNames, DraftPlatform.IsClient(machine.Os));

        // A domain that got its name from the lab.
        if (Draft.Domains.IndexOf(domain) is not (>= 0 and var at)) return;
        Draft.Domains[at] = DomainFor(name);
        foreach (var machine in Draft.Machines.Where(m => m.DomainName == domain)) machine.DomainName = Draft.Domains[at];
    }

    public void RenameMachine(MachineDraft machine, string name)
    {
        machine.Name = name;
        _ownNames.Add(machine.Id);
    }

    /// <summary>The network stays selected. Nobody is told, because its name is being typed and the field has to keep the focus.</summary>
    public void RenameNetwork(NetworkDraft network, string name)
    {
        Draft.RenameNetwork(network, name);
        SelectedNetwork = name;
    }

    private static string DomainFor(string lab)
    {
        var stem = new string([.. lab.Where(char.IsAsciiLetterOrDigit)]).ToLowerInvariant();
        return $"{(stem.Length > 0 ? stem : "lab")}.local";
    }

    // ---- Machines ----

    /// <param name="network">Null for none, except that a lab with one network puts every machine on it.</param>
    public MachineDraft Add(OsChoice os, string? role = null, string? network = null)
    {
        var machine = Draft.AddMachine(os.Name, role, Host.ExistingVmNames);
        machine.OsVersion = os.Version;
        if (network is not null) Draft.AttachToNetwork(machine, network);
        FitSystem(machine);
        JoinDomain(machine);
        return machine;
    }

    /// <summary>A server with a role, or a client. It gets the system that others of its kind in the lab have.</summary>
    public MachineDraft Add(string? role, bool isClient = false, string? network = null) => Add(Pick(isClient), role, network);

    /// <summary>For <see cref="Features.ModifyLabRequest"/>: a server that is on several networks.</summary>
    public MachineDraft AddServer(string role, IReadOnlyList<string> networks)
    {
        var machine = Add(role, network: networks.FirstOrDefault());
        machine.Nics.AddRange(networks.Skip(1).Select(n => Draft.Connect(new NicDraft(), n)));
        return machine;
    }

    public void AddRole(MachineDraft machine, string role)
    {
        if (!Draft.AddRole(machine, role)) return;
        FitSystem(machine);
        if (IsController(role)) JoinDomain(machine);
    }

    /// <summary>Copies the selected machines, and selects the copies.</summary>
    public void Copy(int times)
    {
        var copies = new List<MachineDraft>();
        foreach (var machine in SelectedMachines.Where(m => !IsLocked(m)))
        {
            var made = Draft.Duplicate(machine, times, Host.ExistingVmNames);
            if (_ownSizes.Contains(machine.Id)) _ownSizes.UnionWith(made.Select(m => m.Id));
            copies.AddRange(made);
        }

        if (copies.Count > 0) Select(copies);
    }

    /// <summary>Takes away what is selected.</summary>
    public void RemoveSelected()
    {
        if (_selection.Count > 0) Draft.RemoveMachines(SelectedMachines);
        else if (!IsModify && SelectedNetwork is { } name && Draft.FindNetwork(name) is { } network) Draft.RemoveNetwork(network);
        ClearSelection();
    }

    private OsChoice Pick(bool isClient)
    {
        var used = Draft.Machines.Select(m => m.Os).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The images of Azure are listed with the newest first, and the ISOs by name.
        return OperatingSystems.Where(o => o.IsClient == isClient)
                .OrderByDescending(o => used.Contains(o.Name)).ThenByDescending(o => o.Name.Contains("Desktop", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(o => o.Name.Contains("Datacenter", StringComparison.OrdinalIgnoreCase)).ThenByDescending(o => IsAzure ? "" : o.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
            ?? OperatingSystems.FirstOrDefault()
            ?? throw new InvalidOperationException("No operating system is known yet. Put a Windows ISO into the ISOs folder of LabSources, then read the ISO files again.");
    }

    /// <summary>In Azure, SQL Server comes with an image of its own, and not every Windows version has one.</summary>
    private void FitSystem(MachineDraft machine)
    {
        if (!IsAzure || AzureImages.For(machine) is not null || AzureImages.SqlRoleOf(machine) is null) return;

        var now = machine.Os;
        foreach (var image in Images.Where(o => !o.IsClient))
        {
            machine.Os = image.Name;
            if (AzureImages.For(machine) is not null) return;
        }

        machine.Os = now;
    }

    private static bool IsController(string role) => role is "RootDC" or "FirstChildDC" or "DC";

    /// <summary>A domain controller needs a domain, and the lab gets one the first time. The others join it, except those that stand outside on purpose.</summary>
    private void JoinDomain(MachineDraft machine)
    {
        if (machine.DomainName.Length > 0) return;
        if (Draft.Domains.Count == 0)
        {
            if (!machine.Roles.Any(r => IsController(r.Name))) return;
            Draft.Domains.Add(DomainFor(Draft.Name));
        }

        if (!machine.HasRole("ADFSWAP") && !machine.HasRole("ADFSProxy")) machine.DomainName = Draft.Domains[0];
    }

    // ---- Networks ----

    public NetworkDraft AddHostSwitch(SwitchChoice choice) => Draft.AddExistingNetwork(choice.Name, choice.Type, choice.AdapterName);

    /// <summary>Gives a network addresses that nothing uses.</summary>
    public void FindAddresses(NetworkDraft network)
    {
        network.AddressSpace = "";
        Draft.UseAddresses(Addresses ?? new AddressPlan([]));
    }

    // ---- Sizes in Azure ----

    /// <summary>What the region of the lab has. Null also while the answer for another region is still the last one.</summary>
    private RegionOffer? CurrentOffer => Draft.Azure is { } azure && Offer is { } offer && ArmId.Same(offer.Region, azure.Region) ? offer : null;

    /// <summary>What the size of a machine means. Null when Azure has not said it.</summary>
    public AzureMachineSize? SizeOf(MachineDraft machine) => CurrentOffer?.Find(machine.AzureSize);

    public void ChooseSize(MachineDraft machine, string size)
    {
        machine.AzureSize = size;
        _ownSizes.Add(machine.Id);
    }

    /// <summary>Gives every new machine a size that is large enough for its roles, unless the user chose one.</summary>
    private void FitSizes()
    {
        if (CurrentOffer is not { } offer) return;

        foreach (var machine in Draft.Machines)
        {
            if (!IsLocked(machine) && !_ownSizes.Contains(machine.Id))
            {
                (machine.Processors, machine.MemoryMb) = RoleDefaults.Sizing(machine.Roles.Select(r => r.Name));
                machine.AzureSize = offer.Suggest(machine, Draft.Azure!.DiskType)?.Name ?? "";
            }

            // The size decides how many processors and how much memory the machine has.
            if (offer.Find(machine.AzureSize) is { } size) (machine.Processors, machine.MemoryMb) = (size.Cpus, (int)(size.MemoryGb * 1024));
        }
    }

    private IEnumerable<ValidationIssue> CheckSizes()
    {
        if (CurrentOffer is not { } offer) return [];

        // Azure already counts what the lab has. A machine that goes or gets another size makes room.
        var before = (Baseline?.Machines ?? []).ToDictionary(m => m.ExistingName, StringComparer.OrdinalIgnoreCase);
        var asBefore = Draft.Machines.Where(m => m.IsExisting && before.TryGetValue(m.ExistingName, out var was) && ArmId.Same(was.AzureSize, m.AzureSize)).ToHashSet();
        var released = before.Values.Where(b => b.IsDeployed && asBefore.All(m => m.ExistingName != b.ExistingName)).Select(b => b.AzureSize).ToList();
        var wanted = Draft.Machines.Where(m => m.AzureSize.Length > 0 && !asBefore.Contains(m)).ToList();

        var misfits = wanted.Select(m => (Machine: m, Why: offer.Find(m.AzureSize) is { } size ? AzureLabReviews.FindMisfit(size, AzureImages.For(m), Draft.Azure!.DiskType) : null))
            .Where(x => x.Why is not null).Select(x => new ValidationIssue(IssueSeverity.Error, $"'{x.Machine.Name}' cannot have the size {x.Machine.AzureSize}: {x.Why}.", x.Machine.Name));
        return offer.Check(RegionTitle, [.. wanted.Select(m => (m.Name, m.AzureSize))], released).Select(text => new ValidationIssue(IssueSeverity.Error, text, "lab")).Concat(misfits);
    }
}
