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

    /// <summary>False for a link that is not in Lab Manager's list. It gets into it for as long as the removal takes.</summary>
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
    private readonly List<OwnedItem> _owned;
    private decimal _saved;

    private RemovalPlanner(RemovalRequest request) => (_request, _link, _facts, _owned) = (request, request.Known.Link, request.Facts, [.. request.Known.Owned]);

    public static ChangePlan Plan(RemovalRequest request) => new RemovalPlanner(request).Plan();

    private ChangePlan Plan()
    {
        string?[] problems = [_facts.Network.Problem, _facts.Gateway.Problem, _facts.PublicIp.Problem, _facts.LocalGateway.Problem, _facts.Connection.Problem, .. _facts.OtherPublicIps.Select(p => p.Problem)];
        foreach (var problem in problems.OfType<string>().Distinct())
            _draft.Block($"The Azure end could not be read, and what is left there can cost money. {problem}");

        if (!problems.OfType<string>().Any())
        {
            Begin();
            RemoveConnection();
            RemoveGateway();
            RemoveOtherPublicIps();
        }

        HandOverWayOut();
        new RemovalSteps(_draft, _link, _facts, isLast: true).Remove(_owned);

        _draft.Add("link", ChangeAction.Delete, InList, $"Take '{_link.Name}' off the list of links", new ForgetLink(_link.Id), takes: TimeSpan.FromSeconds(1), undo: RemovalSteps.Undo);

        if (_link.HyperV.Gateway is null)
            _draft.Warn("The tunnel on your own router is not part of this. Remove it there.");

        var made = _owned.Where(o => o.Kind == OwnedKind.Host).Select(o => o.Id).ToHashSet();
        if (_facts.ReachedFromHost.Where(r => !made.Contains(HostParts.Route(r, default).Id)).ToList() is { Count: > 0 } others)
            _draft.Warn($"This host keeps its route to {string.Join(", ", others)} through '{_link.HyperV.Gateway?.Name}', because the link did not make it. Delete it on the Networks page if nothing else uses it.");

        return _draft.Build(_link, $"Remove the link '{_link.Name}'", Summarize(), prices: null, seenAddress: null, _request.Now);
    }

    private string Summarize() => string.Join(" ", new[]
    {
        _saved > 0 ? $"Saves about {Money(_saved)} a month." : null,
        _link.HyperV.Gateway is { } machine ? $"Routing and Remote Access stays in '{machine.Name}', because other machines can use it." : null,
    }.OfType<string>());

    private PlanResource InList => new("Link", _link.Name, Location: "Lab Manager");

    private bool Owns(string? id) => id is not null && _owned.Any(o => o.Kind == OwnedKind.AzureResource && ResourceIds.Same(o.Id, id));

    /// <summary>Whether it is really the one that was written down, and not one of the same name that someone else made.</summary>
    private bool IsOurs(string? id, IReadOnlyDictionary<string, string>? tags) => Ownership.IsConfirmed(_owned, _link.Name, id, tags);

    /// <summary>
    /// When the plan stops halfway, the next one has to find what is left. So the list first learns that the link goes, also
    /// when it was not in there, and which public IP the gateway has since it was moved.
    /// </summary>
    private void Begin()
    {
        if (_facts.Gateway.Value is { PublicIpId: { } publicIp } gateway && IsOurs(gateway.Id, gateway.Tags) && !Owns(publicIp))
            _owned.Add(new OwnedItem(OwnedKind.AzureResource, publicIp, Value: Ownership.TakenOver));

        var record = _request.Known with { Owned = _owned, IsLeaving = true, ChangedAt = _request.Now };
        if (_request.IsSaved && _request.Known.HasSameContentAs(record with { ChangedAt = _request.Known.ChangedAt })) return;

        _draft.Add("link:leaving", _request.IsSaved ? ChangeAction.Update : ChangeAction.Create, InList, $"Remember that '{_link.Name}' is being removed",
            new SaveLink(record, _request.IsSaved ? _request.Known.ChangedAt : null), takes: TimeSpan.FromSeconds(1));
    }

    // --- The connection ----------------------------------------------------------------------

    private void RemoveConnection()
    {
        var connection = _facts.Connection.Value;
        var isOurs = connection is not null && IsOurs(connection.Id, connection.Tags);

        if (isOurs) Delete(connection!.Id, "connection", connection.Tags, TimeSpan.FromMinutes(2), RemovalSteps.Undo, isDestructive: true);
        else if (Owns(connection?.Id)) LeaveForeign("connection", connection!.Id, connection.Tags, "");

        if (_facts.LocalGateway.Value is not { } localGateway || !Owns(localGateway.Id)) return;

        if (_facts.OtherLinks.FirstOrDefault(o => ResourceIds.Same(o.LocalGatewayId, localGateway.Id)) is { } user)
            _draft.Warn($"The local network gateway '{localGateway.Name}' stays, because the link '{user.Name}' uses it too. It costs nothing.");
        else if (IsOurs(localGateway.Id, localGateway.Tags) || (isOurs && ResourceIds.Same(connection!.LocalGatewayId, localGateway.Id)))
            Delete(localGateway.Id, "local network gateway", localGateway.Tags, TimeSpan.FromMinutes(1), RemovalSteps.Undo);
        else
            LeaveForeign("local network gateway", localGateway.Id, localGateway.Tags, " It costs nothing.");
    }

    private void LeaveForeign(string kind, string id, IReadOnlyDictionary<string, string> tags, string cost) =>
        _draft.Warn($"The {kind} '{ResourceIds.NameOf(id)}' stays, because it {(tags.GetValueOrDefault(LinkTags.Name) is { } other ? $"belongs to the link '{other}'" : $"does not carry the tag {LinkTags.Name}, so something else made it")}.{cost}");

    // --- The gateway and what it stands on ------------------------------------------------------

    private void RemoveGateway()
    {
        if (_facts.Gateway.Value is { } gateway)
        {
            // An earlier run can have stopped right after it gave the gateway the name of the other link.
            var isHandedOver = Owns(gateway.Id) && Heir is { } next && gateway.Tags.GetValueOrDefault(LinkTags.Name) == next.Link.Name;

            if (!IsOurs(gateway.Id, gateway.Tags) && !isHandedOver)
            {
                Stays(gateway, Owns(gateway.Id) ? $"does not carry the tag {LinkTags.Name} of this link" : "was there before this link");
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

        // Here the gateway goes with the plan, or is gone already. An address that only it uses goes too, whatever its tag says.
        if (_facts.PublicIp.Value is { } publicIp) RemovePublicIp(publicIp, isOfGateway: _facts.Gateway.Value is not null);
        RemoveSubnetAndRange();
    }

    /// <summary>One that nothing uses costs as much as one in use, so none is passed over in silence.</summary>
    private void RemoveOtherPublicIps()
    {
        foreach (var publicIp in _facts.OtherPublicIps.Select(p => p.Value).OfType<PublicIpFacts>()) RemovePublicIp(publicIp, isOfGateway: false);
    }

    private void RemovePublicIp(PublicIpFacts publicIp, bool isOfGateway)
    {
        var price = _request.Prices.PublicIpPerMonth is { } p ? $" It keeps costing about {Money(p)} a month." : " It keeps costing money.";
        var isInUse = publicIp.UsedBy is { } user && !(isOfGateway && _facts.Gateway.Value is { } gateway && user.StartsWith($"{gateway.Id}/", StringComparison.OrdinalIgnoreCase));

        if (isInUse)
        {
            if (Owns(publicIp.Id)) _draft.Warn($"The public IP address '{publicIp.Name}' stays, because something else uses it by now.{price}");
        }
        else if (isOfGateway || IsOurs(publicIp.Id, publicIp.Tags))
        {
            Delete(publicIp.Id, "public IP address", publicIp.Tags, TimeSpan.FromMinutes(1), "Create the link again. The address is not kept.");
            _saved += _request.Prices.PublicIpPerMonth ?? 0;
        }
        else if (Owns(publicIp.Id))
        {
            LeaveForeign("public IP address", publicIp.Id, publicIp.Tags, price);
        }
    }

    private void RemoveSubnetAndRange()
    {
        if (_facts.Network.Value is not { } network) return;

        // A subnet has no tags. One with another range is not the one that this link got.
        var subnet = network.GatewaySubnet;
        var made = _owned.FirstOrDefault(o => o.Kind == OwnedKind.AzureSubnet && ResourceIds.Same(o.Id, subnet?.Id));
        var isOurs = made is not null && (made.Value is null || (subnet!.Prefixes is [var range] && range.ToString() == made.Value));
        var isFree = subnet is null || (isOurs && subnet.UsedBy.All(u => _facts.Gateway.Value is { } gateway && u.StartsWith($"{gateway.Id}/", StringComparison.OrdinalIgnoreCase)));

        if (subnet is not null && isFree) Delete(subnet.Id, "subnet", null, TimeSpan.FromMinutes(1), RemovalSteps.Undo);

        foreach (var item in _owned.Where(o => o.Kind == OwnedKind.AzureAddressRange))
        {
            if (!Ipv4Prefix.TryParse(item.Value, out var added) || !network.AddressSpace.Contains(added)) continue;

            var users = network.Subnets.Where(s => (s != subnet || !isFree) && s.Prefixes.Any(p => p.Overlaps(added))).Select(s => $"'{s.Name}'").ToList();
            if (users.Count > 0)
            {
                _draft.Warn($"The range {added} stays in the virtual network '{network.Name}', because {string.Join(", ", users)} {(users.Count == 1 ? "uses" : "use")} it.");
                continue;
            }

            _draft.Add("azure:range", ChangeAction.Update, InAzure("Virtual network", network.Id), $"Take the range {added} out of the virtual network '{network.Name}' again",
                new RemoveAddressRange(network.Id, added),
                [new("Address ranges", string.Join(", ", network.AddressSpace), string.Join(", ", network.AddressSpace.Where(r => r != added)))],
                TimeSpan.FromMinutes(1), RemovalSteps.Undo);
        }
    }

    /// <summary>A link in Lab Manager's list that uses the same gateway, or null.</summary>
    private LinkRecord? Heir => _request.OtherLinks.FirstOrDefault(r => _facts.OtherLinks.Any(o => ResourceIds.Same(o.ConnectionId, r.Link.Azure.ConnectionId)));

    /// <summary>Another link still needs the gateway, so it belongs to that link from now on.</summary>
    private void HandOver(GatewayFacts gateway)
    {
        if (Heir is not { } heir)
        {
            var names = _facts.OtherLinks.Select(o => $"'{o.Name}'").ToList();
            Stays(gateway, $"is still used by {string.Join(", ", names)}");
            Mark(gateway, null);
            return;
        }

        // The tag first: what the other link has on its list has to carry its name.
        Mark(gateway, heir.Link.Name);
        Leave($"the VPN gateway '{gateway.Name}'", heir, _owned.Where(o => o.Kind is OwnedKind.AzureSubnet or OwnedKind.AzureAddressRange
            || (o.Kind == OwnedKind.AzureResource && (ResourceIds.Same(o.Id, gateway.Id) || ResourceIds.Same(o.Id, gateway.PublicIpId)))));
        _draft.Warn($"The VPN gateway '{gateway.Name}' stays for the link '{heir.Link.Name}'. {PriceOf(gateway)}");
    }

    /// <summary>
    /// Another link can need the way to the internet that this one has set up. It is on the list of that link from now on, so
    /// the removal of that one says what is left.
    /// </summary>
    private void HandOverWayOut()
    {
        foreach (var heir in _request.OtherLinks)
        {
            var seen = heir.Link.HyperV.Gateway?.Id == _link.HyperV.Gateway?.Id ? _facts.Machine.Value : null;
            var shared = _owned.Where(o => o.Kind == OwnedKind.WayOut && WayOutParts.IsNeededBy(o, heir.Link, seen)).ToList();
            if (shared.Count == 0 || _draft.Has(StepOf(heir))) continue;

            Leave($"the way to the internet that '{_link.HyperV.Gateway?.Name}' has", heir, shared);
            foreach (var item in shared) _owned.Remove(item);
        }
    }

    private void Leave(string what, LinkRecord heir, IEnumerable<OwnedItem> items)
    {
        var owned = heir.Owned.ToList();
        foreach (var item in items) Ownership.Add(owned, item);

        _draft.Add(StepOf(heir), ChangeAction.Update, new PlanResource("Link", heir.Link.Name, Location: "Lab Manager"),
            $"Leave {what} to the link '{heir.Link.Name}', which still uses it",
            new SaveLink(heir with { Owned = owned, ChangedAt = _request.Now }, heir.ChangedAt), takes: TimeSpan.FromSeconds(1));
    }

    private static string StepOf(LinkRecord heir) => $"link:{heir.Link.Id:N}";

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
