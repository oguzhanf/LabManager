using LabManager.App.Design;
using LabManager.Core.Networking;

namespace LabManager.App.ViewModels;

/// <summary>A row of the address plan: a range, and who uses it. Updated in place.</summary>
public sealed class RangeItem : ObservableItem
{
    internal RangeItem(UsedRange range) => Source = range;

    internal UsedRange Source { get; private set; }

    public string Range => Source.Range.ToString();
    public string Size => SizeOf(Source.Range.Length);
    public string Owner => Source.Owner;
    public string Description => Source.Description;

    /// <summary>What it is when it is no network of its own, for a tag.</summary>
    public string Tag => Source.Use switch { AddressUse.Container => "NAT range", AddressUse.Remote => "Elsewhere", _ => "" };

    public StatusLook? Look => Source.HasConflict ? new(StatusKind.Critical, "Conflict") : !Source.Exists ? new(StatusKind.Neutral, "Planned") : null;
    public bool HasLook => Look is not null;

    internal void Update(UsedRange range)
    {
        Source = range;
        RaiseAll();
    }

    /// <summary>"254 addresses": how many computers fit in a network of this length.</summary>
    internal static string SizeOf(int length) => length switch
    {
        32 => "1 address",
        31 => "2 addresses",
        _ => $"{(1L << (32 - length)) - 2:N0} addresses",
    };

    public override string ToString() => string.Join(", ", new[] { Range, Owner, Tag, Look?.Text ?? "" }.Where(t => t.Length > 0));
}

/// <summary>All claims for the same addresses of one network, such as the definition of a lab and this host's address in it.</summary>
internal sealed record UsedRange(string Network, Ipv4Prefix Range, IReadOnlyList<AddressClaim> Claims, bool HasConflict)
{
    public string Owner => Capitalize(Claims[0].Owner);
    public string Description => string.Join("  ·  ", Claims.Select(c => c.Description).Where(d => d.Length > 0).Distinct());
    public AddressUse Use => Claims[0].Use;
    public bool Exists => Claims.Any(c => c.Exists);
    public bool IsHere => Claims[0].Zone == AddressClaim.HostZone;

    public static IReadOnlyList<UsedRange> From(AddressPlan plan)
    {
        var conflicts = plan.Overlaps.Where(o => o.IsConflict).SelectMany(o => new[] { o.First, o.Second }).Select(c => (c.Network.ToLowerInvariant(), c.Range)).ToHashSet();

        return plan.Claims.GroupBy(c => (Network: c.Network.ToLowerInvariant(), c.Range))
            .Select(g => new UsedRange(g.Key.Network, g.Key.Range, g.ToList(), conflicts.Contains(g.Key))).ToList();
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpper(text[0]) + text[1..];
}