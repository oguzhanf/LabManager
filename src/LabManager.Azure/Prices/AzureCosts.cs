using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Azure.Prices;

/// <summary>What a subscription costs with everything as it is now.</summary>
public sealed record AzureBill
{
    public required CostEstimate Total { get; init; }

    /// <summary>By the id of the resource group. Only groups that hold something with a price.</summary>
    public required IReadOnlyDictionary<string, CostEstimate> Groups { get; init; }

    /// <summary>What a resource costs in a month, by its id. A machine as if it ran, without its disks. Only where a price was found.</summary>
    public required IReadOnlyDictionary<string, decimal> Resources { get; init; }
}

/// <summary>What resources that exist cost, from the price list.</summary>
public sealed class AzureCosts(AzurePrices prices)
{
    public async Task<AzureBill> BillAsync(AzureInventory azure, CancellationToken cancellationToken = default)
    {
        var groups = await Task.WhenAll(azure.Groups.Select(async g =>
            (g.Id, Cost: await EstimateAsync(azure, id => id.StartsWith(g.Id + "/", StringComparison.OrdinalIgnoreCase), cancellationToken))));
        var resources = await Task.WhenAll(azure.Machines.Select(m => (m.Id, Price: prices.MachineAsync(m.Name, m.Location, m.Size, m.IsWindows, cancellationToken)))
            .Concat(PriceOthers(azure, _ => true, cancellationToken)).Select(async r => (r.Id, Price: (await r.Price).Monthly)));

        return new AzureBill
        {
            Total = await EstimateAsync(azure, _ => true, cancellationToken),
            Groups = groups.Where(g => g.Cost.Lines.Count > 0).ToDictionary(g => g.Id, g => g.Cost, StringComparer.OrdinalIgnoreCase),
            Resources = resources.Where(r => r.Price is not null).ToDictionary(r => r.Id, r => r.Price!.Value, StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <param name="includes">Which resources count, by their ids.</param>
    /// <returns>One line for each resource that is billed. A machine that is off costs nothing itself, but its disks do.</returns>
    public async Task<CostEstimate> EstimateAsync(AzureInventory azure, Func<string, bool> includes, CancellationToken cancellationToken = default)
    {
        var lines = azure.Machines.Where(m => includes(m.Id) && (m.IsBilledWhileOff || m.State is not (VmState.Off or VmState.Unknown)))
            .Select(m => prices.MachineAsync($"Virtual machine '{m.Name}'", m.Location, m.Size, m.IsWindows, cancellationToken))
            .Concat(PriceOthers(azure, includes, cancellationToken).Select(r => r.Price)).ToList();

        var notIncluded = new List<string>();
        if (azure.Snapshots.Any(s => includes(s.Id))) notIncluded.Add("Snapshots");
        if (azure.Networks.Any(n => n.HasGateway && includes(n.Id))) notIncluded.Add("Gateways");
        return prices.Estimate(await Task.WhenAll(lines), [.. notIncluded]);
    }

    /// <summary>Everything with a price except the machines, whose price depends on whether they run.</summary>
    private IEnumerable<(string Id, Task<CostLine> Price)> PriceOthers(AzureInventory azure, Func<string, bool> includes, CancellationToken cancellationToken)
    {
        static string Title(AzureResource resource) => $"{ArmTypes.NameOf(ArmId.TypeOf(resource.Id))} '{resource.Name}'";
        IEnumerable<(string, Task<CostLine>)> Of<T>(IEnumerable<T> all, Func<T, Task<CostLine>> price) where T : AzureResource => all.Where(r => includes(r.Id)).Select(r => (r.Id, price(r)));

        return
        [
            .. Of(azure.Disks, d => prices.DiskAsync(Title(d), d.Location, d.Sku, d.SizeGb, cancellationToken)),
            .. Of(azure.PublicAddresses, a => prices.PublicAddressAsync(Title(a), a.Location, cancellationToken)),
            .. Of(azure.LoadBalancers.Where(b => b.BilledRules > 0), b => prices.LoadBalancerAsync(Title(b), b.BilledRules, cancellationToken)),
            .. Of(azure.NatGateways, n => prices.NatGatewayAsync(Title(n), cancellationToken)),
            .. Of(azure.BastionHosts, b => prices.BastionAsync(Title(b), b.Location, b.Sku, b.Instances, cancellationToken)),
            .. Of(azure.PrivateZones, z => prices.PrivateZoneAsync(Title(z), cancellationToken)),
        ];
    }
}
