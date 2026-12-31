using LabManager.App.Design;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Hybrid;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;

namespace LabManager.App.ViewModels;

/// <summary>A link in the list. Updated in place.</summary>
public sealed class LinkItem : ObservableItem
{
    private readonly Func<LinkEntry, ResourceActions> _actions;

    internal LinkItem(LinkEntry entry, Func<LinkEntry, ResourceActions> actions)
    {
        _actions = actions;
        Source = entry;
        Actions = ResourceActions.None;
        Update(entry);
    }

    internal LinkEntry Source { get; private set; }

    /// <summary>True while a plan works on the link.</summary>
    internal bool IsWorking { get; private set; }

    public string Name => Source.Link.Name;

    public string Subtitle => string.Join("  ·  ", new[]
    {
        Source.IsOurs ? string.Join(", ", Source.Link.Labs) : string.Join(", ", Source.Link.HyperV.Networks),
        $"{ResourceIds.NameOf(Source.Link.Azure.GatewayId)} ({Source.Gateway?.Size ?? Source.Link.Azure.GatewaySize})",
        Source.Origin == LinkOrigin.AutomatedLab ? "made with Connect-Lab" : "",
    }.Where(p => p.Length > 0));

    public StatusLook Look => LinkActions.LookOf(Source);

    public string AzureEnd => "Azure";
    public StatusLook AzureLook => LinkActions.AzureLookOf(Source);

    public string HyperVEnd => Source.Link.HyperV.Gateway?.Name ?? (Source.IsOurs ? "Router" : Source.Link.HyperV.PublicEndpoint.ToString());
    public StatusLook HyperVLook => LinkActions.HyperVLookOf(Source);

    public string FromAzure => LinkFactLists.Traffic(Source) is { } t ? $"{Format.Bytes(t.FromAzure)} from Azure" : "";
    public string ToAzure => LinkFactLists.Traffic(Source) is { } t ? $"{Format.Bytes(t.ToAzure)} to Azure" : "";

    public ResourceActions Actions { get; private set; }

    internal void Update(LinkEntry entry)
    {
        Source = entry;
        IsWorking = LinkActions.RunningOn(entry.Link.Id) is not null;
        Actions = _actions(entry);
        RaiseAll();
    }

    public override string ToString() => $"{Name}, {Look.Text}";
}

/// <summary>One check of a link, with what was seen.</summary>
public sealed class LinkCheckItem : ObservableItem
{
    private readonly LinkCheck _check;
    private bool _isOpen;

    /// <param name="repair">Repairs only this, or null when that is not offered.</param>
    internal LinkCheckItem(LinkCheck check, bool isCause, Func<Task>? repair)
    {
        _check = check;
        _isOpen = isCause;
        Look = check.Result switch
        {
            CheckResult.Problem => new(StatusKind.Critical, isCause ? "Likely cause" : "Problem"),
            CheckResult.Warning => new(StatusKind.Caution, "Should change"),
            CheckResult.NotChecked => new(StatusKind.Neutral, "Not checked"),
            _ => new(StatusKind.Success, "Fine"),
        };
        Actions = repair is null ? ResourceActions.None
            : new ResourceActions(new ResourceAction(check.Result == CheckResult.Problem ? "Repair only this…" : "Change this…", "", repair, CapabilityArea.Hybrid), []);
    }

    public string Title => _check.Title;
    public string Text => _check.Text;
    public StatusLook Look { get; }
    public string Evidence => string.Join(Environment.NewLine, _check.Evidence);
    public string Advice => _check.Advice ?? "";
    public bool HasNothingMore => Evidence.Length == 0 && Advice.Length == 0;
    public ResourceActions Actions { get; }

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            _isOpen = value;
            Raise(nameof(IsOpen));
        }
    }

    public override string ToString() => $"{Title}, {Look.Text}. {Text}";
}

/// <summary>Something to choose in a list: a virtual network, a machine.</summary>
public sealed class LinkOption(string title, string detail, object value)
{
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    internal object Value { get; } = value;

    public override string ToString() => Title;
}

/// <summary>A lab in the form for a link.</summary>
public sealed class LinkLabOption
{
    internal LinkLabOption(LabChoice lab, LinkForm form)
    {
        Lab = lab;
        IsChosen = form.IsChosen(lab);
        Obstacle = form.FindObstacle(lab) ?? "";
    }

    internal LabChoice Lab { get; }
    public string Name => Lab.Name;
    /// <summary>With their names only where those say more than the name of the lab.</summary>
    public string Networks => string.Join(", ", Lab.Networks.Select(n => n.Name.Equals(Lab.Name, StringComparison.OrdinalIgnoreCase) ? $"{n.Range}" : $"{n.Name} {n.Range}"));
    public bool IsChosen { get; }

    /// <summary>Why it cannot be linked with the chosen network, or "".</summary>
    public string Obstacle { get; }

    /// <summary>A lab that is chosen can always be taken out again.</summary>
    public bool CanChoose => Obstacle.Length == 0 || IsChosen;
}

/// <summary>The labelled values about a link.</summary>
internal static class LinkFactLists
{
    /// <summary>What went through the tunnel. The machine counts at once, Azure later. Null when neither can say.</summary>
    public static (long FromAzure, long ToAzure)? Traffic(LinkEntry entry) =>
        entry.Tunnel?.Value is { } tunnel ? (tunnel.BytesIn, tunnel.BytesOut)
        : entry.Connection is { } connection ? (connection.BytesOut, connection.BytesIn) : null;

    public static IReadOnlyList<Fact> OfHyperV(LinkEntry entry)
    {
        var end = entry.Link.HyperV;
        List<Fact> facts = [];

        if (entry.IsOurs) facts.Add(new("Labs", entry.Link.Labs.Count > 0 ? string.Join(", ", entry.Link.Labs) : "Not known"));
        facts.Add(new("Networks", List(end.Networks), IsCode: true));
        if (end.Gateway is not null) facts.Add(new("VPN interface", end.InterfaceName));
        facts.Add(new("Public address", end.PublicEndpoint.ToString() is { Length: > 0 } address ? address : "Not known", IsCode: true));

        if (end.PublicEndpoint is { DnsName: null, Address: not null } && entry.IsOurs && entry.Record is not null)
            facts.Add(new("Address from", end.PublicEndpoint.Source switch
            {
                PublicAddressSource.Machine => $"Seen from {end.Gateway?.Name}",
                PublicAddressSource.Host => "Seen from this host",
                _ => "Entered",
            }));
        if (entry.Tunnel is { Problem: { } problem }) facts.Add(new("State", problem));
        else if (entry.LastError is { } error) facts.Add(new("Last attempt", error));
        return facts;
    }

    public static IReadOnlyList<Fact> OfAzure(LinkEntry entry, NetworkFacts? network)
    {
        var end = entry.Link.Azure;
        List<Fact> facts =
        [
            new("Virtual network", end.VirtualNetworkId.Length > 0 ? ResourceIds.NameOf(end.VirtualNetworkId) : "Not known"),
        ];
        if ((network?.AddressSpace ?? end.Networks) is { Count: > 0 } ranges) facts.Add(new("Networks", List(ranges), IsCode: true));
        if (network?.SharesGatewayWith.Where(p => p.RemoteAddressSpace.Count > 0).Select(p => $"{ResourceIds.NameOf(p.RemoteNetworkId)} ({List(p.RemoteAddressSpace)})").ToList() is { Count: > 0 } peers)
            facts.Add(new("Also reaches", string.Join(Environment.NewLine, peers)));
        facts.Add(new("Gateway size", entry.Gateway?.Size ?? end.GatewaySize));
        facts.Add(new("Public address", entry.Gateway?.PublicAddress ?? "None yet", IsCode: true));
        facts.Add(new("Resource group", $"{ResourceIds.GroupOf(end.GatewayId)}, {end.Location}"));
        if (entry.Problem is { } problem) facts.Add(new("State", problem));
        return facts;
    }

    public static IReadOnlyList<Fact> OfSettings(LinkEntry entry, LinkFacts? seen, LinkPrices? prices)
    {
        var link = entry.Link;
        var encryption = entry.Connection is { } connection ? connection.Encryption : link.Encryption;
        var names = link.Names.Lab.Select(f => $"{f.Server.Name} asks {List(f.Servers)} for {f.Zone}")
            .Concat(link.Names.Azure.Select(f => $"{ResourceIds.NameOf(f.MachineId)} in Azure asks {List(f.Servers)} for {f.Zone}"))
            .Concat(link.Names.AzureAdapters.Select(a => $"{ResourceIds.NameOf(a.AdapterId)} in Azure asks {List(a.Servers)} for all names")).ToList();

        List<Fact> facts =
        [
            new("Made with", entry switch
            {
                { Record: { } record } => $"Lab Manager, {Format.When(record.CreatedAt)}",
                { Origin: LinkOrigin.LabManager } => "Lab Manager, on another host or before its list was lost",
                { Origin: LinkOrigin.AutomatedLab } => "AutomatedLab's Connect-Lab",
                _ => "Something else",
            }),
            new("Connection", ResourceIds.NameOf(link.Azure.ConnectionId)),
            new("Encryption", encryption?.ToString() ?? "Azure's default settings"),
        ];
        if (entry.IsOurs)
        {
            facts.Add(new("Names", names.Count > 0 ? string.Join(Environment.NewLine, names) : "Not set up by this link"));
            facts.Add(new("This host", link.HostUsesLink ? "Uses the link too"
                : seen?.ReachedFromHost is { Count: > 0 } reached ? $"Reaches {List(reached)} through it, by a route that is not part of the link" : "Does not use the link itself"));
        }
        if (prices?.TogetherPerMonth(entry.Gateway?.Size ?? link.Azure.GatewaySize) is { } cost)
            facts.Add(new("Cost", $"About {Format.Money(cost, prices.Currency)} a month for the gateway and its public IP, without traffic. {prices.Basis}"));
        return facts;
    }

    /// <summary>What was made for the link or taken over by it, by where it is.</summary>
    public static IReadOnlyList<Fact> OfOwned(LinkRecord record)
    {
        static string Where(OwnedItem item) => item.Machine?.Name ?? (item.Kind is OwnedKind.Host or OwnedKind.WayOut ? "This host" : "Azure");

        return [.. record.Owned.GroupBy(Where).OrderBy(g => g.Key != "Azure").Select(g => new Fact(g.Key, string.Join(Environment.NewLine, g.Select(i => i.Title))))];
    }

    private static string List<T>(IReadOnlyCollection<T> values) => values.Count > 0 ? string.Join(", ", values) : "Not known";
}
