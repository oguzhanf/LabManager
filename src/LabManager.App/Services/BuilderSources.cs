using LabManager.App.Features;
using LabManager.Azure;
using LabManager.Azure.Arm;
using LabManager.Azure.Limits;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;

namespace LabManager.App.Services;

/// <summary>What the builder knows about Azure at one moment.</summary>
/// <param name="Regions">Empty while nobody is signed in.</param>
/// <param name="Offer">What the region of the lab has. Null while none is chosen.</param>
/// <param name="Groups">The resource groups of the subscription.</param>
internal sealed record AzureKnowledge(AzureSessionInfo Session, IReadOnlyList<AzureRegion> Regions, RegionOffer? Offer, IReadOnlyList<string> Groups);

/// <summary>
/// Reads what the builder has to know besides this host. The page and the assistant use the same, so both judge a draft in
/// the same way.
/// </summary>
internal static class BuilderSources
{
    /// <summary>The region for a lab when the user has not chosen one: where the subscription already has the most.</summary>
    public static string FavouriteRegion => (AzureFeature.Inventory.Current is { } azure ? azure.Machines.Select(m => m.Location).Concat(azure.Networks.Select(n => n.Location)) : [])
        .GroupBy(r => r, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? "";

    /// <summary>
    /// The switches of this host, and which addresses are free. It waits for the networks of all features, which can take some
    /// seconds.
    /// </summary>
    /// <returns>Null while the network area is off.</returns>
    public static async Task<NetworkState?> ReadNetworksAsync(CancellationToken cancellationToken) =>
        AppServices.Access.CanView(CapabilityArea.Network) ? await NetworkMonitor.Shared.GetAsync(cancellationToken) : null;

    /// <param name="region">"westeurope", or empty.</param>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public static async Task<AzureKnowledge> ReadAzureAsync(string region, CancellationToken cancellationToken)
    {
        var session = await AzureMonitor.GetSessionAsync(cancellationToken);
        if (!session.IsSignedIn) return new AzureKnowledge(session, [], null, []);

        var regions = await AzureFeature.Limits.GetRegionsAsync(cancellationToken);
        var offer = regions.Any(r => ArmId.Same(r.Name, region)) ? await RegionOffer.ReadAsync(AzureFeature.Limits, AzureFeature.Prices, region, cancellationToken: cancellationToken) : null;
        return new AzureKnowledge(session, regions, offer, [.. (AzureFeature.Inventory.Current?.Groups ?? []).Select(g => g.Name)]);
    }
}