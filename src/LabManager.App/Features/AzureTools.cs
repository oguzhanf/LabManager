using System.Runtime.CompilerServices;
using LabManager.Agent.Tools;
using LabManager.App.Services;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Labs;
using LabManager.Azure.Machines;
using LabManager.Azure.Networking;
using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.App.Features;

/// <summary>
/// The assistant's tools for Azure. Without a sign-in there is only the one that says so. Whatever changes something
/// shows its plan first, and a new lab goes through the builder like every other.
/// </summary>
internal static class AzureTools
{
    /// <summary>The job that belongs to a reviewed plan of AutomatedLab.</summary>
    private static readonly ConditionalWeakTable<ChangePlan, AzureLabJob> Jobs = [];

    private static AzureNetworkPlans Plans => AzureFeature.NetworkPlans;

    public static void Add(ToolRegistry registry)
    {
        void Read(string name, string description, IReadOnlyList<ToolParam> parameters, Func<ToolArgs, AzureInventory, object> answer) =>
            registry.Register(new AgentTool(name, description, ToolRisk.ReadOnly, parameters, async (args, _, cancellationToken) =>
            {
                try { return ToolResult.Ok(answer(args, await AzureMonitor.GetAsync(cancellationToken))); }
                catch (ArgumentException ex) { return ToolResult.Error(ex.Message); }
            }) { Area = CapabilityArea.Azure });

        void Change(string name, string description, ToolRisk risk, IReadOnlyList<ToolParam> parameters, Func<ToolArgs, AzureInventory, CancellationToken, Task<ChangePlan>> build) =>
            registry.Register(PlannedTool.Create(name, description, risk, CapabilityArea.Azure, parameters,
                async (args, cancellationToken) => await build(args, await AzureMonitor.GetAsync(cancellationToken), cancellationToken), StartAsync));

        registry.Register(new AgentTool("get_azure", "The Azure sign-in, the subscription, and in short what is in it.", ToolRisk.ReadOnly, [],
            (_, _, _) => Task.FromResult(ToolResult.Ok(AzureReport.Describe(AzureFeature.Session.Current, AzureFeature.Inventory.Current)))) { Area = CapabilityArea.Azure });

        if (!AzureFeature.Session.Current.IsSignedIn) return;

        Read("get_azure_networks", "Virtual networks in Azure with their subnets, peerings and DNS servers. Name one to also see its rules and routes.",
            [ToolParam.Str("name", "One network.", required: false)], (args, azure) => AzureReport.DescribeNetworks(azure, args.GetString("name").Trim()));

        Read("get_azure_machines", "Virtual machines in Azure with their state, size and addresses.",
            [ToolParam.Str("filter", "Text in the name, resource group or size.", required: false)], (args, azure) => AzureReport.DescribeMachines(azure, args.GetString("filter").Trim()));

        Read("diagnose_azure", "Problems with the networks in Azure, with repairs, and what labs left behind there with its cost.", [],
            (_, _) => AzureReport.Describe(AzureMonitor.Findings, AzureMonitor.Leftovers));

        registry.Register(new AgentTool("get_azure_price", "What a machine size costs in a region, from the public price list.", ToolRisk.ReadOnly,
            [ToolParam.Str("size", "Such as Standard_D2s_v5."), ToolParam.Str("region", "Such as westeurope."), ToolParam.Bool("windows", "False for Linux. True when left out.")],
            async (args, _, cancellationToken) =>
            {
                var line = await AzureFeature.Prices.MachineAsync(args.GetString("size"), ArmJson.Region(args.GetString("region")), args.GetString("size"), args.GetBool("windows", true), cancellationToken);
                return ToolResult.Ok(new { perMonth = line.Monthly, currency = LabManager.Azure.Prices.AzurePrices.Currency, line.Detail, note = "For a month of running all the time, without disks." });
            }) { Area = CapabilityArea.Azure });

        AddPower(registry);

        Change("azure_create_network", "Create a virtual network in Azure with one or more subnets.", ToolRisk.Mutating,
            [
                ToolParam.Str("name", "Its name."), ToolParam.Str("resource_group", "Created when it does not exist."), ToolParam.Str("region", "Such as westeurope."),
                ToolParam.Str("range", "Its IPv4 range, such as 10.20.0.0/16. The next free one when left out.", required: false),
                ToolParam.Str("subnets", "Such as 'servers=10.20.1.0/24, clients=10.20.2.0/24'.", required: false),
                ToolParam.Bool("internet", "False to leave out the NAT gateway, which costs money. Machines then cannot reach the internet."),
            ], CreateNetworkAsync);

        Change("azure_set_subnet", "Create a subnet or change what it uses.", ToolRisk.Mutating,
            [
                ToolParam.Str("subnet", "Its network and name: 'hub/servers'."), ToolParam.Str("range", "Needed for a new one.", required: false),
                ToolParam.Str("security_group", "A name, or 'none'.", required: false), ToolParam.Str("route_table", "A name, or 'none'.", required: false),
                ToolParam.Str("nat_gateway", "A name, or 'none'.", required: false),
            ], SetSubnetAsync);

        Change("azure_set_rule", "Create or change a rule of a network security group. Management ports cannot be opened to everyone.", ToolRisk.Mutating,
            [
                ToolParam.Str("rule", "Its group and name: 'nsg-web/allow-https'."), ToolParam.Str("ports", "Such as '443' or '80,443'.", required: false),
                ToolParam.Str("sources", "Addresses, ranges, a service tag, or * for everyone.", required: false), ToolParam.Str("destinations", "* when left out.", required: false),
                ToolParam.Str("protocol", "tcp when left out.", required: false, values: ["tcp", "udp", "icmp", "*"]), ToolParam.Int("priority", "100 to 4096. The next free one when left out."),
                ToolParam.Str("access", "allow when left out.", required: false, values: ["allow", "deny"]), ToolParam.Str("direction", "in when left out.", required: false, values: ["in", "out"]),
            ], SetRuleAsync);

        Change("azure_limit_access", "Let only these addresses connect to machines with Remote Desktop, SSH and PowerShell. For a lab after the address of the user has changed.", ToolRisk.Mutating,
            [ToolParam.Str("security_group", "Its name. That of a lab is called nsg: 'azlab1/nsg'."), ToolParam.Str("addresses", "Such as '203.0.113.10, 203.0.113.64/28'.")],
            (args, azure, ct) => Plans.LimitAccessAsync(AzureLookup.Find(azure.SecurityGroups, g => g.Id, args.GetString("security_group"), "network security group").Id, List(args, "addresses"), ct));

        Change("azure_connect_networks", "Peer two virtual networks, on both sides.", ToolRisk.Mutating,
            [
                ToolParam.Str("network", "One of them."), ToolParam.Str("other", "The other one."),
                ToolParam.Str("share_gateway_of", "The one whose VPN gateway both use. None when left out.", required: false),
            ],
            (args, azure, ct) =>
            {
                var (one, other) = (Network(azure, args.GetString("network")), Network(azure, args.GetString("other")));
                var owner = args.Has("share_gateway_of") ? Network(azure, args.GetString("share_gateway_of")).Id : null;
                return Plans.ConnectAsync(new PeeringDraft(one.Id, other.Id)
                {
                    Gateway = owner is null ? SharedGateway.None : ArmId.Same(owner, one.Id) ? SharedGateway.Local
                        : ArmId.Same(owner, other.Id) ? SharedGateway.Remote : throw new ArgumentException("share_gateway_of has to be one of the two networks."),
                }, ct);
            });

        Change("azure_set_dns_record", "Create or change a record of a private DNS zone.", ToolRisk.Mutating,
            [
                ToolParam.Str("zone", "Such as cloud.contoso.com."), ToolParam.Str("name", "Such as files, or @ for the zone itself."),
                ToolParam.Str("type", "A when left out.", required: false, values: NetworkRules.RecordTypes), ToolParam.Str("values", "One or more, with commas."),
                ToolParam.Int("ttl", "Seconds. 3600 when left out."),
            ], SetRecordAsync);

        Change("azure_change_machine", "Give a machine in Azure another size, or set when it is stopped every day.", ToolRisk.Mutating,
            [
                ToolParam.Str("name", "The machine."), ToolParam.Str("size", "Such as Standard_D4s_v5. Turns the machine off for some minutes.", required: false),
                ToolParam.Str("stop_every_day_at", "Such as 02:00 in the time of this computer, or 'never'.", required: false),
            ], ChangeMachineAsync);

        Change("azure_fix", "Apply a repair that diagnose_azure offered.", ToolRisk.Mutating, [ToolParam.Str("id", "The id of the problem.")],
            (args, _, ct) => (AzureMonitor.Findings.FirstOrDefault(f => ArmId.Same(f.Id, args.GetString("id"))) ?? throw new ArgumentException("There is no such problem any more. Call diagnose_azure again."))
                is { Repair: { } repair } ? repair.PlanAsync(Plans, ct) : throw new ArgumentException("There is no repair for this one. Tell the user what diagnose_azure says to do by hand."));

        Change("azure_delete", "Delete something in Azure.", ToolRisk.Destructive,
            [
                ToolParam.Str("kind", "What it is. 'leftovers' is what diagnose_azure lists for a resource group.", values: [.. Deletions.Keys]),
                ToolParam.Str("name", "Its name. A part of something is named with it: 'hub/servers', 'nsg-web/allow-https', 'cloud.contoso.com/A/files'."),
            ],
            async (args, azure, ct) =>
            {
                var (find, plan) = Deletions[args.GetString("kind").ToLowerInvariant()];
                var id = find(azure, args.GetString("name").Trim());
                return AzureLookup.WithFullName(await plan(azure, id, ct), id, azure);
            });

        Change("azure_finish_lab", "Create what a lab in Azure still misses and install its roles again.", ToolRisk.Mutating, [ToolParam.Str("lab", "The lab.")],
            async (args, _, ct) => Review(await AzureChanges.FinishAsync(Lab(args.GetString("lab")), ct)));

        Change("azure_remove_lab", "Remove a lab from Azure with its resource group.", ToolRisk.Destructive, [ToolParam.Str("lab", "The lab.")],
            async (args, _, ct) => Review(await AzureFeature.LabReviews.RemoveAsync(Lab(args.GetString("lab")).Name, ct)));
    }

    private static ChangePlan Review(AzureLabJob job)
    {
        Jobs.AddOrUpdate(job.Review, job);
        return job.Review;
    }

    /// <summary>AutomatedLab does some of the plans, and its jobs start in another way.</summary>
    private static Task<string> StartAsync(ChangePlan plan, PlanApproval approval, CancellationToken cancellationToken) =>
        Jobs.TryGetValue(plan, out var job) ? AzureLabJobs.StartAsync(job, approval, cancellationToken: cancellationToken)
            : App.Automation.StartPlanJobAsync(plan, approval, cancellationToken: cancellationToken);

    // ---- Finding things ----

    private static IReadOnlyList<string> List(ToolArgs args, string name) => args.GetString(name).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static AzureNetwork Network(AzureInventory azure, string name) => AzureLookup.Find(azure.Networks, n => n.Id, name, "virtual network");

    private static AzureMachine Machine(AzureInventory azure, string name) => AzureLookup.Find(azure.Machines, m => m.Id, name, "virtual machine");

    private static LabOverview Lab(string name) => App.Host.FindLab(name.Trim()) switch
    {
        null => throw new ArgumentException($"There is no lab '{name}'. Use list_labs."),
        { Definition.Platform: not LabPlatform.Azure } => throw new ArgumentException($"'{name}' is not in Azure. Use the tools for labs on this host."),
        var lab => lab,
    };

    // ---- Power ----

    private static void AddPower(ToolRegistry registry)
    {
        // A lab starts and stops in the order its machines need. Single machines have none.
        async Task<IReadOnlyList<IReadOnlyList<AzureMachine>>> FindAsync(ToolArgs args, CancellationToken cancellationToken)
        {
            if (args.Has("lab")) return AzureMachineOperations.StartOrder(Lab(args.GetString("lab")));
            var azure = await AzureMonitor.GetAsync(cancellationToken);
            return [[.. List(args, "machines").Select(name => Machine(azure, name))]];
        }

        // What the user sees is what is started or stopped, even when a name fits another machine by then.
        var found = new ConditionalWeakTable<ToolArgs, IReadOnlyList<IReadOnlyList<AzureMachine>>>();
        IReadOnlyList<IReadOnlyList<AzureMachine>> OrderOf(ToolArgs args) => found.TryGetValue(args, out var order) ? order : throw new InvalidOperationException("The machines of this call are not known.");

        registry.Register(new AgentTool("azure_power", "Start, stop or restart machines in Azure. Stopping gives the hardware back, so that only the disks are still billed.", ToolRisk.Mutating,
            [
                ToolParam.Str("action", "What to do.", values: ["start", "stop", "restart"]),
                ToolParam.Str("machines", "One or more names, with commas.", required: false), ToolParam.Str("lab", "All machines of a lab instead.", required: false),
            ],
            async (args, context, cancellationToken) =>
            {
                var order = OrderOf(args);
                var action = args.GetString("action").ToLowerInvariant();
                try
                {
                    if (action == "restart") await Task.WhenAll(order.SelectMany(g => g).Select(m => AzureFeature.Machines.RestartAsync(m, cancellationToken)));
                    else await AzureFeature.Machines.SetPowerAsync(order, action == "start", cancellationToken, context.Report);
                }
                finally
                {
                    _ = AzureFeature.Inventory.RefreshAsync();
                }

                return ToolResult.Ok(new { done = action, machines = order.SelectMany(g => g).Select(m => m.Name) });
            })
        {
            Area = CapabilityArea.Azure,
            PreCheck = async (args, cancellationToken) =>
            {
                if (args.Has("lab") == args.Has("machines")) return "Name either machines or a lab.";
                try
                {
                    var order = await FindAsync(args, cancellationToken);
                    found.AddOrUpdate(args, order);
                    return order.Any(g => g.Count > 0) ? null : "None of these machines is in Azure.";
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return ex.Message; }
            },
            Describe = args => new ApprovalContent(Fields:
            [
                new("Action", args.GetString("action")),
                .. args.Has("lab") ? [new ApprovalField("Lab", args.GetString("lab"))] : Array.Empty<ApprovalField>(),
                .. OrderOf(args).SelectMany(g => g).Select(m => new ApprovalField("Machine", PlanText.WhereOf(new PlanResource("Virtual machine", m.Name, m.Id, $"{m.ResourceGroup}, {m.Location}, {m.Size}")))),
                .. args.GetString("action").Equals("start", StringComparison.OrdinalIgnoreCase) ? [new ApprovalField("Costs", "Azure bills these sizes while the machines run.")] : Array.Empty<ApprovalField>(),
            ]),
        });
    }

    // ---- Changes ----

    private static async Task<ChangePlan> CreateNetworkAsync(ToolArgs args, AzureInventory azure, CancellationToken cancellationToken)
    {
        var addresses = (await NetworkMonitor.Shared.GetAsync(cancellationToken)).Addresses;
        var range = args.Has("range") ? args.GetString("range").Trim() : AzureDraft.FindAddressSpace(addresses);
        if (range.Length == 0) throw new InvalidOperationException("No range is free. Name one.");

        var subnets = args.GetString("subnets").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Split('=', StringSplitOptions.TrimEntries)).ToList();
        if (subnets.Any(s => s.Length != 2)) throw new ArgumentException("subnets looks like 'servers=10.20.1.0/24, clients=10.20.2.0/24'.");

        // One subnet for a start, in the first /24 of the network or in all of a smaller one.
        if (subnets.Count == 0 && Ipv4Prefix.TryParse(range, out var space)) subnets.Add(["default", $"{Ipv4Prefix.Containing(space.Network, Math.Max(24, space.Length))}"]);

        return await Plans.SaveNetworkAsync(new AzureNetworkDraft
        {
            Name = args.GetString("name").Trim(), Place = new AzurePlace(args.GetString("resource_group").Trim(), ArmJson.Region(args.GetString("region"))),
            AddressSpace = [range], Subnets = [.. subnets.Select(s => new SubnetDraft { Name = s[0], Prefix = s[1] })], HasNatGateway = args.GetBool("internet", true),
        }, addresses, cancellationToken);
    }

    private static Task<ChangePlan> SetSubnetAsync(ToolArgs args, AzureInventory azure, CancellationToken cancellationToken)
    {
        var text = args.GetString("subnet").Trim();
        var cut = text.LastIndexOf('/');
        if (cut <= 0) throw new ArgumentException("Name the subnet together with its network, like 'hub/servers'.");

        var network = Network(azure, text[..cut]);
        var now = network.Subnets.FirstOrDefault(s => ArmId.Same(s.Name, text[(cut + 1)..].Trim()));
        var draft = now is null ? new SubnetDraft { Name = text[(cut + 1)..].Trim() } : SubnetDraft.From(now);

        string? Part<T>(string name, string? before, IReadOnlyList<T> all, string what) where T : AzureResource => !args.Has(name) ? before
            : args.GetString(name).Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? null : AzureLookup.Find(all, r => r.Id, args.GetString(name), what).Id;

        return Plans.SaveSubnetAsync(network.Id, draft with
        {
            Prefix = args.Has("range") ? args.GetString("range").Trim() : draft.Prefix,
            SecurityGroupId = Part("security_group", draft.SecurityGroupId, azure.SecurityGroups, "network security group"),
            RouteTableId = Part("route_table", draft.RouteTableId, azure.RouteTables, "route table"),
            NatGatewayId = Part("nat_gateway", draft.NatGatewayId, azure.NatGateways, "NAT gateway"),
        }, cancellationToken);
    }

    private static Task<ChangePlan> SetRuleAsync(ToolArgs args, AzureInventory azure, CancellationToken cancellationToken)
    {
        var text = args.GetString("rule").Trim();
        var cut = text.LastIndexOf('/');
        if (cut <= 0) throw new ArgumentException("Name the rule together with its group, like 'nsg-web/allow-https'.");

        var group = AzureLookup.Find(azure.SecurityGroups, g => g.Id, text[..cut], "network security group");
        var name = text[(cut + 1)..].Trim();
        var draft = group.Rules.FirstOrDefault(r => ArmId.Same(r.Name, name)) is { } now ? RuleDraft.From(now) : new RuleDraft { Name = name, Priority = 0 };
        if (args.Has("direction")) draft = draft with { IsInbound = args.GetString("direction").Equals("in", StringComparison.OrdinalIgnoreCase) };

        var taken = group.Rules.Where(r => r.IsInbound == draft.IsInbound).Select(r => r.Priority).ToHashSet();
        return Plans.SaveRuleAsync(group.Id, draft with
        {
            Priority = args.GetInt("priority", draft.Priority > 0 ? draft.Priority : Enumerable.Range(20, 390).Select(i => i * 10).First(p => !taken.Contains(p))),
            Allows = args.Has("access") ? args.GetString("access").Equals("allow", StringComparison.OrdinalIgnoreCase) : draft.Allows,
            Protocol = args.GetString("protocol", draft.Protocol) is var protocol && protocol.Length > 1 ? char.ToUpperInvariant(protocol[0]) + protocol[1..].ToLowerInvariant() : protocol,
            Ports = args.Has("ports") ? List(args, "ports") : draft.Ports,
            Sources = args.Has("sources") ? List(args, "sources") : draft.Sources,
            Destinations = args.Has("destinations") ? List(args, "destinations") : draft.Destinations,
        }, cancellationToken);
    }

    private static async Task<ChangePlan> SetRecordAsync(ToolArgs args, AzureInventory azure, CancellationToken cancellationToken)
    {
        var zone = AzureLookup.Find(azure.PrivateZones, z => z.Id, args.GetString("zone"), "private DNS zone");
        var (name, type) = (args.GetString("name").Trim(), args.GetString("type", "A").ToUpperInvariant());
        var records = await AzureReader.ReadRecordsAsync(new ArmApi(AzureFeature.Session.GetArmClient()), zone.Id, cancellationToken);
        var now = records.FirstOrDefault(r => ArmId.Same(r.Name, name) && r.Type == type);

        // Only a comma separates here: values of some types have spaces in them.
        var values = args.GetString("values").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return await Plans.SaveRecordAsync(new RecordDraft
        {
            Id = now?.Id, ZoneId = zone.Id, Name = name, Type = type, Values = values, TimeToLiveSeconds = args.GetInt("ttl", now?.TimeToLiveSeconds ?? 3600),
        }, cancellationToken);
    }

    private static Task<ChangePlan> ChangeMachineAsync(ToolArgs args, AzureInventory azure, CancellationToken cancellationToken)
    {
        if (args.Has("size") == args.Has("stop_every_day_at")) throw new ArgumentException("Name either a size or a time. Use two calls for both.");

        var machine = Machine(azure, args.GetString("name"));
        if (args.Has("size")) return AzureChanges.ResizeAsync(machine, args.GetString("size").Trim(), cancellationToken);

        var text = args.GetString("stop_every_day_at").Trim();
        TimeOnly? time = text.Equals("never", StringComparison.OrdinalIgnoreCase) ? null
            : TimeOnly.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var at) ? at : throw new ArgumentException("The time looks like 02:00, or it is 'never'.");
        return AzureFeature.MachinePlans.SetShutdownAsync([machine], time, cancellationToken: cancellationToken);
    }

    /// <summary>What can be deleted, by the word the model uses: the id that a name leads to, and the plan for that id.</summary>
    private static readonly IReadOnlyDictionary<string, (Func<AzureInventory, string, string> Find, Func<AzureInventory, string, CancellationToken, Task<ChangePlan>> Plan)> Deletions =
        new Dictionary<string, (Func<AzureInventory, string, string>, Func<AzureInventory, string, CancellationToken, Task<ChangePlan>>)>
        {
            ["machine"] = ((azure, name) => Machine(azure, name).Id, (azure, id, ct) => AzureChanges.DeleteAsync(azure.Machines.First(m => ArmId.Same(m.Id, id)), ct)),
            ["network"] = ((azure, name) => Network(azure, name).Id, (_, id, ct) => Plans.DeleteNetworkAsync(id, ct)),
            ["subnet"] = ((azure, name) => AzureLookup.FindPart(azure.Networks, n => n.Subnets, name, "virtual network", "subnet").Child.Id, (_, id, ct) => Plans.DeleteSubnetAsync(id, ct)),
            ["peering"] = ((azure, name) => AzureLookup.FindPart(azure.Networks, n => n.Peerings, name, "virtual network", "peering").Child.Id, (_, id, ct) => Plans.DisconnectAsync(id, ct)),
            ["security_group"] = ((azure, name) => AzureLookup.Find(azure.SecurityGroups, g => g.Id, name, "network security group").Id, (_, id, ct) => Plans.DeleteSecurityGroupAsync(id, ct)),
            ["rule"] = ((azure, name) => AzureLookup.FindPart(azure.SecurityGroups, g => g.Rules, name, "network security group", "rule").Child.Id, (_, id, ct) => Plans.DeleteRuleAsync(id, ct)),
            ["route_table"] = ((azure, name) => AzureLookup.Find(azure.RouteTables, t => t.Id, name, "route table").Id, (_, id, ct) => Plans.DeleteRouteTableAsync(id, ct)),
            ["route"] = ((azure, name) => AzureLookup.FindPart(azure.RouteTables, t => t.Routes, name, "route table", "route").Child.Id, (_, id, ct) => Plans.DeleteRouteAsync(id, ct)),
            ["nat_gateway"] = ((azure, name) => AzureLookup.Find(azure.NatGateways, n => n.Id, name, "NAT gateway").Id, (_, id, ct) => Plans.DeleteNatGatewayAsync(id, ct)),
            ["bastion"] = ((azure, name) => AzureLookup.Find(azure.BastionHosts, b => b.Id, name, "Bastion host").Id, (_, id, ct) => Plans.DeleteBastionAsync(id, ct)),
            ["public_address"] = ((azure, name) => AzureLookup.Find(azure.PublicAddresses, a => a.Id, name, "public IP address").Id, (_, id, ct) => Plans.DeleteAddressAsync(id, ct)),
            ["dns_zone"] = ((azure, name) => AzureLookup.Find(azure.PrivateZones, z => z.Id, name, "private DNS zone").Id, (_, id, ct) => Plans.DeleteZoneAsync(id, ct)),
            ["dns_record"] = (RecordId, (_, id, ct) => Plans.DeleteRecordAsync(id, ct)),
            ["leftovers"] = ((azure, name) => AzureLookup.Find(azure.Groups, g => g.Id, name, "resource group").Id, (_, id, ct) => AzureFeature.Leftovers.RemoveAsync(id, ct)),
        };

    /// <param name="name">"cloud.contoso.com/A/files", or with the resource group of the zone in front.</param>
    private static string RecordId(AzureInventory azure, string name) => name.Split('/', StringSplitOptions.TrimEntries) is [.. { Length: 1 or 2 } zone, var type, var record]
        ? $"{AzureLookup.Find(azure.PrivateZones, z => z.Id, string.Join('/', zone), "private DNS zone").Id}/{type.ToUpperInvariant()}/{record}"
        : throw new ArgumentException("Name a record like 'cloud.contoso.com/A/files'.");
}
