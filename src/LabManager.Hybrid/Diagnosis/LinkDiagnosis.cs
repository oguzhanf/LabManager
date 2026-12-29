using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;

namespace LabManager.Hybrid.Diagnosis;

public enum CheckResult
{
    Fine,

    /// <summary>The link works in spite of it, but it should change: a retired size, a key that everyone knows.</summary>
    Warning,

    Problem,

    /// <summary>It could not be looked at. <see cref="LinkCheck.Text"/> says why.</summary>
    NotChecked,

    /// <summary>The link does not have this, so there is nothing to check.</summary>
    NotUsed,
}

/// <summary>One thing that was looked at, with what was seen.</summary>
public sealed record LinkCheck
{
    /// <summary>Stays the same between versions: "public-address".</summary>
    public required string Id { get; init; }

    /// <summary>"Public address of the Hyper-V end".</summary>
    public required string Title { get; init; }

    public required CheckResult Result { get; init; }

    /// <summary>What was found, in a sentence or two.</summary>
    public required string Text { get; init; }

    /// <summary>What was seen at either end, one fact each.</summary>
    public IReadOnlyList<string> Evidence { get; init; } = [];

    /// <summary>What a plan can put right. None when only the user can.</summary>
    public LinkAspects Repair { get; init; }

    /// <summary>What the user can do where a plan cannot help.</summary>
    public string? Advice { get; init; }
}

/// <summary>The result of looking at both ends of a link.</summary>
public sealed record LinkDiagnosis
{
    public const string TunnelId = "tunnel";

    public required DateTimeOffset At { get; init; }

    /// <summary>Whether the tunnel is up. The gateway machine's word counts more than Azure's, which is minutes old.</summary>
    public required bool IsConnected { get; init; }

    /// <summary>In the order in which one thing depends on the other, so the first problem is the likeliest cause.</summary>
    public required IReadOnlyList<LinkCheck> Checks { get; init; }

    /// <summary>The link as it should be: as it is, with everything corrected that a plan can correct.</summary>
    public required LinkDefinition Wanted { get; init; }

    public IEnumerable<LinkCheck> Problems => Checks.Where(c => c.Result == CheckResult.Problem);

    /// <summary>The likeliest cause. That the tunnel is down is only one when nothing explains it.</summary>
    public LinkCheck? Cause => Problems.OrderBy(c => c.Id == TunnelId).FirstOrDefault();

    /// <summary>False when something could not be looked at. Then "no problem found" does not mean that there is none.</summary>
    public bool IsComplete => Checks.All(c => c.Result != CheckResult.NotChecked);

    /// <summary>What a plan can put right about the problems.</summary>
    public LinkAspects Repair => Problems.Aggregate(LinkAspects.None, (all, check) => all | check.Repair);

    public string Summary
    {
        get
        {
            if (Cause is { } cause) return cause.Text;
            var state = IsConnected ? "The tunnel is up" : "The tunnel is down";
            var open = Checks.Count(c => c.Result == CheckResult.NotChecked);
            return open == 0 ? $"{state}, and no problem was found."
                : $"{state}. No problem was found, but {(open == 1 ? "one check" : $"{open} checks")} could not be made.";
        }
    }
}

/// <summary>
/// The link as it really is. What Lab Manager wrote down only fills in what cannot be read, so a change that someone made
/// in Azure is not undone by a repair of something else.
/// </summary>
public static class CurrentLink
{
    public static LinkDefinition Of(LinkDefinition link, LinkFacts facts)
    {
        var (gateway, connection, localGateway) = (facts.Gateway.Value, facts.Connection.Value, facts.LocalGateway.Value);

        return link with
        {
            Encryption = connection is null ? link.Encryption : connection.Encryption,
            Azure = link.Azure with
            {
                GatewayId = gateway?.Id ?? link.Azure.GatewayId,
                GatewaySize = gateway?.Size ?? link.Azure.GatewaySize,
                PublicIpId = gateway?.PublicIpId ?? link.Azure.PublicIpId,
            },
            HyperV = localGateway is null ? link.HyperV with { PublicEndpoint = Renew(link.HyperV.PublicEndpoint, facts) } : link.HyperV with
            {
                Networks = [.. localGateway.Networks.Union(link.HyperV.Networks)],
                PublicEndpoint = EndpointOf(localGateway, facts) is var live && live.ToString() == link.HyperV.PublicEndpoint.ToString() ? link.HyperV.PublicEndpoint : live,
            },
        };
    }

    /// <summary>
    /// Azure does not know the address yet, for example because the first plan stopped before that. It can have changed since
    /// then, so what is seen now counts, unless the user entered it.
    /// </summary>
    private static PublicEndpoint Renew(PublicEndpoint endpoint, LinkFacts facts) =>
        endpoint is { DnsName: null, Source: not PublicAddressSource.Entered } && facts.PublicAddress.Value is { Single: { } seen, Source: var source }
            ? new PublicEndpoint { Address = seen, Source = source } : endpoint;

    private static PublicEndpoint EndpointOf(LocalGatewayFacts localGateway, LinkFacts facts)
    {
        if (localGateway.DnsName is { } name) return new PublicEndpoint { DnsName = name };
        Core.Networking.Ipv4Address? address = Core.Networking.Ipv4Address.TryParse(localGateway.Address, out var known) ? known : null;
        var isSeen = address is not null && facts.PublicAddress.Value is { Source: PublicAddressSource.Machine } seen && seen.Single == address;
        return new PublicEndpoint { Address = address, Source = isSeen ? PublicAddressSource.Machine : PublicAddressSource.Entered };
    }
}
