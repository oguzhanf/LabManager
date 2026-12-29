using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using LabManager.Azure.Prices;

namespace LabManager.Azure.Tests;

public class AzurePricesTests
{
    /// <summary>Entries as the real price list has them, with the ones that are easily taken for the right one.</summary>
    private static readonly object[] List =
    [
        Entry("Virtual Machines", "westeurope", "Virtual Machines Dsv5 Series Windows", "Standard_D2s_v5", "D2s v5", 0.207m, armSku: "Standard_D2s_v5"),
        Entry("Virtual Machines", "westeurope", "Virtual Machines Dsv5 Series Windows", "Standard_D2s_v5 Spot", "D2s v5 Spot", 0.038m, armSku: "Standard_D2s_v5"),
        Entry("Virtual Machines", "westeurope", "Virtual Machines Dsv5 Series Windows", "Standard_D2s_v5 Low Priority", "D2s v5 Low Priority", 0.08m, armSku: "Standard_D2s_v5"),
        Entry("Virtual Machines", "westeurope", "Virtual Machines Dsv5 Series", "Standard_D2s_v5", "D2s v5", 0.115m, armSku: "Standard_D2s_v5"),
        Entry("Virtual Machines", "westeurope", "Dsv5 Series Cloud Services", "Standard_D2s_v5", "D2s v5", 0.19m, armSku: "Standard_D2s_v5"),
        Entry("Storage", "westeurope", "Premium Page Blob", "P10 LRS", "P10 LRS Disk", 99m),
        Entry("Storage", "westeurope", "Premium SSD Managed Disks", "P10 LRS", "P10 LRS Disk", 21.68m),
        Entry("Storage", "westeurope", "Standard HDD Managed Disks", "S4 LRS", "S4 LRS Disk", 1.536m),
        Entry("Virtual Network", "westeurope", "IP Addresses", "Standard", "Standard IPv4 Static Public IP", 0.005m),
        Entry("NAT Gateway", "Global", "NAT Gateway", "Standard", "Standard Data Processed", 0.045m),
        Entry("NAT Gateway", "Global", "NAT Gateway", "Standard", "Standard Gateway", 0.045m),
        Entry("Load Balancer", "Global", "Load Balancer", "Standard", "Standard Included LB Rules and Outbound Rules", 0.025m),
        Entry("Load Balancer", "Global", "Load Balancer", "Standard", "Standard Overage LB Rules and Outbound Rules", 0.01m),
        Entry("Azure Bastion", "westeurope", "Azure Bastion", "Basic", "Basic Gateway", 0.19m),
        Entry("Azure Bastion", "westeurope", "Azure Bastion", "Standard", "Standard Gateway", 0.29m),
        Entry("Azure Bastion", "westeurope", "Azure Bastion", "Standard", "Standard Additional Gateway", 0.14m),
        Entry("VPN Gateway", "westeurope", "VPN Gateway", "VpnGw1AZ", "VpnGw1AZ", 0.21m),
        Entry("VPN Gateway", "westeurope", "VPN Gateway", "VpnGw1AZ", "S2S Connection", 0.015m),
        Entry("VPN Gateway", "westeurope", "VPN Gateway", "Basic", "Basic Gateway", 0.036m),
        Entry("Azure DNS", "US Gov Zone 1", "Azure DNS", "Private", "Private Zone", 0.63m),
        Entry("Azure DNS", "", "Azure DNS", "Private", "Private Zone", 0.1m, tier: 25),
        Entry("Azure DNS", "", "Azure DNS", "Private", "Private Zone", 0.5m),
    ];

    private readonly PriceList _list = new();
    private readonly AzurePrices _prices;

    public AzurePricesTests() => _prices = new AzurePrices(_list);

    private static object Entry(
        string service, string region, string product, string sku, string meter, decimal price, string armSku = "", int tier = 0) => new
    {
        serviceName = service, armRegionName = region, productName = product, skuName = sku, meterName = meter, retailPrice = price,
        armSkuName = armSku, tierMinimumUnits = tier, isPrimaryMeterRegion = true, effectiveStartDate = "2025-01-01T00:00:00Z",
    };

    [Fact]
    public async Task EachItem_GetsItsOwnPrice_NotASimilarOne()
    {
        async Task Costs(decimal monthly, Task<Core.Plans.CostLine> line) => Assert.Equal(monthly, (await line).Monthly);

        await Costs(151.11m, _prices.MachineAsync("web1", "westeurope", "Standard_D2s_v5", windows: true));
        await Costs(83.95m, _prices.MachineAsync("web1", "westeurope", "Standard_D2s_v5", windows: false));
        await Costs(21.68m, _prices.DiskAsync("disk", "westeurope", "Premium_LRS", 127));
        await Costs(1.54m, _prices.DiskAsync("disk", "westeurope", "Standard_LRS", 8));
        await Costs(3.65m, _prices.PublicAddressAsync("ip", "westeurope"));
        await Costs(32.85m, _prices.NatGatewayAsync("nat"));
        await Costs(0m, _prices.LoadBalancerAsync("lb", 0));
        await Costs(18.25m, _prices.LoadBalancerAsync("lb", 5));
        await Costs(32.85m, _prices.LoadBalancerAsync("lb", 7));
        await Costs(0m, _prices.BastionAsync("b", "westeurope", "Developer"));
        await Costs(211.7m, _prices.BastionAsync("b", "westeurope", "Standard"));
        await Costs(313.9m, _prices.BastionAsync("b", "westeurope", "Standard", instances: 3));
        await Costs(153.3m, _prices.VpnGatewayAsync("gw", "westeurope", "VpnGw1AZ", tunnels: 10));
        await Costs(175.2m, _prices.VpnGatewayAsync("gw", "westeurope", "VpnGw1AZ", tunnels: 12));
        await Costs(26.28m, _prices.VpnGatewayAsync("gw", "westeurope", "Basic"));
        await Costs(0.5m, _prices.PrivateZoneAsync("zone"));

        Assert.Equal(0.207m, (await _prices.MachineSizesAsync("westeurope", windows: true))["standard_d2s_v5"]);
    }

    [Fact]
    public async Task AnItemWithoutAPrice_MakesTheEstimateIncomplete_NotFree()
    {
        var unknown = await _prices.MachineAsync("web1", "westeurope", "Standard_New_v9", windows: true);
        var estimate = _prices.Estimate([unknown, await _prices.NatGatewayAsync("nat")], "Data the NAT gateway processes");

        Assert.Null(unknown.Monthly);
        Assert.False(estimate.IsComplete);
        Assert.Equal(32.85m, estimate.MonthlyTotal);
        Assert.Contains("Data the NAT gateway processes", estimate.NotIncluded);
    }

    [Fact]
    public async Task APriceList_IsReadOnce_AndAFailureIsTriedAgain()
    {
        _list.Offline = true;
        Assert.Contains("could not be read", (await _prices.NatGatewayAsync("nat")).Detail);

        _list.Offline = false;
        Assert.NotNull((await _prices.NatGatewayAsync("nat")).Monthly);

        var requests = _list.Requests;
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _prices.NatGatewayAsync("nat")));
        Assert.Equal(requests, _list.Requests);
    }

    [Fact]
    public Task ANameThatCouldChangeTheQuery_IsRefused() =>
        Assert.ThrowsAsync<ArgumentException>(() => _prices.PublicAddressAsync("ip", "x' or serviceName eq 'Storage"));

    /// <summary>Applies the filter like the real list does, one entry per page.</summary>
    private sealed class PriceList : HttpMessageHandler
    {
        public bool Offline { get; set; }
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Offline) throw new HttpRequestException("No such host is known.");

            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var conditions = query["$filter"]!.Split(" and ").Select(c => c.Split(" eq ")).Where(c => c[0] != "priceType")
                .ToDictionary(c => c[0], c => c[1].Trim('\''));
            Assert.Contains("priceType eq 'Consumption'", query["$filter"]);

            var hits = List.Select(e => JsonSerializer.SerializeToElement(e))
                .Where(e => conditions.All(c => e.GetProperty(c.Key).GetString()!.Equals(c.Value, StringComparison.OrdinalIgnoreCase))).ToList();
            var skip = int.Parse(query["$skip"] ?? "0");
            var next = skip + 1 < hits.Count ? $"{request.RequestUri.GetLeftPart(UriPartial.Path)}?$filter={Uri.EscapeDataString(query["$filter"]!)}&$skip={skip + 1}" : null;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { Items = hits.Skip(skip).Take(1), NextPageLink = next, Count = 1 }), Encoding.UTF8, "application/json"),
            });
        }
    }
}
