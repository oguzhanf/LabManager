using System.Text.Json.Nodes;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Machines;
using LabManager.Core.Models;

namespace LabManager.Azure.Labs;

public enum ResourceOwner
{
    /// <summary>Proven to be a part of the lab.</summary>
    Lab,

    /// <summary>A part of a hybrid link.</summary>
    Link,

    /// <summary>Nothing says whose it is.</summary>
    Unknown,
}

/// <summary>One resource in the group of a lab.</summary>
public sealed record LabResource(string Id, string Type, string Name, ResourceOwner Owner)
{
    /// <summary>"Virtual machine 'azlab1-DC1'"</summary>
    public string Title => $"{ArmTypes.NameOf(Type)} '{Name}'";
}

/// <summary>What tells the resources of one lab from those of another.</summary>
/// <param name="Id">The ID Lab Manager gave the lab. Empty for a lab made outside Lab Manager.</param>
/// <param name="Definition">Null for a lab whose definition is gone.</param>
public sealed record LabMark(string Name, string Id, Lab? Definition = null)
{
    public static LabMark Of(Lab lab) => new(lab.Name, lab.LabManagerId, lab);
}

/// <summary>
/// A resource group, judged for one lab: does it belong to the lab, and does everything in it?
///
/// Only proof counts. The group is the lab's when it carries the lab's ID. A resource in it is the lab's when it
/// carries the lab's tag, or when Azure says that it is a part of a machine that does: its disk, its schedule, an
/// extension. A name that looks right proves nothing.
/// </summary>
public sealed record LabContent
{
    public required string Group { get; init; }

    /// <summary>False when there is no such resource group.</summary>
    public required bool Exists { get; init; }

    /// <summary>Why it is not certain that the group is the lab's. Null when it is.</summary>
    public string? Doubt { get; init; }

    public IReadOnlyList<LabResource> Resources { get; init; } = [];

    public IEnumerable<LabResource> OwnedBy(ResourceOwner owner) => Resources.Where(r => r.Owner == owner);

    public bool Has(string type, string name) => Resources.Any(r => ArmId.Same(r.Type, type) && ArmId.Same(r.Name, name));

    /// <param name="snapshots">Snapshots carry no tag. This says which disks they were made from.</param>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public static async Task<LabContent> ReadAsync(
        ArmApi api, string subscriptionId, string group, LabMark lab, IReadOnlyList<AzureSnapshot> snapshots, CancellationToken cancellationToken = default)
    {
        var id = ArmId.Group(subscriptionId, group);
        if (await api.GetAsync(id, cancellationToken) is not { } found) return new LabContent { Group = group, Exists = false };

        var resources = await api.ListAsync($"{id}/resources", ArmTypes.Get(ArmTypes.ResourceGroups).ApiVersion, cancellationToken);
        return new LabContent
        {
            Group = found.Name(), Exists = true,
            Doubt = FindDoubt(found.Name(), found.Tags(), lab, resources),
            Resources = Judge(lab, resources, snapshots),
        };
    }

    private static string? FindDoubt(string group, IReadOnlyDictionary<string, string> tags, LabMark lab, IReadOnlyList<JsonObject> resources)
    {
        var mark = tags.GetValueOrDefault(AzureTags.Lab, "");
        if (lab.Id.Length > 0)
            return ArmId.Same(mark, lab.Id) ? null : $"The group carries {(mark.Length > 0 ? "the ID of another lab" : "no ID of a lab")}.";
        if (mark.Length > 0) return "The group carries the ID of a lab, and the definition on this computer has none.";
        if (lab.Definition is null) return "Nothing on this computer defines the lab.";

        // A lab made outside Lab Manager has no ID. Then its definition has to name this group and everything in it.
        if (!ArmId.Same(lab.Definition.Azure?.ResourceGroup, group)) return $"The definition names '{lab.Definition.Azure?.ResourceGroup}' as the group of the lab.";
        var known = lab.Definition.Machines.Select(m => m.ResourceName).Concat(lab.Definition.Networks.Select(n => n.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var others = resources.Where(r => (Is(r, ArmTypes.VirtualMachines) || Is(r, ArmTypes.VirtualNetworks)) && !known.Contains(r.Name())).Select(r => r.Name()).ToList();
        return others.Count == 0 ? null : $"The definition does not have these machines or networks: {string.Join(", ", others)}.";
    }

    internal static IReadOnlyList<LabResource> Judge(LabMark lab, IReadOnlyList<JsonObject> resources, IReadOnlyList<AzureSnapshot> snapshots)
    {
        bool IsLink(JsonObject r) => r.Tags().ContainsKey(AzureTags.Link);
        bool IsMarked(JsonObject r) => !IsLink(r) && (ArmId.Same(r.Tags().GetValueOrDefault(AzureTags.AutomatedLab), lab.Name)
            || (lab.Id.Length > 0 && ArmId.Same(r.Tags().GetValueOrDefault(AzureTags.Lab), lab.Id)));

        var machines = resources.Where(r => Is(r, ArmTypes.VirtualMachines) && IsMarked(r)).Select(r => r.Id()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var disks = resources.Where(r => Is(r, ArmTypes.ManagedDisks) && (IsMarked(r) || machines.Contains(r.Text("managedBy"))))
            .Select(r => r.Id()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool IsPart(string id) => disks.Contains(id)
            || machines.Any(m => id.StartsWith(m + "/", StringComparison.OrdinalIgnoreCase) || ArmId.Same(id, AzureMachinePlans.ScheduleOf(m)))
            || snapshots.Any(s => ArmId.Same(s.Id, id) && disks.Contains(s.SourceId));

        return [.. resources.Select(r => new LabResource(r.Id(), r.Text("type"), r.Name(),
            IsLink(r) ? ResourceOwner.Link : IsMarked(r) || IsPart(r.Id()) ? ResourceOwner.Lab : ResourceOwner.Unknown))];
    }

    private static bool Is(JsonObject resource, string type) => ArmId.Same(resource.Text("type"), type);
}
