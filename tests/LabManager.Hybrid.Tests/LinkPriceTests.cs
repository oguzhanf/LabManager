using LabManager.App.SampleData;
using LabManager.Azure.Prices;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;

namespace LabManager.Hybrid.Tests;

public class LinkPriceTests
{
    private readonly SamplePrices _list = new(
    [
        SamplePrices.Entry("VPN Gateway", "westeurope", "VPN Gateway", "Basic", "Basic Gateway", 0.04m),
        SamplePrices.Entry("VPN Gateway", "westeurope", "VPN Gateway", "VpnGw1AZ", "VpnGw1AZ", 0.2m),
        SamplePrices.Entry("VPN Gateway", "westeurope", "VPN Gateway", "VpnGw1AZ", "S2S Connection", 0.02m),
        SamplePrices.Entry("Virtual Network", "westeurope", "IP Addresses", "Standard", "Standard IPv4 Static Public IP", 0.01m),
    ]);

    private AzureLinkPrices Prices => new(new AzurePrices(_list));

    [Fact]
    public async Task Prices_AreThoseOfTheRegion()
    {
        var prices = await Prices.GetAsync("westeurope", default);

        Assert.Equal((36.5m, 153.3m), (prices.TogetherPerMonth(GatewaySizes.Basic), prices.TogetherPerMonth(GatewaySizes.VpnGw1AZ)));
        Assert.Equal(14.6m, prices.MoreLinkPerMonth);
        Assert.Null(prices.TogetherPerMonth("VpnGw2AZ"));
        Assert.Contains("Azure's public price list", prices.Basis);
    }

    [Theory]
    [InlineData("westeurope", true)]
    [InlineData("atlantis", false)]
    public async Task WithoutPricesOfTheRegion_ThoseOfAnotherDayAreUsed_WhichSayWhatTheyAre(string region, bool isOffline)
    {
        _list.Offline = isOffline;
        using var world = new SimulatedWorld();

        var prices = await new LinkService(world.Sources, world, Prices).GetPricesAsync(region, default);

        Assert.Same(ListPrices.WestEurope, prices);
    }
}
