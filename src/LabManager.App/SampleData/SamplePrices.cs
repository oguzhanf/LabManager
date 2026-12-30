using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

namespace LabManager.App.SampleData;

/// <summary>
/// Answers instead of Azure's public price list, with made-up prices. It applies the filter of a request the way the
/// real list does. The tests of LabManager.Azure use it with their own entries.
/// </summary>
internal sealed class SamplePrices(IEnumerable<object> entries) : HttpMessageHandler
{
    /// <summary>The region of an entry that costs the same everywhere in the sample data.</summary>
    private const string AnyRegion = "*";

    private readonly IReadOnlyList<JsonElement> _entries = [.. entries.Select(e => JsonSerializer.SerializeToElement(e))];

    public SamplePrices() : this(Everyday()) { }

    public bool Offline { get; set; }
    public int Requests { get; private set; }

    /// <summary>The real list gives 1000 entries at a time.</summary>
    public int PageSize { get; init; } = 1000;

    public static object Entry(
        string service, string region, string product, string sku, string meter, decimal price, string armSku = "", int tier = 0) => new
    {
        serviceName = service, armRegionName = region, productName = product, skuName = sku, meterName = meter, retailPrice = price,
        armSkuName = armSku, tierMinimumUnits = tier, isPrimaryMeterRegion = true, effectiveStartDate = "2025-01-01T00:00:00Z",
    };

    private static IEnumerable<object> Everyday()
    {
        (string Size, string Series, decimal Linux, decimal Windows)[] machines =
        [
            ("Standard_B2ms", "BS", 0.096m, 0.105m), ("Standard_B4ms", "BS", 0.192m, 0.209m), ("Standard_D2s_v5", "Dsv5", 0.115m, 0.207m),
            ("Standard_D4s_v5", "Dsv5", 0.23m, 0.414m), ("Standard_D8s_v5", "Dsv5", 0.46m, 0.828m), ("Standard_D2ds_v5", "Ddsv5", 0.136m, 0.228m),
            ("Standard_D4ds_v5", "Ddsv5", 0.272m, 0.456m), ("Standard_E2s_v5", "Esv5", 0.152m, 0.244m), ("Standard_E4s_v5", "Esv5", 0.304m, 0.488m),
            ("Standard_F2s_v2", "FSv2", 0.097m, 0.189m),
        ];
        foreach (var (size, series, linux, windows) in machines)
        {
            yield return Entry("Virtual Machines", AnyRegion, $"Virtual Machines {series} Series", size, size, linux, size);
            yield return Entry("Virtual Machines", AnyRegion, $"Virtual Machines {series} Series Windows", size, size, windows, size);
        }

        (string Product, string Letter, decimal PerGb)[] disks = [("Standard HDD Managed Disks", "S", 0.045m), ("Standard SSD Managed Disks", "E", 0.075m), ("Premium SSD Managed Disks", "P", 0.17m)];
        foreach (var (product, letter, perGb) in disks)
            foreach (var (tier, gb) in new[] { (4, 32), (6, 64), (10, 128), (15, 256), (20, 512), (30, 1024) })
                yield return Entry("Storage", AnyRegion, product, $"{letter}{tier} LRS", $"{letter}{tier} LRS Disk", Math.Round(perGb * gb, 2));

        yield return Entry("Virtual Network", AnyRegion, "IP Addresses", "Standard", "Standard IPv4 Static Public IP", 0.005m);
        yield return Entry("NAT Gateway", "Global", "NAT Gateway", "Standard", "Standard Gateway", 0.045m);
        yield return Entry("Load Balancer", "Global", "Load Balancer", "Standard", "Standard Included LB Rules and Outbound Rules", 0.025m);
        yield return Entry("Load Balancer", "Global", "Load Balancer", "Standard", "Standard Overage LB Rules and Outbound Rules", 0.01m);
        foreach (var (tier, first, more) in new[] { ("Basic", 0.19m, 0m), ("Standard", 0.29m, 0.14m), ("Premium", 0.45m, 0.22m) })
        {
            yield return Entry("Azure Bastion", AnyRegion, "Azure Bastion", tier, $"{tier} Gateway", first);
            if (more > 0) yield return Entry("Azure Bastion", AnyRegion, "Azure Bastion", tier, $"{tier} Additional Gateway", more);
        }

        yield return Entry("VPN Gateway", AnyRegion, "VPN Gateway", "Basic", "Basic Gateway", 0.036m);
        foreach (var (sku, price) in new[] { ("VpnGw1AZ", 0.21m), ("VpnGw2AZ", 0.54m), ("VpnGw3AZ", 1.38m) })
        {
            yield return Entry("VPN Gateway", AnyRegion, "VPN Gateway", sku, sku, price);
            yield return Entry("VPN Gateway", AnyRegion, "VPN Gateway", sku, "S2S Connection", 0.015m);
        }
        yield return Entry("Azure DNS", "", "Azure DNS", "Private", "Private Zone", 0.5m);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        if (Offline) throw new HttpRequestException("No such host is known.");

        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var conditions = query["$filter"]!.Split(" and ").Select(c => c.Split(" eq ")).Where(c => c[0] != "priceType").ToDictionary(c => c[0], c => c[1].Trim('\''));
        if (!query["$filter"]!.Contains("priceType eq 'Consumption'")) throw new InvalidOperationException("A price without its type could be one for a reservation.");

        var hits = _entries.Where(e => conditions.All(c => e.GetProperty(c.Key).GetString() is var value
            && (value!.Equals(c.Value, StringComparison.OrdinalIgnoreCase) || (value == AnyRegion && c.Value != "Global")))).ToList();
        var skip = int.Parse(query["$skip"] ?? "0");
        var next = skip + PageSize < hits.Count
            ? $"{request.RequestUri.GetLeftPart(UriPartial.Path)}?$filter={Uri.EscapeDataString(query["$filter"]!)}&$skip={skip + PageSize}" : null;

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { Items = hits.Skip(skip).Take(PageSize), NextPageLink = next, Count = PageSize }), Encoding.UTF8, "application/json"),
        });
    }
}
