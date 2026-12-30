using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Azure.Prices;

/// <summary>What resources that exist cost, from the price list.</summary>
public sealed class AzureCosts(AzurePrices prices)
{
    /// <param name="includes">Which resources count, by their ids.</param>
    /// <returns>One line for each resource that is billed. A machine that is off costs nothing itself, but its disks do.</returns>
    public async Task<CostEstimate> EstimateAsync(AzureInventory azure, Func<string, bool> includes, CancellationToken cancellationToken = default)
    {
        static string Title(AzureResource resource) => $"{ArmTypes.NameOf(ArmId.TypeOf(resource.Id))} '{resource.Name}'";

        List<Task<CostLine>> lines =
        [
            .. azure.Machines.Where(m => includes(m.Id) && (m.IsBilledWhileOff || m.State is not (VmState.Off or VmState.Unknown)))
                .Select(m => prices.MachineAsync($"Virtual machine '{m.Name}'", m.Location, m.Size, m.IsWindows, cancellationToken)),
            .. azure.Disks.Where(d => includes(d.Id)).Select(d => prices.DiskAsync(Title(d), d.Location, d.Sku, d.SizeGb, cancellationToken)),
            .. azure.PublicAddresses.Where(a => includes(a.Id)).Select(a => prices.PublicAddressAsync(Title(a), a.Location, cancellationToken)),
            .. azure.LoadBalancers.Where(b => b.BilledRules > 0 && includes(b.Id)).Select(b => prices.LoadBalancerAsync(Title(b), b.BilledRules, cancellationToken)),
            .. azure.NatGateways.Where(n => includes(n.Id)).Select(n => prices.NatGatewayAsync(Title(n), cancellationToken)),
            .. azure.BastionHosts.Where(b => includes(b.Id)).Select(b => prices.BastionAsync(Title(b), b.Location, b.Sku, b.Instances, cancellationToken)),
            .. azure.PrivateZones.Where(z => includes(z.Id)).Select(z => prices.PrivateZoneAsync(Title(z), cancellationToken)),
        ];

        var notIncluded = new List<string> { "Traffic" };
        if (azure.Snapshots.Any(s => includes(s.Id))) notIncluded.Add("Snapshots");
        if (azure.Networks.Any(n => n.HasGateway && includes(n.Id))) notIncluded.Add("Gateways");
        return prices.Estimate(await Task.WhenAll(lines), [.. notIncluded]);
    }
}
