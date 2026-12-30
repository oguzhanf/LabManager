using LabManager.Azure.Arm;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid;

/// <summary>
/// Tells the address plan which virtual networks are linked with this host. The same addresses at both ends are then a
/// conflict, and the plan knows these networks while nobody is signed in to Azure.
/// </summary>
public sealed class LinkAddresses(ILinkStore store, LinkService service) : IAddressPlanContributor
{
    public CapabilityArea Area => CapabilityArea.Hybrid;

    public Task<AddressContribution> ContributeAsync(CancellationToken cancellationToken)
    {
        var stored = store.Load();
        if (stored.Problems.Count > 0) throw new InvalidOperationException(string.Join(" ", stored.Problems));

        // A link that something else made is in no file. It is known once the list was read.
        var links = stored.Records.Select(r => r.Link)
            .Concat(service.Latest.Links.Where(l => l is { IsOurs: true, Record: null }).Select(l => l.Link))
            .Where(l => l.Azure.VirtualNetworkId.Length > 0).ToList();

        return Task.FromResult(new AddressContribution
        {
            Links = [.. links.Select(l => new AddressLink(KeyOf(l), AddressClaim.HostZone)).Distinct()],
            Claims =
            [
                .. links.SelectMany(l => l.Azure.Networks, (link, range) => new AddressClaim
                {
                    Network = KeyOf(link), Zone = KeyOf(link), Range = range, Owner = $"virtual network '{ResourceIds.NameOf(link.Azure.VirtualNetworkId)}'",
                    Description = $"Reached over the link '{link.Name}'", PageTag = LinkMap.PageTag, PageParameter = link.Id.ToString(),
                }).DistinctBy(c => (c.Network, c.Range)),
            ],
        });
    }

    /// <summary>What every feature calls a virtual network in the address plan.</summary>
    private static string KeyOf(LinkDefinition link) => ArmId.MapNode(link.Azure.VirtualNetworkId);
}
