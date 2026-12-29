using System.Globalization;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

public sealed record RemovalRequest
{
    /// <summary>The link and everything that belongs to it.</summary>
    public required LinkRecord Known { get; init; }

    /// <summary>False for a link that something else made and that is not in Lab Manager's list.</summary>
    public bool IsSaved { get; init; } = true;

    public required LinkFacts Facts { get; init; }
    public IReadOnlyList<LinkRecord> OtherLinks { get; init; } = [];
    public LinkPrices Prices { get; init; } = ListPrices.WestEurope;
    public DateTimeOffset Now { get; init; } = DateTimeOffset.Now;
}

/// <summary>
/// Plans the removal of a link. It deletes what belongs to the link and nothing else, starts with what costs money, and
/// says what stays and what that costs.
/// </summary>
public sealed class RemovalPlanner
{
    private readonly RemovalRequest _request;
    private readonly LinkDefinition _link;
    private readonly LinkFacts _facts;
    private readonly PlanDraft _draft = new();
    private decimal _saved;

    private RemovalPlanner(RemovalRequest request) => (_request, _link, _facts) = (request, request.Known.Link, request.Facts);

    public static ChangePlan Plan(RemovalRequest request) => new RemovalPlanner(request).Plan();

    private ChangePlan Plan()
    {
        var problems = new[] { _facts.Network.Problem, _facts.Gateway.Problem, _facts.PublicIp.Problem, _facts.LocalGateway.Problem, _facts.Connection.Problem };
        foreach (var problem in problems.OfType<string>().Distinct())
            _draft.Block($"The Azure end could not be read, and what is left there can cost money. {problem}");

        if (!problems.OfType<string>().Any())
        {
            RemoveConnection();
            RemoveGateway();
        }

        new RemovalSteps(_draft, _link, _facts).Remove(_request.Known.Owned);

        if (_request.IsSaved)
            _draft.Add("link", ChangeAction.Delete, new PlanResource("Link", _link.Name, Location: "Lab Manager"), $"Take '{_link.Name}' off the list of links",
                new ForgetLink(_link.Id), takes: TimeSpan.FromSeconds(1), undo: RemovalSteps.Undo);

        if (_link.HyperV.Gateway is null)
            _draft.Warn("The tunnel on your own router is not part of this. Remove it there.");

        return _draft.Build(_link, $"Remove the link '{_link.Name}'", Summarize(), prices: null, seenAddress: null, _request.Now);
    }

    private string Summarize() => string.Join(" ", new[]
    {
        _saved > 0 ? $"Saves about {Money(_saved)} a month." : null,
        _link.HyperV.Gateway is { } machine ? $"Routing and Remote Access stays in '{machine.Name}', and so does the NAT of this host, because other machines can use them." : null,
    }.OfType<string>());

    private bool Owns(string? id) => id is not null && (_request.Known.Owns(OwnedKind.AzureResource, id) || _request.Known.Owns(OwnedKind.AzureSubnet, id));

    // --- The connection ----------------------------------------------------------------------

    private void RemoveConnection()
    {
        if (_facts.Connection.Value is { } connection && Owns(connection.Id))
            Delete(connection.Id, "connection", connection.Tags, TimeSpan.FromMinutes(2), RemovalSteps.Undo, isDestructive: true);

        if (_facts.LocalGateway.Value is not { } localGateway || !Owns(localGateway.Id)) return;

        if (_facts.OtherLinks.FirstOrDefault(o => ResourceIds.Same(o.LocalGatewayId, localGateway.Id)) is { } user)
            _draft.Warn($"The local network gateway '{localGateway.Name}' stays, because the link '{user.Name}' uses it too. It costs nothing.");
        else
            Delete(localGateway.Id, "local network gateway", localGateway.Tags, TimeSpan.FromMinutes(1), RemovalSteps.Undo);
    }

    // --- The gateway and what it stands on ------------------------------------------------------

    private void RemoveGateway()
    {
        if (_facts.Gateway.Value is { } gateway)
        {
            if (!Owns(gateway.Id))
            {
                Stays(gateway, "was there before this link");
                return;
            }

            if (_facts.OtherLinksProblem is { } problem)
            {
                _draft.Block($"It is not known whether other links use the gateway '{gateway.Name}'. {problem}");
                return;
            }

            if (_facts.OtherLinks.Count > 0)
            {
                HandOver(gateway);
                return;
            }

            if (gateway.HasPointToSite)
            {
                Stays(gateway, "is also used by single computers, with point-to-site VPN");
                Mark(gateway, null);
                return;
            }

            if (gateway.State.Equals("Updating", StringComparison.OrdinalIgnoreCase))
                _draft.Warn($"Azure is still working on the gateway '{gateway.Name}'. The plan waits until that is done, because Azure does not delete it before.");

            Delete(gateway.Id, "VPN gateway", gateway.Tags, TimeSpan.FromMinutes(20), "Create the link again. The new gateway gets another public address.", isDestructive: true);
            _saved += _request.Prices.GatewayPerMonth(gateway.Size) ?? 0;
        }

        if (_facts.PublicIp.Value is { } publicIp && IsOnlyOurs(publicIp))
        {
            Delete(publicIp.Id, "public IP address", publicIp.Tags, TimeSpan.FromMinutes(1), "Create the link again. The address is not kept.");
            _saved += _request.Prices.PublicIpPerMonth ?? 0;
        }

        RemoveSubnetAndRange();
    }

    /// <summary>After a migration the gateway can have another public IP than the one that was written down.</summary>
    private bool IsOnlyOurs(PublicIpFacts publicIp) =>
        _facts.Gateway.Value is { } gateway
            ? publicIp.UsedBy is null || publicIp.UsedBy.StartsWith($"{gateway.Id}/", StringComparison.OrdinalIgnoreCase)
            : publicIp.UsedBy is null && Owns(publicIp.Id);

    private void RemoveSubnetAndRange()
    {
        if (_facts.Network.Value is not { } network) return;

        var subnet = network.GatewaySubnet;
        var isFree = subnet is null || (Owns(subnet.Id)
            && subnet.UsedBy.All(u => _facts.Gateway.Value is { } gateway && u.StartsWith($"{gateway.Id}/", StringComparison.OrdinalIgnoreCase)));

        if (subnet is not null && isFree) Delete(subnet.Id, "subnet", null, TimeSpan.FromMinutes(1), RemovalSteps.Undo);

        foreach (var item in _request.Known.Owned.Where(o => o.Kind == OwnedKind.AzureAddressRange))
        {
            if (!Ipv4Prefix.TryParse(item.Value, out var range) || !network.AddressSpace.Contains(range)) continue;

            var users = network.Subnets.Where(s => (s != subnet || !isFree) && s.Prefixes.Any(p => p.Overlaps(range))).Select(s => $"'{s.Name}'").ToList();
            if (users.Count > 0)
            {
                _draft.Warn($"The range {range} stays in the virtual network '{network.Name}', because {string.Join(", ", users)} {(users.Count == 1 ? "uses" : "use")} it.");
                continue;
            }

            _draft.Add("azure:range", ChangeAction.Update, InAzure("Virtual network", network.Id), $"Take the range {range} out of the virtual network '{network.Name}' again",
                new RemoveAddressRange(network.Id, range),
                [new("Address ranges", string.Join(", ", network.AddressSpace), string.Join(", ", network.AddressSpace.Where(r => r != range)))],
                TimeSpan.FromMinutes(1), RemovalSteps.Undo);
        }
    }

    /// <summary>Another link still needs the gateway, so it belongs to that link from now on.</summary>
    private void HandOver(GatewayFacts gateway)
    {
        var heir = _request.OtherLinks.FirstOrDefault(r => _facts.OtherLinks.Any(o => ResourceIds.Same(o.ConnectionId, r.Link.Azure.ConnectionId)));
        if (heir is null)
        {
            var names = _facts.OtherLinks.Select(o => $"'{o.Name}'").ToList();
            Stays(gateway, $"is still used by {string.Join(", ", names)}");
            Mark(gateway, null);
            return;
        }

        var owned = heir.Owned.ToList();
        foreach (var item in _request.Known.Owned.Where(o => o.Kind is OwnedKind.AzureSubnet or OwnedKind.AzureAddressRange
            || (o.Kind == OwnedKind.AzureResource && (ResourceIds.Same(o.Id, gateway.Id) || ResourceIds.Same(o.Id, gateway.PublicIpId)))))
            Ownership.Add(owned, item);

        _draft.Add($"link:{heir.Link.Id:N}", ChangeAction.Update, new PlanResource("Link", heir.Link.Name, Location: "Lab Manager"),
            $"Leave the VPN gateway '{gateway.Name}' to the link '{heir.Link.Name}', which still uses it",
            new SaveLink(heir with { Owned = owned, ChangedAt = _request.Now }, heir.ChangedAt), takes: TimeSpan.FromSeconds(1));
        Mark(gateway, heir.Link.Name);
        _draft.Warn($"The VPN gateway '{gateway.Name}' stays for the link '{heir.Link.Name}'. {PriceOf(gateway)}");
    }

    private void Stays(GatewayFacts gateway, string why) => _draft.Warn($"The VPN gateway '{gateway.Name}' {why}, so it stays. {PriceOf(gateway)}");

    private string PriceOf(GatewayFacts gateway) =>
        _request.Prices.GatewayPerMonth(gateway.Size) is { } price
            ? $"It keeps costing about {Money(price + (_request.Prices.PublicIpPerMonth ?? 0))} a month with its public IP address."
            : "It keeps costing money.";

    /// <summary>Resources that no longer belong to this link must not say so, or cleaning up in Azure would wait for it.</summary>
    private void Mark(GatewayFacts gateway, string? link)
    {
        var ids = new[] { gateway.Id, gateway.PublicIpId }.OfType<string>().ToList();
        _draft.Add("azure:mark", ChangeAction.Update, InAzure("VPN gateway", gateway.Id),
            link is null ? $"Take the mark of this link off '{gateway.Name}'" : $"Mark '{gateway.Name}' as part of the link '{link}'",
            new MarkResources(ids, link), [new($"Tag {LinkTags.Name}", _link.Name, link)], TimeSpan.FromSeconds(20));
    }

    // --- Helpers ----------------------------------------------------------------------------------

    private void Delete(
        string id, string kind, IReadOnlyDictionary<string, string>? tags, TimeSpan takes, string undo, bool isDestructive = false)
    {
        var name = ResourceIds.NameOf(id);
        _draft.Add($"azure:delete:{kind.Replace(' ', '-')}".ToLowerInvariant(), ChangeAction.Delete, InAzure(char.ToUpperInvariant(kind[0]) + kind[1..], id), $"Delete the {kind} '{name}'",
            new DeleteAzureResource(id, tags?.GetValueOrDefault(LinkTags.Name)), takes: takes, undo: undo, isDestructive: isDestructive, isReversible: false);
    }

    private string Money(decimal amount) => string.Create(CultureInfo.InvariantCulture, $"{amount:0.00} {_request.Prices.Currency}");

    private PlanResource InAzure(string kind, string id) => new(kind, ResourceIds.NameOf(id), id, ResourceIds.LocationText(id, _link.Azure.Location));
}
