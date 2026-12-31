using LabManager.Azure.Prices;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Plans;

/// <summary>What the parts of a link that cost money cost in one region, for a full month.</summary>
public sealed record LinkPrices
{
    /// <summary>The price of a gateway covers this many links.</summary>
    public const int LinksIncluded = 10;

    /// <summary>ISO 4217 code: "USD".</summary>
    public required string Currency { get; init; }

    /// <summary>By the name of the gateway size. A size without an entry has no known price.</summary>
    public required IReadOnlyDictionary<string, decimal> Gateways { get; init; }

    /// <summary>A Standard public IP. Null when its price is not known.</summary>
    public decimal? PublicIpPerMonth { get; init; }

    /// <summary>Each link after the first <see cref="LinksIncluded"/>. Null when its price is not known.</summary>
    public decimal? MoreLinkPerMonth { get; init; }

    /// <summary>Where the prices come from and when they were read, for the user.</summary>
    public required string Basis { get; init; }

    public decimal? GatewayPerMonth(string size) => Gateways.TryGetValue(size, out var price) ? price : null;

    /// <summary>What a gateway of this size and its public IP cost together. Null when one of the prices is not known.</summary>
    public decimal? TogetherPerMonth(string size) => GatewayPerMonth(size) + PublicIpPerMonth;
}

/// <summary>Looks up prices.</summary>
public interface ILinkPrices
{
    /// <param name="region">"westeurope".</param>
    /// <exception cref="InvalidOperationException">There are no prices for the region, or they could not be read.</exception>
    Task<LinkPrices> GetAsync(string region, CancellationToken ct);
}

/// <summary>Azure's public price list.</summary>
public sealed class AzureLinkPrices(AzurePrices prices) : ILinkPrices
{
    public async Task<LinkPrices> GetAsync(string region, CancellationToken ct)
    {
        // One request answers for all sizes of the region.
        var gateways = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var problem = "";
        foreach (var size in GatewaySizes.All)
        {
            var line = await prices.VpnGatewayAsync("VPN gateway", region, size.Name, cancellationToken: ct);
            if (line.Monthly is { } price) gateways[size.Name] = price;
            else problem = line.Detail;
        }
        if (gateways.Count == 0) throw new InvalidOperationException($"There are no prices of VPN gateways in {region}. {problem}.");

        // A Basic gateway cannot have more. For the others, each further link costs the same.
        var more = await prices.VpnGatewayAsync("VPN gateway", region, GatewaySizes.VpnGw1AZ, LinkPrices.LinksIncluded + 1, ct);
        return new LinkPrices
        {
            Currency = AzurePrices.Currency, Gateways = gateways,
            PublicIpPerMonth = (await prices.PublicAddressAsync("Public IP address", region, ct)).Monthly,
            MoreLinkPerMonth = more.Monthly - gateways.GetValueOrDefault(GatewaySizes.VpnGw1AZ),
            Basis = prices.Estimate([]).Basis,
        };
    }
}

/// <summary>
/// List prices of one region on one day, for when Azure's price list cannot be read. They are an order of magnitude for
/// other regions, and the text says so.
/// </summary>
public static class ListPrices
{
    public static LinkPrices WestEurope { get; } = new()
    {
        Currency = "USD",
        Gateways = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["Basic"] = PerMonth(0.036m), ["VpnGw1AZ"] = PerMonth(0.21m), ["VpnGw2AZ"] = PerMonth(0.54m), ["VpnGw3AZ"] = PerMonth(1.38m),
            ["VpnGw4AZ"] = PerMonth(2.31m), ["VpnGw5AZ"] = PerMonth(4.02m),
        },
        PublicIpPerMonth = PerMonth(0.005m),
        MoreLinkPerMonth = PerMonth(0.015m),
        Basis = "List prices in West Europe on 2026-12-29. Your region and contract can differ.",
    };

    private static decimal PerMonth(decimal perHour) => decimal.Round(perHour * AzurePrices.HoursPerMonth, 2);
}
