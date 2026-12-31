using System.Globalization;
using System.Text.RegularExpressions;
using LabManager.Core.Folders;
using LabManager.Core.Networking;

namespace LabManager.Core.Builder;

public enum IssueSeverity
{
    Warning,
    Error,
}

/// <summary>One validation finding. <see cref="Subject"/> names the machine or network it concerns, if any.</summary>
public sealed record ValidationIssue(IssueSeverity Severity, string Message, string? Subject = null);

/// <summary>What the host offers, as plain values so the validator needs no Hyper-V types.</summary>
public sealed record HostCapacity
{
    /// <summary>Null when unknown; the matching check is then skipped.</summary>
    public long? TotalMemoryBytes { get; init; }
    public long? AvailableMemoryBytes { get; init; }
    public int? LogicalProcessors { get; init; }

    /// <summary>Free bytes keyed by volume root such as "D:". Empty when unknown.</summary>
    public IReadOnlyDictionary<string, long> FreeBytesByVolume { get; init; } = new Dictionary<string, long>();

    /// <summary>Where VMs go when the draft names no path.</summary>
    public string DefaultVmPath { get; init; } = "";

    /// <summary>VM names on the host, including machines defined by existing labs.</summary>
    public IReadOnlyCollection<string> ExistingVmNames { get; init; } = [];
    public IReadOnlyCollection<string> ExistingLabNames { get; init; } = [];

    /// <summary>Host switch names. A new network cannot reuse one: AutomatedLab would silently adopt it.</summary>
    public IReadOnlyCollection<string> ExistingSwitchNames { get; init; } = [];

    /// <summary>Operating system names from the ISO catalogue. Empty when the catalogue is unknown.</summary>
    public IReadOnlyCollection<string> OperatingSystems { get; init; } = [];

    /// <summary>The ISO files in LabSources. Null when unknown.</summary>
    public IReadOnlyCollection<MediaFile>? LabSourcesMedia { get; init; }

    /// <summary>For a lab in Azure: names of the resource groups its subscription has. Empty when unknown.</summary>
    public IReadOnlyCollection<string> ResourceGroups { get; init; } = [];

    /// <summary>
    /// For a lab in Azure: why it is not known what Azure has, as the beginning of a sentence: "Nobody is signed in to
    /// Azure". Null when it is known.
    /// </summary>
    public string? AzureGap { get; init; }
}

public sealed record ValidationResult(IReadOnlyList<ValidationIssue> Issues, int MachineCount, int TotalProcessors, long TotalStartupMemoryBytes)
{
    public IEnumerable<ValidationIssue> Errors => Issues.Where(i => i.Severity == IssueSeverity.Error);
    public IEnumerable<ValidationIssue> Warnings => Issues.Where(i => i.Severity == IssueSeverity.Warning);
    public bool CanDeploy => !Errors.Any();

    /// <summary>Roughly what the machines take on a disk of this host.</summary>
    public long DiskBytes { get; init; }
}

/// <summary>What a change to an existing lab adds up to, for <see cref="LabDraftValidator.ValidateModification"/>.</summary>
public sealed record ModifyOptions
{
    /// <summary>Machines this change deletes. Their VM names stop blocking new machines of the same name.</summary>
    public IReadOnlyCollection<string> RemovedMachines { get; init; } = [];

    /// <summary>Extra memory that resizing existing machines upward needs (the increase only).</summary>
    public long AdditionalMemoryBytes { get; init; }

    public int AdditionalProcessors { get; init; }
}

/// <summary>Checks a draft against AutomatedLab's rules and what the host can really do.</summary>
public static partial class LabDraftValidator
{
    private const long Gb = 1024L * 1024 * 1024;

    // Conservative disk estimates. AutomatedLab builds one reference image per distinct OS
    // and a differencing disk per machine; data disks are dynamic so only part is used.
    private const long ReferenceImageBytes = 20 * Gb;
    private const long MachineDiskBytes = 15 * Gb;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,29}$")]
    private static partial Regex LabNamePattern();

    /// <summary>On Hyper-V, AutomatedLab allows no other characters.</summary>
    [GeneratedRegex("^[A-Za-z0-9]{1,30}$")]
    private static partial Regex HostLabNamePattern();

    [GeneratedRegex("^[A-Za-z0-9-]{1,15}$")]
    private static partial Regex MachineNamePattern();

    [GeneratedRegex(@"^[\w.-]{2,15}$")]
    private static partial Regex UserNamePattern();

    [GeneratedRegex(@"^(?!-)[A-Za-z0-9-]{1,63}(?<!-)(\.(?!-)[A-Za-z0-9-]{1,63}(?<!-))+$")]
    private static partial Regex DomainPattern();

    [GeneratedRegex(@"^[A-Za-z]:\\")]
    private static partial Regex AbsolutePathPattern();

    public static ValidationResult Validate(LabDraft draft, HostCapacity host, string? installationPassword) =>
        Run(draft, host, installationPassword, modify: null);

    /// <summary>
    /// Validates a draft of an existing lab. Machines the lab already has are not checked
    /// against the host (their VMs are supposed to be there) and neither is the lab's own
    /// name or its networks; only new machines go through the full rules, plus the rules
    /// that need the whole forest in view. No password is needed: new machines use the
    /// installation credential the lab already stores.
    /// </summary>
    public static ValidationResult ValidateModification(LabDraft draft, HostCapacity host, ModifyOptions options) =>
        Run(draft, host, null, options);

    private static ValidationResult Run(LabDraft draft, HostCapacity host, string? installationPassword, ModifyOptions? modify)
    {
        var issues = new List<ValidationIssue>();
        void Error(string message, string? subject = null) => issues.Add(new(IssueSeverity.Error, message, subject));
        void Warn(string message, string? subject = null) => issues.Add(new(IssueSeverity.Warning, message, subject));

        // AutomatedLab checks a new lab on this host itself, and installs nothing when it breaks one of its rules.
        var refuse = modify is null && draft.Azure is null ? (Action<string, string?>)Error : Warn;

        CheckLab(draft, host, installationPassword, modify is not null, Error, Warn);
        if (draft.Azure is { } azure)
        {
            CheckAzureChoices(draft, azure, host, modify is not null, Error);
            CheckSubnets(draft, azure, modify is not null, Error, Warn);
        }
        else CheckNetworks(draft, host, modify is not null, Error);
        CheckOtherNetworks(draft, modify is not null, Error, Warn);
        if (modify is null) CheckDomains(draft, Error, Warn);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A VM that this change deletes first no longer blocks a new machine of the same name. In Azure a name only
        // has to be unique in the lab's resource group, so the machines on this host do not count.
        var hostVms = new HashSet<string>(draft.Azure is null ? host.ExistingVmNames : [], StringComparer.OrdinalIgnoreCase);
        if (modify is not null) hostVms.ExceptWith(modify.RemovedMachines);

        foreach (var machine in draft.Machines)
        {
            var subject = SubjectOf(machine);

            if (modify is not null && machine.IsExisting)
                CheckExistingMachine(machine, subject, names, Error);
            else
                CheckMachine(draft, host, machine, subject, names, hostVms, Error, Warn, refuse);
        }

        CheckForest(draft, modify is not null, Error, Warn, refuse);
        CheckAddresses(draft, Error, modify is null ? Error : Warn);
        if (draft.Azure is not null) CheckReservedAddresses(draft, Error);

        if (draft.Machines.Count == 0)
            Error(modify is null
                ? "Add at least one machine: drag an operating system onto the canvas."
                : "A lab with no machines is not useful. Remove the lab instead, or keep at least one machine.");

        // Modify mode counts only what the change adds: machines already running are
        // already part of the host's memory use.
        var counted = modify is null ? draft.Machines : draft.Machines.Where(m => !m.IsExisting).ToList();
        var processors = counted.Sum(m => m.Processors) + (modify?.AdditionalProcessors ?? 0);
        var memory = counted.Sum(m => (long)m.MemoryMb) * 1024 * 1024 + (modify?.AdditionalMemoryBytes ?? 0);
        var disk = EstimateDisk(counted);
        if (draft.Azure is null) CheckCapacity(draft, host, processors, memory, disk, Error, Warn);

        return new ValidationResult(issues, draft.Machines.Count, processors, memory) { DiskBytes = disk };
    }

    private static string SubjectOf(MachineDraft machine) => machine.Name.Length > 0 ? machine.Name : "(unnamed machine)";

    /// <summary>Whether a text can look like another one, also in the review: some of these characters change the order of the others.</summary>
    private static bool HasHidden(string text) => text.Any(c => char.IsControl(c)
        || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    /// <summary>
    /// What an existing machine can be wrong about in modify mode: only its sizing (the rest is
    /// locked, and the planner reports a change to a locked field).
    /// </summary>
    private static void CheckExistingMachine(MachineDraft m, string subject, HashSet<string> names, Action<string, string?> error)
    {
        if (m.Name.Length > 0 && !names.Add(m.Name)) error($"Two machines are named '{m.Name}'.", subject);
        if (m.AzureSize.Length > 0) return; // The size decides the rest, and Azure checks it.

        if (m.Processors is < 1 or > 64) error($"{subject}: processors must be between 1 and 64.", subject);
        if (m.MemoryMb is < 128 or > 128 * 1024) error($"{subject}: memory must be between 128 MB and 128 GB.", subject);
    }

    private static void CheckLab(LabDraft draft, HostCapacity host, string? password, bool modify,
        Action<string, string?> error, Action<string, string?> warn)
    {
        if (modify)
        {
            if (draft.Name.Length == 0) error("The lab needs a name.", "lab");
            return;
        }

        if (draft.Name.Length == 0)
            error("The lab needs a name.", "lab");
        else if (draft.Azure is null && !HostLabNamePattern().IsMatch(draft.Name))
            error("The name of a lab on this computer can only have letters and digits (30 characters at most).", "lab");
        else if (!LabNamePattern().IsMatch(draft.Name))
            error("The lab name must start with a letter or digit and use only letters, digits, '-' and '_' (30 characters at most).", "lab");
        else if (host.ExistingLabNames.Contains(draft.Name, StringComparer.OrdinalIgnoreCase))
            error($"A lab named '{draft.Name}' already exists on this host.", "lab");

        if (!UserNamePattern().IsMatch(draft.AdminUser))
            error("The administrator user name must be 2 to 15 characters: letters, digits, '.', '_' or '-'.", "lab");

        if (password is null || password.Length < 8)
            error("The administrator password must be at least 8 characters.", "lab");

        if (draft.Azure is { } azure)
        {
            CheckAzureLab(draft, azure, host, password ?? "", error, warn);
            return;
        }

        if (draft.VmPath.Length > 0)
        {
            if (!AbsolutePathPattern().IsMatch(draft.VmPath) || HasHidden(draft.VmPath)
                || draft.VmPath.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
                error("The VM path must be a full path on a local drive, such as D:\\LabVMs.", "lab");
            else if (LabFolderFinder.FindProblem(draft.VmPath) is { } problem)
                error($"The machines cannot go to '{draft.VmPath}'. {problem}", "lab");
        }

        if (draft.OsDiskGb is < 20 or > 2000)
            error("The OS disk size must be between 20 and 2000 GB.", "lab");
    }

    private static void CheckNetworks(LabDraft draft, HostCapacity host, bool modify, Action<string, string?> error)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostSwitches = new HashSet<string>(host.ExistingSwitchNames, StringComparer.OrdinalIgnoreCase);
        var spaces = new List<(string Name, Cidr Range)>();

        foreach (var net in draft.Networks)
        {
            if (net.Name.Length == 0 || HasHidden(net.Name))
            {
                error("A network needs a name without characters that cannot be seen.", "(unnamed network)");
                continue;
            }

            if (!seen.Add(net.Name))
                error($"Two networks are named '{net.Name}'.", net.Name);

            // The lab's own networks are never created, changed or checked against the host here.
            if (modify && net.IsExisting) continue;

            if (HasHidden(net.AdapterName)) error($"The physical adapter of '{net.Name}' has a name with characters that cannot be seen.", net.Name);

            if (net.IsExisting)
            {
                if (hostSwitches.Count > 0 && !hostSwitches.Contains(net.Name))
                    error($"The host has no virtual switch named '{net.Name}'.", net.Name);
            }
            else if (hostSwitches.Contains(net.Name))
            {
                error($"A virtual switch named '{net.Name}' already exists. Pick another name, or use the existing switch.", net.Name);
            }

            if (net.AddressSpace.Length == 0)
            {
                if (!net.IsExisting)
                    error($"Network '{net.Name}' needs an address space such as 192.168.90.0/24.", net.Name);
            }
            else if (!Cidr.TryParse(net.AddressSpace, out var range) || range.Prefix > 30)
            {
                error($"'{net.AddressSpace}' is not a valid address space for network '{net.Name}'.", net.Name);
            }
            else
            {
                if (range.Address != range.NetworkAddress)
                    error($"The address space of '{net.Name}' must start at the network address ({Cidr.Format(range.NetworkAddress)}/{range.Prefix}).", net.Name);

                foreach (var (otherName, other) in spaces)
                    if (range.Overlaps(other))
                        error($"Networks '{net.Name}' and '{otherName}' have overlapping address spaces.", net.Name);

                spaces.Add((net.Name, range));
            }
        }
    }

    /// <summary>Compares the new networks of the draft with those of this host, of other labs and in Azure.</summary>
    private static void CheckOtherNetworks(LabDraft draft, bool modify, Action<string, string?> error, Action<string, string?> warn)
    {
        if (draft.Addresses is not { } addresses) return;

        void Check(string text, AddressClaim planned, string subject)
        {
            if (!Ipv4Prefix.TryParse(text, out var range)) return;

            foreach (var overlap in addresses.Check(planned with { Range = range }))
            {
                var other = overlap.First.Network == planned.Network ? overlap.Second : overlap.First;
                (overlap.IsConflict && other.Exists ? error : warn)(overlap.Text, subject);
            }
        }

        if (draft.Azure is { } azure)
        {
            // An existing lab keeps the network it has.
            if (!modify) Check(azure.AddressSpace, new AddressClaim { Network = "azure:new", Zone = "azure:new", Range = default, Owner = "the virtual network of this lab" }, "lab");
            return;
        }

        // An external network has the addresses of the physical one, which this host uses as well.
        foreach (var network in draft.Networks.Where(n => !n.IsExisting && n.SwitchType != DraftSwitchType.External))
            Check(network.AddressSpace, new AddressClaim
            {
                Network = HostAddresses.SwitchKey(network.Name), Range = default, Owner = $"network '{network.Name}'",
                Zone = network.SwitchType == DraftSwitchType.Private ? HostAddresses.SwitchKey(network.Name) : AddressClaim.HostZone,

                // Labs get no NAT from AutomatedLab. But somebody whose NAT network covers many ranges has to find one for a lab.
                SharesNat = true,
            }, network.Name);
    }

    private static void CheckDomains(LabDraft draft, Action<string, string?> error, Action<string, string?> warn)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var domain in draft.Domains)
        {
            if (!DomainPattern().IsMatch(domain))
                error($"'{domain}' is not a valid domain name. Use a name with at least one dot, such as contoso.com.", domain);
            else if (domain.IndexOf('.') > 15)
                error($"The first part of '{domain}' is also the short name of the domain, and can have at most 15 characters.", domain);
            else if (!seen.Add(domain))
                error($"Domain '{domain}' is listed twice.", domain);
        }
    }

    private static void CheckMachine(LabDraft draft, HostCapacity host, MachineDraft m, string subject,
        HashSet<string> names, HashSet<string> hostVms,
        Action<string, string?> error, Action<string, string?> warn, Action<string, string?> refuse)
    {
        if (m.Name.Length == 0)
            error("A machine has no name.", subject);
        else if (!MachineNamePattern().IsMatch(m.Name) || m.Name.All(char.IsDigit)
                 || m.Name.StartsWith('-') || m.Name.EndsWith('-'))
            error($"'{m.Name}' is not a valid machine name: use 1 to 15 letters, digits or '-', not all digits.", subject);
        else
        {
            if (!names.Add(m.Name)) error($"Two machines are named '{m.Name}'.", subject);
            if (hostVms.Contains(m.Name)) error($"A virtual machine named '{m.Name}' already exists on this host.", subject);
            if (m.Name.Equals(draft.AdminUser, StringComparison.OrdinalIgnoreCase)) error($"{subject} has the name of its administrator. Windows does not allow that.", subject);
        }

        if (m.Os.Length == 0)
            error($"{subject} has no operating system.", subject);
        else if (HasHidden(m.Os))
            error($"{subject}: the name of the operating system has characters that cannot be seen.", subject);
        else if (draft.Azure is null && host.OperatingSystems.Count > 0 && !host.OperatingSystems.Contains(m.Os, StringComparer.OrdinalIgnoreCase))
            error($"{subject}: '{m.Os}' is not in the ISO catalogue on this host.", subject);

        if (draft.Azure is not null) CheckAzureMachine(m, subject, error, warn);
        else CheckHardware(m, subject, error);

        if (m.DomainName.Length > 0 && !draft.Domains.Contains(m.DomainName, StringComparer.OrdinalIgnoreCase))
            error($"{subject} is in domain '{m.DomainName}', which the lab does not define.", subject);

        if (m.Nics.Count == 0)
            error($"{subject} has no network adapter. Drag it into a network.", subject);
        else if (draft.Azure is null && m.Nics.Count > 8)
            error($"{subject}: a machine in Hyper-V can have at most 8 network adapters.", subject);
        else if (draft.Azure is null && m.Nics.Count == 1 && m.HasRole("Routing"))
            warn($"{subject}: a router with one network adapter connects no networks. It can only be the gateway of a hybrid link.", subject);

        // Without a choice, AutomatedLab gives it the domain controller.
        var servers = m.Nics.SelectMany(n => LabScriptGenerator.SplitList(n.Dns)).ToList();
        if (m.DomainName.Length > 0 && servers.Count > 0)
        {
            var controllers = AddressesOfControllers(draft, m.DomainName).ToList();
            var tell = controllers.Count > 0 ? refuse : warn;
            if (!controllers.Intersect(servers).Any())
                tell($"{subject}: the DNS servers that you chose have to know the domain '{m.DomainName}', or it cannot join. Leave them empty to use the domain controller.", subject);
        }

        foreach (var nic in m.Nics)
        {
            if (nic.Network.Length == 0)
                error($"{subject} has a network adapter that is not connected to a network.", subject);
            else if (draft.FindNetwork(nic.Network) is null)
                error($"{subject} is connected to network '{nic.Network}', which does not exist.", subject);
        }

        foreach (var role in m.Roles)
        {
            if (Roles.RoleCatalog.Find(role.Name) is not { IsComposite: false })
                error($"{subject}: '{role.Name}' is not a role a machine can have.", subject);
            else if (WhyNot(role.Name, draft.Azure is not null) is { } reason)
                error($"{subject}: {reason} Remove the role.", subject);

            foreach (var key in RoleDefaults.MandatoryProperties(role.Name))
                if (!role.Properties.TryGetValue(key, out var v) || v.Length == 0)
                    error($"{subject}: role {role.Name} needs the property {key}.", subject);

            foreach (var (key, value) in role.Properties)
            {
                if (HasHidden(key) || HasHidden(value))
                    error($"{subject}: role {role.Name} has a setting with characters that cannot be seen.", subject);
                if (RoleDefaults.IsSecretProperty(key))
                    error($"{subject}: role property '{key}' holds a secret and cannot be put in a script.", subject);
            }

            if (host.LabSourcesMedia is not null && draft.NeededMedia([m]).Contains(RoleMedia.NameFor(role.Name)) && !draft.Media.ContainsKey(RoleMedia.NameFor(role.Name)!))
                error($"{subject}: {role.Name} is installed from an ISO. Put one into the ISOs folder of LabSources, or choose the file.", subject);
        }
    }

    /// <summary>Those that are known. AutomatedLab chooses an automatic one later.</summary>
    private static IEnumerable<string> AddressesOfControllers(LabDraft draft, string domain) => draft.Machines
        .Where(m => m.DomainName.Equals(domain, StringComparison.OrdinalIgnoreCase) && (m.HasRole("RootDC") || m.HasRole("FirstChildDC") || m.HasRole("DC")))
        .SelectMany(m => m.Nics).Select(n => n.Ipv4.Split('/')[0]).Where(a => a.Length > 0);

    private static void CheckHardware(MachineDraft m, string subject, Action<string, string?> error)
    {
        if (m.Processors is < 1 or > 64) error($"{subject}: processors must be between 1 and 64.", subject);

        const int minMb = 128, maxMb = 128 * 1024;
        if (m.MemoryMb is < minMb or > maxMb) error($"{subject}: memory must be between 128 MB and 128 GB.", subject);

        if (m.DynamicMemory)
        {
            if (m.MinMemoryMb is < minMb or > maxMb || m.MaxMemoryMb is < minMb or > maxMb)
                error($"{subject}: dynamic memory limits must be between 128 MB and 128 GB.", subject);
            else if (m.MinMemoryMb > m.MemoryMb || m.MemoryMb > m.MaxMemoryMb)
                error($"{subject}: dynamic memory needs minimum <= startup <= maximum.", subject);
        }

        if (m.DiskGb is < 0 or > 64000) error($"{subject}: the data disk size must be between 0 and 64000 GB.", subject);
    }

    private static void CheckForest(LabDraft draft, bool modify, Action<string, string?> error, Action<string, string?> warn, Action<string, string?> refuse)
    {
        var machines = draft.Machines;
        bool IsDc(MachineDraft m) => m.HasRole("RootDC") || m.HasRole("FirstChildDC");

        var roots = machines.Where(m => m.HasRole("RootDC")).ToList();
        if (roots.Count > 1)
            error("A forest has exactly one root domain controller. Use the Additional Domain Controller role for the others.", roots[1].Name);

        foreach (var m in machines.Where(m => m.HasRole("RootDC") && m.HasRole("FirstChildDC")))
            error($"{m.Name} cannot be both a root and a child domain controller.", m.Name);

        foreach (var m in machines.Where(m => (IsDc(m) || m.HasRole("DC")) && m.DomainName.Length == 0))
            error($"{m.Name} is a domain controller and needs a domain.", m.Name);

        if (roots.Count == 0 && machines.Any(m => m.HasRole("FirstChildDC")))
            error("A child domain controller needs a root domain controller in the lab.", null);

        foreach (var m in machines.Where(m => m.HasRole("DC") && m.DomainName.Length > 0))
            if (!machines.Any(o => o != m && IsDc(o) && o.DomainName.Equals(m.DomainName, StringComparison.OrdinalIgnoreCase)))
                error($"{m.Name} is an additional domain controller but nothing in the lab creates domain '{m.DomainName}'.", m.Name);

        foreach (var m in machines.Where(m => !m.IsExisting && m.HasRole("Routing") && m.DomainName.Length > 0))
            if (machines.Any(c => c.HasRole("FirstChildDC") && c.DomainName.Equals(m.DomainName, StringComparison.OrdinalIgnoreCase)))
                refuse($"{m.Name}: a router can be in the root domain or in none, but not in the child domain '{m.DomainName}'.", m.Name);

        // A domain that anything uses must have a controller, or its members cannot join.
        var used = draft.Domains.Concat(machines.Select(m => m.DomainName).Where(d => d.Length > 0))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        // Modify mode reports a controller removed from a domain with members in the change plan,
        // naming the machine; a lab that was already without one is not this change's doing.
        foreach (var domain in used.Where(_ => !modify))
            if (!machines.Any(m => IsDc(m) && m.DomainName.Equals(domain, StringComparison.OrdinalIgnoreCase)))
                error($"Domain '{domain}' has no domain controller. Give a machine the Root or First Child Domain Controller role in it.", domain);

        if (machines.Any(m => m.HasRole("CaSubordinate")) && !machines.Any(m => m.HasRole("CaRoot")))
            warn("A subordinate certificate authority normally needs a root CA in the same lab.", null);
    }

    /// <param name="taken">Says that something on this host has an address. A change can also remove the machine that has it.</param>
    private static void CheckAddresses(LabDraft draft, Action<string, string?> error, Action<string, string?> taken)
    {
        var assigned = new Dictionary<(string Network, uint Address), string>();

        // Existing machines' addresses are facts, not input: they claim their address so a new
        // machine cannot take it, and are never reported on themselves.
        foreach (var existing in draft.Machines.Where(m => m.IsExisting))
            foreach (var nic in existing.Nics.Where(n => n.Addressing == NicAddressing.Static && Cidr.TryParse(n.Ipv4, out _)))
            {
                Cidr.TryParse(nic.Ipv4, out var ip);
                assigned.TryAdd((nic.Network.ToUpperInvariant(), ip.Address), existing.Name);
            }

        foreach (var m in draft.Machines.Where(m => !m.IsExisting))
        {
            foreach (var nic in m.Nics)
            {
                var net = draft.FindNetwork(nic.Network);
                Cidr space = default;
                var hasSpace = net is { AddressSpace.Length: > 0 } && Cidr.TryParse(net.AddressSpace, out space);

                foreach (var (label, text) in new[] { ("gateway", nic.Gateway) }.Where(t => t.Item2.Length > 0))
                    if (!Cidr.TryParseAddress(text, out _)) error($"{m.Name}: the {label} '{text}' is not an IPv4 address.", m.Name);

                foreach (var dns in LabScriptGenerator.SplitList(nic.Dns))
                    if (!Cidr.TryParseAddress(dns, out _)) error($"{m.Name}: the DNS server '{dns}' is not an IPv4 address.", m.Name);

                switch (nic.Addressing)
                {
                    case NicAddressing.Auto when net is not null && !hasSpace:
                        error($"{m.Name}: network '{net.Name}' has no address space, so it cannot assign an address. Enter its address space, or give the machine a static address or DHCP.", m.Name);
                        break;

                    case NicAddressing.Static:
                        if (!Cidr.TryParse(nic.Ipv4, out var ip) || ip.Prefix < 2)
                        {
                            error($"{m.Name}: '{nic.Ipv4}' is not a valid address with prefix, such as 192.168.90.10/24.", m.Name);
                            break;
                        }

                        if (hasSpace)
                        {
                            if (ip.Prefix != space.Prefix)
                                error($"{m.Name}: {nic.Ipv4} has a different prefix length from network '{net!.Name}' ({net.AddressSpace}).", m.Name);
                            else if (!space.Contains(ip.Address))
                                error($"{m.Name}: {nic.Ipv4} is outside network '{net!.Name}' ({net.AddressSpace}).", m.Name);
                            else if (ip.Prefix < 31 && (ip.Address == space.NetworkAddress || ip.Address == space.Broadcast))
                                error($"{m.Name}: {nic.Ipv4} is the network or broadcast address of '{net!.Name}'.", m.Name);
                        }

                        if (net is not null && !assigned.TryAdd((net.Name.ToUpperInvariant(), ip.Address), m.Name))
                            error($"{m.Name}: {Cidr.Format(ip.Address)} is already used by {assigned[(net.Name.ToUpperInvariant(), ip.Address)]} on network '{net.Name}'.", m.Name);
                        else if (draft.FindSwitch(nic.Network)?.InUse.Contains(new Ipv4Address(ip.Address)) == true)
                            taken($"{m.Name}: {Cidr.Format(ip.Address)} is already used on '{nic.Network}', by this computer or a machine there.", m.Name);
                        break;
                }
            }
        }
    }

    private static long EstimateDisk(IReadOnlyCollection<MachineDraft> machines)
    {
        var distinctOs = machines.Select(m => m.Os).Where(o => o.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return distinctOs * ReferenceImageBytes + machines.Count * MachineDiskBytes + machines.Sum(m => (long)m.DiskGb) * Gb / 2;
    }

    /// <summary>The drive the machines go to: "D:". Null when AutomatedLab chooses one.</summary>
    public static string? VolumeOf(LabDraft draft, HostCapacity host)
    {
        var path = draft.VmPath.Length > 0 ? draft.VmPath : host.DefaultVmPath;
        return path.Length >= 2 && path[1] == ':' ? path[..2].ToUpperInvariant() : null;
    }

    private static void CheckCapacity(LabDraft draft, HostCapacity host, int processors, long memory, long needed, Action<string, string?> error, Action<string, string?> warn)
    {
        string GbText(long bytes) => (bytes / (double)Gb).ToString("0.#", CultureInfo.InvariantCulture) + " GB";

        if (host.AvailableMemoryBytes is { } avail && memory > avail)
            error($"The machines need {GbText(memory)} of startup memory but only {GbText(avail)} is free on the host.", "lab");
        else if (host.TotalMemoryBytes is { } total && memory > total * 0.8)
            warn($"The machines need {GbText(memory)} of the host's {GbText(total)}, leaving little for the host itself.", "lab");

        if (host.LogicalProcessors is { } cpus && processors > cpus)
            warn($"{processors} virtual processors on {cpus} logical processors means machines will contend for CPU.", "lab");

        if (host.FreeBytesByVolume.Count == 0) return;

        if (VolumeOf(draft, host) is { } volume)
        {
            var free = host.FreeBytesByVolume.FirstOrDefault(v => v.Key.Equals(volume, StringComparison.OrdinalIgnoreCase));
            if (free.Key is not null && needed > free.Value)
                error($"The lab needs roughly {GbText(needed)} on {volume} but only {GbText(free.Value)} is free.", "lab");
        }
        else
        {
            var best = host.FreeBytesByVolume.Max(v => v.Value);
            if (needed > best)
                warn($"The lab needs roughly {GbText(needed)} but the largest free volume has {GbText(best)}. Set a VM path.", "lab");
        }
    }
}

/// <summary>An IPv4 network or host address with prefix, parsed without allocating System.Net types.</summary>
public readonly record struct Cidr(uint Address, int Prefix)
{
    private uint Mask => Prefix == 0 ? 0 : uint.MaxValue << (32 - Prefix);
    public uint NetworkAddress => Address & Mask;
    public uint Broadcast => NetworkAddress | ~Mask;

    public bool Contains(uint address) => (address & Mask) == NetworkAddress;
    public bool Overlaps(Cidr other) => Contains(other.NetworkAddress) || other.Contains(NetworkAddress);

    public static bool TryParseAddress(string text, out uint address)
    {
        address = 0;
        var parts = text.Split('.');
        if (parts.Length != 4) return false;

        foreach (var part in parts)
        {
            if (part.Length is 0 or > 3 || !part.All(char.IsAsciiDigit)) return false;
            var value = int.Parse(part, CultureInfo.InvariantCulture);
            if (value > 255) return false;
            address = (address << 8) | (uint)value;
        }

        return true;
    }

    public static bool TryParse(string text, out Cidr cidr)
    {
        cidr = default;
        var slash = text.IndexOf('/');
        if (slash < 0) return false;

        var prefixText = text[(slash + 1)..];
        if (prefixText.Length is 0 or > 2 || !prefixText.All(char.IsAsciiDigit)) return false;

        var prefix = int.Parse(prefixText, CultureInfo.InvariantCulture);
        if (prefix > 32 || !TryParseAddress(text[..slash], out var address)) return false;

        cidr = new Cidr(address, prefix);
        return true;
    }

    public static string Format(uint address) =>
        $"{address >> 24}.{(address >> 16) & 255}.{(address >> 8) & 255}.{address & 255}";
}
