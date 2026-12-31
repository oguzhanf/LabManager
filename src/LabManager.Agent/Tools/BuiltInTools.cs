using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Roles;

namespace LabManager.Agent.Tools;

/// <summary>
/// The assistant's tools for labs, machines, guests and cleanup, grouped so that each feature can add its own.
/// Every tool that works on an area names it: the agent loop checks that area's access level.
/// </summary>
public static class BuiltInTools
{
    public const int MaxListItems = 50;

    public static readonly IReadOnlyList<string> LabActions =
        ["start", "stop", "checkpoint", "restore_checkpoint", "export"];

    // ---- Host and jobs: always available to the assistant ---------------------------

    public static void AddHostTools(ToolRegistry r, IAgentHost host)
    {
        r.Register(new AgentTool("get_host_summary",
            "Host capacity and totals: CPUs, memory, lab and VM counts, AutomatedLab version.",
            ToolRisk.ReadOnly, [],
            async (_, _, ct) =>
            {
                var snap = await host.GetInventoryAsync(ct);
                var o = snap.Overview;
                return ToolResult.Ok(new
                {
                    computer = o.Host?.ComputerName,
                    logicalProcessors = o.Host?.LogicalProcessorCount,
                    memoryGb = o.Host is null ? (long?)null : o.Host.TotalMemoryBytes / (1L << 30),
                    labs = o.Labs.Count,
                    machines = o.TotalMachineCount,
                    runningMachines = o.DistinctMachines.Count(m => m.State == VmState.Running),
                    unmanagedMachines = o.UnmanagedMachines.Count,
                    switches = o.Switches.Count,
                    automatedLabVersion = host.AutomatedLabVersion,
                    warning = snap.Warning,
                });
            }));

        r.Register(new AgentTool("list_jobs",
            "Recent worker jobs, newest first.",
            ToolRisk.ReadOnly, [],
            (_, _, _) => Task.FromResult(ToolResult.Ok(host.ListJobs(15).Select(j => new
            {
                j.JobId, j.Command, j.Status, started = j.Started,
            })))));

        r.Register(new AgentTool("get_job",
            "Status and last log lines of one job.",
            ToolRisk.ReadOnly,
            [ToolParam.Str("jobId", "Job id."), ToolParam.Int("tailLines", "Log lines to return (default 20, max 100).")],
            (a, _, _) =>
            {
                var detail = host.GetJob(a.GetString("jobId"), Math.Clamp(a.GetInt("tailLines", 20), 1, 100));
                return Task.FromResult(detail is null
                    ? ToolResult.Error($"No job '{a.GetString("jobId")}'. Use list_jobs.")
                    : ToolResult.Ok(new
                    {
                        detail.Summary.JobId,
                        detail.Summary.Command,
                        detail.Summary.Status,
                        detail.Summary.IsComplete,
                        error = detail.Error,
                        logTail = detail.LogTail,
                    }));
            }));
    }

    // ---- Labs -----------------------------------------------------------------------

    public static void AddLabTools(ToolRegistry r, IAgentHost host)
    {
        r.Register(new AgentTool("list_labs",
            "All labs with health, machine counts and running counts.",
            ToolRisk.ReadOnly, [],
            async (_, _, ct) =>
            {
                var o = (await host.GetInventoryAsync(ct)).Overview;
                return ToolResult.Ok(o.Labs.Select(l => new
                {
                    name = l.Name,
                    platform = l.Definition.Platform.ToString(),
                    health = l.Health.ToString(),
                    detail = l.HealthDetail.Length > 0 ? l.HealthDetail : null,
                    defined = l.DefinedCount,
                    deployed = l.DeployedCount,
                    running = l.RunningCount,
                    duplicateOf = l.IsDuplicateOfAnotherLab ? l.DuplicateOf : null,
                }));
            }) { Area = CapabilityArea.Labs });

        r.Register(new AgentTool("get_lab",
            "One lab in detail: machines, networks, health.",
            ToolRisk.ReadOnly, [ToolParam.Str("name", "Lab name.")],
            async (a, _, ct) =>
            {
                var lab = FindLab((await host.GetInventoryAsync(ct)).Overview, a.GetString("name"));
                if (lab is null) return ToolResult.Error($"No lab named '{a.GetString("name")}'. Use list_labs.");
                return ToolResult.Ok(new
                {
                    name = lab.Name,
                    platform = lab.Definition.Platform.ToString(),
                    health = lab.Health.ToString(),
                    detail = lab.HealthDetail.Length > 0 ? lab.HealthDetail : null,
                    directory = lab.Definition.DirectoryPath,
                    vmPath = lab.Definition.VmPath,
                    domains = lab.Definition.DomainNames,
                    networks = lab.Definition.Networks.Select(n => new { n.Name, n.SwitchType, n.Subnets }),
                    machines = lab.Machines.Select(MachineBrief),
                });
            }) { Area = CapabilityArea.Labs });

        r.Register(new AgentTool("list_os_editions",
            $"Operating systems installable from the scanned ISOs (max {MaxListItems}). Optional filter.",
            ToolRisk.ReadOnly, [ToolParam.Str("filter", "Text to match, e.g. 2022.", required: false)],
            (a, _, _) =>
            {
                var filter = a.GetString("filter").Trim();
                var all = host.GetOsEditions()
                    .Where(e => filter.Length == 0 || e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || e.Edition.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                return Task.FromResult(ToolResult.Ok(new
                {
                    total = all.Count,
                    editions = all.Take(MaxListItems).Select(e => new { e.Name, e.Version, e.Edition, e.Architecture }),
                    note = all.Count == 0 ? "No cached ISO scan. Open Lab sources to scan." : null,
                }));
            }) { Area = CapabilityArea.Labs });

        r.Register(new AgentTool("list_roles",
            $"AutomatedLab roles a machine can be given (max {MaxListItems}). Optional filter.",
            ToolRisk.ReadOnly, [ToolParam.Str("filter", "Text to match name or category.", required: false)],
            (a, _, _) =>
            {
                var filter = a.GetString("filter").Trim();
                var all = RoleCatalog.Assignable
                    .Where(x => LabDraftValidator.WhyNot(x.Name, isAzure: false) is null)
                    .Where(x => filter.Length == 0
                        || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || x.Category.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                return Task.FromResult(ToolResult.Ok(new
                {
                    total = all.Count,
                    roles = all.Take(MaxListItems).Select(x => new { x.Name, category = x.Category.ToString() }),
                }));
            }) { Area = CapabilityArea.Labs });

        // The jobs behind these tools act on Hyper-V. They refuse any other lab, and one that others can change.
        // Say so before asking for approval.
        async Task<string?> RequireLab(ToolArgs a, CancellationToken ct) =>
            FindLab((await host.GetInventoryAsync(ct)).Overview, a.GetString("labName")) switch
            {
                null => $"No lab named '{a.GetString("labName")}'. Use list_labs.",
                { Health: LabHealth.NotTrusted } lab => lab.HealthDetail,
                { Definition.IsHyperVOnly: false } lab => $"'{lab.Name}' is not a Hyper-V lab, and this tool only works on those.",
                _ => null,
            };

        async Task<string> Canonical(ToolArgs a, CancellationToken ct) =>
            FindLab((await host.GetInventoryAsync(ct)).Overview, a.GetString("labName"))?.Name ?? a.GetString("labName");

        r.Register(new AgentTool("lab_action",
            "Start, stop, checkpoint, restore a checkpoint of, or export a lab. Runs as a background job.",
            ToolRisk.Mutating,
            [
                ToolParam.Str("labName", "Lab name."),
                ToolParam.Str("action", "What to do.", values: LabActions),
                ToolParam.Str("checkpointName", "For checkpoint and restore_checkpoint.", required: false),
                ToolParam.Str("destinationPath", "For export: folder to write to.", required: false),
            ],
            async (a, _, ct) =>
            {
                var (command, parameters) = LabActionJob(a, await Canonical(a, ct));
                var jobId = await host.StartJobAsync(command, parameters, ct);
                return ToolResult.JobStarted(jobId, command);
            })
        {
            Area = CapabilityArea.Labs,
            PreCheck = async (a, ct) =>
            {
                var action = a.GetString("action").ToLowerInvariant();
                if (action is "checkpoint" or "restore_checkpoint" && a.GetString("checkpointName").Trim().Length == 0)
                    return "checkpointName is required for this action.";
                if (action == "export" && a.GetString("destinationPath").Trim().Length == 0)
                    return "destinationPath is required for export.";
                return await RequireLab(a, ct);
            },
            Describe = a =>
            {
                var (command, parameters) = LabActionJob(a, a.GetString("labName"));
                return new ApprovalContent(Fields:
                [
                    new("Worker command", command),
                    .. parameters.Select(kv => new ApprovalField(kv.Key, kv.Value?.ToString() ?? "")),
                ]);
            },
        });

        r.Register(new AgentTool("install_lab",
            "Install (deploy) an already defined lab. Takes a long time; runs as a background job.",
            ToolRisk.Mutating, [ToolParam.Str("labName", "Lab name.")],
            async (a, _, ct) =>
            {
                var jobId = await host.StartJobAsync("InstallLab",
                    new Dictionary<string, object?> { ["labName"] = await Canonical(a, ct) }, ct);
                return ToolResult.JobStarted(jobId, "InstallLab");
            })
        {
            Area = CapabilityArea.Labs,
            PreCheck = (a, ct) => RequireLab(a, ct),
            Describe = a => new ApprovalContent(Fields:
            [
                new("Worker command", "InstallLab"),
                new("Lab", a.GetString("labName")),
                new("Note", "This creates VMs and can run for hours."),
            ]),
        });

        r.Register(new AgentTool("remove_lab",
            "Permanently remove a lab and its VMs. Runs as a background job.",
            ToolRisk.Destructive, [ToolParam.Str("labName", "Lab name.")],
            async (a, _, ct) =>
            {
                var jobId = await host.StartJobAsync("RemoveLab",
                    new Dictionary<string, object?> { ["labName"] = await Canonical(a, ct) }, ct);
                return ToolResult.JobStarted(jobId, "RemoveLab");
            })
        {
            Area = CapabilityArea.Labs,
            PreCheck = (a, ct) => RequireLab(a, ct),
            Describe = a => new ApprovalContent(Fields:
            [
                new("Worker command", "RemoveLab"),
                new("Lab", a.GetString("labName")),
                new("Note", "All of its VMs and disks are deleted."),
            ]),
            ConfirmTarget = a => a.GetString("labName").Trim(),
        });
    }

    // ---- Machines -------------------------------------------------------------------

    /// <param name="vm">Null leaves out the tools that act on one VM.</param>
    public static void AddMachineTools(ToolRegistry r, IAgentHost host, IVmActionService? vm)
    {
        r.Register(new AgentTool("list_machines",
            $"Virtual machines (max {MaxListItems}). Optional filter matches name, lab, role or state.",
            ToolRisk.ReadOnly, [ToolParam.Str("filter", "Text to match.", required: false)],
            async (a, _, ct) =>
            {
                var o = (await host.GetInventoryAsync(ct)).Overview;
                var filter = a.GetString("filter").Trim();
                var all = o.DistinctMachines
                    .Where(m => filter.Length == 0
                        || m.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || m.LabName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || m.State.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || m.RoleNames.Any(x => x.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                return ToolResult.Ok(new
                {
                    total = all.Count,
                    shown = Math.Min(all.Count, MaxListItems),
                    machines = all.Take(MaxListItems).Select(MachineBrief),
                });
            }) { Area = CapabilityArea.Machines });

        r.Register(new AgentTool("get_machine",
            "One virtual machine in detail: state, hardware, roles, NICs, addresses.",
            ToolRisk.ReadOnly, [ToolParam.Str("name", "Machine name.")],
            async (a, _, ct) =>
            {
                var name = a.GetString("name");
                var o = (await host.GetInventoryAsync(ct)).Overview;
                var hits = o.Labs.SelectMany(l => l.Machines).Concat(o.UnmanagedMachines)
                    .Where(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (hits.Count == 0) return ToolResult.Error($"No machine named '{name}'. Use list_machines.");
                return ToolResult.Ok(hits.Select(MachineDetail));
            }) { Area = CapabilityArea.Machines });

        if (vm is null) return;

        r.Register(new AgentTool("vm_action",
            "Start, stop (graceful), turn off, restart, pause, resume or save one virtual machine.",
            ToolRisk.Mutating,
            [ToolParam.Str("name", "VM name."), ToolParam.Str("action", "What to do.", values: vm.SupportedActions)],
            async (a, _, ct) => ToolResult.Ok(new { result = await vm.InvokeAsync(a.GetString("name"), a.GetString("action"), ct) }))
        {
            Area = CapabilityArea.Machines,
            Describe = a => new ApprovalContent(Fields: [new("VM", a.GetString("name")), new("Action", a.GetString("action"))]),
        });

        r.Register(new AgentTool("get_vm_details",
            "Hardware, firmware, checkpoints, disks and integration services of one VM.",
            ToolRisk.ReadOnly, [ToolParam.Str("name", "VM name.")],
            async (a, _, ct) => new ToolResult(await vm.GetDetailsAsync(a.GetString("name"), ct))) { Area = CapabilityArea.Machines });
    }

    // ---- Network --------------------------------------------------------------------

    public static void AddNetworkTools(ToolRegistry r, IAgentHost host)
    {
        r.Register(new AgentTool("list_switches",
            "Hyper-V virtual switches on the host.",
            ToolRisk.ReadOnly, [],
            async (_, _, ct) =>
            {
                var o = (await host.GetInventoryAsync(ct)).Overview;
                return ToolResult.Ok(o.Switches.Select(s => new
                {
                    s.Name,
                    type = s.SwitchType.ToString(),
                    uplink = s.NetAdapterDescription.Length > 0 ? s.NetAdapterDescription : null,
                    connectedAdapters = s.ConnectedAdapterCount,
                }));
            }) { Area = CapabilityArea.Network });
    }

    // ---- Host scripts ---------------------------------------------------------------

    public static void AddHostScriptTools(ToolRegistry r, IAgentHost host)
    {
        r.Register(new AgentTool("run_powershell",
            "Run a PowerShell script on the host as a background job. Prefer the other tools when one fits.",
            ToolRisk.Mutating,
            [
                ToolParam.Str("script", "The PowerShell script. It finds only modules that are installed for all users. For others it adds their folder to $env:PSModulePath."),
                ToolParam.Str("description", "One sentence: what the script does and why."),
                ToolParam.Bool("importAutomatedLab", "True to import the AutomatedLab module first."),
            ],
            async (a, _, ct) =>
            {
                var jobId = await host.StartJobAsync("RunScript", new Dictionary<string, object?>
                {
                    ["script"] = a.GetString("script"),
                    ["description"] = a.GetString("description"),
                    ["importAutomatedLab"] = a.GetBool("importAutomatedLab"),
                }, ct);
                return ToolResult.JobStarted(jobId, "RunScript");
            })
        {
            Area = CapabilityArea.HostScripts,
            Describe = RunPowerShellApproval,
            FreeTextParams = ["script", "description"],
        });
    }

    internal static ApprovalContent RunPowerShellApproval(ToolArgs a) => new(
        Summary: a.GetString("description"),
        Fields: [new("Import AutomatedLab", a.GetBool("importAutomatedLab") ? "yes" : "no")],
        Code: a.GetString("script"),
        CodeLanguage: "powershell",
        CodeLabel: "Script that will run as Administrator on this host");

    internal static (string Command, Dictionary<string, object?> Parameters) LabActionJob(ToolArgs a, string labName)
    {
        var p = new Dictionary<string, object?> { ["labName"] = labName };
        switch (a.GetString("action").ToLowerInvariant())
        {
            case "start": return ("StartLab", p);
            case "stop": return ("StopLab", p);
            case "checkpoint":
                p["checkpointName"] = a.GetString("checkpointName");
                return ("CheckpointLab", p);
            case "restore_checkpoint":
                p["checkpointName"] = a.GetString("checkpointName");
                return ("RestoreLabCheckpoint", p);
            case "export":
                p["destinationPath"] = a.GetString("destinationPath");
                return ("ExportLab", p);
            default:
                throw new ArgumentException($"Unknown lab action '{a.GetString("action")}'.");
        }
    }

    // ---- Builder, cleanup and guests ----------------------------------------------

    public static void AddProposeLab(ToolRegistry r, ILabDraftSink drafts) =>
        r.Register(new AgentTool("propose_lab",
            "Open the lab builder pre-filled with a draft lab. Nothing is deployed until the user deploys it.",
            ToolRisk.Mutating,
            [ToolParam.Str("draft", "The lab draft as JSON.")],
            async (a, _, ct) =>
            {
                try
                {
                    return ToolResult.Ok(new { result = await drafts.OpenDraftAsync(a.GetString("draft"), ct) });
                }
                catch (FormatException ex)
                {
                    return ToolResult.Error("Invalid draft: " + ex.Message);
                }
            })
        {
            Area = CapabilityArea.Labs,
            Describe = a => new ApprovalContent(
                Code: a.GetString("draft"), CodeLanguage: "json", CodeLabel: "Lab draft that will open in the builder"),
            FreeTextParams = ["draft"],
        });

    private static IReadOnlyList<string> SplitIds(string text) =>
        text.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static void AddCleanup(ToolRegistry r, ICleanupService cleanup)
    {
        r.Register(new AgentTool("cleanup_plan",
            "Dry-run scan for stale lab folders, orphan VMs and disks, unused switches. Changes nothing; returns findings with ids.",
            ToolRisk.ReadOnly, [],
            async (_, _, ct) => new ToolResult(await cleanup.PlanAsync(ct))) { Area = CapabilityArea.Cleanup });

        r.Register(new AgentTool("cleanup_apply",
            "Apply chosen findings from the latest cleanup_plan. Deletes what they list.",
            ToolRisk.Destructive,
            [ToolParam.Str("findingIds", "Comma-separated finding ids from cleanup_plan.")],
            async (a, _, ct) => ToolResult.Ok(new { result = await cleanup.ApplyAsync(SplitIds(a.GetString("findingIds")), ct) }))
        {
            Area = CapabilityArea.Cleanup,
            PreCheck = (a, _) =>
            {
                var ids = SplitIds(a.GetString("findingIds"));
                return Task.FromResult(ids.Count == 0 ? "findingIds is empty. Use cleanup_plan first." : cleanup.Validate(ids));
            },
            Describe = a => new ApprovalContent(
                Summary: "Exactly what will be touched (the dry run).",
                Code: cleanup.DescribeApply(SplitIds(a.GetString("findingIds"))),
                CodeLanguage: "text",
                CodeLabel: "Cleanup dry run"),
            ConfirmTarget = a => $"delete {SplitIds(a.GetString("findingIds")).Count}",
            FreeTextParams = ["findingIds"],
        });
    }

    public static void AddGuestRun(ToolRegistry r, IGuestRunner guest) =>
        r.Register(new AgentTool("guest_run",
            "Run a PowerShell script inside a VM through PowerShell Direct.",
            ToolRisk.Mutating,
            [ToolParam.Str("vmName", "VM name."), ToolParam.Str("script", "The PowerShell script.")],
            async (a, _, ct) => ToolResult.Ok(new { output = await guest.RunAsync(a.GetString("vmName"), a.GetString("script"), ct) }))
        {
            Area = CapabilityArea.Guests,
            Describe = a => new ApprovalContent(
                Fields: [new("VM", a.GetString("vmName"))],
                Code: a.GetString("script"),
                CodeLanguage: "powershell",
                CodeLabel: "Script that will run inside the VM"),
            FreeTextParams = ["script"],
        });

    public static void AddGuestEnableSsh(ToolRegistry r, IGuestSshEnabler ssh) =>
        r.Register(new AgentTool("guest_enable_ssh",
            "Enable OpenSSH inside one or more running VMs (installs the Lab Manager key).",
            ToolRisk.Mutating,
            [ToolParam.Str("vmNames", "Comma-separated VM names.")],
            async (a, _, ct) => ToolResult.Ok(new { result = await ssh.EnableAsync(SplitIds(a.GetString("vmNames")), ct) }))
        {
            Area = CapabilityArea.Guests,
            PreCheck = (a, _) => Task.FromResult(SplitIds(a.GetString("vmNames")).Count == 0 ? "vmNames is empty." : null),
            Describe = a => new ApprovalContent(
                Fields: [new("VMs", string.Join(", ", SplitIds(a.GetString("vmNames"))))],
                Summary: "Installs and starts OpenSSH in each guest and adds the Lab Manager public key."),
        });

    // ---- Shaping ------------------------------------------------------------------

    private static LabOverview? FindLab(HostOverview o, string name) =>
        o.Labs.FirstOrDefault(l => string.Equals(l.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string StateOf(MachineOverview m) =>
        m.IsDeployed ? m.State.ToString() : m.IsMissing ? "NotDeployed" : "Unknown";

    private static object MachineBrief(MachineOverview m) => new
    {
        m.Name,
        lab = m.LabName.Length > 0 ? m.LabName : null,
        platform = m.Platform.ToString(),
        state = StateOf(m),
        roles = m.RoleNames.Count > 0 ? m.RoleNames : null,
        ip = m.DisplayIpAddress,
        os = m.Definition?.OperatingSystem?.OperatingSystemName ?? m.Host?.GuestOperatingSystem,
    };

    // Credentials (installation password, product key) are deliberately never included.
    private static object MachineDetail(MachineOverview m) => new
    {
        m.Name,
        lab = m.LabName.Length > 0 ? m.LabName : null,
        platform = m.Platform.ToString(),
        state = StateOf(m),
        labManaged = m.IsLabManaged,
        sharedWithLabs = m.SharedWithLabs.Count > 0 ? m.SharedWithLabs : null,
        roles = m.RoleNames,
        os = m.Definition?.OperatingSystem?.OperatingSystemName ?? m.Host?.GuestOperatingSystem,
        processors = m.Host?.ProcessorCount ?? m.Definition?.ProcessorCount,
        memoryMb = (m.Host?.MemoryStartupBytes ?? m.Definition?.MemoryBytes) / (1024 * 1024),
        generation = m.Host?.Generation ?? m.Definition?.VmGeneration,
        uptime = m.Host is { IsRunning: true } h ? h.Uptime.ToString(@"d\.hh\:mm") : null,
        ip = m.DisplayIpAddress,
        addressDrift = m.HasAddressDrift ? true : (bool?)null,
        adapters = m.Host?.NetworkAdapters.Select(n => new { n.Name, n.SwitchName, n.MacAddress }),
        plannedAdapters = m.Definition?.NetworkAdapters.Select(n => new
        {
            n.SwitchName, ip = n.Ipv4AddressWithPrefix, n.UseDhcp, vlan = n.AccessVlanId == 0 ? (int?)null : n.AccessVlanId,
        }),
    };
}
