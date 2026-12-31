using LabManager.Core.Builder;
using LabManager.Core.Inventory;
using LabManager.Core.Networking;
using LabManager.HyperV.Networking;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>What the lab builder learns about real switches. <c>.github/scripts/live.ps1 -AddLab</c> makes one with NAT.</summary>
public class SwitchFactsLiveTests(ITestOutputHelper output)
{
    [LiveHostFact]
    public async Task ASwitchWithNat_HasARange_AndThisHostIsItsGateway()
    {
        var host = await new HostNetworkReader(new HyperVInventory()).ReadAsync(HostNetworkParts.Picture & ~HostNetworkParts.Connection);
        var known = SwitchFacts.From(new NetworkOverview(host, new HostOverview()));

        foreach (var problem in host.Problems) output.WriteLine($"not known: {problem.Part}: {problem.Message}");
        foreach (var system in host.SystemNetworks) output.WriteLine($"of Windows: {system.Name} {system.Type} {system.Id} {string.Join(", ", system.Ranges)}");
        foreach (var adapter in host.Interfaces.Where(i => i.Kind == HostInterfaceKind.Switch))
            output.WriteLine($"adapter: {adapter.Name} on {adapter.SwitchId}: {string.Join(", ", adapter.Addresses.Select(a => $"{a.Address} {a.Origin}"))}");
        foreach (var item in host.Switches) output.WriteLine($"switch: {item.Name} {item.Type} {item.Id}");
        foreach (var fact in known) output.WriteLine($"for the builder: {fact.Name}, range {fact.Range}, gateway {fact.Gateway}, {fact.InUse.Count} in use");

        var behindNat = host.Switches.Where(s => host.AdaptersOn(s).SelectMany(i => i.Addresses)
            .Any(a => host.NatNetworks.Any(n => host.FindOwner(n) is null && n.Range?.Contains(a.Address.Address) == true))).ToList();
        if (behindNat.Count == 0) return; // this host has no such network

        Assert.All(behindNat, s => Assert.Contains(known, k => k.Name == s.Name && k is { Range: not null, Gateway: not null }));
    }
}
