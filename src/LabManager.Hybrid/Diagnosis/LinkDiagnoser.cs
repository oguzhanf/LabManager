using System.Globalization;
using LabManager.Core.Networking;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Diagnosis;

/// <summary>
/// Finds out why a link does not work. It only looks at facts, so the same facts always give the same answer.
///
/// NAT between the gateway machine and Azure is normal and never a finding. A tunnel that is up proves that the ports, the
/// keys and the encryption settings fit, so these are only questioned while it is down.
/// </summary>
public sealed class LinkDiagnoser
{
    private readonly LinkDefinition _link;
    private readonly LinkFacts _facts;
    private readonly List<LinkCheck> _checks = [];
    private readonly GatewayMachineFacts? _machine;
    private readonly VpnInterfaceFacts? _interface;
    private readonly ConnectionFacts? _connection;
    private readonly bool _isConnected;
    private readonly IReadOnlyList<PublicRange> _unusedPublic;
    private LinkDefinition _wanted;

    private LinkDiagnoser(LinkDefinition link, LinkFacts facts, LinkRecord? known)
    {
        (_link, _facts) = (link, facts);
        _wanted = CurrentLink.Of(link, facts);
        _machine = facts.Machine.Value;
        _interface = _machine?.FindInterface(link.HyperV.InterfaceName);
        _connection = facts.Connection.Value;
        _isConnected = _interface?.IsConnected ?? (_machine is null && _connection?.IsConnected == true);
        _unusedPublic = facts.Network.Value is { } network ? RangeCheck.FindUnusedPublic(network, _interface?.Routes ?? [], known?.Owned ?? []) : [];
    }

    /// <param name="known">What Lab Manager wrote down about the link, or null.</param>
    public static LinkDiagnosis Diagnose(LinkDefinition link, LinkFacts facts, LinkRecord? known = null) => new LinkDiagnoser(link, facts, known).Diagnose();

    private bool HasMachine => _link.HyperV.Gateway is not null;
    private string MachineName => _link.HyperV.Gateway?.Name ?? "";
    private VpnErrorKind Error => _isConnected || _interface is null ? VpnErrorKind.None : VpnErrors.KindOf(_interface.LastError);

    /// <summary>True when the last attempt got something back from Azure, on whichever port.</summary>
    private bool HasAnswer => _machine?.LastAttempt is AttemptProgress.Answered or AttemptProgress.NoAnswerOn4500 || IsAnswer(Error);

    private static bool IsAnswer(VpnErrorKind error) => error is VpnErrorKind.DifferentKeys or VpnErrorKind.DifferentEncryption or VpnErrorKind.DifferentVersion or VpnErrorKind.Refused;

    /// <summary>True when the VPN interface connects to something else than the gateway. What happened then says nothing about the gateway.</summary>
    private bool LeadsElsewhere =>
        !_isConnected && _interface is { } current && _facts.Gateway.Value?.PublicAddress is { } target && !(current.Destinations is [var only] && only == target);

    private const string AfterTheInterface = "This can only be judged when the VPN interface connects to the gateway in Azure.";

    /// <summary>
    /// Why an answer says nothing about the settings and the key of this link, or null. The other end finds them by the address
    /// that the tunnel comes from, and another server has its own.
    /// </summary>
    private string? WhyWorthless => LeadsElsewhere ? AfterTheInterface
        : _checks.Any(c => c is { Id: "public-address", Result: CheckResult.Problem }) ? "This can only be judged when Azure expects the right public address." : null;

    /// <summary>What the lab should reach. A public range that the link does not use is not missing: see <see cref="CheckPublicRanges"/>.</summary>
    private IReadOnlyList<Ipv4Prefix> AzureRanges => [.. (_facts.Network.Value?.LinkedRanges ?? []).Except(_unusedPublic.Select(p => p.Range))];

    private LinkDiagnosis Diagnose()
    {
        CheckAzureEnd();
        CheckGateway();
        CheckGatewaySubnet();
        if (HasMachine)
        {
            CheckMachine();
            CheckWayOut();
        }
        CheckPublicAddress();
        if (HasMachine)
        {
            CheckService();
            CheckInterface();
        }
        CheckConnectionSettings();
        if (HasMachine)
        {
            CheckPorts();
            CheckEncryption();
        }
        CheckKey();
        CheckLabDefinitions();
        CheckOverlaps();
        CheckRanges();
        CheckPublicRanges();
        CheckSharedGateway();
        if (HasMachine) CheckLabMachines();
        CheckAzureAccess();
        CheckNames();
        CheckNetworkDns();
        CheckHost();
        CheckTunnel();

        return new LinkDiagnosis { At = _facts.ReadAt, IsConnected = _isConnected, Checks = _checks, Wanted = _wanted };
    }

    // --- Azure --------------------------------------------------------------------------------

    private void CheckAzureEnd()
    {
        const string id = "azure-end", title = "Azure end";
        var problems = new[] { _facts.Network.Problem, _facts.Gateway.Problem, _facts.Connection.Problem, _facts.LocalGateway.Problem }.OfType<string>().Distinct().ToList();

        if (_facts.Network.IsAbsent)
            Problem(id, title, $"The virtual network '{ResourceIds.NameOf(_link.Azure.VirtualNetworkId)}' no longer exists.", advice: "Remove the link.");
        else if (_facts.Gateway.IsAbsent)
            Problem(id, title, "The virtual network has no VPN gateway any more.", LinkAspects.Link);
        else if (_facts.Connection.IsAbsent)
            Problem(id, title, $"The connection '{ResourceIds.NameOf(_link.Azure.ConnectionId)}' no longer exists.", LinkAspects.Link);
        else if (_facts.LocalGateway.IsAbsent)
            Problem(id, title, $"The local network gateway '{ResourceIds.NameOf(_link.Azure.LocalGatewayId)}' no longer exists.", LinkAspects.Link);
        else if (problems.Count > 0)
            NotChecked(id, title, string.Join(" ", problems));
        else if (_connection!.State.Equals("Failed", StringComparison.OrdinalIgnoreCase))
            Problem(id, title, $"Azure reports that the last change to the connection '{_connection.Name}' failed.", LinkAspects.Connection, advice: "Its activity log in Azure has the reason.");
        else
            Fine(id, title, "The gateway, the local network gateway and the connection exist.");
    }

    private void CheckGateway()
    {
        if (_facts.Gateway.Value is not { } gateway) return;
        const string id = "gateway", title = "VPN gateway in Azure";
        string[] evidence = [$"'{gateway.Name}' has the size {gateway.Size} and the state {gateway.State}."];

        if (!gateway.IsVpn || !gateway.IsRouteBased)
            Problem(id, title, $"The gateway '{gateway.Name}' is {(gateway.IsVpn ? "policy-based" : "for ExpressRoute")}. Windows can only connect to a route-based VPN gateway.", advice: "Create a route-based gateway.", evidence: evidence);
        else if (gateway.State.Equals("Failed", StringComparison.OrdinalIgnoreCase))
            Problem(id, title, $"The gateway '{gateway.Name}' is in a failed state.", LinkAspects.Gateway, evidence: evidence);
        else if (gateway.State.Equals("Updating", StringComparison.OrdinalIgnoreCase))
            Warning(id, title, $"Azure is changing the gateway '{gateway.Name}' right now. The tunnel can be down until that is done.", evidence: evidence);
        else if (gateway.IsRetired)
            Warning(id, title, $"The gateway has the size {gateway.Size}, which Azure has retired. It keeps running, but Azure refuses every change to it and its links until it moves to {GatewaySizes.Find(gateway.Size)!.ReplacedBy}.",
                LinkAspects.Gateway, evidence: gateway.HasBasicPublicIp == true ? [.. evidence, "Its public IP is of the retired Basic kind, so it moves in three phases and keeps its address."] : evidence);
        else
            Fine(id, title, $"'{gateway.Name}' ({gateway.Size}) works.", evidence);
    }

    private void CheckGatewaySubnet()
    {
        if (_facts.Network.Value is not { GatewaySubnet: not null } network) return;
        const string id = "gateway-subnet", title = "GatewaySubnet";

        if (AccessCheck.FindGatewaySubnetProblems(network, _facts.Access.Value) is { Texts: var problems })
            Problem(id, title, problems[0], LinkAspects.Gateway, evidence: problems.Skip(1).ToArray());
        else if (network.GatewaySubnet!.RouteTableId is { } table && _facts.Access.Value?.FindRouteTable(table) is null)
            NotChecked(id, title, $"The route table '{ResourceIds.NameOf(table)}' of the GatewaySubnet could not be read. {_facts.Access.Problem}");
        else
            Fine(id, title, "It has nothing that Azure does not support there.");
    }

    // --- The gateway machine --------------------------------------------------------------------

    private void CheckMachine()
    {
        const string id = "machine", title = "Gateway machine";

        if (_machine is not null)
        {
            // Lab machines use an address in their own network to get to it.
            var apart = _facts.LabNetworks.FirstOrDefault(n => _wanted.HyperV.Networks.Contains(n.Range) && _machine.AddressIn(n.Range) is null);
            if (apart is null) Fine(id, title, $"'{MachineName}' runs {_machine.OperatingSystem}.");
            else Problem(id, title, $"'{MachineName}' has no address in {apart.Range}, the network of the lab '{apart.Lab}', so machines there cannot reach it.", LinkAspects.Interface | LinkAspects.MachineRoutes);
            return;
        }

        var onHost = _facts.Host.Value?.Network.Machines.FirstOrDefault(m => Guid.TryParse(m.Id, out var known) && known == _link.HyperV.Gateway!.Id);
        if (_facts.Host.Value?.Network.Knows(HostNetworkParts.Machines) == true && onHost is null)
            Problem(id, title, $"The gateway machine '{MachineName}' no longer exists on this host.", advice: "Change the link and choose another machine.");
        else if (onHost is { IsRunning: false })
            Problem(id, title, $"The gateway machine '{MachineName}' is not running ({onHost.State}).", advice: "Start it. The tunnel then comes up by itself.");
        else
            NotChecked(id, title, _facts.Machine.Problem ?? "It was not looked at.");
    }

    private void CheckWayOut()
    {
        const string id = "way-out", title = "Way to the internet";
        if (_machine is null)
        {
            NotChecked(id, title, "The gateway machine was not looked at.");
            return;
        }

        var host = _facts.Host.Value;
        var way = host is null ? null : WayOut.Of(_machine, host);

        if (_facts.PublicAddress.Value is { Source: PublicAddressSource.Machine } seen)
        {
            var evidence = $"Seen on the internet as {string.Join(", ", seen.Addresses)}.";
            if (host?.Azure?.WayOut == AzureWayOut.Default)
                Warning(id, title, "This host is a virtual machine in Azure without a public IP or NAT gateway of its own. Azure can change its public address without notice, and the link is then down until it is repaired.",
                    advice: "Give this host a public IP or a NAT gateway in Azure.", evidence: [evidence]);
            else
                Fine(id, title, $"'{MachineName}' reaches the internet{(way is { Kind: not WayOutKind.None } ? $" through {way.Title}" : "")}.", [evidence]);
            return;
        }

        // The service that tells the address can be blocked where nothing else is.
        if (_isConnected)
            Fine(id, title, "The tunnel is up, so the machine reaches Azure.");
        else if (HasAnswer && way?.Problem is null)
            Fine(id, title, "Azure answered the last attempt, so the machine reaches it.");
        else if (_facts.PublicAddress.Problem is { } problem && way?.Problem is null)
            NotChecked(id, title, problem);
        else
            Problem(id, title, $"'{MachineName}' does not reach the internet. {way?.Problem ?? "Its settings look right, so a firewall in the machine or on this host may block it."}",
                way is { Kind: not (WayOutKind.ExternalSwitch or WayOutKind.DefaultSwitch), Problem: not null } ? LinkAspects.WayOut : LinkAspects.None,
                advice: way?.Problem is null ? "Check the firewall of the machine and the network of this host." : null,
                evidence: [$"Default gateway: {_machine.DefaultGateway?.ToString() ?? "none"}.", .. PublicAddressService.Explain(_facts.PublicAddress.Value?.MachineProblem).Trim() is { Length: > 0 } said ? [said] : Array.Empty<string>()]);
    }

    private void CheckPublicAddress()
    {
        const string id = "public-address", title = "Public address of the Hyper-V end";
        if (_facts.LocalGateway.Value is not { } localGateway) return;

        var expected = localGateway.DnsName is null ? localGateway.Address : _facts.DnsNameAddress?.Value?.Single?.ToString();
        var known = localGateway.DnsName is { } name ? $"{name}, which leads to {expected ?? "no address"}" : localGateway.Address ?? "none";
        var evidence = new List<string> { $"Azure expects the tunnel from {known} (local network gateway '{localGateway.Name}')." };
        if (_facts.PublicAddress.Value is { } address)
            evidence.Add($"{(address.Source == PublicAddressSource.Machine ? $"'{MachineName}'" : "This host")} is seen as {string.Join(", ", address.Addresses)}.");

        if (_isConnected && localGateway.DnsName is null && _link.HyperV.PublicEndpoint is not { Source: PublicAddressSource.Entered }
            && _facts.PublicAddress.Value is { Source: PublicAddressSource.Machine, Single: { } moved } && moved.ToString() != expected)
        {
            Correct(l => l with { HyperV = l.HyperV with { PublicEndpoint = new PublicEndpoint { Address = moved, Source = PublicAddressSource.Machine } } });
            Warning(id, title, $"'{MachineName}' is seen on the internet as {moved} now, and Azure still expects {expected}. Windows shows the tunnel as connected, but it notices such a change only after some minutes.", LinkAspects.LocalGateway, evidence: evidence);
        }
        else if (_isConnected)
            Fine(id, title, "The tunnel is up, so Azure expects the right address.", [evidence[0]]);
        else if (_facts.PublicAddress.Value is not { } seen)
            NotChecked(id, title, _facts.PublicAddress.Problem ?? $"{PublicAddressService.Host} did not answer, so the public address is not known.", evidence);
        else if (seen.Single is not { } single)
            Problem(id, title, $"The public address changes from request to request: {string.Join(", ", seen.Addresses)}. Azure accepts the tunnel from one address only.",
                advice: "Give this host's network one address that stays, for example with a NAT gateway that has a single public IP.", evidence: evidence);
        else if (single.ToString() == expected)
            Fine(id, title, $"Azure expects {expected}, and that is the address.", evidence);
        else if (!HasMachine)
        {
            // This host is probably behind the user's router, but nobody knows.
            Correct(l => l with { HyperV = l.HyperV with { PublicEndpoint = new PublicEndpoint { Address = single, Source = seen.Source } } });
            Warning(id, title, $"This host is seen on the internet as {single}, but Azure expects {expected}. If your router uses the same internet connection, its address has changed.", LinkAspects.LocalGateway, evidence: evidence);
        }
        else if (seen.Source == PublicAddressSource.Host && !LeavesThroughHost)
            Warning(id, title, $"This host is seen on the internet as {single}, and Azure expects {expected ?? "no address"}. {(_machine is null ? $"'{MachineName}' could not be asked" : $"'{MachineName}' has another way out than this host")}, so it is not known whether this is the cause.",
                advice: _machine is null ? "Look again when the machine can be reached." : "Compare the address that the machine's way out has on the internet.", evidence: evidence);
        else if (localGateway.DnsName is not null)
            Problem(id, title, $"The name {localGateway.DnsName} leads to {expected ?? "no address"}, but the public address is {single}.", advice: $"Let {localGateway.DnsName} lead to {single}. Azure looks it up again by itself.", evidence: evidence);
        else if (_link.HyperV.PublicEndpoint is { Source: PublicAddressSource.Entered, Address: not null })
            Warning(id, title, $"'{MachineName}' is seen on the internet as {single}, but you entered {expected ?? "no address"} for this link. That is right when the tunnel leaves through another address than web requests.",
                advice: "If nothing else explains why the tunnel is down, change the link and let it use the address that is seen.", evidence: evidence);
        else
        {
            Correct(l => l with { HyperV = l.HyperV with { PublicEndpoint = new PublicEndpoint { Address = single, Source = seen.Source } } });
            Problem(id, title, $"The public address of the Hyper-V end is {single} now, and Azure still expects {expected}.", LinkAspects.LocalGateway, evidence: evidence);
        }
    }

    /// <summary>True when the packets of the gateway machine get the public address of this host.</summary>
    private bool LeavesThroughHost => _machine is not null && _facts.Host.Value is { } host && WayOut.Of(_machine, host).Kind == WayOutKind.HostNat;

    private void CheckService()
    {
        const string id = "vpn-service", title = "VPN service in the gateway machine";
        const LinkAspects repair = LinkAspects.VpnService | LinkAspects.Interface;

        // Nobody misses an answer in a network where the gateway machine is alone.
        bool HasOtherMachines(MachineAdapterFacts adapter) => _facts.LabMachines.Any(m => m.Machine.Id != _link.HyperV.Gateway?.Id
            && m.Addresses.Any(a => adapter.Addresses.Any(own => own.Network.Contains(a.Address))));

        if (_machine is not { } machine) NotChecked(id, title, "The gateway machine was not looked at.");
        else if (!machine.IsWindowsServer) Problem(id, title, $"'{MachineName}' runs {machine.OperatingSystem}. Routing and Remote Access needs Windows Server.", advice: "Change the link and choose another machine.");
        else if (machine.Service.MissingFeatures.Count > 0) Problem(id, title, $"Routing and Remote Access is not installed in '{MachineName}'.", repair, evidence: [$"Missing Windows features: {string.Join(", ", machine.Service.MissingFeatures)}."]);
        else if (machine.Service.NeedsRestart) Problem(id, title, $"'{MachineName}' has to restart to finish installing Routing and Remote Access.", repair);
        else if (!machine.Service.IsSiteToSiteOn) Problem(id, title, $"Site-to-site VPN is turned off in '{MachineName}'.", repair);
        else if (machine.Service.LacksTunnelPorts) Problem(id, title, $"Routing and Remote Access in '{MachineName}' runs, but it was never set up for tunnels.", repair,
            evidence: ["All its ports are for clients that dial in. AutomatedLab's role Routing leaves it like that.", .. LastError()]);
        else if (!machine.Service.IsRunning) Problem(id, title, $"The Routing and Remote Access service in '{MachineName}' does not run.", repair, evidence: [$"State: {machine.Service.ServiceState}. Start type: {machine.Service.StartType}."]);
        else if (machine.NatAdaptersIn(_link.HyperV.Networks).FirstOrDefault(a => !machine.NeedsNatOn(a)) is { } useless)
            Problem(id, title, $"'{MachineName}' has NAT on '{useless.Name}', its adapter in the lab. That NAT lets almost nothing through between the lab and Azure.",
                LinkAspects.VpnService, evidence: ["AutomatedLab turns on NAT at the adapter on an external switch."]);
        else if (!machine.Service.StartsByItself) Warning(id, title, $"The Routing and Remote Access service does not start by itself, so the tunnel stays down after a restart of '{MachineName}'.", LinkAspects.VpnService, evidence: [$"Start type: {machine.Service.StartType}."]);
        else if (machine.NatAdaptersIn(_link.HyperV.Networks).FirstOrDefault(HasOtherMachines) is { } needed)
            Warning(id, title, $"'{MachineName}' has NAT on '{needed.Name}', and the lab needs it for its way to the internet. It also keeps the machines on the side of '{needed.Name}' and Azure apart.",
                advice: $"If they have to reach each other: give the router {machine.DefaultGateway} a route to the other networks of the lab through '{MachineName}', and take '{needed.Name}' out of the NAT.");
        else Fine(id, title, "Routing and Remote Access is installed and runs.");
    }

    private void CheckInterface()
    {
        const string id = "interface", title = "VPN interface";
        var name = _link.HyperV.InterfaceName;

        if (_machine is not { } machine || machine.Service is not { IsSiteToSiteOn: true, IsRunning: true })
        {
            NotChecked(id, title, _machine is null ? "The gateway machine was not looked at." : "Windows only shows its interfaces while the service runs.");
            return;
        }

        if (_interface is not { } current)
        {
            var others = machine.Interfaces.Select(i => $"'{i.Name}' to {string.Join(", ", i.Destinations)}").ToList();
            Problem(id, title, $"The VPN interface '{name}' does not exist in '{MachineName}'.", LinkAspects.Interface, evidence: others.Count == 0 ? [] : [$"There are others: {string.Join("; ", others)}."]);
            return;
        }

        if (LeadsElsewhere)
            Problem(id, title, $"'{name}' connects to {string.Join(", ", current.Destinations)}, but the gateway in Azure has the address {_facts.Gateway.Value!.PublicAddress}.", LinkAspects.Interface);
        else if (!current.IsEnabled)
            Problem(id, title, $"'{name}' is disabled.", LinkAspects.Interface);
        else if (!current.UsesSharedKey || !current.Protocol.Equals("IKEv2", StringComparison.OrdinalIgnoreCase))
            Problem(id, title, $"'{name}' does not use IKEv2 with a shared key.", LinkAspects.Interface, evidence: [$"Protocol: {current.Protocol}. Shared key: {(current.UsesSharedKey ? "yes" : "no")}."]);
        else if (!current.StaysConnected)
            Warning(id, title, $"'{name}' disconnects when there is no traffic. Azure cannot open the tunnel from its side, so it stays down until a lab machine needs it.", LinkAspects.Interface);
        else if (machine.PingOf(name) is not { } ping || !AzureRanges.Any(r => r.Contains(ping)))
            Warning(id, title, $"Nothing keeps '{name}' open. After five minutes without traffic, Windows closes the tunnel and does not show it. Machines in Azure then do not reach the lab until something there sends first.", LinkAspects.Interface);
        else
            Fine(id, title, $"'{name}' connects to {string.Join(", ", current.Destinations)} and stays connected.");
    }

    // --- What both ends have to agree on -----------------------------------------------------------

    private void CheckConnectionSettings()
    {
        if (_connection is not { } connection) return;
        const string id = "connection", title = "Connection settings";

        if (HasMachine && !connection.Protocol.Equals("IKEv2", StringComparison.OrdinalIgnoreCase))
            Problem(id, title, $"The connection uses {connection.Protocol}. Windows only has IKEv2.", LinkAspects.Connection);
        else if (connection.Mode == "InitiatorOnly" || (Error == VpnErrorKind.Refused && !LeadsElsewhere))
            Problem(id, title, "Only Azure may start this connection. Behind NAT it has to be the Hyper-V end.", LinkAspects.Connection, evidence: [$"Connection mode: {connection.Mode}.", .. LastError()]);
        else if (connection.UsesPolicySelectors)
            Problem(id, title, "The connection only accepts traffic between single pairs of ranges. Windows offers all of them at once.", LinkAspects.Connection, evidence: ["Policy-based traffic selectors are on."]);
        else
            Fine(id, title, $"The connection uses {connection.Protocol} and accepts it from both ends.");
    }

    private void CheckPorts()
    {
        const string id = "ports", title = "UDP 500 and 4500";
        var attempt = _machine?.LastAttempt ?? AttemptProgress.Unknown;

        if (_isConnected)
        {
            Fine(id, title, "The tunnel is up, so both ports work.");
            return;
        }

        if (LeadsElsewhere)
        {
            NotChecked(id, title, AfterTheInterface);
            return;
        }

        if (attempt == AttemptProgress.Answered || IsAnswer(Error))
        {
            Fine(id, title, "Azure answered the last attempt, so the packets get there and back.", LastError());
            return;
        }

        // Azure keeps silent towards an address it does not know, so silence proves nothing about the ports.
        if (_checks.Any(c => c is { Id: "public-address" or "way-out" or "gateway", Result: CheckResult.Problem }))
        {
            NotChecked(id, title, "This can only be judged when the problem above is solved.");
            return;
        }

        if (Error != VpnErrorKind.NoAnswer && attempt == AttemptProgress.Unknown)
        {
            NotChecked(id, title, _machine is null ? "The gateway machine was not looked at." : _interface is { IsTrying: true } ? "Windows is still trying to connect." : "There was no attempt to connect yet.");
            return;
        }

        var silent = attempt switch { AttemptProgress.NoAnswerOn500 => "UDP 500", AttemptProgress.NoAnswerOn4500 => "UDP 4500", _ => "UDP 500 or 4500" };
        var needed = attempt == AttemptProgress.NoAnswerOn4500 ? 4500 : 500;
        var host = _facts.Host.Value;
        var evidence = LastError().ToList();
        var advice = "Something between this host and Azure drops the packets. Allow UDP 500 and 4500 in both directions there.";

        if (host?.Azure?.Blocks is { Count: > 0 } blocks)
        {
            Problem(id, title, blocks[0], advice: "Allow UDP 500 and 4500 from this host to the internet in Azure.", evidence: [.. evidence, .. blocks.Skip(1)]);
            return;
        }

        if (host?.NatPorts is { } passed && _machine is not null && WayOut.Of(_machine, host).Kind == WayOutKind.HostNat)
        {
            evidence.Add(passed.Count == 0 ? "The NAT of this host has seen no packets to the gateway in Azure." : $"The NAT of this host has sent packets to the gateway in Azure on UDP {string.Join(" and ", passed)}.");

            if (!passed.Contains(needed))
            {
                Problem(id, title, $"Azure does not answer on {silent}, and the packets do not even leave this host.",
                    advice: $"Something in '{MachineName}' or on this host drops UDP {needed}. A rule of Windows' own firewall in the machine does not stop its VPN, so look for " +
                            "a security product, or for an access list on the network adapter of the machine in Hyper-V.", evidence: evidence);
                return;
            }

            // Windows does not say which of the two was silent.
            if (attempt == AttemptProgress.Unknown && !passed.Contains(4500))
            {
                evidence.Add("None went out on UDP 4500, which Windows uses as soon as UDP 500 is answered.");
                advice += $" If they are allowed, something in '{MachineName}' or on this host drops UDP 4500.";
            }
        }

        if (host?.Azure?.NotRead is { } unread) evidence.Add($"The network of this host in Azure could not be checked: {unread}");
        Problem(id, title, $"Azure does not answer on {silent}.", advice: advice, evidence: evidence);
    }

    private void CheckEncryption()
    {
        const string id = "encryption", title = "Encryption settings";
        if (_connection is not { } connection || _interface is not { } current)
        {
            NotChecked(id, title, "The settings of both ends are needed for this.");
            return;
        }

        var fit = Encryption.Compare(connection.Encryption, current.Encryption, out var differences);
        string[] evidence =
        [
            $"Azure: {connection.Encryption?.ToString() ?? "default"}.",
            $"Windows: {(current.IsEncryptionUnclear ? "settings of its own that could not be read" : current.Encryption?.ToString() ?? "default")}.",
        ];

        if (_isConnected)
            Fine(id, title, "The tunnel is up, so the settings fit.", evidence);
        else if (!current.IsEncryptionUnclear && fit == EncryptionFit.DoesNotFit)
            Mismatch($"The two ends have different settings: {string.Join("; ", differences.Select(d => $"{d.Setting} is {d.Azure} in Azure and {d.Windows} in Windows"))}.");
        else if (Error == VpnErrorKind.DifferentEncryption && WhyWorthless is { } reason)
            NotChecked(id, title, reason, [.. evidence, .. LastError()]);
        else if (Error == VpnErrorKind.DifferentEncryption)
            Mismatch("The two ends found no encryption settings that both accept.");
        else if (current.IsEncryptionUnclear || fit == EncryptionFit.Unclear)
            NotChecked(id, title, "Only a connection attempt shows whether the settings fit.", evidence);
        else
            Fine(id, title, "The settings of the two ends fit.", evidence);

        void Mismatch(string text)
        {
            // The Hyper-V end follows Azure, unless Windows does not have what Azure wants.
            var impossible = connection.Encryption is null ? [] : Encryption.NotInWindows(connection.Encryption);
            if (impossible.Count > 0) Correct(l => l with { Encryption = GatewaySizes.Find(l.Azure.GatewaySize)?.HasCustomEncryption == false ? null : EncryptionSettings.Strong });

            Problem(id, title, text, impossible.Count > 0 ? LinkAspects.Interface | LinkAspects.Connection : LinkAspects.Interface,
                evidence: [.. evidence, .. LastError(), .. impossible.Count > 0 ? [$"Windows does not have {string.Join(", ", impossible)}."] : Array.Empty<string>()]);
        }
    }

    private void CheckKey()
    {
        if (_connection is not { } connection) return;
        const string id = "shared-key", title = "Shared key";
        var noKey = _isConnected ? null : _machine?.Events.FirstOrDefault(e => e.Id == 20287);

        if (Error == VpnErrorKind.DifferentKeys && WhyWorthless is { } reason)
            NotChecked(id, title, reason, LastError());
        else if (Error == VpnErrorKind.DifferentKeys)
            Problem(id, title, "The two ends have different shared keys.", LinkAspects.Key, evidence: LastError());
        else if (noKey is not null && Error is VpnErrorKind.Other or VpnErrorKind.None)
            Problem(id, title, "The VPN interface has no usable shared key.", LinkAspects.Key, evidence: [Describe(noKey)]);
        else if (connection.Key == KeyKind.BuiltIn)
            Warning(id, title, "The link uses AutomatedLab's built-in key. Everyone can read it in AutomatedLab's source, so it protects nothing.", LinkAspects.Key);
        else if (_isConnected)
            Fine(id, title, "The tunnel is up, so the keys are the same.", connection.Key == KeyKind.Unknown ? ["The key in Azure could not be read, so it is not known whether it is AutomatedLab's built-in one."] : []);
        else
            NotChecked(id, title, HasMachine ? "Windows does not show its key. Only an answered attempt tells whether the two are the same." : "Compare it with the key in your router.");
    }

    // --- Address ranges -----------------------------------------------------------------------------

    private void CheckLabDefinitions()
    {
        if (_facts.FindLabProblems(_link.Labs) is { Count: > 0 } problems)
            Warning("lab-definition", "Definition of the lab", problems[0], advice: "Correct that first. Until then the link can be removed, but not changed or repaired.", evidence: [.. problems.Skip(1)]);
    }

    /// <summary>
    /// True when a range of the link belongs to no lab any more. Nobody knows that while the definition of a linked lab is
    /// not used, because the range can be the one of that lab.
    /// </summary>
    private bool IsOfNoLab(Ipv4Prefix range) =>
        _facts.LabNetworks.Count > 0 && !_facts.LabNetworks.Any(l => l.Range.Overlaps(range))
        && _facts.FindLabProblems(_link.Labs.Count > 0 ? _link.Labs : _facts.LabProblems.Keys).Count == 0;

    private void CheckOverlaps()
    {
        const string id = "overlap", title = "Overlapping ranges";
        if (_facts.Network.Value is not { } network || _facts.LocalGateway.Value is null) return;

        var overlaps = RangeCheck.FindOverlaps(_wanted, _facts, network, network.AddressSpace);
        if (overlaps.Count == 0)
        {
            if (_facts.OtherLinksProblem is { } problem) NotChecked(id, title, $"The other links of the gateway could not be read. {problem}");
            else Fine(id, title, "The ranges of the lab, of Azure and of other links do not overlap.");
            return;
        }

        // An entry that belongs to no lab any more can go. Anything else means that one side has to move.
        var unused = _wanted.HyperV.Networks.Where(n => overlaps.Any(o => o.Range == n || o.Other == n) && IsOfNoLab(n)).ToList();
        var canRepair = unused.Count > 0 && unused.Count < _wanted.HyperV.Networks.Count && overlaps.All(o => unused.Contains(o.Range) || unused.Contains(o.Other));

        if (canRepair) Correct(l => l with { HyperV = l.HyperV with { Networks = [.. l.HyperV.Networks.Except(unused)] } });
        Problem(id, title, overlaps[0].ToString(), canRepair ? LinkAspects.LocalGateway : LinkAspects.None,
            advice: canRepair ? null : "Give the lab or the virtual network another range. Traffic between the two goes the wrong way until then.",
            evidence: [.. overlaps.Skip(1).Select(o => o.ToString()), .. canRepair ? [$"No lab uses {string.Join(", ", unused)} any more, so it can be taken out of the link."] : Array.Empty<string>()]);
    }

    private void CheckRanges()
    {
        const string id = "ranges", title = "Address ranges of the link";
        if (_facts.LocalGateway.Value is not { } localGateway || _facts.Network.Value is not { } network) return;

        var missing = new List<string>();
        var repair = LinkAspects.None;

        // A lab that was built again can have another network than the link knows.
        var labs = _facts.LabNetworks.Where(n => _link.Labs.Contains(n.Lab, StringComparer.OrdinalIgnoreCase)).ToList();
        var stale = _wanted.HyperV.Networks.Where(n => labs.Count > 0 && IsOfNoLab(n)).ToList();
        var moved = stale.Count == 0 ? [] : labs.Where(l => !_wanted.HyperV.Networks.Any(n => n.Contains(l.Range))).ToList();
        if (moved.Count > 0)
        {
            Correct(l => l with { HyperV = l.HyperV with { Networks = [.. l.HyperV.Networks.Except(stale), .. moved.Select(m => m.Range)] } });
            missing.Add($"The network of the lab '{moved[0].Lab}' is {string.Join(", ", moved.Select(m => m.Range))} now, and the link still has {string.Join(", ", stale)}.");
            repair |= LinkAspects.LocalGateway | LinkAspects.Interface | LinkAspects.MachineRoutes;
        }

        var unknown = _wanted.HyperV.Networks.Where(n => moved.Count == 0 && !localGateway.Networks.Any(l => l.Contains(n))).ToList();
        if (unknown.Count > 0)
        {
            missing.Add($"The local network gateway '{localGateway.Name}' does not have {string.Join(", ", unknown)}, so Azure sends no traffic for it into the tunnel.");
            repair |= LinkAspects.LocalGateway;
        }

        if (_interface is { } current && AzureRanges.Where(r => !current.Routes.Any(x => x.Contains(r))).ToList() is { Count: > 0 } unrouted)
        {
            missing.Add($"The VPN interface has no route to {string.Join(", ", unrouted)}, so the gateway machine sends no traffic for it into the tunnel.");
            missing.AddRange(network.SharesGatewayWith.Where(p => p.RemoteAddressSpace.Any(unrouted.Contains))
                .Select(p => $"'{ResourceIds.NameOf(p.RemoteNetworkId)}' ({string.Join(", ", p.RemoteAddressSpace)}) is peered with '{network.Name}' and uses its gateway."));
            repair |= LinkAspects.Interface;
        }

        if (missing.Count > 0)
            Problem(id, title, missing[0], repair, evidence: [.. missing.Skip(1)]);
        else if (HasMachine && _interface is null)
            NotChecked(id, title, "Azure has the networks of the lab. The routes of the VPN interface were not looked at.");
        else
            Fine(id, title, "Both ends know the ranges of the other.", [$"To the lab: {string.Join(", ", localGateway.Networks)}.", $"To Azure: {string.Join(", ", AzureRanges)}."]);
    }

    /// <summary>Everybody who may change the network can add such a range, so no repair sends traffic there.</summary>
    private void CheckPublicRanges()
    {
        const string id = "public-ranges", title = "Public addresses in Azure";
        if (_facts.Network.Value is not { PublicRanges: { Count: > 0 } ranges }) return;
        var more = _unusedPublic.Skip(1).Select(p => p.ToString()).ToArray();

        if (_unusedPublic.Count == 0)
            Fine(id, title, $"{ranges[0]} The link sends traffic for these addresses into the tunnel, as it was set up.", [.. ranges.Skip(1).Select(p => p.ToString())]);
        else if (!HasMachine)
            Warning(id, title, $"{_unusedPublic[0]} The exported settings for your router leave it out.", advice: "Send it into the tunnel only when you know what it is for.", evidence: more);
        else if (_machine is null)
            NotChecked(id, title, $"{_unusedPublic[0]} Whether the link uses it is not known, because the gateway machine was not looked at.", more);
        else
            Warning(id, title, $"{_unusedPublic[0]} The link does not use it, so traffic for these addresses goes to the internet as before.",
                advice: "Change the link if the lab should reach these addresses through the tunnel. If you do not know this range, find out who added it.", evidence: more);
    }

    private void CheckSharedGateway()
    {
        const string id = "shared-gateway", title = "Networks that share the gateway";
        if (_facts.Network.Value is not { } network) return;

        string Name(PeeringFacts peering) => ResourceIds.NameOf(peering.RemoteNetworkId);
        var reached = network.SharesGatewayWith.Where(p => p.RemoteAddressSpace.Count == 0 || p.RemoteAddressSpace.Any(AzureRanges.Contains)).Select(p => $"The link also reaches '{Name(p)}'.").ToList();

        if (network.Peerings.Where(p => p.GatewayUse == GatewayUse.OnlyAllowed).ToList() is { Count: > 0 } idle)
            Warning(id, title, idle[0].Obstacle!,
                advice: $"Set the peering {(idle[0].OtherSide is { } side ? $"'{side}' of '{Name(idle[0])}'" : $"of '{Name(idle[0])}' with '{network.Name}'")} to use the gateway of the other network (useRemoteGateways). Then check the link again, because it still needs the routes.",
                evidence: [.. idle.Skip(1).Select(p => p.Obstacle!), .. reached]);
        else if (network.Peerings.Where(p => p.GatewayUse == GatewayUse.Unknown).ToList() is { Count: > 0 } unread)
            NotChecked(id, title, unread[0].Obstacle!, [.. unread.Skip(1).Select(p => p.Obstacle!), .. reached]);
        else if (reached.Count > 0)
            Fine(id, title, reached[0], reached.Skip(1).ToArray());
    }

    private void CheckLabMachines()
    {
        const string id = "lab-routes", title = "Routes of the lab machines";
        if (_machine is not { } gateway || _facts.Network.Value is null)
        {
            NotChecked(id, title, "The gateway machine and the virtual network are needed for this.");
            return;
        }

        var missing = new List<string>();
        var machines = _facts.LabMachines.Where(m => m.Machine.Id != gateway.Machine.Id).ToList();
        var unread = machines.Where(m => m.NotRead is not null).Select(m => $"'{m.Machine.Name}' was not looked at: {m.NotRead}").Concat(_facts.FindLabProblems(_link.Labs)).ToList();
        var read = machines.Where(m => m.NotRead is null).ToList();

        foreach (var machine in read)
        {
            if (machine.Addresses.Select(a => gateway.AddressIn(a.Network)).FirstOrDefault(a => a is not null) is not { } hop)
                unread.Add($"'{machine.Machine.Name}' is in no network of the gateway machine.");
            else if (RouteCheck.FindMissing(machine, AzureRanges, hop) is { Count: > 0 } ranges)
                missing.Add(RouteCheck.FindRoute(machine, ranges[0]) is { } now && now.NextHop == hop
                    ? $"The route of '{machine.Machine.Name}' for {string.Join(", ", ranges)} is lost at the next restart."
                    : $"'{machine.Machine.Name}' sends traffic for {string.Join(", ", ranges)} to {RouteCheck.FindRoute(machine, ranges[0])?.NextHop?.ToString() ?? "nowhere"} instead of {hop}.");
        }

        if (missing.Count > 0)
            Problem(id, title, missing.Count == 1 ? missing[0] : $"{missing.Count} machines do not send their traffic for Azure to the gateway machine.", LinkAspects.MachineRoutes,
                evidence: [.. missing.Count == 1 ? [] : missing, .. unread]);
        else if (machines.Count == 0 && unread.Count == 0)
            NotUsed(id, title, "The linked labs have no other machines on this host.");
        else if (read.Count == 0)
            NotChecked(id, title, "No machine of the lab could be looked at.", unread);
        else if (unread.Count > 0)
            NotChecked(id, title, $"The {(read.Count == 1 ? "machine that was" : $"{read.Count} machines that were")} looked at {(read.Count == 1 ? "has its" : "have their")} routes. Others could not be looked at.", unread);
        else
            Fine(id, title, "Every machine sends its traffic for Azure to the gateway machine.");
    }

    // --- Azure routes and rules, names, this host -------------------------------------------------------

    private void CheckAzureAccess()
    {
        const string id = "azure-access", title = "Routes and rules in Azure";
        if (_facts.Network.Value is not { } network) return;
        if (_facts.Access.Value is not { } access)
        {
            NotChecked(id, title, _facts.Access.Problem ?? "It was not looked at.");
            return;
        }

        var found = AccessCheck.Find(network, access, _wanted.HyperV.Networks);
        var total = found.Where(p => p.IsTotal).Select(p => p.ToString()).ToList();
        var partial = found.Where(p => !p.IsTotal).Select(p => p.ToString()).Distinct().ToList();

        if (total.Count > 0)
            Problem(id, title, total[0], LinkAspects.AzureAccess, advice: "It can be there on purpose, so look at the plan before you apply it.", evidence: [.. total.Skip(1), .. partial]);
        else if (access.NotRead.Count > 0)
            NotChecked(id, title, "Not everything that decides about this could be read.", access.NotRead);
        else
            Fine(id, title, partial.Count == 0 ? "No route or rule keeps the virtual network and the lab apart." : "No route or rule keeps the virtual network and the lab apart. Some rules block a part of the traffic.", partial);
    }

    private void CheckNames()
    {
        const string id = "names", title = "Name resolution";
        var names = _link.Names;
        if (names.Lab.Count == 0 && names.Azure.Count == 0 && names.AzureAdapters.Count == 0)
        {
            NotUsed(id, title, "It is not set up, so machines on the two sides reach each other by address only. Change the link to add it.");
            return;
        }

        var problems = new List<string>();
        var unread = new List<string>();
        var needsUser = new List<string>();

        foreach (var wanted in names.Lab)
        {
            IReadOnlyList<string> silent = [];

            if (_facts.LabMachines.FirstOrDefault(m => m.Machine.Id == wanted.Server.Id) is not { NotRead: null } server)
                unread.Add($"'{wanted.Server.Name}' was not looked at.{Because(_facts.LabMachines.FirstOrDefault(m => m.Machine.Id == wanted.Server.Id)?.NotRead)}");
            else if (!server.IsDnsServer)
                needsUser.Add($"'{wanted.Server.Name}' is no DNS server any more.");
            else if (server.IsDnsSilent)
                needsUser.Add($"The DNS server of '{wanted.Server.Name}' does not answer.");
            else if (server.Forwarders.FirstOrDefault(f => f.Zone.Equals(wanted.Zone, StringComparison.OrdinalIgnoreCase)) is not { } current)
                problems.Add($"'{wanted.Server.Name}' does not forward names in {wanted.Zone}.");
            else if (!current.Servers.SequenceEqual(wanted.Servers.Select(s => s.ToString())))
                problems.Add($"'{wanted.Server.Name}' forwards names in {wanted.Zone} to {string.Join(", ", current.Servers)} instead of {string.Join(", ", wanted.Servers)}.");
            else if (_isConnected)
                silent = current.Silent;

            foreach (var target in wanted.Servers)
                if (WhyUnreachable(target) is { } reason) needsUser.Add(reason);
                else if (silent.Contains(target.ToString())) needsUser.Add($"The DNS server {target} in Azure does not answer '{wanted.Server.Name}'.");
        }

        foreach (var wanted in names.Azure)
        {
            var (name, server) = (ResourceIds.NameOf(wanted.MachineId), _facts.AzureServers.GetValueOrDefault(wanted.MachineId));
            if (server?.IsAbsent == true) needsUser.Add($"The DNS server '{name}' no longer exists in Azure.");
            else if (server is { Value.IsRunning: false }) needsUser.Add($"The DNS server '{name}' in Azure does not run ({server.Value!.State}).");
            else unread.Add($"The forwarder for {wanted.Zone} on '{name}' was not looked at.{Because(server?.Problem ?? "That would run a script in the machine.")}");
        }

        foreach (var wanted in names.AzureAdapters)
        {
            var adapter = _facts.Access.Value?.Adapters.FirstOrDefault(a => ResourceIds.Same(a.Id, wanted.AdapterId));
            if (adapter is null) unread.Add($"The adapter '{ResourceIds.NameOf(wanted.AdapterId)}' was not found among those that could be read.");
            else if (!wanted.Servers.All(s => adapter.DnsServers.Contains(s.ToString()))) problems.Add($"'{adapter.MachineName ?? adapter.Name}' in Azure does not ask the DNS servers of the lab.");
        }

        if (problems.Count > 0) Problem(id, title, problems[0], LinkAspects.Names, evidence: [.. problems.Skip(1), .. needsUser, .. unread]);
        else if (needsUser.Count > 0) Problem(id, title, needsUser[0], advice: "Start or repair that server, or change the link so that it asks another one.", evidence: [.. needsUser.Skip(1), .. unread]);
        else if (unread.Count > 0) NotChecked(id, title, unread[0], unread.Skip(1).ToList());
        else Fine(id, title, "Names are passed on as set up.");

        static string Because(string? reason) => reason is null ? "" : $" {reason}";
    }

    /// <summary>Why a DNS server in Azure cannot be asked from the lab, as far as the facts tell.</summary>
    private string? WhyUnreachable(Ipv4Address server)
    {
        if (_facts.Network.Value is not { } network) return null;
        var labs = _wanted.HyperV.Networks;
        var linked = network.AddressSpace.Concat(network.Peerings.SelectMany(p => p.RemoteAddressSpace)).ToList();
        if (!linked.Any(r => r.Contains(server))) return $"The DNS server {server} is in no range of the virtual network, so the lab cannot ask it through the link.";

        var target = Ipv4Prefix.Containing(server, 32);
        var adapter = _facts.Access.Value?.Adapters.FirstOrDefault(a => a.Addresses.Contains(server));
        var subnet = network.Subnets.FirstOrDefault(s => s.Prefixes.Any(p => p.Contains(server)));

        foreach (var group in new[] { subnet?.SecurityGroupId, adapter?.SecurityGroupId }.Select(g => _facts.Access.Value?.FindSecurityGroup(g)).OfType<SecurityGroupFacts>())
            foreach (var lab in labs)
                if (NetworkRules.FindBlock(group, new Traffic(true, lab, target, "Udp", 53), [.. linked, .. labs]) is { } block)
                    return $"Rule '{block.Rule.Name}' of the security group '{group.Name}' blocks DNS requests from {lab} to {server}.";

        return null;
    }

    /// <summary>
    /// Azure maintains the gateway from inside the network, with the network's DNS servers. Ones at the other end of the
    /// tunnel cannot answer when it is down.
    /// </summary>
    private void CheckNetworkDns()
    {
        if (_facts.Network.Value is not { } network || network.DnsServers.Count == 0) return;
        const string id = "network-dns", title = "DNS servers of the virtual network";
        var labs = _wanted.HyperV.Networks;

        if (network.DnsServers.All(s => Ipv4Address.TryParse(s, out var address) && labs.Any(l => l.Contains(address))))
            Warning(id, title, $"The virtual network only asks DNS servers in the lab ({string.Join(", ", network.DnsServers)}). Without the tunnel nothing in it resolves names, and Azure cannot maintain the gateway.",
                advice: $"Add a DNS server in Azure to the virtual network, one that forwards to {LinkPlanner.AzureDns}.");
        else
            Fine(id, title, $"The virtual network has DNS servers that do not depend on the tunnel: {string.Join(", ", network.DnsServers)}.");
    }

    private void CheckHost()
    {
        if (!_link.HostUsesLink) return;
        const string id = "this-host", title = "This host's own way to Azure";

        if (_facts.Host.Value is not { } host)
        {
            NotChecked(id, title, _facts.Host.Problem ?? "It was not looked at.");
            return;
        }

        var hops = _machine?.Addresses.Select(a => a.Address).ToList();
        var missing = AzureRanges.Where(r => !host.Network.Routes.Any(x => x.Destination == r && x.IsSaved && (hops is null || (x.NextHop is { } hop && hops.Contains(hop))))).ToList();

        var zones = _link.Names.Lab.Select(f => f.Zone).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(z => !host.Network.NameRules.Any(r => r.IsOurs && NameRuleChange.IsFor(r, z))).ToList();

        // The lab reaches Azure without these, so they are no problem of the link.
        if (missing.Count > 0) Warning(id, title, $"The link works for the lab, but this host itself has no route to {string.Join(", ", missing)} through '{MachineName}' yet.", LinkAspects.Host);
        else if (zones.Count > 0) Warning(id, title, $"The link works for the lab, but this host itself has no name rule for {string.Join(", ", zones)} yet.", LinkAspects.Host);
        else Fine(id, title, $"This host sends traffic for Azure to '{MachineName}'.");
    }

    private void CheckTunnel()
    {
        const string title = "Tunnel";
        var evidence = new List<string>();
        if (_interface is not null) evidence.Add($"Windows: '{_interface.Name}' is {_interface.State}.");
        if (_connection is not null) evidence.Add($"Azure: '{_connection.Name}' is {_connection.Status}. Azure updates this every few minutes.");
        if (!_isConnected) evidence.AddRange(LastError());

        if (_isConnected)
        {
            Fine(LinkDiagnosis.TunnelId, title, "The tunnel is up.", evidence);
        }
        else if (_machine is null && _connection is null)
        {
            NotChecked(LinkDiagnosis.TunnelId, title, "Neither end could be looked at.", evidence);
        }
        else
        {
            var isExplained = _checks.Any(c => c.Result == CheckResult.Problem);
            var isTrying = _interface is { IsTrying: true };
            if (!isExplained && _machine is not null) evidence.AddRange(_machine.Events.Take(3).Select(Describe));
            if (!isExplained && _facts.Machine.Problem is { } unread) evidence.Add(unread);

            Problem(LinkDiagnosis.TunnelId, title,
                isExplained ? "The tunnel is down. The problems above explain it."
                    : !HasMachine ? "The tunnel is down. Azure alone does not tell why."
                    : _machine is null ? $"The tunnel is down. The cause is not known, because '{MachineName}' could not be looked at."
                    : isTrying ? "The tunnel is down, and Windows is still trying to connect." : "The tunnel is down, and no check explains it.",
                HasMachine && _machine is not null ? LinkAspects.VpnService | LinkAspects.Interface : LinkAspects.None,
                advice: !HasMachine ? "Compare the settings of your router with the exported ones." : isExplained ? null
                    : _machine is null ? "Check the link again when the machine can be reached."
                    : isTrying ? "Check it again in a minute. When the attempt has ended, Windows tells why it failed." : "Connect it again. If it stays down, give both ends a new key.",
                evidence: evidence);
        }
    }

    // --- Helpers -------------------------------------------------------------------------------------

    private IReadOnlyList<string> LastError() =>
        _interface is { IsConnected: false } && Error != VpnErrorKind.None ? [$"Windows: {VpnErrors.Explain(_interface.LastError)}"] : [];

    private static string Describe(VpnEventFacts e) =>
        string.Create(CultureInfo.InvariantCulture, $"Windows, {e.Time.ToLocalTime():yyyy-MM-dd HH:mm}: {e.Message.ReplaceLineEndings(" ")} (event {e.Id})");

    private void Correct(Func<LinkDefinition, LinkDefinition> change) => _wanted = change(_wanted);

    private void Fine(string id, string title, string text, IReadOnlyList<string>? evidence = null) =>
        Add(id, title, CheckResult.Fine, text, LinkAspects.None, null, evidence);

    private void Warning(string id, string title, string text, LinkAspects repair = LinkAspects.None, string? advice = null, IReadOnlyList<string>? evidence = null) =>
        Add(id, title, CheckResult.Warning, text, repair, advice, evidence);

    private void Problem(string id, string title, string text, LinkAspects repair = LinkAspects.None, string? advice = null, IReadOnlyList<string>? evidence = null) =>
        Add(id, title, CheckResult.Problem, text, repair, advice, evidence);

    private void NotChecked(string id, string title, string text, IReadOnlyList<string>? evidence = null) =>
        Add(id, title, CheckResult.NotChecked, text, LinkAspects.None, null, evidence);

    private void NotUsed(string id, string title, string text) => Add(id, title, CheckResult.NotUsed, text, LinkAspects.None, null, null);

    private void Add(string id, string title, CheckResult result, string text, LinkAspects repair, string? advice, IReadOnlyList<string>? evidence) =>
        _checks.Add(new LinkCheck { Id = id, Title = title, Result = result, Text = text, Repair = repair, Advice = advice, Evidence = evidence ?? [] });
}
