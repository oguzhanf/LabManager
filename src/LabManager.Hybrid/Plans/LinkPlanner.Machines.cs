using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>The steps in the gateway machine and in the machines of the lab.</summary>
public sealed partial class LinkPlanner
{
    // --- The gateway machine --------------------------------------------------------------------

    private const LinkAspects MachineAspects =
        LinkAspects.WayOut | LinkAspects.VpnService | LinkAspects.Interface | LinkAspects.MachineRoutes | LinkAspects.Key;

    private GatewayMachineFacts? Machine => _facts.Machine.Value;

    private void PlanMachine()
    {
        if (_link.HyperV.Gateway is not { } gateway || !Allows(MachineAspects)) return;

        if (Machine is not { } machine)
        {
            _draft.Block(_facts.Machine.Problem is { } problem ? $"The gateway machine '{gateway.Name}' is needed for this. {problem}" : $"'{gateway.Name}' does not exist.");
            return;
        }

        if (!machine.IsWindowsServer)
        {
            _draft.Block($"'{gateway.Name}' runs {machine.OperatingSystem}. Routing and Remote Access needs Windows Server.");
            return;
        }

        if (machine.Build < 14393)
        {
            _draft.Block($"'{gateway.Name}' runs {machine.OperatingSystem}. A link needs Windows Server 2016 or later.");
            return;
        }

        if (Allows(LinkAspects.Interface)) PlanAdapters(gateway, machine);
        if (Allows(LinkAspects.WayOut)) PlanWayOut(gateway, machine);
        if (Allows(LinkAspects.VpnService))
        {
            PlanVpnService(gateway, machine);
            PlanNat(gateway, machine);
        }
    }

    /// <summary>The machine needs an address in every linked lab network, or the lab's machines cannot use it.</summary>
    private void PlanAdapters(MachineRef gateway, GatewayMachineFacts machine)
    {
        foreach (var range in _link.HyperV.Networks.Where(r => machine.AddressIn(r) is null))
        {
            var lab = _facts.LabNetworks.FirstOrDefault(n => n.Range == range);
            var hostSwitch = lab is null ? null : _facts.Host.Value?.Network.Switches.FirstOrDefault(s => s.Name.Equals(lab.Name, StringComparison.OrdinalIgnoreCase));

            // A range that belongs to no lab lies behind the lab's own router.
            if (lab is null) continue;
            if (hostSwitch is null)
            {
                _draft.Block($"The switch '{lab.Name}' of the lab '{lab.Lab}' does not exist on this host.");
                continue;
            }

            if (FindFreeAddress(range) is not { } address)
            {
                _draft.Block($"There is no free address in {range} for '{gateway.Name}'.");
                continue;
            }

            if (machine.Adapters.FirstOrDefault(a => string.Equals(a.SwitchId, hostSwitch.Id, StringComparison.OrdinalIgnoreCase)) is { } unset)
            {
                _draft.Block($"'{unset.Name}' of '{gateway.Name}' is connected to the switch '{hostSwitch.Name}', but has no address in {range}. " +
                             $"Give it one in Windows, for example {address}, and plan again.");
                continue;
            }

            if (_facts.Host.Value?.Network.Machines.FirstOrDefault(m => Guid.TryParse(m.Id, out var id) && id == gateway.Id) is { Generation: 1, IsRunning: true })
            {
                _draft.Block($"'{gateway.Name}' is a generation 1 machine, and Hyper-V cannot add an adapter to it while it runs. " +
                             $"Turn it off, add an adapter on the switch '{hostSwitch.Name}', give it the address {address} and plan again.");
                continue;
            }

            _newAddresses[range] = address;
            _draft.Add($"machine:adapter:{lab.Name.ToLowerInvariant()}", ChangeAction.Create, OnHost("Network adapter", gateway.Name),
                $"Connect '{gateway.Name}' to the network '{lab.Name}'",
                new AddGatewayAdapter(gateway, hostSwitch.Id, hostSwitch.Name, new Ipv4HostAddress(address, range.Length)),
                [new("Switch", null, hostSwitch.Name), new("Address", null, $"{address}/{range.Length}")],
                TimeSpan.FromMinutes(1), "Remove the network adapter.");
            Own(new OwnedItem(OwnedKind.MachineAdapter, hostSwitch.Id, gateway, address.ToString()));
        }
    }

    /// <summary>From the end of the range, because labs number their machines from the start.</summary>
    private Ipv4Address? FindFreeAddress(Ipv4Prefix range)
    {
        var used = FindUsedAddresses();
        used.UnionWith(_facts.LabNetworks.Select(n => n.HostAddress).OfType<Ipv4Address>());

        for (var value = range.LastUsable.Value - 1; value > range.FirstUsable.Value; value--)
            if (!used.Contains(new Ipv4Address(value))) return new Ipv4Address(value);
        return null;
    }

    /// <summary>
    /// The address this host should have in a lab network: the one from the definition of the lab, the one the gateway
    /// machine already uses as its default gateway, or else the first that is free.
    /// </summary>
    private Ipv4Address? FindHostAddress(Ipv4Prefix range, GatewayMachineFacts machine)
    {
        var used = FindUsedAddresses();
        used.UnionWith(machine.Addresses.Select(a => a.Address));

        foreach (var wanted in new[] { _facts.LabNetworks.FirstOrDefault(n => n.Range == range)?.HostAddress, machine.DefaultGateway }.OfType<Ipv4Address>())
            if (range.Contains(wanted) && !used.Contains(wanted)) return wanted;

        for (var value = range.FirstUsable.Value; value <= range.LastUsable.Value; value++)
            if (!used.Contains(new Ipv4Address(value))) return new Ipv4Address(value);
        return null;
    }

    private HashSet<Ipv4Address> FindUsedAddresses()
    {
        var host = _facts.Host.Value?.Network;
        return _facts.LabNetworks.SelectMany(n => n.UsedAddresses)
            .Concat(_facts.LabMachines.SelectMany(m => m.Addresses).Select(a => a.Address))
            .Concat(host?.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Address.Address) ?? [])
            .Concat(host?.Machines.SelectMany(m => m.GuestIpAddresses).Select(a => Ipv4Address.TryParse(a, out var known) ? known : default) ?? [])
            .ToHashSet();
    }

    private void PlanWayOut(MachineRef gateway, GatewayMachineFacts machine)
    {
        // It was seen on the internet, so it has a way out, whatever its settings say.
        if (_facts.PublicAddress.Value is { Source: PublicAddressSource.Machine }) return;

        if (_facts.Host.Value is not { } host)
        {
            _draft.Block($"'{gateway.Name}' does not reach the internet, and the network of this host could not be read. {_facts.Host.Problem}");
            return;
        }

        var now = WayOut.Of(machine, host);

        if (now.Kind == WayOutKind.ExternalSwitch && now.Problem is { } dead)
        {
            _draft.Block($"'{gateway.Name}' does not reach the internet. {dead} Give it one adapter, on the switch of its lab, and plan again.");
            return;
        }

        if (now is { Kind: not WayOutKind.None, Problem: null })
        {
            // A tunnel that is up needs no other proof.
            if (machine.FindInterface(_link.HyperV.InterfaceName) is { IsConnected: true }) return;

            var (unknown, said) = (_facts.PublicAddress.Problem, PublicAddressService.Explain(_facts.PublicAddress.Value?.MachineProblem));

            // Some networks block the service that tells the address. Who knows the address does not need it.
            if (_link.HyperV.PublicEndpoint.Source == PublicAddressSource.Entered)
                _draft.Warn($"It is not known whether '{gateway.Name}' reaches the internet. {unknown ?? $"Its way out through {now.Title} looks right.{said}"} The plan goes on, because you entered the public address.");
            else
                _draft.Block(unknown is not null ? $"It is not known whether '{gateway.Name}' reaches the internet. {unknown}"
                    : $"'{gateway.Name}' does not reach the internet, although its way out through {now.Title} looks right.{said} Check its firewall and the network of this host.");
            return;
        }

        // What is missing can be set up here: this host as the router, with an address on the machine's switch and NAT.
        var shared = (
            from adapter in machine.Adapters
            let hostSwitch = host.Network.FindSwitch(adapter.SwitchId ?? "")
            where hostSwitch?.Type == SwitchType.Internal && host.Network.FindOwner(hostSwitch) is null
            from own in adapter.Addresses
            let router = host.Network.AdaptersOn(hostSwitch).SelectMany(i => i.Addresses)
                .Where(a => a.Address.Network == own.Network).Select(a => (Ipv4Address?)a.Address.Address).FirstOrDefault()
            orderby router is null
            select (Range: own.Network, Switch: hostSwitch, Router: router)).FirstOrDefault();

        if (shared.Switch is null)
        {
            _draft.Block($"'{gateway.Name}' does not reach the internet, and it has no adapter on an internal switch, where this host could be its router. " +
                         "Give it one adapter, on the switch of its lab, and plan again.");
            return;
        }

        if (shared.Router is null)
        {
            shared.Router = FindHostAddress(shared.Range, machine);
            if (shared.Router is not { } free)
            {
                _draft.Block($"There is no free address in {shared.Range} for this host, which '{gateway.Name}' needs as its router.");
                return;
            }

            var address = new Ipv4HostAddress(free, shared.Range.Length);
            _draft.Add(HostNetworkPlanner.SetHostAddress(host.Network, shared.Switch.Name, address));
            Own(WayOutParts.HostAddress(address));
            if (host.Network.AdaptersOn(shared.Switch).ToList() is [var onSwitch]) _newHostAddress = (shared.Range, InterfaceRef.To(onSwitch));
        }

        var nat = HostNetworkPlanner.ShareNat(host.Network, shared.Range);
        _draft.Add(nat);
        if (nat.Changes.Count > 0) Own(WayOutParts.Nat(shared.Range));

        var isSet = machine.DefaultGateway == shared.Router;
        if (!isSet && shared.Router is { } hostAddress) Own(WayOutParts.DefaultGateway(gateway, hostAddress));
        var endpoint = _link.HyperV.PublicEndpoint;
        var seenAs = endpoint.Source == PublicAddressSource.Entered ? null : endpoint.Address;

        _draft.Add("machine:way-out", ChangeAction.Update, OnHost("Machine", gateway.Name),
            isSet ? $"Check that '{gateway.Name}' reaches the internet" : $"Let '{gateway.Name}' reach the internet through this host",
            new OpenWayOut(gateway, isSet ? null : shared.Router, isSet ? null : machine.DefaultGateway, seenAs),
            new PropertyChange?[]
            {
                isSet ? null : new("Default gateway", machine.DefaultGateway?.ToString(), shared.Router.ToString()!),
                seenAs is null ? null : new("Seen on the internet as", null, seenAs.ToString()),
            }.OfType<PropertyChange>(),
            TimeSpan.FromMinutes(1), isSet ? null : "Set the default gateway as it was.");
    }

    private void PlanVpnService(MachineRef gateway, GatewayMachineFacts machine)
    {
        var service = machine.Service;
        var resource = OnHost("Machine", gateway.Name);

        if (service.MissingFeatures.Count > 0 || service.NeedsRestart)
        {
            _draft.Add("machine:vpn-role", ChangeAction.Create, resource, $"Install Routing and Remote Access in '{gateway.Name}'",
                new InstallVpnRole(gateway),
                service.MissingFeatures.Count > 0 ? [new("Windows features", null, string.Join(", ", service.MissingFeatures))] : [],
                TimeSpan.FromMinutes(6), "Remove the features in Server Manager. Removing the link leaves them, because the lab can use them for more.");
            _draft.Warn($"'{gateway.Name}' may restart while Routing and Remote Access is installed.");
        }

        if (service is { MissingFeatures.Count: 0, NeedsRestart: false, IsSiteToSiteOn: true, LacksTunnelPorts: false, IsRunning: true, StartsByItself: true }) return;

        _draft.Add("machine:vpn-service", ChangeAction.Update, resource, $"Turn on site-to-site VPN in '{gateway.Name}'",
            new TurnOnVpn(gateway),
            new PropertyChange?[]
            {
                service is { IsSiteToSiteOn: true, LacksTunnelPorts: false } ? null : new("Site-to-site VPN", service.IsSiteToSiteOn ? "not set up" : "off", "on"),
                service.IsRunning ? null : new("Service", service.ServiceState ?? "not installed", "Running"),
                service.StartsByItself ? null : new("Start type", service.StartType, "Automatic"),
            }.OfType<PropertyChange>(),
            TimeSpan.FromMinutes(service.LacksTunnelPorts ? 5 : 2), "Turn it off in Routing and Remote Access.");

        if (service.LacksTunnelPorts)
            _draft.Warn($"Routing and Remote Access in '{gateway.Name}' runs, but it was never set up for tunnels. AutomatedLab's role Routing leaves it like that. Setting it up takes up to five minutes, " +
                        $"and nothing gets through this machine during that time. {(FindUselessNat(machine).Any() ? "" : "Its NAT stays. ")}If clients dial in to it, that has to be set up again.");
    }

    private IEnumerable<MachineAdapterFacts> FindUselessNat(GatewayMachineFacts machine) => machine.NatAdaptersIn(_link.HyperV.Networks).Where(a => !machine.NeedsNatOn(a));

    private void PlanNat(MachineRef gateway, GatewayMachineFacts machine)
    {
        foreach (var adapter in FindUselessNat(machine))
        {
            _draft.Add($"machine:nat:{adapter.Name.ToLowerInvariant()}", ChangeAction.Update, OnHost("Network adapter", $"{adapter.Name} of {gateway.Name}"),
                $"Take '{adapter.Name}' out of the NAT of '{gateway.Name}'", new LeaveNat(gateway, adapter.Name),
                [new("NAT", "on", "off")], TimeSpan.FromSeconds(20), $"Run 'netsh routing ip nat add interface \"{adapter.Name}\" mode=full' in the machine.");
            _draft.Warn($"'{gateway.Name}' has NAT on '{adapter.Name}', its adapter in the lab. Packets from Azure would reach the lab with the address of '{gateway.Name}', and no answer would fit. " +
                        $"Without this NAT, machines that go out through '{gateway.Name}' do so with their own addresses.");
        }
    }

    // --- The tunnel --------------------------------------------------------------------------------------

    private const LinkAspects TunnelAspects =
        LinkAspects.Interface | LinkAspects.Key | LinkAspects.Connection | LinkAspects.LocalGateway | LinkAspects.VpnService | LinkAspects.Gateway;

    private void PlanTunnel()
    {
        if (_link.HyperV.Gateway is not { } gateway || Machine is not { IsWindowsServer: true } machine) return;
        if (!Allows(TunnelAspects)) return;

        // Another link, or something else, can have an interface with this name. Changing it would cut that off.
        if (machine.HasInterface(_link.HyperV.InterfaceName)
            && !_owned.Any(o => o.Kind == OwnedKind.VpnInterface && o.Machine?.Id == gateway.Id && ResourceIds.Same(o.Id, _link.HyperV.InterfaceName)))
        {
            _draft.Block($"'{gateway.Name}' already has a VPN interface '{_link.HyperV.InterfaceName}' that belongs to something else. Make the plan again, or rename that interface.");
            return;
        }

        // Without the service its interfaces cannot be read. The step then compares and corrects when it runs. A new setup of
        // the service deletes them.
        var isKnown = machine.Service is { IsSiteToSiteOn: true, LacksTunnelPorts: false, IsRunning: true };
        var current = machine.Service.LacksTunnelPorts ? null : machine.FindInterface(_link.HyperV.InterfaceName);

        var newKey = Allows(LinkAspects.Key) || _createsConnection;
        var changes = new List<PropertyChange>();
        EncryptionSettings? encryption = null;
        var replace = false;
        var wantedEncryption = _link.Encryption ?? EncryptionSettings.AzureDefault;

        // A plan for another part of the link leaves the routes as they are, or the review would not show that they change.
        var routes = current is null || Allows(LinkAspects.Interface) ? _azureRanges : current.Routes;

        if (current is null)
        {
            _changesRoutes = true;
            encryption = wantedEncryption;
            changes.Add(new("Connects to", null, Gateway?.PublicAddress ?? "the address of the new gateway"));
            changes.Add(new("Routes", null, string.Join(", ", routes)));
            changes.Add(new("Encryption", null, encryption.ToString()));
            changes.Add(PropertyChange.Secret("Shared key", existsNow: false));
        }
        else if (Allows(LinkAspects.Interface | LinkAspects.Key | LinkAspects.Connection))
        {
            if (Allows(LinkAspects.Interface))
            {
                if (Gateway?.PublicAddress is { } address && !(current.Destinations is [var only] && only == address))
                    changes.Add(new("Connects to", string.Join(", ", current.Destinations), address));
                if (!current.Routes.ToHashSet().SetEquals(routes))
                {
                    _changesRoutes = true;
                    changes.Add(new("Routes", string.Join(", ", current.Routes), string.Join(", ", routes)));
                }
                if (!current.IsEnabled) changes.Add(new("Enabled", "no", "yes"));
                if (!current.StaysConnected) changes.Add(new("Stays connected", "no", "yes"));

                replace = !current.UsesSharedKey || !current.Protocol.Equals("IKEv2", StringComparison.OrdinalIgnoreCase);
                if (replace) changes.Add(new("Protocol", current.Protocol, "IKEv2 with a shared key"));
            }

            if (NeedsEncryption(current))
            {
                encryption = wantedEncryption;
                changes.Add(new("Encryption", current.Encryption?.ToString() ?? "Windows' default", encryption.ToString()));
            }

            if (newKey) changes.Add(PropertyChange.Secret("Shared key", existsNow: true));
        }

        if (changes.Count > 0)
        {
            var name = _link.HyperV.InterfaceName;
            _draft.Add("machine:interface", current is null && isKnown ? ChangeAction.Create : ChangeAction.Update, OnHost("VPN interface", $"{name} in {gateway.Name}"),
                current is null ? $"Create the VPN interface '{name}' in '{gateway.Name}'" : $"Change the VPN interface '{name}' in '{gateway.Name}'",
                new SetVpnInterface(gateway)
                {
                    Name = name, GatewayId = Gateway?.Id ?? _link.Azure.GatewayId, Routes = routes, Replace = replace,
                    Encryption = replace ? wantedEncryption : encryption,
                    KeyOf = newKey || current is null || replace ? _link.Azure.ConnectionId : null,
                },
                changes, TimeSpan.FromMinutes(2), "Remove the link.");
            _tunnelChanges = true;
        }
        Own(new OwnedItem(OwnedKind.VpnInterface, _link.HyperV.InterfaceName, gateway));
        if (Allows(LinkAspects.Interface)) PlanPing(gateway, machine);
    }

    /// <summary>It goes to the gateway in Azure itself, which is always behind the tunnel. Whether it answers does not matter.</summary>
    private void PlanPing(MachineRef gateway, GatewayMachineFacts machine)
    {
        var name = _link.HyperV.InterfaceName;
        var now = machine.PingOf(name);
        if (_gatewayRange is not { } range || (now is { } known && _azureRanges.Any(r => r.Contains(known)))) return;

        // Azure keeps the first four addresses of each subnet for itself.
        var target = range.AddressAt(4);
        _draft.Add("machine:keep-open", now is null ? ChangeAction.Create : ChangeAction.Update, OnHost("Scheduled task", $"{TunnelPing.TaskOf(name)}, in {gateway.Name}"),
            $"Let '{gateway.Name}' send a ping to Azure every {TunnelPing.Seconds} seconds, so that the tunnel stays open",
            new KeepTunnelOpen(gateway, name, target), [new("Ping to", now?.ToString(), target.ToString())], TimeSpan.FromSeconds(20), "Remove the link.");
    }

    /// <summary>Comes last. If the tunnel does not come up, everything else is in place and only that is left to repair.</summary>
    private void PlanConnecting()
    {
        if (_link.HyperV.Gateway is not { } gateway || Machine is not { IsWindowsServer: true } machine || !Allows(TunnelAspects)) return;

        var current = machine.FindInterface(_link.HyperV.InterfaceName);
        if (!_tunnelChanges && !_draft.Has<TurnOnVpn>() && current is { IsConnected: true }) return;

        _draft.Add("machine:connect", ChangeAction.Update, OnHost("Tunnel", _link.Name), "Connect the tunnel",
            new ConnectTunnel(gateway, _link.HyperV.InterfaceName),
            [new("State", current?.State ?? "not there", "Connected")], TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// Settings that fit are left alone, also when they are not the ones this app would choose. What is unclear only
    /// counts while the tunnel is down.
    /// </summary>
    private bool NeedsEncryption(VpnInterfaceFacts current)
    {
        if (current.IsEncryptionUnclear) return !current.IsConnected && Allows(LinkAspects.Interface);

        // What Windows says about an attempt counts more than what should fit.
        if (!current.IsConnected && VpnErrors.KindOf(current.LastError) == VpnErrorKind.DifferentEncryption && Allows(LinkAspects.Interface))
            return !SameEncryption(current.Encryption, _link.Encryption ?? EncryptionSettings.AzureDefault);

        return Encryption.Compare(_link.Encryption, current.Encryption, out _) switch
        {
            EncryptionFit.DoesNotFit => true,
            EncryptionFit.Unclear => !current.IsConnected,
            _ => false,
        };
    }

    // --- Lab machines -----------------------------------------------------------------------------------------

    private void PlanLabMachines()
    {
        if (!Allows(LinkAspects.MachineRoutes) || Machine is not { } gateway) return;

        // Machines of a lab that leaves the link were looked at too, to take their routes away.
        var linked = _facts.LabMachines.Where(m => IsInLinkedLab(m.Machine) && m.Machine.Id != gateway.Machine.Id).ToList();

        foreach (var machine in linked.Where(m => m.NotRead is null))
        {
            var hop = machine.Addresses
                .Select(a => gateway.AddressIn(a.Network) ?? (_newAddresses.TryGetValue(a.Network, out var added) ? added : (Ipv4Address?)null))
                .FirstOrDefault(a => a is not null);

            if (hop is not { } next)
            {
                _draft.Warn($"'{machine.Machine.Name}' is in no network of the gateway machine, so it gets no route to Azure.");
                continue;
            }

            // A route that this plan takes away carries nothing any more, for example when a range in Azure has grown.
            var leaving = !RemovesLeftovers ? [] : _owned
                .Where(o => o.Kind == OwnedKind.MachineRoute && o.Machine?.Id == machine.Machine.Id && !IsNeeded(o) && Ipv4Address.TryParse(o.Value, out _))
                .Select(o => (Ipv4Prefix.Parse(o.Id), Ipv4Address.Parse(o.Value!))).ToList();

            var missing = RouteCheck.FindMissing(machine, _azureRanges, next, leaving);
            if (missing.Count == 0) continue;
            _changesRoutes = true;

            var replaces = machine.Routes.Where(r => missing.Contains(r.Destination) && r.NextHop != next).Select(r => r.NextHop).FirstOrDefault();

            _draft.Add($"routes:{machine.Machine.Id:N}", replaces is null ? ChangeAction.Create : ChangeAction.Update, OnHost("Machine", machine.Machine.Name),
                $"Send traffic for Azure from '{machine.Machine.Name}' to '{gateway.Machine.Name}'",
                new SetMachineRoutes(machine.Machine, missing, next, replaces),
                missing.Select(r => new PropertyChange($"Route to {r}", machine.Routes.FirstOrDefault(x => x.Destination == r)?.NextHop?.ToString(), next.ToString())),
                TimeSpan.FromSeconds(30), "Remove the link.");
            foreach (var range in missing) Own(new OwnedItem(OwnedKind.MachineRoute, range.ToString(), machine.Machine, next.ToString()));
        }

        if (linked.Where(m => m.NotRead is not null).ToList() is { Count: > 0 } skipped)
            _draft.Warn("These machines could not be looked at, so this plan gives them no route to Azure. Repair the link when they can be reached. " +
                        string.Join(" ", skipped.Select(m => $"'{m.Machine.Name}': {m.NotRead}")));
    }
}
