using System.Collections.Concurrent;
using System.Text;
using LabManager.Agent.Tools;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;

namespace LabManager.Hybrid;

/// <summary>Starts a job that applies a plan, and returns its id.</summary>
public delegate Task<string> StartPlan(ChangePlan plan, PlanApproval approval, CancellationToken ct);

/// <summary>
/// The assistant's tools for links. Looking, diagnosing and planning change nothing. A plan is applied by its id, so what
/// the user approves is exactly the plan that was made, and removing a link asks for its name.
/// </summary>
public sealed class LinkTools(LinkService service, StartPlan start)
{
    /// <summary>What was seen can have changed after this time.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);

    /// <summary>The plans of this conversation. Tools are registered again for every message, so this object has to stay.</summary>
    private readonly ConcurrentDictionary<Guid, ChangePlan> _plans = new();

    public void Add(ToolRegistry registry)
    {
        registry.Register(new AgentTool("list_links",
            "Site-to-site VPN links between Hyper-V labs and Azure virtual networks, with their state.",
            ToolRisk.ReadOnly, [],
            async (_, _, ct) =>
            {
                var list = await service.ListAsync(ct);
                return ToolResult.Ok(new
                {
                    links = list.Links.Select(l => new
                    {
                        name = l.Link.Name, status = l.StatusText, madeBy = l.Origin.ToString(), canBeChangedHere = l.IsOurs, whyNot = l.Doubt, labs = l.Link.Labs,
                        planStoppedBeforeItsEnd = l.IsUnfinished || l.IsLeaving ? true : (bool?)null,
                        gatewayMachine = l.Link.HyperV.Gateway?.Name, publicAddress = l.Link.HyperV.PublicEndpoint.ToString(), labNetworks = l.Link.HyperV.Networks.Select(n => n.ToString()),
                        virtualNetwork = ResourceIds.NameOf(l.Link.Azure.VirtualNetworkId), azureGateway = ResourceIds.NameOf(l.Link.Azure.GatewayId),
                        size = l.Gateway?.Size, isRetiredSize = l.Gateway?.IsRetired, bytesToAzure = l.Connection?.BytesIn, bytesFromAzure = l.Connection?.BytesOut,
                    }),
                    problems = list.Problems,
                });
            }) { Area = CapabilityArea.Hybrid });

        registry.Register(new AgentTool("diagnose_link",
            "Look at both ends of a link and find out why it does not work, with evidence. Changes nothing. Takes up to a minute.",
            ToolRisk.ReadOnly, [ToolParam.Str("name", "The link's name from list_links.")],
            async (a, context, ct) =>
            {
                var report = await service.DiagnoseAsync(await FindAsync(a, ct), context.Report, ct);
                return ToolResult.Ok(new
                {
                    summary = report.Diagnosis.Summary, isConnected = report.Diagnosis.IsConnected, likelyCause = report.Diagnosis.Cause?.Id,
                    checks = report.Diagnosis.Checks.Select(c => new
                    {
                        id = c.Id, c.Title, result = c.Result.ToString(), c.Text, evidence = c.Evidence.Count > 0 ? c.Evidence : null, c.Advice,
                        canBeRepaired = c.Repair != LinkAspects.None ? true : (bool?)null,
                    }),
                });
            }) { Area = CapabilityArea.Hybrid });

        registry.Register(new AgentTool("plan_link_repair",
            "Make a plan that repairs a link, or completes one whose plan stopped before its end. Changes nothing. Show the user what it does, then use apply_link_plan.",
            ToolRisk.ReadOnly,
            [
                ToolParam.Str("name", "The link's name from list_links."),
                ToolParam.Str("checks", "Comma-separated ids of checks from diagnose_link to repair. Leave out for every problem.", required: false),
            ],
            async (a, context, ct) =>
            {
                var entry = await FindAsync(a, ct);
                var ids = a.GetString("checks").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                LinkAspects? aspects = null;
                if (ids.Length > 0)
                {
                    var checks = (await service.DiagnoseAsync(entry, context.Report, ct)).Diagnosis.Checks;
                    if (ids.FirstOrDefault(id => !checks.Any(c => c.Id == id && c.Repair != LinkAspects.None)) is { } unknown)
                        return ToolResult.Error($"'{unknown}' is no check that a plan can repair.");
                    aspects = checks.Where(c => ids.Contains(c.Id)).Aggregate(LinkAspects.None, (all, c) => all | c.Repair);
                }

                return Remember(await service.PlanRepairAsync(entry, aspects, KeySource.Generated, context.Report, ct));
            }) { Area = CapabilityArea.Hybrid });

        registry.Register(new AgentTool("plan_new_link",
            "Make a plan for a new link between a lab and an Azure virtual network. Changes nothing. A new VPN gateway costs money, so tell the user the monthly price from the plan, then use apply_link_plan.",
            ToolRisk.ReadOnly,
            [
                ToolParam.Str("lab", "The lab on this host."),
                ToolParam.Str("virtualNetwork", "The name of the virtual network in the selected subscription."),
                ToolParam.Str("gatewayMachine", "The Windows Server machine of the lab that ends the tunnel. Leave out for the best one.", required: false),
                ToolParam.Str("gatewaySize", "The size of a new gateway. Basic is the cheapest and for tests.", required: false, values: [.. GatewaySizes.Current.Select(s => s.Name)]),
            ],
            async (a, context, ct) =>
            {
                var labs = await service.ReadLabsAsync(ct);
                if (labs.FirstOrDefault(l => Same(l.Name, a.GetString("lab"))) is not { } lab) return ToolResult.Error($"There is no lab '{a.GetString("lab")}' on this host. Labs: {string.Join(", ", labs.Select(l => l.Name))}.");
                if (lab.Problem is { } problem) return ToolResult.Error(problem);

                var networks = await service.ListNetworksAsync(ct);
                if (networks.FirstOrDefault(n => Same(n.Name, a.GetString("virtualNetwork"))) is not { } network)
                    return ToolResult.Error($"There is no virtual network '{a.GetString("virtualNetwork")}' in the selected subscription. Networks: {string.Join(", ", networks.Select(n => n.Name))}.");

                var wanted = a.GetString("gatewayMachine").Trim();
                var machine = lab.Machines.FirstOrDefault(m => wanted.Length == 0 ? m.Problem is null : Same(m.Machine.Name, wanted));
                if (machine is null) return ToolResult.Error(wanted.Length == 0 ? $"The lab '{lab.Name}' has no running Windows Server machine that can end the tunnel." : $"The lab '{lab.Name}' has no machine '{wanted}'.");

                context.Report("Finding out the public address");
                var address = await service.FindPublicAddressAsync(machine.Machine, ct);
                var choice = await service.ReadNetworkAsync(network.Id, ct);
                return Remember(await service.PlanCreateAsync(new LinkChoices
                {
                    Network = choice, Labs = [lab], Gateway = machine.Machine,
                    PublicEndpoint = new PublicEndpoint { Address = address?.Single, Source = address?.Source ?? PublicAddressSource.Host },
                    GatewaySize = a.GetString("gatewaySize") is { Length: > 0 } size ? GatewaySizes.Find(size)!.Name : GatewaySizes.Basic,
                    Names = LinkDrafter.SuggestNames([lab], choice),
                }, KeySource.Generated, context.Report, ct));
            }) { Area = CapabilityArea.Hybrid });

        registry.Register(new AgentTool("plan_link_removal",
            "Make a plan that removes a link and what belongs to it. Changes nothing. Tell the user what stays and what that costs, then use remove_link.",
            ToolRisk.ReadOnly, [ToolParam.Str("name", "The link's name from list_links.")],
            async (a, context, ct) => Remember(await service.PlanRemovalAsync(await FindAsync(a, ct), context.Report, ct))) { Area = CapabilityArea.Hybrid });

        registry.Register(new AgentTool("apply_link_plan",
            "Apply a plan from plan_link_repair or plan_new_link as a background job.",
            ToolRisk.Mutating, [ToolParam.Str("planId", "The id of the plan.")],
            async (a, _, ct) => await StartAsync(a, null, ct))
        {
            Area = CapabilityArea.Hybrid,
            PreCheck = (a, _) => Task.FromResult(Find(a, out var plan) ?? (plan!.IsDestructive ? "This plan deletes something. Use remove_link." : null)),
            Describe = Describe,
        });

        registry.Register(new AgentTool("remove_link",
            "Apply a plan from plan_link_removal as a background job. Deletes the link.",
            ToolRisk.Destructive, [ToolParam.Str("planId", "The id of the plan.")],
            async (a, _, ct) => await StartAsync(a, Find(a, out var plan) is null ? plan!.ConfirmationName : null, ct))
        {
            Area = CapabilityArea.Hybrid,
            PreCheck = (a, _) => Task.FromResult(Find(a, out var plan) ?? (plan!.ConfirmationName is null ? "This plan deletes nothing that needs a confirmation. Use apply_link_plan." : null)),
            ConfirmTarget = a => Find(a, out var plan) is null ? plan!.ConfirmationName ?? "" : "",
            Describe = Describe,
        });
    }

    private async Task<LinkEntry> FindAsync(ToolArgs args, CancellationToken ct)
    {
        var name = args.GetString("name").Trim();
        var links = (await service.ListAsync(ct)).Links;
        return links.FirstOrDefault(l => Same(l.Link.Name, name))
            ?? throw new InvalidOperationException($"There is no link '{name}'. Links: {(links.Count == 0 ? "none" : string.Join(", ", links.Select(l => $"'{l.Link.Name}'")))}.");
    }

    // --- Plans ---------------------------------------------------------------------------------

    private ToolResult Remember(ChangePlan plan)
    {
        foreach (var old in _plans.Values.Where(p => DateTimeOffset.Now - p.CreatedAt > MaxAge)) _plans.TryRemove(old.Id, out _);
        _plans[plan.Id] = plan;

        return ToolResult.Ok(new
        {
            planId = plan.Id, plan.Title, summary = plan.Summary.Length > 0 ? plan.Summary : null, hasChanges = plan.HasChanges,
            steps = plan.Steps.Where(s => s.Action != ChangeAction.NoChange).Select(s => new { s.Title, changes = s.Changes.Select(c => $"{c.Name}: {c.Before ?? "not set"} -> {c.After ?? "not set"}"), minutes = s.ExpectedDuration?.TotalMinutes }),
            warnings = plan.Warnings, blockers = plan.Blockers, monthlyCost = plan.Cost is { } cost ? $"{cost.MonthlyTotal:0.00} {cost.Currency}. {cost.Basis}" : null,
            needsConfirmation = plan.IsDestructive,
        });
    }

    /// <summary>Returns why the plan cannot be used, or null.</summary>
    private string? Find(ToolArgs args, out ChangePlan? plan)
    {
        plan = null;
        if (!Guid.TryParse(args.GetString("planId"), out var id) || !_plans.TryGetValue(id, out plan)) return "There is no such plan. Make one first.";
        if (DateTimeOffset.Now - plan.CreatedAt > MaxAge) return "This plan is too old. Make a new one.";
        return PlanGuard.FindDefect(plan) ?? (plan.Blockers.Count > 0 ? $"The plan is blocked: {plan.Blockers[0]}" : plan.HasChanges ? null : "The plan has nothing to change.");
    }

    private async Task<ToolResult> StartAsync(ToolArgs args, string? confirmation, CancellationToken ct)
    {
        if (Find(args, out var plan) is { } problem) return ToolResult.Error(problem);

        var jobId = await start(plan!, new PlanApproval(plan!.Id, confirmation), ct);
        _plans.TryRemove(plan.Id, out _);
        return ToolResult.JobStarted(jobId, plan.Title);
    }

    /// <summary>The approval card shows every step of the plan, not what the model says about it.</summary>
    private ApprovalContent Describe(ToolArgs args)
    {
        if (Find(args, out var plan) is not null) return new ApprovalContent(Fields: [new("Plan", args.GetString("planId"))]);

        var text = new StringBuilder();
        foreach (var step in plan!.Steps.Where(s => s.Action != ChangeAction.NoChange))
        {
            text.Append("- ").AppendLine(step.Title);
            foreach (var change in step.Changes) text.Append("    ").Append(change.Name).Append(": ").Append(change.Before ?? "not set").Append(" -> ").AppendLine(change.After ?? "not set");
        }
        foreach (var warning in plan.Warnings) text.Append("! ").AppendLine(warning);

        var fields = new List<ApprovalField> { new("Plan", plan.Title) };
        if (plan.Cost is { } cost) fields.Add(new("Cost", $"About {cost.MonthlyTotal:0.00} {cost.Currency} a month. {cost.Basis}"));
        return new ApprovalContent(Fields: fields, Code: text.ToString(), CodeLanguage: "text", CodeLabel: "What the plan does");
    }

    private static bool Same(string one, string other) => one.Equals(other.Trim(), StringComparison.OrdinalIgnoreCase);
}
