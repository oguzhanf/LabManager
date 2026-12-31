using LabManager.Azure.Prices;
using LabManager.Core.Builder;
using LabManager.Core.Plans;

namespace LabManager.Azure.Labs;

/// <param name="Running">With every machine running all the time.</param>
/// <param name="WhileOff">With every machine stopped: the disks, the public address and the load balancer are still billed.</param>
public sealed record AzureLabCost(CostEstimate Running, decimal WhileOff);

/// <summary>What the parts of a lab in Azure cost. The builder shows the whole lab, and a review what its job creates.</summary>
public static class AzureLabCosts
{
    /// <summary>Every Windows image in the Marketplace has a system disk of this size.</summary>
    internal const int SystemDiskGb = 127;

    internal const string PublicAddress = "lbip0", LoadBalancer = "lb0";
    internal const string NotIncluded = "Storage and traffic for LabSources";

    public static async Task<AzureLabCost> EstimateAsync(AzurePrices prices, LabDraft lab, CancellationToken cancellationToken = default)
    {
        var azure = lab.Azure ?? throw new ArgumentException("The lab is not in Azure.", nameof(lab));

        var machines = lab.Machines.Select(m => MachineAsync(prices, azure, m)).ToList();
        var rest = lab.Machines.SelectMany(m => new[] { SystemDiskAsync(prices, azure, m) }.Concat(m.DiskGb > 0 ? [DiskAsync(prices, azure, LabScriptGenerator.DiskName(m), m.DiskGb)] : []))
            .Append(PublicAddressAsync(prices, azure)).Append(LoadBalancerAsync(prices)).ToList();

        var (running, always) = (await Task.WhenAll(machines).WaitAsync(cancellationToken), await Task.WhenAll(rest).WaitAsync(cancellationToken));
        return new AzureLabCost(prices.Estimate([.. running, .. always], NotIncluded), always.Sum(l => l.Monthly ?? 0));
    }

    internal static Task<CostLine> MachineAsync(AzurePrices prices, AzureDraft azure, MachineDraft machine)
    {
        var item = $"Virtual machine '{machine.Name}'";
        return machine.AzureSize.Length > 0 ? prices.MachineAsync(item, azure.Region, machine.AzureSize, windows: true) : Task.FromResult(new CostLine(item, null, "It has no size yet."));
    }

    internal static Task<CostLine> SystemDiskAsync(AzurePrices prices, AzureDraft azure, MachineDraft machine) =>
        prices.DiskAsync($"System disk of '{machine.Name}'", azure.Region, azure.DiskType, SystemDiskGb);

    internal static Task<CostLine> DiskAsync(AzurePrices prices, AzureDraft azure, string name, int sizeGb) => prices.DiskAsync($"Disk '{name}'", azure.Region, azure.DiskType, sizeGb);

    internal static Task<CostLine> PublicAddressAsync(AzurePrices prices, AzureDraft azure) => prices.PublicAddressAsync($"Public IP address '{PublicAddress}'", azure.Region);

    /// <summary>AutomatedLab gives it one outbound rule. The rules that lead to a machine do not count.</summary>
    internal static Task<CostLine> LoadBalancerAsync(AzurePrices prices) => prices.LoadBalancerAsync($"Load balancer '{LoadBalancer}'", rules: 1);
}
