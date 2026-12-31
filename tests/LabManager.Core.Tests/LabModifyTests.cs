using LabManager.Core.Builder;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

/// <summary>
/// Modify-lab logic: the draft built from a definition, the change plan, the modify-mode
/// validation and the add script. Everything runs on in-memory labs; no host is touched.
/// </summary>
public class LabModifyTests
{
    private const string Os = "Windows Server 2019 Datacenter (Desktop Experience)";
    private const long Mb = 1024L * 1024;

    private static readonly HostCapacity Roomy = new()
    {
        TotalMemoryBytes = 192L << 30,
        AvailableMemoryBytes = 100L << 30,
        LogicalProcessors = 32,
        FreeBytesByVolume = new Dictionary<string, long> { ["C:"] = 500L << 30 },
        DefaultVmPath = "C:\\VMs",
        ExistingVmNames = ["DC01", "SRV01", "CL01"],
        ExistingLabNames = ["demo"],
        ExistingSwitchNames = ["demo-net"],
    };

    private static LabNetworkAdapter Nic(string ip) => new()
    {
        SwitchName = "demo-net",
        Ipv4Address = ip,
        Ipv4PrefixLength = 24,
    };

    private static MachineOverview Machine(
        string name, string domain, string[] roles, string ip, VmState? state, int cpu = 2, int memoryMb = 2048,
        IReadOnlyList<string>? shared = null, bool collision = false) =>
        new()
        {
            LabName = "demo",
            SharedWithLabs = shared ?? [],
            HostNameCollision = collision,
            Definition = new LabMachine
            {
                Name = name,
                DomainName = domain,
                IsDomainJoined = domain.Length > 0,
                ProcessorCount = cpu,
                MemoryBytes = memoryMb * Mb,
                OperatingSystem = new OperatingSystemInfo { OperatingSystemName = Os },
                Roles = roles.Select(r => new MachineRole { Name = r }).ToList(),
                NetworkAdapters = [Nic(ip)],
                InstallationUserName = "labadmin",
            },
            Host = state is null ? null : new HostVirtualMachine
            {
                Id = "vm-" + name,
                Name = name,
                State = state.Value,
                ProcessorCount = cpu,
                MemoryStartupBytes = memoryMb * Mb,
                GuestIpAddresses = [ip],
            },
        };

    /// <summary>DC01 (root DC, off), SRV01 (member, running), CL01 (member, defined but not deployed).</summary>
    private static LabOverview Lab(bool duplicate = false, bool sharedSrv = false, bool collideSrv = false, params MachineOverview[] more)
    {
        var machines = new List<MachineOverview>
        {
            Machine("DC01", "corp.local", ["RootDC"], "192.168.90.4", VmState.Off),
            Machine("SRV01", "corp.local", [], "192.168.90.5", VmState.Running,
                shared: sharedSrv ? ["otherlab"] : null, collision: collideSrv),
            Machine("CL01", "corp.local", [], "192.168.90.6", null),
        };
        machines.AddRange(more);

        return new LabOverview
        {
            Definition = new Models.Lab
            {
                Name = "demo",
                DirectoryPath = "C:\\ProgramData\\AutomatedLab\\Labs\\demo",
                VmPath = "D:\\VMs",
                Networks =
                [
                    new VirtualNetworkDefinition { Name = "demo-net", SwitchType = "Internal", AddressSpace = "192.168.90.0/24" },
                ],
                Machines = machines.Select(m => m.Definition!).ToList(),
            },
            Machines = machines,
            Health = duplicate ? LabHealth.DuplicateOfAnotherLab : LabHealth.PartiallyDeployed,
            DuplicateOf = duplicate ? ["original"] : [],
        };
    }

    private static (LabDraft Baseline, LabDraft Draft, ModifyContext Context) Open(LabOverview? lab = null)
    {
        lab ??= Lab();
        return (LabDraftFromDefinition.Create(lab), LabDraftFromDefinition.Create(lab), ModifyContext.From(lab));
    }

    private static LabModifyPlan Plan(LabDraft baseline, LabDraft draft, ModifyContext context, HostCapacity? host = null) =>
        LabModifyPlanner.Plan(baseline, draft, host ?? Roomy, context);

    private static MachineDraft AddNew(LabDraft draft, string name, params string[] roles)
    {
        var m = draft.AddMachine(Os, roles.FirstOrDefault());
        m.Name = name;
        m.DomainName = "corp.local";
        foreach (var role in roles.Skip(1)) draft.AddRole(m, role);
        m.Nics.Clear();
        m.Nics.Add(new NicDraft { Network = "demo-net" });
        return m;
    }

    // ---- draft from definition ----

    [Fact]
    public void The_draft_marks_every_defined_machine_existing_and_keeps_live_sizing()
    {
        var lab = Lab();
        var draft = LabDraftFromDefinition.Create(lab);

        Assert.Equal("demo", draft.Name);
        Assert.Equal("labadmin", draft.AdminUser);
        Assert.Equal(["corp.local"], draft.Domains);
        Assert.All(draft.Machines, m => Assert.True(m.IsExisting));
        Assert.Equal(["CL01", "DC01", "SRV01"], draft.Machines.Select(m => m.Name).Order());

        var dc = draft.Machines.Single(m => m.Name == "DC01");
        Assert.True(dc.IsDeployed);
        Assert.Equal(VmState.Off, dc.HostState);
        Assert.Equal("DC01", dc.ExistingName);
        Assert.True(dc.HasRole("RootDC"));
        Assert.Equal(NicAddressing.Static, dc.Nics.Single().Addressing);
        Assert.Equal("192.168.90.4/24", dc.Nics.Single().Ipv4);

        Assert.False(draft.Machines.Single(m => m.Name == "CL01").IsDeployed);

        var net = Assert.Single(draft.Networks);
        Assert.True(net.IsExisting);
        Assert.Equal("192.168.90.0/24", net.AddressSpace);
        Assert.Equal(DraftSwitchType.Internal, net.SwitchType);
    }

    [Fact]
    public void Role_secrets_are_not_copied_into_the_draft()
    {
        var lab = Lab();
        var withSecret = new LabOverview
        {
            Definition = lab.Definition,
            Health = lab.Health,
            Machines = [lab.Machines[0] with
            {
                Definition = new LabMachine
                {
                    Name = "DC01",
                    Roles = [new MachineRole
                    {
                        Name = "SQLServer2019",
                        Properties = new Dictionary<string, string> { ["InstanceName"] = "X", ["SAPassword"] = "hunter2" },
                    }],
                },
            }],
        };

        var role = LabDraftFromDefinition.Create(withSecret).Machines.Single().Roles.Single();

        Assert.True(role.Properties.ContainsKey("InstanceName"));
        Assert.DoesNotContain(role.Properties.Keys, RoleDefaults.IsSecretProperty);
    }

    [Fact]
    public void Every_change_survives_when_more_becomes_known_about_the_lab()
    {
        var (before, draft, _) = Open();
        draft.RemoveMachines(draft.Machines.Where(m => m.Name == "CL01").ToList());
        draft.Machines.Single(m => m.Name == "DC01").MemoryMb = 8192;
        var sql = AddNew(draft, "SQL01", "SQLServer2022");
        var iso = draft.Media["SQLServer2022"] = new MediaFile("D:\\LabSources\\ISOs\\sql.iso", 1);

        var again = LabDraftFromDefinition.Refresh(Lab(), draft, before);

        Assert.Equal([("DC01", 8192), ("SRV01", 2048), ("SQL01", sql.MemoryMb)], again.Machines.Select(m => (m.Name, m.MemoryMb)));
        Assert.Same(sql, again.Machines[^1]);
        Assert.Equal(iso, again.Media["SQLServer2022"]);
    }

    [Fact]
    public void After_a_job_only_the_new_machines_stay_that_the_lab_still_lacks()
    {
        var (_, draft, _) = Open();
        draft.RemoveMachines(draft.Machines.Where(m => m.Name == "CL01").ToList());
        draft.Machines.Single(m => m.Name == "DC01").MemoryMb = 8192;
        AddNew(draft, "WEB01");
        AddNew(draft, "WEB02");

        // The job made one of them, and failed after that.
        var lab = Lab();
        var again = LabDraftFromDefinition.Refresh(
            lab with { Machines = [.. lab.Machines, Machine("WEB01", "corp.local", [], "192.168.90.7", VmState.Running)] }, draft);

        Assert.Equal([("DC01", true), ("SRV01", true), ("CL01", true), ("WEB01", true), ("WEB02", false)], again.Machines.Select(m => (m.Name, m.IsExisting)));
        Assert.Equal(2048, again.Machines[0].MemoryMb);
    }

    [Fact]
    public void An_unchanged_draft_has_nothing_to_do()
    {
        var (baseline, draft, context) = Open();

        var plan = Plan(baseline, draft, context);

        Assert.False(plan.HasChanges);
        Assert.False(plan.HasWork);
        Assert.False(plan.CanApply);
        Assert.False(plan.HasErrors, string.Join("; ", plan.Errors.Select(e => e.Message)));
    }

    // ---- add ----

    [Fact]
    public void A_new_machine_on_an_existing_network_is_planned_and_gets_an_unused_address()
    {
        var (baseline, draft, context) = Open();
        AddNew(draft, "SRV02");

        var plan = Plan(baseline, draft, context);

        Assert.False(plan.HasErrors, string.Join("; ", plan.Errors.Select(e => e.Message)));
        Assert.True(plan.CanApply);
        Assert.False(plan.NeedsTypedConfirmation);

        var added = Assert.Single(plan.Add);
        var nic = Assert.Single(added.Nics);
        Assert.Equal(NicAddressing.Static, nic.Addressing);

        // .4, .5 and .6 belong to the existing machines.
        Assert.Equal("192.168.90.7/24", nic.Ipv4);

        // The draft keeps what the user edited: the clone carries the explicit address.
        Assert.Equal(NicAddressing.Auto, draft.Machines.Single(m => m.Name == "SRV02").Nics.Single().Addressing);
    }

    /// <summary>A router can carry the tunnel of a hybrid link, and SQLServer2022 is set up together with SQLServer2019.</summary>
    [Fact]
    public void Machines_that_AutomatedLab_restarts_for_a_new_one_are_named()
    {
        var (baseline, draft, context) = Open(Lab(more:
        [
            Machine("RTR01", "corp.local", ["Routing"], "192.168.90.7", VmState.Running),
            Machine("RTR02", "corp.local", ["Routing"], "192.168.90.8", null),
            Machine("SQL01", "corp.local", ["SQLServer2019"], "192.168.90.9", VmState.Running),
        ]));
        AddNew(draft, "RTR03", "Routing");
        AddNew(draft, "SQL02", "SQLServer2022");
        AddNew(draft, "DC02", "DC");

        Assert.Equal(["RTR03: AutomatedLab also restarts RTR01", "SQL02: AutomatedLab also restarts SQL01"],
            Plan(baseline, draft, context).Issues.Where(i => i.Severity == IssueSeverity.Warning && i.Message.Contains("restarts")).Select(i => i.Message.Split(',')[0]));
    }

    [Fact]
    public void Addresses_in_use_on_the_host_are_never_handed_to_a_new_machine()
    {
        var (baseline, draft, context) = Open();
        context = context with { LiveAddresses = ["192.168.90.7", "192.168.90.8"] };
        AddNew(draft, "SRV02");
        AddNew(draft, "SRV03");

        var plan = Plan(baseline, draft, context);

        Assert.Equal(["192.168.90.9/24", "192.168.90.10/24"], plan.Add.Select(m => m.Nics.Single().Ipv4));
    }

    [Fact]
    public void A_full_network_is_an_error()
    {
        var (baseline, draft, context) = Open();
        draft.Networks[0].AddressSpace = "192.168.90.0/29";
        baseline.Networks[0].AddressSpace = "192.168.90.0/29";
        AddNew(draft, "SRV02");

        var plan = Plan(baseline, draft, context);

        Assert.Contains(plan.Errors, e => e.Message.Contains("no free address"));
    }

    [Fact]
    public void A_new_name_may_not_clash_with_a_vm_on_the_host()
    {
        var (baseline, draft, context) = Open();
        AddNew(draft, "CL01"); // also a name in the lab

        var plan = Plan(baseline, draft, context with { });

        Assert.Contains(plan.Errors, e => e.Message.Contains("CL01"));

        // A VM that is not in the lab but is on the host.
        var (b2, d2, c2) = Open();
        var host = Roomy with { ExistingVmNames = [.. Roomy.ExistingVmNames, "OTHERVM"] };
        AddNew(d2, "OTHERVM");

        Assert.Contains(Plan(b2, d2, c2, host).Errors, e => e.Message.Contains("already exists on this host"));
    }

    [Fact]
    public void A_new_machine_may_reuse_the_name_of_a_machine_the_same_change_removes()
    {
        var (baseline, draft, context) = Open();
        draft.Machines.RemoveAll(m => m.Name == "SRV01");
        AddNew(draft, "SRV01");

        var plan = Plan(baseline, draft, context);

        Assert.DoesNotContain(plan.Errors, e => e.Message.Contains("already exists on this host"));
        Assert.Equal("SRV01", Assert.Single(plan.Remove).Name);
        Assert.Equal("SRV01", Assert.Single(plan.Add).Name);
    }

    [Fact]
    public void A_new_machine_must_use_one_of_the_labs_networks_and_cannot_add_networks()
    {
        var (baseline, draft, context) = Open();
        draft.AddNetwork("extra", "10.1.0.0/24");

        Assert.Contains(Plan(baseline, draft, context).Errors, e => e.Message.Contains("cannot be added to an existing lab"));

        var (b2, d2, c2) = Open();
        var m = AddNew(d2, "SRV02");
        m.Nics[0].Network = "nowhere";

        Assert.Contains(Plan(b2, d2, c2).Errors, e => e.Message.Contains("does not exist"));
    }

    [Fact]
    public void The_add_script_defines_only_the_new_machines()
    {
        var (_, draft, _) = Open();
        var m = AddNew(draft, "SRV02");
        m.DiskGb = 40;

        var script = LabScriptGenerator.GenerateAdd([m], new LabDraft());

        Assert.Contains("Add-LabMachineDefinition @machine", script);
        Assert.Contains("Name            = 'SRV02'", script);
        Assert.Contains("Add-LabDiskDefinition", script);
        Assert.Contains("New-LabNetworkAdapterDefinition -VirtualSwitch 'demo-net'", script);

        foreach (var forbidden in new[]
                 { "New-LabDefinition", "Set-LabInstallationCredential", "Add-LabVirtualNetworkDefinition", "Add-LabDomainDefinition", "Password" })
            Assert.DoesNotContain(forbidden, script);
    }

    [Fact]
    public void The_add_script_quotes_hostile_names()
    {
        var m = new MachineDraft { Name = "a'b", Os = Os };

        var script = LabScriptGenerator.GenerateAdd([m], new LabDraft());

        Assert.Contains("'a''b'", script);
    }

    // ---- remove ----

    [Fact]
    public void Removing_a_deployed_machine_needs_typed_confirmation_and_an_undeployed_one_does_not()
    {
        var (baseline, draft, context) = Open();
        draft.Machines.RemoveAll(m => m.Name == "SRV01");

        var plan = Plan(baseline, draft, context);

        Assert.False(plan.HasErrors, string.Join("; ", plan.Errors.Select(e => e.Message)));
        Assert.Equal(new PlannedRemoval("SRV01", true), Assert.Single(plan.Remove));
        Assert.True(plan.NeedsTypedConfirmation);

        var (b2, d2, c2) = Open();
        d2.Machines.RemoveAll(m => m.Name == "CL01");
        var plan2 = Plan(b2, d2, c2);

        Assert.Equal(new PlannedRemoval("CL01", false), Assert.Single(plan2.Remove));
        Assert.False(plan2.NeedsTypedConfirmation);
        Assert.True(plan2.CanApply);
    }

    [Fact]
    public void Removing_the_only_root_dc_while_members_remain_is_an_error()
    {
        var (baseline, draft, context) = Open();
        draft.Machines.RemoveAll(m => m.Name == "DC01");

        var plan = Plan(baseline, draft, context);

        var error = Assert.Single(plan.Errors, e => e.Message.Contains("no domain controller"));
        Assert.Contains("DC01", error.Message);
        Assert.Contains("corp.local", error.Message);
        Assert.Contains("SRV01", error.Message);
        Assert.False(plan.CanApply);
    }

    [Fact]
    public void Removing_the_dc_together_with_every_member_is_allowed()
    {
        var (baseline, draft, context) = Open();
        draft.Machines.RemoveAll(m => m.Name is "DC01" or "SRV01");
        // CL01 stays as the lab's only machine and is a member too: it must go as well.
        Assert.Contains(Plan(baseline, draft, context).Errors, e => e.Message.Contains("CL01"));

        draft.Machines.RemoveAll(m => m.Name == "CL01");
        var plan = Plan(baseline, draft, context);

        Assert.DoesNotContain(plan.Errors, e => e.Message.Contains("no domain controller"));
        // Nothing left in the lab at all is its own error.
        Assert.Contains(plan.Errors, e => e.Message.Contains("no machines"));
    }

    [Fact]
    public void Replacing_the_root_dc_in_the_same_change_does_not_leave_the_domain_without_one()
    {
        var (baseline, draft, context) = Open();
        draft.Machines.RemoveAll(m => m.Name == "DC01");
        AddNew(draft, "DC02", "RootDC");

        var plan = Plan(baseline, draft, context);

        Assert.DoesNotContain(plan.Errors, e => e.Message.Contains("no domain controller"));
    }

    [Fact]
    public void A_copy_of_another_lab_cannot_be_modified()
    {
        var lab = Lab(duplicate: true);
        var (baseline, draft, context) = Open(lab);
        AddNew(draft, "SRV02");

        var plan = Plan(baseline, draft, context);

        Assert.Contains(plan.Errors, e => e.Message.Contains("copy of original"));
        Assert.False(plan.CanApply);
    }

    [Fact]
    public void A_machine_shared_with_another_lab_cannot_be_removed_but_can_be_resized_with_a_warning()
    {
        var (baseline, draft, context) = Open(Lab(sharedSrv: true));
        draft.Machines.RemoveAll(m => m.Name == "SRV01");

        Assert.Contains(Plan(baseline, draft, context).Errors, e => e.Message.Contains("also defined by another lab"));

        var (b2, d2, c2) = Open(Lab(sharedSrv: true));
        d2.Machines.Single(m => m.Name == "SRV01").Processors = 4;
        var plan = Plan(b2, d2, c2);

        Assert.DoesNotContain(plan.Errors, e => e.Message.Contains("also defined"));
        Assert.Contains(plan.Warnings, w => w.Message.Contains("also defined by another lab"));
    }

    [Fact]
    public void A_machine_whose_name_two_vms_share_cannot_be_removed()
    {
        var (baseline, draft, context) = Open(Lab(collideSrv: true));
        draft.Machines.RemoveAll(m => m.Name == "SRV01");

        Assert.Contains(Plan(baseline, draft, context).Errors, e => e.Message.Contains("More than one VM"));
    }

    // ---- resize ----

    [Fact]
    public void A_resize_is_applied_now_for_an_off_vm_pending_for_a_running_one_and_definition_only_when_not_deployed()
    {
        var (baseline, draft, context) = Open();
        foreach (var m in draft.Machines)
        {
            m.Processors = 4;
            m.MemoryMb = 4096;
        }

        var plan = Plan(baseline, draft, context);

        Assert.False(plan.HasErrors, string.Join("; ", plan.Errors.Select(e => e.Message)));
        Assert.Equal(ResizeDisposition.ApplyNow, plan.Resize.Single(r => r.Name == "DC01").Disposition);
        Assert.Equal(ResizeDisposition.PendingUntilOff, plan.Resize.Single(r => r.Name == "SRV01").Disposition);
        Assert.Equal(ResizeDisposition.DefinitionOnly, plan.Resize.Single(r => r.Name == "CL01").Disposition);

        Assert.Equal(["CL01", "DC01"], plan.RunnableResize.Select(r => r.Name).Order());
        Assert.Contains("pending", plan.Resize.Single(r => r.Name == "SRV01").Describe());
    }

    [Fact]
    public void A_plan_with_only_a_pending_resize_has_no_work()
    {
        var (baseline, draft, context) = Open();
        draft.Machines.Single(m => m.Name == "SRV01").MemoryMb = 4096;

        var plan = Plan(baseline, draft, context);

        Assert.True(plan.HasChanges);
        Assert.False(plan.HasWork);
        Assert.False(plan.CanApply);
    }

    [Fact]
    public void A_resize_beyond_the_hosts_free_memory_is_an_error()
    {
        var (baseline, draft, context) = Open();
        draft.Machines.Single(m => m.Name == "DC01").MemoryMb = 120 * 1024;
        var host = Roomy with { AvailableMemoryBytes = 8L << 30 };

        Assert.Contains(Plan(baseline, draft, context, host).Errors, e => e.Message.Contains("free on the host"));
    }

    // ---- locks ----

    [Fact]
    public void The_locked_fields_of_an_existing_machine_cannot_change()
    {
        var (baseline, draft, context) = Open();
        var dc = draft.Machines.Single(m => m.ExistingName == "DC01");
        dc.Name = "DC99";
        dc.Os = "Windows Server 2022";
        dc.DomainName = "other.local";
        dc.Roles.Add(new RoleDraft { Name = "CaRoot" });
        dc.Nics.Clear();

        var messages = Plan(baseline, draft, context).Errors.Select(e => e.Message).ToList();

        Assert.Contains(messages, m => m.Contains("cannot be renamed"));
        Assert.Contains(messages, m => m.Contains("operating system"));
        Assert.Contains(messages, m => m.Contains("domain of an existing machine"));
        Assert.Contains(messages, m => m.Contains("roles of an existing machine"));
        Assert.Contains(messages, m => m.Contains("network connections"));
    }

    [Fact]
    public void Changing_the_labs_domains_or_removing_a_network_is_refused()
    {
        var (baseline, draft, context) = Open();
        draft.Domains.Add("new.local");
        draft.Networks.Clear();

        var messages = Plan(baseline, draft, context).Errors.Select(e => e.Message).ToList();

        Assert.Contains(messages, m => m.Contains("domains cannot be changed"));
        Assert.Contains(messages, m => m.Contains("belongs to the lab"));
    }

    [Fact]
    public void Modify_mode_needs_no_password_and_does_not_flag_the_labs_own_name_or_switch()
    {
        var (_, draft, _) = Open();

        var result = LabDraftValidator.ValidateModification(draft, Roomy, new ModifyOptions());

        Assert.True(result.CanDeploy, string.Join("; ", result.Errors.Select(e => e.Message)));
    }

    [Fact]
    public void The_plan_describes_every_change()
    {
        var (baseline, draft, context) = Open();
        AddNew(draft, "SRV02");
        draft.Machines.RemoveAll(m => m.Name == "CL01");
        draft.Machines.Single(m => m.Name == "DC01").Processors = 4;

        var lines = LabModifyPlanner.Describe(Plan(baseline, draft, context));

        Assert.Contains(lines, l => l.StartsWith("Add SRV02"));
        Assert.Contains(lines, l => l.StartsWith("Remove CL01"));
        Assert.Contains(lines, l => l.StartsWith("Resize DC01"));
    }

    // ---- store reader ----

    [Fact]
    public void The_lab_store_reader_reads_a_networks_address_space()
    {
        var store = Path.Combine(Path.GetTempPath(), "labman-addrspace-" + Guid.NewGuid().ToString("N"));
        var labDir = Path.Combine(store, "tmp");
        Directory.CreateDirectory(labDir);

        try
        {
            File.WriteAllText(Path.Combine(labDir, "Lab.xml"), """
                <Lab><Name>tmp</Name><VirtualNetworks>
                <VirtualNetwork Name="tmp" SwitchType="Internal" HostType="HyperV">
                  <Subnets />
                  <AddressSpace SerializationNetworkAddress="174324480" SerializationAddressFamily="InterNetwork" SerializationCidr="24">
                    <IpAddress AddressAsString="10.10.251.0" />
                  </AddressSpace>
                </VirtualNetwork></VirtualNetworks></Lab>
                """);

            var lab = new LabStoreReader(store).ReadAllLabs().Single();

            Assert.Equal("10.10.251.0/24", Assert.Single(lab.Networks).AddressSpace);
        }
        finally
        {
            Directory.Delete(store, recursive: true);
        }
    }

    // ---- graph ----

    private static HostOverview Overview(params LabOverview[] labs) => new()
    {
        Labs = labs,
        Switches = [new HostVirtualSwitch { Id = "s1", Name = "demo-net", SwitchType = SwitchType.Internal },
                    new HostVirtualSwitch { Id = "s2", Name = "unrelated", SwitchType = SwitchType.Private }],
    };

    [Fact]
    public void The_lab_graph_holds_only_that_labs_machines_and_the_switches_they_use()
    {
        var other = new LabOverview
        {
            Definition = new Models.Lab { Name = "other", DirectoryPath = "x" },
            Machines = [Machine("OTHER1", "", [], "10.0.0.2", VmState.Running) with { LabName = "other" }],
        };

        var graph = LabGraphBuilder.BuildForLab(Overview(Lab(), other), "demo");

        Assert.Equal(["lab:demo"], graph.Nodes.Where(n => n.Kind == GraphNodeKind.Lab).Select(n => n.Id));
        Assert.Equal(["CL01", "DC01", "SRV01"], graph.Nodes.Where(n => n.Kind == GraphNodeKind.Machine).Select(n => n.Label).Order());
        Assert.Equal(["demo-net"], graph.Nodes.Where(n => n.Kind == GraphNodeKind.Switch).Select(n => n.Label));
    }

    [Fact]
    public void The_lab_graph_links_machines_to_their_switch_and_the_dc_to_its_domain_members()
    {
        var graph = LabGraphBuilder.BuildForLab(Overview(Lab()), "demo");

        var switchLinks = graph.Edges.Where(e => e.Kind == GraphEdgeKind.Link && e.ToId.StartsWith("switch:")).ToList();
        Assert.Equal(3, switchLinks.Count);

        var domain = graph.Edges.Where(e => e.Kind == GraphEdgeKind.DomainMember).ToList();
        Assert.Equal(2, domain.Count);
        Assert.All(domain, e =>
        {
            Assert.EndsWith("DC01", e.FromId.Replace("machine:vm-", "").Replace("machine:defined:", ""));
            Assert.Equal("corp.local", e.Label);
        });

        var dc = graph.Nodes.Single(n => n.Label == "DC01");
        Assert.True(dc.IsDomainController);
        Assert.Equal("corp.local", dc.Domain);
        Assert.Contains("RootDC", dc.Roles);
    }

    [Fact]
    public void A_child_domain_controller_hangs_under_its_parent_domains_controller()
    {
        var lab = Lab();
        var child = Machine("DC10", "child.corp.local", ["FirstChildDC"], "192.168.90.20", VmState.Running);
        var withChild = new LabOverview
        {
            Definition = lab.Definition,
            Health = lab.Health,
            Machines = [.. lab.Machines, child],
        };

        var graph = LabGraphBuilder.BuildForLab(Overview(withChild), "demo");

        var parent = Assert.Single(graph.Edges, e => e.Kind == GraphEdgeKind.DomainParent);
        Assert.EndsWith("DC01", parent.FromId);
        Assert.EndsWith("DC10", parent.ToId);
    }

    [Fact]
    public void The_overview_graph_has_no_domain_edges_and_domain_edges_are_not_nets()
    {
        var overview = Overview(Lab());

        Assert.DoesNotContain(LabGraphBuilder.Build(overview).Edges, e => e.Kind != GraphEdgeKind.Link);

        var scoped = LabGraphBuilder.BuildForLab(overview, "demo");
        var data = MorphoGraphAdapter.Build(scoped);

        // One net per structural edge only; the domain edges travel as relations.
        Assert.Equal(scoped.Edges.Count(e => e.Kind == GraphEdgeKind.Link), data.NetDriverCell.Length);
        Assert.Equal(2, data.Relations.Count(r => r.Kind == "domain"));
        Assert.All(data.Relations, r =>
        {
            Assert.InRange(r.From, 0, data.CellCount - 1);
            Assert.InRange(r.To, 0, data.CellCount - 1);
        });

        Assert.Contains(data.Nodes, n => n.Domain == "corp.local" && n.IsDomainController);
    }

    [Fact]
    public void An_unknown_lab_gives_an_empty_graph()
    {
        Assert.Empty(LabGraphBuilder.BuildForLab(Overview(Lab()), "nope").Nodes);
    }
}
