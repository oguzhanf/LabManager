using LabManager.Azure.Arm;
using LabManager.Azure.Labs;
using LabManager.Azure.Prices;
using LabManager.Core.Builder;

namespace LabManager.Azure.Limits;

/// <summary>What a region has for machines: the sizes, what they cost, and how much of each the subscription may still use.</summary>
/// <param name="HourlyPrices">For Windows, by size. Empty when the price list did not answer.</param>
/// <param name="Quotas">Empty when Azure did not say.</param>
public sealed record RegionOffer(
    string Region, IReadOnlyList<AzureMachineSize> Sizes, IReadOnlyDictionary<string, decimal> HourlyPrices, IReadOnlyList<AzureQuota> Quotas)
{
    /// <summary>Windows starts with less, but is no use then.</summary>
    private const double LeastMemoryGb = 4;
    private const int LeastCpus = 2;

    /// <exception cref="ArmException">Azure did not say which sizes there are. Missing prices or limits only make the offer less complete.</exception>
    public static async Task<RegionOffer> ReadAsync(AzureLimits limits, AzurePrices prices, string region, bool windows = true, CancellationToken cancellationToken = default)
    {
        var hourly = PricesAsync();
        var quotas = QuotasAsync();
        return new RegionOffer(region, await limits.GetSizesAsync(region, cancellationToken), await hourly, await quotas);

        async Task<IReadOnlyDictionary<string, decimal>> PricesAsync()
        {
            try { return await prices.MachineSizesAsync(region, windows, cancellationToken); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !cancellationToken.IsCancellationRequested)
            {
                return new Dictionary<string, decimal>();
            }
        }

        async Task<IReadOnlyList<AzureQuota>> QuotasAsync()
        {
            try { return await limits.GetMachineQuotasAsync(region, cancellationToken); }
            catch (ArmException) { return []; }
        }
    }

    public AzureMachineSize? Find(string size) => Sizes.FirstOrDefault(s => ArmId.Same(s.Name, size));

    /// <summary>For a month of running all the time. Null when no price is known.</summary>
    public decimal? MonthlyPriceOf(string size) => HourlyPrices.TryGetValue(size, out var hourly) ? Math.Round(hourly * AzurePrices.HoursPerMonth, 2) : null;

    /// <summary>The limit for all vCPUs in the region together. Null when it is not known.</summary>
    public AzureQuota? AllCpus => Quotas.FirstOrDefault(q => ArmId.Same(q.Name, "cores"));

    /// <summary>What stands in the way of new machines: the region does not have a size, or the subscription has no room for it.</summary>
    /// <param name="title">The region for people: "West Europe".</param>
    /// <param name="released">The sizes of machines that go. They make room.</param>
    public IReadOnlyList<string> Check(string title, IReadOnlyCollection<(string Machine, string Size)> wanted, IReadOnlyCollection<string>? released = null) =>
    [
        .. AzureLimits.FindSizeProblems(title, wanted, Sizes),
        .. AzureLimits.FindQuotaProblems(title, wanted.Select(w => w.Size), released ?? [], Sizes, Quotas),
    ];

    /// <summary>The sizes that a machine of a lab can have, the cheapest first. Those without a known price come last.</summary>
    public IReadOnlyList<AzureMachineSize> FindFor(MachineDraft machine, string diskType)
    {
        var image = AzureImages.For(machine);
        return [.. Sizes.Where(s => s.IsUsable && AzureLabReviews.FindMisfit(s, image, diskType) is null).OrderBy(s => HourlyPrices.GetValueOrDefault(s.Name, decimal.MaxValue))];
    }

    /// <summary>
    /// The cheapest size with the processors and the memory a machine should have. One that the subscription has no room
    /// for is only proposed when there is no other.
    /// </summary>
    public AzureMachineSize? Suggest(MachineDraft machine, string diskType)
    {
        var (cpus, memory) = (Math.Max(machine.Processors, LeastCpus), Math.Max(machine.MemoryMb / 1024.0, LeastMemoryGb));
        return FindFor(machine, diskType).Where(s => s.Cpus >= cpus && s.MemoryGb >= memory)
            .OrderByDescending(s => Quotas.FirstOrDefault(q => ArmId.Same(q.Name, s.Family)) is not { } quota || quota.Free >= s.Cpus).FirstOrDefault();
    }
}
