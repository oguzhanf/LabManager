using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.App.Features;

/// <summary>The assistant's tools for the networks of this host.</summary>
internal static class NetworkTools
{
    private static NetworkMonitor Networks => NetworkMonitor.Shared;

    public static void Add(ToolRegistry registry)
    {
        void Read(string name, string description, IReadOnlyList<ToolParam> parameters, Func<ToolArgs, NetworkState, object> answer) =>
            registry.Register(new AgentTool(name, description, ToolRisk.ReadOnly, parameters,
                async (args, _, cancellationToken) => ToolResult.Ok(answer(args, await Networks.GetAsync(cancellationToken)))) { Area = CapabilityArea.Network });

        void Change(string name, string description, ToolRisk risk, IReadOnlyList<ToolParam> parameters, Func<ToolArgs, CancellationToken, Task<ChangePlan>> build) =>
            registry.Register(PlannedTool.Create(name, description, risk, CapabilityArea.Network, parameters, build));

        Read("get_host_network", "The networks of this host: virtual switches with their labs and machines, NAT and port mappings, host adapters, routes and name rules.", [],
            (_, state) => NetworkReport.Describe(state.Overview));

        Read("get_address_plan", "Which IPv4 ranges are in use on this host, in labs and in linked features, where they conflict, and the next free one.", [],
            (_, state) => NetworkReport.Describe(state.Addresses));

        Read("find_free_network", "The next IPv4 network that nothing uses, for a new network on this host.",
            [
                ToolParam.Int("prefix_length", "8 to 29. 24 when left out."),
                ToolParam.Bool("nat", "False for a network without NAT. True when left out."),
            ],
            (args, state) => args.GetInt("prefix_length", 24) is >= 8 and <= 29 and var length
                ? new { free = state.Addresses.FindFreeOnHost(length, args.GetBool("nat", true))?.ToString() ?? "none", notKnown = state.Addresses.Problems }
                : new { error = "prefix_length is a number from 8 to 29." });

        Read("diagnose_network", "Looks for problems with the networks of this host and its labs. Each finding has an id, evidence and numbered repairs.", [],
            (_, state) => NetworkReport.Describe(state.Findings, state.Overview));

        Change("create_network", "Create a network for machines: an internal switch with an address of this host, and NAT.", ToolRisk.Mutating,
            [
                ToolParam.Str("name", "The name of the switch."),
                ToolParam.Str("range", "Its IPv4 network, such as 192.168.90.0/24. The next free one when left out.", required: false),
                ToolParam.Bool("nat", "False when the machines need no other networks. True when left out."),
            ], CreateNetworkAsync);

        Change("add_port_mapping", "Pass a port of this host on to a machine behind NAT.", ToolRisk.Mutating,
            [
                ToolParam.Int("port", "The port of this host.", required: true),
                ToolParam.Str("machine", "The name of the machine, or its IPv4 address."),
                ToolParam.Int("machine_port", "The port of the machine. The same port when left out."),
                ToolParam.Str("protocol", "TCP when left out.", required: false, values: ["tcp", "udp"]),
            ], AddPortMappingAsync);

        Change("fix_network_problem", "Apply a repair that diagnose_network offered. For one that deletes something, use delete_network_item.", ToolRisk.Mutating,
            [
                ToolParam.Str("id", "The id of the finding."),
                ToolParam.Int("repair", "The number of the repair. 1 when left out."),
            ], FixAsync);

        Change("delete_network_item", "Delete a switch, a NAT network, a port mapping, a route or a name rule of this host.", ToolRisk.Destructive,
            [
                ToolParam.Str("kind", "What it is.", values: ["switch", "nat", "port_mapping", "route", "name_rule"]),
                ToolParam.Str("name", "Its name as get_host_network shows it: 'lab1', 'TCP 8080', '10.1.0.0/16' or 'contoso.com'."),
            ], DeleteAsync);
    }

    private static Task<ChangePlan> CreateNetworkAsync(ToolArgs args, CancellationToken cancellationToken)
    {
        var (name, useNat) = (args.GetString("name").Trim(), args.GetBool("nat", true));

        return Networks.PlanAsync($"Create the network '{name}'", (view, addresses) => HostNetworkPlanner.CreateNetwork(view, new NewNetwork
        {
            Name = name,
            Range = args.Has("range") ? Ipv4Prefix.Parse(args.GetString("range"))
                : addresses.FindFreeOnHost(withNat: useNat) ?? throw new InvalidOperationException("No network is free. Name a range."),
            UseNat = useNat,
        }, addresses), cancellationToken: cancellationToken);
    }

    private static Task<ChangePlan> AddPortMappingAsync(ToolArgs args, CancellationToken cancellationToken)
    {
        var (port, machine) = (args.GetInt("port"), args.GetString("machine").Trim());

        return Networks.PlanAsync($"Pass port {port} on to {machine}", view =>
        {
            if (!Ipv4Address.TryParse(machine, out var address))
            {
                var found = view.Host.DistinctMachines.FirstOrDefault(m => string.Equals(m.Name, machine, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"There is no machine '{machine}'. Use list_machines.");
                if (!Ipv4Address.TryParse(found.DisplayIpAddress, out address)) throw new InvalidOperationException($"The address of '{found.Name}' is not known. Name it instead of the machine.");
            }

            return HostNetworkPlanner.SetPortMapping(view.Network, new PortMapping
            {
                NatName = "",
                Protocol = args.GetString("protocol", "tcp").Equals("udp", StringComparison.OrdinalIgnoreCase) ? PortProtocol.Udp : PortProtocol.Tcp,
                ExternalPort = port,
                InternalAddress = address,
                InternalPort = args.GetInt("machine_port", port),
            });
        }, cancellationToken: cancellationToken);
    }

    private static async Task<ChangePlan> FixAsync(ToolArgs args, CancellationToken cancellationToken)
    {
        var finding = (await Networks.GetAsync(cancellationToken)).FindFinding(args.GetString("id"))
            ?? throw new ArgumentException("There is no such finding any more. Call diagnose_network again.");
        var repair = finding.Repairs.ElementAtOrDefault(args.GetInt("repair", 1) - 1)
            ?? throw new ArgumentException($"This finding has {finding.Repairs.Count} repairs. {finding.ManualAction}");

        return await Networks.PlanAsync(repair.Title, repair.Plan, cancellationToken: cancellationToken);
    }

    private static Task<ChangePlan> DeleteAsync(ToolArgs args, CancellationToken cancellationToken)
    {
        var (kind, name) = (args.GetString("kind").ToLowerInvariant(), args.GetString("name").Trim());

        return Networks.PlanAsync($"Delete '{name}'", view =>
        {
            var now = view.Network;

            switch (kind)
            {
                case "switch":
                    var switches = now.Switches.Where(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
                    return switches is [var only] ? HostNetworkPlanner.DeleteSwitch(view, only.Id)
                        : throw new ArgumentException(switches.Count == 0 ? $"There is no switch '{name}'." : $"{switches.Count} switches are called '{name}'. The user has to choose one on the Networks page.");

                case "nat":
                    return HostNetworkPlanner.DeleteNat(now, name);

                case "port_mapping":
                    var mapping = now.PortMappings.FirstOrDefault(m => string.Equals(PortMappingChange.Describe(m), name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"There is no port mapping '{name}'. It looks like 'TCP 8080'.");
                    return HostNetworkPlanner.DeletePortMapping(now, mapping);

                case "route":
                    var destination = Ipv4Prefix.Parse(name);
                    var route = now.Routes.FirstOrDefault(r => r.IsSaved && r.Destination == destination) ?? throw new ArgumentException($"There is no saved route to {destination}.");
                    return HostNetworkPlanner.DeleteRoute(now, destination, route.NextHop);

                default:
                    return HostNetworkPlanner.DeleteNameRule(now, name);
            }
        }, confirm: kind == "switch" ? name : null, cancellationToken);
    }
}
