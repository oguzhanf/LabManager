using System.Globalization;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using LabManager.Core.Plans;

namespace LabManager.Azure.Prices;

/// <summary>
/// Azure's public price list. It needs no sign-in, and it does not know discounts of an agreement.
///
/// Every method gives one line of a <see cref="CostEstimate"/> for a full month of running all the time. An item
/// without a price has none in its line, which makes the estimate incomplete. It is never counted as free.
///
/// One instance serves the whole app, from any thread.
/// </summary>
public sealed partial class AzurePrices : IDisposable
{
    public const string Currency = "USD";
    public const int HoursPerMonth = 730;

    private static readonly Uri Address = new("https://prices.azure.com/api/retail/prices");
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(12);

    /// <summary>Sizes of managed disks, in GB, with the number of their price tier: S10, E10 or P10 is 128 GB.</summary>
    private static readonly (int Gb, int Tier)[] DiskTiers =
    [
        (4, 1), (8, 2), (16, 3), (32, 4), (64, 6), (128, 10), (256, 15), (512, 20), (1024, 30), (2048, 40), (4096, 50),
        (8192, 60), (16384, 70), (32767, 80),
    ];

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset ReadAt, Task<IReadOnlyList<Item>> Items)> _read = [];

    public AzurePrices() : this(new HttpClientHandler()) { }

    /// <param name="handler">Answers instead of the price list, for tests and sample data.</param>
    public AzurePrices(HttpMessageHandler handler, TimeProvider? clock = null)
    {
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        _clock = clock ?? TimeProvider.System;
    }

    public void Dispose() => _http.Dispose();

    // ---- Lines ----

    /// <param name="item">What the line is about: "Virtual machine 'web1'".</param>
    /// <param name="region">"westeurope"</param>
    /// <param name="size">"Standard_D2s_v5"</param>
    public async Task<CostLine> MachineAsync(string item, string region, string size, bool windows, CancellationToken cancellationToken = default)
    {
        var read = await FindAsync(
            $"serviceName eq 'Virtual Machines' and armRegionName eq '{Name(region)}' and armSkuName eq '{Name(size)}'",
            i => IsMachine(i) && IsWindows(i) == windows, cancellationToken);
        return Hourly(item, read, 1, $"{size}, ", " while it runs");
    }

    /// <summary>What each size costs per hour in a region. Slower than single prices: the list is long.</summary>
    public async Task<IReadOnlyDictionary<string, decimal>> MachineSizesAsync(string region, bool windows, CancellationToken cancellationToken = default)
    {
        var items = await ReadAsync($"serviceName eq 'Virtual Machines' and armRegionName eq '{Name(region)}'").WaitAsync(cancellationToken);
        return items.Where(i => IsMachine(i) && IsWindows(i) == windows)
            .GroupBy(i => i.ArmSkuName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Min(i => i.RetailPrice), StringComparer.OrdinalIgnoreCase);
    }

    /// <param name="sku">"Standard_LRS", "StandardSSD_LRS" or "Premium_LRS".</param>
    public async Task<CostLine> DiskAsync(string item, string region, string sku, int sizeGb, CancellationToken cancellationToken = default)
    {
        var (letter, product) = sku.ToUpperInvariant() switch
        {
            "STANDARD_LRS" => ("S", "Standard HDD Managed Disks"),
            "STANDARDSSD_LRS" => ("E", "Standard SSD Managed Disks"),
            "PREMIUM_LRS" => ("P", "Premium SSD Managed Disks"),
            _ => ("", ""),
        };

        // Azure bills the next larger tier. The smallest one of a standard HDD is 32 GB.
        var tier = DiskTiers.FirstOrDefault(t => t.Gb >= sizeGb && (letter != "S" || t.Gb >= 32));
        if (letter.Length == 0 || tier.Tier == 0) return new CostLine(item, null, $"No price is known for a {sizeGb} GB disk of type {sku}.");

        var read = await FindAsync(
            $"serviceName eq 'Storage' and armRegionName eq '{Name(region)}' and meterName eq '{letter}{tier.Tier} LRS Disk'",
            i => i.ProductName == product, cancellationToken);
        return Monthly(item, read, $"{product.Replace(" Managed Disks", "")}, {tier.Gb} GB, also while the machine is stopped");
    }

    public async Task<CostLine> PublicAddressAsync(string item, string region, CancellationToken cancellationToken = default) =>
        Hourly(item, await FindAsync(
            $"serviceName eq 'Virtual Network' and armRegionName eq '{Name(region)}' and meterName eq 'Standard IPv4 Static Public IP'",
            _ => true, cancellationToken), 1);

    public async Task<CostLine> NatGatewayAsync(string item, CancellationToken cancellationToken = default) =>
        Hourly(item, await FindAsync("serviceName eq 'NAT Gateway' and armRegionName eq 'Global'",
            i => i.MeterName == "Standard Gateway", cancellationToken), 1);

    /// <param name="rules">Load balancing and outbound rules. Inbound NAT rules do not count.</param>
    public async Task<CostLine> LoadBalancerAsync(string item, int rules, CancellationToken cancellationToken = default)
    {
        const int included = 5;
        if (rules == 0) return new CostLine(item, 0, "Free without load balancing or outbound rules");

        const string filter = "serviceName eq 'Load Balancer' and armRegionName eq 'Global'";
        var first = await FindAsync(filter, i => i.MeterName == "Standard Included LB Rules and Outbound Rules", cancellationToken);
        if (rules <= included) return Hourly(item, first, 1);

        var more = await FindAsync(filter, i => i.MeterName == "Standard Overage LB Rules and Outbound Rules", cancellationToken);
        return Sum(item, Hourly(item, first, 1), Hourly(item, more, rules - included));
    }

    /// <param name="sku">"Developer", "Basic", "Standard" or "Premium".</param>
    /// <param name="instances">Two are part of the price.</param>
    public async Task<CostLine> BastionAsync(string item, string region, string sku, int instances = 2, CancellationToken cancellationToken = default)
    {
        const int included = 2;
        if (sku.Equals("Developer", StringComparison.OrdinalIgnoreCase)) return new CostLine(item, 0, "The Developer tier is free");

        var filter = $"serviceName eq 'Azure Bastion' and armRegionName eq '{Name(region)}'";
        var first = await FindAsync(filter, i => Is(i.MeterName, $"{sku} Gateway"), cancellationToken);
        if (instances <= included) return Hourly(item, first, 1);

        var more = await FindAsync(filter, i => Is(i.MeterName, $"{sku} Additional Gateway"), cancellationToken);
        return Sum(item, Hourly(item, first, 1), Hourly(item, more, instances - included));
    }

    /// <param name="sku">"VpnGw1AZ", or "Basic".</param>
    /// <param name="tunnels">Site-to-site connections. Ten are part of the price.</param>
    public async Task<CostLine> VpnGatewayAsync(string item, string region, string sku, int tunnels = 1, CancellationToken cancellationToken = default)
    {
        const int included = 10;
        var filter = $"serviceName eq 'VPN Gateway' and armRegionName eq '{Name(region)}'";
        var gateway = await FindAsync(filter, i => Is(i.SkuName, sku) && (Is(i.MeterName, sku) || Is(i.MeterName, $"{sku} Gateway")), cancellationToken);
        if (tunnels <= included) return Hourly(item, gateway, 1);

        var more = await FindAsync(filter, i => Is(i.SkuName, sku) && i.MeterName == "S2S Connection", cancellationToken);
        return Sum(item, Hourly(item, gateway, 1), Hourly(item, more, tunnels - included));
    }

    public async Task<CostLine> PrivateZoneAsync(string item, CancellationToken cancellationToken = default) =>
        Monthly(item, await FindAsync("serviceName eq 'Azure DNS' and meterName eq 'Private Zone'",
            i => string.IsNullOrEmpty(i.ArmRegionName), cancellationToken), "The same in every region"); // US Government has its own

    /// <param name="notIncluded">What the plan can also cost: "Data the NAT gateway processes".</param>
    public CostEstimate Estimate(IEnumerable<CostLine> lines, params string[] notIncluded) => new()
    {
        Currency = Currency,
        Lines = [.. lines],
        Basis = $"Azure's public price list, read on {_clock.GetLocalNow():d}, for a month of running all the time. Discounts of an agreement are not known.",
        NotIncluded = [.. notIncluded, "Data transfer out of Azure", "Taxes"],
    };

    // ---- Reading ----

    private sealed record Item
    {
        public string? ArmRegionName { get; init; }
        public string? ArmSkuName { get; init; }
        public string SkuName { get; init; } = "";
        public string MeterName { get; init; } = "";
        public string ProductName { get; init; } = "";
        public decimal RetailPrice { get; init; }
        public decimal TierMinimumUnits { get; init; }
        public bool IsPrimaryMeterRegion { get; init; }
        public DateTimeOffset EffectiveStartDate { get; init; }
    }

    private sealed record Page
    {
        public IReadOnlyList<Item> Items { get; init; } = [];
        public string? NextPageLink { get; init; }
    }

    /// <summary>A price, or why there is none.</summary>
    private readonly record struct Found(decimal? Price, string Problem = "");

    private async Task<Found> FindAsync(string filter, Func<Item, bool> isIt, CancellationToken cancellationToken)
    {
        IReadOnlyList<Item> items;
        try
        {
            items = await ReadAsync(filter).WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !cancellationToken.IsCancellationRequested)
        {
            return new Found(null, "The price list could not be read");
        }

        // A price can start at a number of units: the first of them is what a lab pays.
        var item = items.Where(isIt).OrderBy(i => i.TierMinimumUnits).ThenByDescending(i => i.IsPrimaryMeterRegion)
            .ThenByDescending(i => i.EffectiveStartDate).FirstOrDefault();
        return item is null ? new Found(null, "The price list has no price for it") : new Found(item.RetailPrice);
    }

    /// <summary>One request per filter, shared by everyone who asks. A failed one is not kept.</summary>
    private async Task<IReadOnlyList<Item>> ReadAsync(string filter)
    {
        Task<IReadOnlyList<Item>> reading;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_read.TryGetValue(filter, out var known) && now - known.ReadAt < Fresh) reading = known.Items;
            else _read[filter] = (now, reading = RequestAsync(filter));
        }

        try
        {
            return await reading;
        }
        catch
        {
            lock (_gate) if (_read.TryGetValue(filter, out var failed) && failed.Items == reading) _read.Remove(filter);
            throw;
        }
    }

    private async Task<IReadOnlyList<Item>> RequestAsync(string filter)
    {
        var items = new List<Item>();
        Uri? next = new($"{Address}?api-version=2023-01-01-preview&currencyCode={Currency}&$filter=" +
            Uri.EscapeDataString($"{filter} and priceType eq 'Consumption'"));

        while (next is not null)
        {
            var page = await _http.GetFromJsonAsync<Page>(next).ConfigureAwait(false) ?? new Page();
            items.AddRange(page.Items);
            next = Uri.TryCreate(page.NextPageLink, UriKind.Absolute, out var link) && link.Host == Address.Host ? link : null;
        }

        return items;
    }

    /// <summary>The same size is also sold as a cloud service, as spot capacity and with low priority.</summary>
    private static bool IsMachine(Item item) =>
        item.ArmSkuName is { Length: > 0 } && item.ProductName.StartsWith("Virtual Machines ", StringComparison.Ordinal)
        && !item.SkuName.EndsWith(" Spot", StringComparison.Ordinal) && !item.SkuName.EndsWith(" Low Priority", StringComparison.Ordinal);

    private static bool IsWindows(Item item) => item.ProductName.EndsWith(" Windows", StringComparison.Ordinal);

    private static bool Is(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Names go into the filter of a request, so they may not hold anything else.</summary>
    private static string Name(string name) =>
        PlainName().IsMatch(name) ? name : throw new ArgumentException($"'{name}' is not the name of a region or size.");

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex PlainName();

    // ---- Lines from prices ----

    private static CostLine Hourly(string item, Found found, int count, string before = "", string after = "")
    {
        if (found.Price is not { } price) return new CostLine(item, null, found.Problem);
        var each = string.Create(CultureInfo.InvariantCulture, $"{price:0.####} {Currency} per hour");
        return new CostLine(item, Math.Round(price * count * HoursPerMonth, 2), $"{before}{(count > 1 ? $"{count} x " : "")}{each}{after}");
    }

    private static CostLine Monthly(string item, Found found, string detail) =>
        found.Price is { } price ? new CostLine(item, Math.Round(price, 2), detail) : new CostLine(item, null, found.Problem);

    private static CostLine Sum(string item, CostLine first, CostLine more) =>
        first.Monthly is { } a && more.Monthly is { } b ? new CostLine(item, a + b, $"{first.Detail}, and {more.Detail} on top")
        : new CostLine(item, null, first.Monthly is null ? first.Detail : more.Detail);
}
