using LabManager.Azure;
using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Hybrid.Cloud;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;

namespace LabManager.Hybrid;

/// <summary>
/// What links need to work, checked live for the Capabilities page. The checks only read what is on this host and in Azure.
/// They ask no service on the internet for the public address, which happens only when the user diagnoses or plans.
/// </summary>
public static class LinkCapabilities
{
    /// <param name="signIn">The capability that is ready while somebody is signed in to Azure.</param>
    public static IReadOnlyList<ICapabilityProvider> Create(LinkService service, LinkSources sources, string signIn) =>
    [
        new CapabilityProvider(new CapabilityDefinition
        {
            Id = "hybrid.azure", Title = "Azure end", Area = CapabilityArea.Hybrid, Order = 0, DependsOn = [signIn],
            Description = "What your account may do in the subscription: a link needs a VPN gateway with its public IP address, and a connection.",
        }, ct => CheckAzureAsync(sources.Azure, ct)),

        new CapabilityProvider(new CapabilityDefinition
        {
            Id = "hybrid.machine", Title = "Gateway machine", Area = CapabilityArea.Hybrid, Order = 1,
            Description = "A Windows Server machine in a lab that can end the tunnel with Routing and Remote Access.",
        }, async ct => CheckMachines(await service.ReadLabsAsync(ct))),

        new CapabilityProvider(new CapabilityDefinition
        {
            Id = "hybrid.wayout", Title = "Way to the internet", Area = CapabilityArea.Hybrid, Order = 2,
            Description = "How a gateway machine gets to Azure: this host's NAT, the Default Switch or an external switch.",
        }, async ct => CheckWayOut(await new LinkReader(sources).ReadHostAsync(ct), LabDefinitions.NetworksOf(LabDefinitions.Read(sources.Labs).Usable))),

        new CapabilityProvider(new CapabilityDefinition
        {
            Id = "hybrid.links", Title = "Links", Area = CapabilityArea.Hybrid, Order = 3, DependsOn = [signIn],
            Description = "The state of every link of this host, as Azure sees it.",
        }, async ct => CheckLinks(await service.ListAsync(ct), service)),
    ];

    private static async Task<CapabilityReport> CheckAzureAsync(IAzureSession session, CancellationToken ct)
    {
        var reader = await AzureReader.OpenAsync(session, ct);
        var missing = (await reader.GetPermissionsAsync(session.Current.Subscription!.SubscriptionId, null, ct)).Missing;

        CapabilityEvidence[] evidence =
        [
            .. PermissionFacts.Needed.Select(n => (n.Operation, n.Purpose, IsMissing: missing.Contains(n.Operation))).Select(n => new CapabilityEvidence(
                $"{char.ToUpperInvariant(n.Purpose[0])}{n.Purpose[1..]}", n.IsMissing ? "Not allowed" : "Allowed", n.IsMissing ? EvidenceOutcome.Warning : EvidenceOutcome.Pass, n.Operation)),
        ];
        if (missing.Count == 0) return CapabilityReport.Ready("Your account may create everything that a link needs in Azure.", evidence);

        var purposes = PermissionFacts.Needed.Where(n => missing.Contains(n.Operation)).Select(n => n.Purpose).ToList();
        return CapabilityReport.Limited(missing.Count == evidence.Length ? "Your account can only look at links in this subscription." : $"Your account may not {string.Join(", ", purposes)} in this subscription.", evidence) with
        {
            ManualAction = "Ask an owner of the subscription for the role Network Contributor. A role in the resource group of a virtual network is enough for its links, but is not shown here.",
        };
    }

    internal static CapabilityReport CheckMachines(IReadOnlyList<LabChoice> labs)
    {
        const string source = "Lab definitions and Hyper-V";
        if (labs.Count == 0)
            return CapabilityReport.NeedsSetup("There is no lab on this host to link.") with { ManualAction = "Create a lab first." };

        var evidence = labs.Select(lab => lab switch
        {
            { Problem: { } problem } => new CapabilityEvidence(lab.Name, problem, EvidenceOutcome.Warning, source),
            { Machines: [] } => new CapabilityEvidence(lab.Name, "No machine of this lab is on this host", EvidenceOutcome.Warning, source),
            { Machines: [{ Problem: null } best, ..] } => new CapabilityEvidence(lab.Name, $"{best.Machine.Name}{(best.IsRouter ? ", with the role Routing" : "")}", EvidenceOutcome.Pass, source),
            _ => new CapabilityEvidence(lab.Name, $"{lab.Machines[0].Machine.Name}: {lab.Machines[0].Problem}", EvidenceOutcome.Warning, source),
        }).ToArray();

        var usable = evidence.Count(e => e.Outcome == EvidenceOutcome.Pass);
        return usable > 0
            ? CapabilityReport.Ready($"{(labs.Count == 1 ? "The lab has" : usable == 1 ? $"1 of {labs.Count} labs has" : $"{usable} of {labs.Count} labs have")} a machine that can end a tunnel.", evidence)
            : CapabilityReport.NeedsSetup("No lab has a running Windows Server machine that can end a tunnel.", evidence) with
            {
                ManualAction = "Start one, or add a machine with Windows Server and the role Routing to the lab. One network adapter on the lab's switch is enough.",
            };
    }

    internal static CapabilityReport CheckWayOut(HostFacts host, IReadOnlyList<LabNetworkFacts> labs)
    {
        var network = host.Network;
        var evidence = new List<CapabilityEvidence>();
        var nat = network.NatNetworks.Where(n => n.Range is not null).ToList();
        var service = network.Services.FirstOrDefault(s => s.Name == HostService.WinNat);

        evidence.Add(new("This host", host.IsInAzure ? "A virtual machine in Azure. Labs get out through NAT, and external switches do not work" : "Not in Azure", EvidenceOutcome.Info, "Chassis asset tag"));
        evidence.Add(new("NAT", nat.Count == 0 ? "None yet. The plan of a new link adds it" : string.Join(", ", nat.Select(n => $"{n.Name}: {n.Range}")), nat.Count == 0 ? EvidenceOutcome.Info : EvidenceOutcome.Pass, "Get-NetNat"));

        foreach (var lab in labs.DistinctBy(l => (l.Name, l.Range)))
        {
            var hostSwitch = network.Switches.FirstOrDefault(s => s.Name.Equals(lab.Name, StringComparison.OrdinalIgnoreCase));
            if (hostSwitch is null) continue;
            var (text, outcome) = hostSwitch.Type switch
            {
                SwitchType.External when host.IsInAzure => ("External switch, which does not work in Azure", EvidenceOutcome.Warning),
                SwitchType.External => ("External switch", EvidenceOutcome.Pass),
                _ when nat.Any(n => n.Range!.Value.Contains(lab.Range)) => ("Uses the NAT of this host", EvidenceOutcome.Pass),
                SwitchType.Private => ("Private switch, so this host is no way out", EvidenceOutcome.Warning),
                _ => ("Not in the NAT of this host yet", EvidenceOutcome.Info),
            };
            evidence.Add(new($"{lab.Name} ({lab.Range})", text, outcome, "Hyper-V switches and NAT"));
        }

        if (service?.State == HostServiceState.NotInstalled)
            return CapabilityReport.NeedsSetup("Windows has no NAT service, which labs behind this host need.", [.. evidence]) with { ManualAction = "Turn on the Windows features Hyper-V and Containers, which bring it." };

        if (host.Azure is { } azure)
        {
            foreach (var block in azure.Blocks) evidence.Add(new("Outbound UDP 500 and 4500", block, EvidenceOutcome.Fail, "Network of this host in Azure"));
            if (azure.WayOut == AzureWayOut.Default) evidence.Add(new("Public address", "Lent by Azure, which can change it without notice", EvidenceOutcome.Warning, "Network of this host in Azure"));
            else if (azure.WayOut != AzureWayOut.Unknown) evidence.Add(new("Public address", azure.WayOut == AzureWayOut.NatGateway ? "From a NAT gateway" : "A public IP of its own", EvidenceOutcome.Pass, "Network of this host in Azure"));

            if (azure.Blocks.Count > 0)
                return CapabilityReport.Limited("The network of this host in Azure blocks the tunnel.", [.. evidence]) with { ManualAction = "Allow UDP 500 and 4500 from this host to the internet in Azure." };
            if (azure.WayOut == AzureWayOut.Default)
                return CapabilityReport.Limited("Labs can get out, but Azure can change the public address of this host without notice. A link is then down until it is repaired.", [.. evidence]) with
                {
                    ManualAction = "Give this host a public IP or a NAT gateway in Azure.",
                };
        }

        return CapabilityReport.Ready("Labs can get to the internet through this host.", [.. evidence]);
    }

    private static CapabilityReport CheckLinks(LinkList list, LinkService service)
    {
        var links = list.Links.Where(l => l.IsOurs).ToList();
        if (links.Count == 0)
            return list.Problems.Count == 0 ? CapabilityReport.Ready("There are no links yet.") : CapabilityReport.Unknown(list.Problems[0]);

        var evidence = new List<CapabilityEvidence>();
        var fixes = new List<CapabilityFix>();

        foreach (var link in links)
        {
            var isRetired = link is { Gateway.IsRetired: true, IsLeaving: false };
            var outcome = link switch
            {
                { IsLeaving: true } => EvidenceOutcome.Warning,
                { IsUp: false } => EvidenceOutcome.Fail,
                { IsUp: null } => EvidenceOutcome.Info,
                _ => isRetired || link.IsUnfinished ? EvidenceOutcome.Warning : EvidenceOutcome.Pass,
            };
            evidence.Add(new(link.Link.Name, $"{link.StatusText}{(isRetired ? $", but its gateway has the retired size {link.Gateway!.Size}" : "")}", outcome, $"Azure connection '{ResourceIds.NameOf(link.Link.Azure.ConnectionId)}'"));

            if (link.IsLeaving)
                fixes.Add(Fix("remove", link, $"Finish the removal of '{link.Link.Name}'", "Plans the removal of what is left of the link.", ct => service.PlanRemovalAsync(link, null, ct)));
            else if (link.IsUnfinished)
                fixes.Add(Fix("finish", link, $"Finish '{link.Link.Name}'", "Plans what is missing from the link.", ct => service.PlanFinishAsync(link, null, ct)));
            else if (link.IsUp == false)
                fixes.Add(Fix("repair", link, $"Repair '{link.Link.Name}'", "Looks at both ends and plans what puts the link right.", ct => service.PlanRepairAsync(link, null, KeySource.Generated, null, ct)));
            else if (isRetired)
                fixes.Add(Fix("move", link, $"Move the gateway of '{link.Link.Name}'", $"Plans the move to {GatewaySizes.Find(link.Gateway!.Size)!.ReplacedBy}. Azure refuses other changes until then.", ct => service.PlanRepairAsync(link, LinkAspects.Gateway, KeySource.Generated, null, ct)));
        }

        var open = links.FirstOrDefault(l => l.IsLeaving || (l.IsUnfinished && l.IsUp == true));
        var down = links.Count(l => l is { IsUp: false, IsLeaving: false });
        var unknown = links.Count(l => l is { IsUp: null, IsLeaving: false });
        var report = down > 0 ? CapabilityReport.Limited($"{(links.Count == 1 ? "The link is" : down == 1 ? $"1 of {links.Count} links is" : $"{down} of {links.Count} links are")} not connected.", [.. evidence])
            : unknown > 0 ? CapabilityReport.Unknown($"The state of {(links.Count == 1 ? "the link" : $"{unknown} of {links.Count} links")} is not known. {list.Problems.FirstOrDefault()}".Trim(), [.. evidence])
            : open is not null ? CapabilityReport.Limited($"A plan for '{open.Link.Name}' stopped before its end.", [.. evidence])
            : fixes.Count > 0 ? CapabilityReport.Limited("Every link is connected, but a gateway has a size that Azure has retired.", [.. evidence])
            : CapabilityReport.Ready(links.Count == 1 ? "The link is connected." : $"All {links.Count} links are connected.", [.. evidence]);
        return report with { Fixes = fixes };
    }

    private static CapabilityFix Fix(string kind, LinkEntry link, string title, string description, Func<CancellationToken, Task<Core.Plans.ChangePlan>> build) =>
        new() { Id = $"hybrid.links.{kind}.{link.Link.Id:N}", Title = title, Description = description, BuildPlanAsync = build };
}
