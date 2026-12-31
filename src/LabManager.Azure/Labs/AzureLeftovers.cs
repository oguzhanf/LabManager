using System.Text.Json;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Azure.Prices;
using LabManager.Core.Capabilities;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Azure.Labs;

public enum LeftoverKind
{
    /// <summary>A whole lab: its resource group exists, and this computer has no definition of it.</summary>
    Lab,

    /// <summary>Parts of a lab that is still there, which it does not use any more.</summary>
    Parts,

    /// <summary>The storage for LabSources, in a subscription without a lab.</summary>
    Sources,
}

/// <summary>One thing that is left.</summary>
/// <param name="Title">"Disk 'data1'"</param>
/// <param name="Detail">"128 GB, on no machine"</param>
public sealed record LeftoverItem(string Id, string Title, string Detail)
{
    /// <summary>Why the app leaves it alone. Null when it can be removed.</summary>
    public string? Kept { get; init; }

    /// <summary>What goes with it and is billed by itself: the disks of a machine.</summary>
    public IReadOnlyList<string> Parts { get; init; } = [];
}

/// <summary>
/// What a lab left in one resource group. It can only be removed when something proves whose it is. Everything else is
/// shown, with the reason, and left alone.
/// </summary>
public sealed record AzureLeftover
{
    public required LeftoverKind Kind { get; init; }
    public required string GroupId { get; init; }
    public required string Region { get; init; }

    /// <summary>The name of the lab it was made for. Empty for <see cref="LeftoverKind.Sources"/>.</summary>
    public string Lab { get; init; } = "";

    /// <summary>Why it is in the list, in one sentence.</summary>
    public required string Reason { get; init; }

    /// <summary>Why the app leaves all of it alone, and what the user can do. Null when it can be removed.</summary>
    public string? Kept { get; init; }

    /// <summary>
    /// What is there, as far as the app reads it. The plan that removes a whole lab lists everything in the group.
    /// </summary>
    public IReadOnlyList<LeftoverItem> Items { get; init; } = [];

    /// <summary>What it costs. Null when that is not known.</summary>
    public CostEstimate? Cost { get; init; }

    public string Group => ArmId.NameOf(GroupId);

    public bool CanBeRemoved => Kept is null && (Kind == LeftoverKind.Lab || Items.Any(i => i.Kept is null));
}

/// <summary>Finds what labs left behind in Azure, and builds the plans that remove it.</summary>
/// <param name="labs">
/// Lab definitions, read in a way that notices files other people could have changed. A definition decides here what
/// is deleted.
/// </param>
/// <param name="deployedLabs">What this computer has written down about the labs it deployed. Nothing else can be removed.</param>
/// <param name="hostId">Names this installation of Lab Manager. The labs it deployed carry it as a tag.</param>
public sealed class AzureLeftovers(
    IAzureSession session, AzureLimits limits, AzurePrices prices, AzureMachinePlans machines, ILabStore labs, DeployedLabs deployedLabs, Func<Task<string>> hostId)
{
    private readonly AzureCosts _costs = new(prices);

    /// <summary>Looks through what was read. It asks Azure nothing, only the price list.</summary>
    public async Task<IReadOnlyList<AzureLeftover>> FindAsync(AzureInventory azure, CancellationToken cancellationToken = default)
    {
        var found = await FindNowAsync(azure, cancellationToken);
        return await Task.WhenAll(found.Select(async leftover =>
        {
            if (leftover.Kind == LeftoverKind.Sources) return leftover;

            var ids = leftover.Items.SelectMany(i => i.Parts.Prepend(i.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return leftover with { Cost = await _costs.EstimateAsync(azure, ids.Contains, cancellationToken) };
        }));
    }

    private async Task<IReadOnlyList<AzureLeftover>> FindNowAsync(AzureInventory azure, CancellationToken cancellationToken)
    {
        IReadOnlyList<Lab>? definitions = null;
        try { definitions = await Task.Run(labs.ReadAllLabs, cancellationToken); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }

        IReadOnlyList<DeployedLab>? deployed = null;
        try { deployed = await deployedLabs.GetAsync(azure, cancellationToken); }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException or UnauthorizedAccessException or TimeoutException) { }

        return Find(azure, definitions, deployed, await hostId());
    }

    /// <param name="definitions">Every lab on this computer. Null when they could not be read.</param>
    /// <param name="deployed">The labs this computer deployed. Null when that could not be read.</param>
    internal static IReadOnlyList<AzureLeftover> Find(AzureInventory azure, IReadOnlyList<Lab>? definitions, IReadOnlyList<DeployedLab>? deployed, string hostId)
    {
        var found = new List<AzureLeftover>();
        var ofLabs = azure.Groups.Where(g => g.Tags.ContainsKey(AzureTags.AutomatedLab) || g.Tags.ContainsKey(AzureTags.Lab)).ToList();

        foreach (var group in ofLabs)
        {
            var id = group.Tags.GetValueOrDefault(AzureTags.Lab, "");

            // The tags can be copies. What this computer has written down cannot.
            var saysOurs = id.Length > 0 && ArmId.Same(group.Tags.GetValueOrDefault(AzureTags.Host), hostId);
            var isOurs = saysOurs && deployed?.Any(l => l.Is(id, group.Id)) == true;

            // The group of a lab that Lab Manager deployed has its name, and the tag could have been changed.
            var name = isOurs ? group.Name : group.Tags.GetValueOrDefault(AzureTags.AutomatedLab, group.Name);

            // A definition that names the group keeps it, even when the IDs do not match.
            var lab = definitions?.FirstOrDefault(l => id.Length > 0 && ArmId.Same(l.LabManagerId, id))
                ?? definitions?.FirstOrDefault(l => ArmId.Same(l.Azure?.SubscriptionId, azure.SubscriptionId) && ArmId.Same(l.Azure?.ResourceGroup, group.Name));

            if (lab is null)
                found.Add(new AzureLeftover
                {
                    Kind = LeftoverKind.Lab, GroupId = group.Id, Region = group.Location, Lab = name,
                    Reason = isOurs ? $"This computer deployed '{name}', and its definition is gone." : $"This computer has no definition of '{name}'.",
                    Kept = WhyKept(definitions, deployed, name, id, saysOurs, isOurs),
                    Items = [.. ItemsOf(azure, group.Name)],
                });
            else if (PartsOf(azure, group, lab, isOurs && ArmId.Same(lab.LabManagerId, id)).ToList() is { Count: > 0 } parts)
                found.Add(new AzureLeftover
                {
                    Kind = LeftoverKind.Parts, GroupId = group.Id, Region = group.Location, Lab = lab.Name,
                    Reason = $"'{lab.Name}' does not use {(parts.Count == 1 ? "this" : "these")} any more.",
                    Items = parts,
                });
        }

        var usesSources = ofLabs.Count > 0 || definitions is null || definitions.Any(l => ArmId.Same(l.Azure?.SubscriptionId, azure.SubscriptionId));
        if (!usesSources && azure.Groups.FirstOrDefault(g => ArmId.Same(g.Name, LabSourcesAccount.ResourceGroup)) is { } sources)
            found.Add(new AzureLeftover
            {
                Kind = LeftoverKind.Sources, GroupId = sources.Id, Region = sources.Location,
                Reason = "The storage for LabSources is there, and the subscription has no lab.",
                Kept = $"Labs of other people use it too. When nobody deploys labs here any more, delete the resource group '{sources.Name}' in the Azure portal.",
                Items = [new LeftoverItem(sources.Id, $"Resource group '{sources.Name}'", "Azure bills what is stored in it")],
            });

        return found;
    }

    /// <param name="saysOurs">The tags name this computer.</param>
    /// <param name="isOurs">This computer has written down that it deployed the lab.</param>
    private static string? WhyKept(IReadOnlyList<Lab>? definitions, IReadOnlyList<DeployedLab>? deployed, string name, string id, bool saysOurs, bool isOurs) =>
        definitions is null ? "The lab definitions on this computer cannot be read, so it is not known whether the lab is still in use."
        : definitions.Any(l => (l.ParseError ?? l.TrustProblem) is not null && ArmId.Same(l.Name, name)) ? $"The definition of '{name}' on this computer cannot be used, so the lab may still be there."
        : isOurs ? null
        : saysOurs ? (deployed is null ? "The list of the labs that this computer deployed cannot be used, so nothing proves that this is one of them."
            : "Its tags name this computer, but this computer has not written down that it deployed the lab. Whoever may set tags can copy them.") + " If it is yours, delete the resource group in the Azure portal."
        : id.Length > 0 ? "Lab Manager deployed it from another computer. Remove it there."
        : "Nothing says who made it. It can be a lab of somebody else.";

    /// <summary>What the app knows to be in a group. Only for showing it.</summary>
    private static IEnumerable<LeftoverItem> ItemsOf(AzureInventory azure, string group)
    {
        static LeftoverItem Item(AzureResource resource, string detail = "") => new(resource.Id, TitleOf(resource), detail);
        bool IsHere(AzureResource resource) => ArmId.Same(resource.Group, group);

        return
        [
            .. azure.Machines.Where(m => ArmId.Same(m.ResourceGroup, group)).Select(m => new LeftoverItem(m.Id, $"Virtual machine '{m.Name}'", $"{m.Size}, {PowerOf(m)}")),
            .. azure.Disks.Where(IsHere).Select(d => Item(d, $"{d.SizeGb} GB{(d.MachineId is null ? ", on no machine" : "")}")),
            .. azure.Snapshots.Where(IsHere).Select(s => Item(s, $"{s.SizeGb} GB")),
            .. azure.PublicAddresses.Where(IsHere).Select(a => Item(a, a.Address ?? "")),
            .. azure.LoadBalancers.Where(IsHere).Select(b => Item(b)),
            .. azure.NatGateways.Where(IsHere).Select(n => Item(n)),
            .. azure.BastionHosts.Where(IsHere).Select(b => Item(b, b.Sku)),
            .. azure.Networks.Where(IsHere).Select(n => Item(n, string.Join(", ", n.AddressSpace))),
        ];
    }

    /// <summary>
    /// What a lab that is still there does not use. The definition and the names AutomatedLab gives say what the lab
    /// needs, also for a machine that is missing: finishing the lab would use its disks and its adapter again.
    /// </summary>
    /// <param name="isCertain">True when this computer deployed the lab and the definition is the one of this group.</param>
    private static IEnumerable<LeftoverItem> PartsOf(AzureInventory azure, AzureResourceGroup group, Lab lab, bool isCertain)
    {
        var name = isCertain ? lab.Name : group.Tags.GetValueOrDefault(AzureTags.AutomatedLab, lab.Name);
        var defined = lab.Machines.Select(m => m.ResourceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var disks = lab.Machines.SelectMany(m => m.Disks).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        string? Kept(IReadOnlyDictionary<string, string> tags) =>
            (lab.TrustProblem ?? lab.ParseError) is not null ? $"The definition of '{lab.Name}' on this computer cannot be used."
            : !isCertain ? "Nothing on this computer says that Lab Manager deployed this lab from here."
            : !ArmId.Same(tags.GetValueOrDefault(AzureTags.AutomatedLab), name) || tags.ContainsKey(AzureTags.Link)
                ? "It has no tag that says it is the lab's. Delete it in the Azure portal if nobody needs it."
            : null;
        bool IsHere(AzureResource resource) => ArmId.Same(resource.Group, group.Name);

        // A machine without the tag is somebody's machine, not something that is left.
        if (azure.MachinesKnown)
            foreach (var machine in azure.Machines.Where(m => ArmId.Same(m.ResourceGroup, group.Name) && !defined.Contains(m.Name)
                         && ArmId.Same(m.Tags.GetValueOrDefault(AzureTags.AutomatedLab), name)))
                yield return new LeftoverItem(machine.Id, $"Virtual machine '{machine.Name}'", $"Not in the definition of the lab, {PowerOf(machine)}")
                {
                    Kept = Kept(machine.Tags), Parts = [.. machine.Disks.Select(d => d.Id)],
                };

        foreach (var disk in azure.Disks.Where(d => IsHere(d) && d.MachineId is null && !disks.Contains(d.Name)))
            yield return new LeftoverItem(disk.Id, TitleOf(disk), $"{disk.SizeGb} GB, on no machine") { Kept = Kept(disk.Tags) };

        foreach (var address in azure.PublicAddresses.Where(a => IsHere(a) && a.UsedBy is null && !a.Name.StartsWith("lbip", StringComparison.OrdinalIgnoreCase)))
            yield return new LeftoverItem(address.Id, TitleOf(address), $"{address.Address}, used by nothing") { Kept = Kept(address.Tags) };

        foreach (var adapter in azure.Adapters.Where(a => IsHere(a) && a.MachineId is null && a.Tags.ContainsKey(AzureTags.AutomatedLab)
                     && !defined.Any(d => a.Name.StartsWith(d + "nic", StringComparison.OrdinalIgnoreCase))))
            yield return new LeftoverItem(adapter.Id, TitleOf(adapter), "On no machine, and free of charge") { Kept = Kept(adapter.Tags) };

        // Whether a disk is gone can only be told when all of them were read.
        if (azure.Problems.Count == 0)
            foreach (var snapshot in azure.Snapshots.Where(s => IsHere(s) && !azure.Disks.Any(d => ArmId.Same(d.Id, s.SourceId))))
                yield return new LeftoverItem(snapshot.Id, TitleOf(snapshot), $"{snapshot.SizeGb} GB, and its disk is gone") { Kept = Kept(snapshot.Tags) };
    }

    private static string TitleOf(AzureResource resource) => $"{ArmTypes.NameOf(ArmId.TypeOf(resource.Id))} '{resource.Name}'";

    private static string PowerOf(AzureMachine machine) =>
        machine.State == VmState.Running ? "running" : machine.IsBilledWhileOff ? "off, but still billed" : "off";

    // ---- Removing ----

    /// <summary>
    /// The plan that removes what is left in one resource group. It reads the group, the subscription and the
    /// definitions again, so it never rests on what a page showed.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Not signed in, or nothing is left there any more. An <see cref="ArmException"/> when Azure did not answer.
    /// </exception>
    public async Task<ChangePlan> RemoveAsync(string groupId, CancellationToken cancellationToken = default)
    {
        var api = new ArmApi(session.GetArmClient());
        var azure = await AzureReader.ReadAsync(api, session.Current, cancellationToken);
        var leftover = (await FindNowAsync(azure, cancellationToken)).FirstOrDefault(l => ArmId.Same(l.GroupId, groupId))
            ?? throw new InvalidOperationException($"Nothing is left over in '{ArmId.NameOf(groupId)}' any more.");

        var plan = new ArmPlanBuilder(session.Current,
            leftover.Kind == LeftoverKind.Lab ? $"Remove what is left of '{leftover.Lab}'" : $"Remove what '{leftover.Lab}' does not use any more",
            LabReview.ScopeOf(azure.SubscriptionId, leftover.Group)) // no lab job works on the group at the same time
        {
            Areas = [CapabilityArea.Azure, CapabilityArea.Cleanup],
            ConfirmationName = leftover.Lab,
        };

        if (leftover.Kept is not null) plan.Blockers.Add(leftover.Kept);
        else if (leftover.Kind == LeftoverKind.Lab) await AddGroupAsync(plan, api, azure, leftover, cancellationToken);
        else await AddPartsAsync(plan, api, azure, leftover, cancellationToken);

        await PlanCheck.AddAsync(plan, limits, cancellationToken);
        return plan.Build();
    }

    private static async Task AddGroupAsync(ArmPlanBuilder plan, ArmApi api, AzureInventory azure, AzureLeftover leftover, CancellationToken cancellationToken)
    {
        var tags = azure.Groups.First(g => ArmId.Same(g.Id, leftover.GroupId)).Tags;
        var content = await LabContent.ReadAsync(api, azure.SubscriptionId, leftover.Group, new LabMark(leftover.Lab, tags[AzureTags.Lab]), azure.Snapshots, cancellationToken);
        if (!content.Exists || await api.GetAsync(leftover.GroupId, cancellationToken) is not { } live) return;

        plan.Summary = "Azure deletes the resource group with everything in it.";
        plan.Blockers.AddRange(content.FindObstacles(azure.Networks));
        plan.Warnings.AddRange(content.FindBrokenPeerings(azure.Networks));
        if (azure.Machines.Where(m => ArmId.Same(m.ResourceGroup, leftover.Group) && m.State == VmState.Running).Select(m => m.Name).ToList() is { Count: > 0 } running)
            plan.Warnings.Add($"Running at the moment: {string.Join(", ", running)}.");
        plan.Warnings.Add("If you have moved the definition of this lab to another computer, the lab is still in use there.");

        plan.DeleteGroup(leftover.GroupId, live, [.. content.Resources.Select(r => r.Id)], "Everything in it is lost.", $"tags.{AzureTags.Lab}");
    }

    private async Task AddPartsAsync(ArmPlanBuilder plan, ArmApi api, AzureInventory azure, AzureLeftover leftover, CancellationToken cancellationToken)
    {
        var items = leftover.Items.Where(i => i.Kept is null).ToList();
        if (items.Count == 1) plan.ConfirmationName = ArmId.NameOf(items[0].Id);

        foreach (var item in items)
        {
            if (azure.Machines.FirstOrDefault(m => ArmId.Same(m.Id, item.Id)) is { } machine)
            {
                await machines.AddDeleteAsync(plan, machine, cancellationToken);
                continue;
            }

            // The second value is empty now. When something uses the resource by the time the plan runs, it stays.
            if (await api.GetAsync(item.Id, cancellationToken) is not { } live) continue;
            _ = ArmId.TypeOf(item.Id).ToUpperInvariant() switch
            {
                "MICROSOFT.COMPUTE/DISKS" => plan.Delete(item.Id, live, "The data on it is lost.", "properties.uniqueId", "managedBy"),
                "MICROSOFT.NETWORK/PUBLICIPADDRESSES" => plan.Delete(item.Id, live, "Azure gives the address to someone else.", "properties.resourceGuid", "properties.ipConfiguration"),
                "MICROSOFT.NETWORK/NETWORKINTERFACES" => plan.Delete(item.Id, live, "Nothing uses it.", "properties.resourceGuid", "properties.virtualMachine"),
                _ => plan.Delete(item.Id, live, "The copy of the disk is lost.", "properties.uniqueId"),
            };
        }

        if (leftover.Items.Where(i => i.Kept is not null).Select(i => i.Title).ToList() is { Count: > 0 } kept)
            plan.Warnings.Add($"Left alone, because nothing proves whose it is: {string.Join(", ", kept)}.");
    }
}
