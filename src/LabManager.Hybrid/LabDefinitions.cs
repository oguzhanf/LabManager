using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid;

/// <summary>The labs of this computer, as their definitions describe them.</summary>
/// <param name="Usable">
/// Also those in Azure. A backup copy of a lab is left out, because it has the machines and networks of the original.
/// </param>
/// <param name="Problems">Why the definition of a lab is not used, by the name of the lab.</param>
internal sealed record LabSet(IReadOnlyList<Lab> Usable, IReadOnlyDictionary<string, string> Problems);

/// <summary>What a link needs to know about labs, from their definitions.</summary>
internal static class LabDefinitions
{
    private static readonly string[] DomainControllers = ["RootDC", "FirstChildDC", "DC"];

    /// <summary>
    /// Reads every definition. It decides which traffic goes to Azure, so one that other people can change is not used.
    /// </summary>
    /// <exception cref="InvalidOperationException">The definitions cannot be read at all.</exception>
    public static LabSet Read(ILabStore store)
    {
        IReadOnlyList<Lab> labs;

        try
        {
            labs = store.ReadAllLabs();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"The lab definitions could not be read. {ex.Message}", ex);
        }

        var usable = labs.Where(l => FindProblem(l) is null).ToList();
        var copies = LabInventoryBuilder.Build(usable, [], hostStateKnown: false).Labs.Where(l => l.IsDuplicateOfAnotherLab).Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new LabSet(
            [.. usable.Where(l => !copies.Contains(l.Name))],
            // A lab in Azure has no network here that somebody could miss.
            labs.Where(l => l.Platform != LabPlatform.Azure).Select(l => (l.Name, Problem: FindProblem(l))).Where(l => l.Problem is not null)
                .ToDictionary(l => l.Name, l => l.Problem!, StringComparer.OrdinalIgnoreCase));
    }

    private static string? FindProblem(Lab lab) =>
        lab.TrustProblem is { } distrust ? $"The definition of lab '{lab.Name}' is not used, because other people can change it. {distrust}"
        : lab.ParseError is { } damage ? $"The definition of lab '{lab.Name}' cannot be read. {damage}" : null;

    /// <summary>The machines of a lab on this host. Others can be in Azure.</summary>
    public static IEnumerable<LabMachine> MachinesOf(Lab lab) => lab.Machines.Where(m => m.Platform == LabPlatform.HyperV);

    /// <summary>The networks of labs on this host. Others can be in Azure.</summary>
    public static IReadOnlyList<LabNetworkFacts> NetworksOf(IEnumerable<Lab> labs) =>
        labs.SelectMany(lab => lab.Networks.Where(n => n.Platform == LabPlatform.HyperV), (lab, network) => (lab, network))
            // The definition can have the address of the host instead of that of the network: 192.168.100.1/24.
            .Where(x => Ipv4Prefix.TryParseHost(x.network.AddressSpace, out _, out _))
            .Select(x =>
            {
                Ipv4Prefix.TryParseHost(x.network.AddressSpace, out var host, out var range);
                return new LabNetworkFacts
                {
                    Lab = x.lab.Name, Name = x.network.Name, Range = range, HostAddress = host == range.Network ? null : host,
                    UsedAddresses = [.. x.lab.Machines.SelectMany(m => m.NetworkAdapters).Select(a => a.Ipv4Address)
                        .Select(t => Ipv4Address.TryParse(t, out var address) ? address : (Ipv4Address?)null).OfType<Ipv4Address>().Where(range.Contains).Distinct()],
                };
            })
            .ToList();

    /// <summary>AutomatedLab's router role.</summary>
    public static bool IsRouter(LabMachine machine) => machine.RoleNames.Contains("Routing", StringComparer.OrdinalIgnoreCase);

    /// <summary>AutomatedLab makes every domain controller a DNS server.</summary>
    public static bool IsDnsServer(LabMachine machine) => machine.RoleNames.Any(r => DomainControllers.Contains(r, StringComparer.OrdinalIgnoreCase));
}
