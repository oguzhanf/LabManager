namespace LabManager.Hybrid.Plans;

/// <summary>What the parts of a link that cost money cost per hour in one region.</summary>
public sealed record LinkPrices
{
    /// <summary>ISO 4217 code: "USD".</summary>
    public required string Currency { get; init; }

    /// <summary>By the name of the gateway size. A size without an entry has no known price.</summary>
    public required IReadOnlyDictionary<string, decimal> GatewayPerHour { get; init; }

    /// <summary>A Standard public IP. Null when its price is not known.</summary>
    public decimal? PublicIpPerHour { get; init; }

    /// <summary>Where the prices come from and when they were read, for the user.</summary>
    public required string Basis { get; init; }

    /// <summary>A month is 730 hours, as in Azure's own price calculator.</summary>
    public const int HoursPerMonth = 730;

    public decimal? GatewayPerMonth(string size) =>
        GatewayPerHour.TryGetValue(size, out var price) ? decimal.Round(price * HoursPerMonth, 2) : null;

    public decimal? PublicIpPerMonth => PublicIpPerHour is { } price ? decimal.Round(price * HoursPerMonth, 2) : null;

    /// <summary>What a gateway of this size and its public IP cost together. Null when one of the prices is not known.</summary>
    public decimal? TogetherPerMonth(string size) => GatewayPerMonth(size) + PublicIpPerMonth;
}

/// <summary>Looks up prices. The Azure part of the app has the real lookup.</summary>
public interface ILinkPrices
{
    /// <param name="region">"westeurope".</param>
    Task<LinkPrices> GetAsync(string region, CancellationToken ct);
}

/// <summary>
/// List prices of one region on one day, for as long as no lookup is connected. They are an order of magnitude for
/// other regions, and the text says so.
/// </summary>
public sealed class ListPrices : ILinkPrices
{
    public static LinkPrices WestEurope { get; } = new()
    {
        Currency = "USD",
        GatewayPerHour = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["Basic"] = 0.036m, ["VpnGw1AZ"] = 0.21m, ["VpnGw2AZ"] = 0.54m, ["VpnGw3AZ"] = 1.38m, ["VpnGw4AZ"] = 2.31m, ["VpnGw5AZ"] = 4.02m,
        },
        PublicIpPerHour = 0.005m,
        Basis = "List prices in West Europe on 2026-12-29. Your region and contract can differ.",
    };

    public Task<LinkPrices> GetAsync(string region, CancellationToken ct) => Task.FromResult(WestEurope);
}
