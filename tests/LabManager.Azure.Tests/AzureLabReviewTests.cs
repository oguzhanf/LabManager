using System.Text.RegularExpressions;
using System.Xml.Linq;
using LabManager.App.SampleData;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Labs;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Azure.Prices;
using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Azure.Tests;

/// <summary>What the user sees before AutomatedLab works on a lab, and what the job may do. Against the sample subscription.</summary>
public sealed partial class AzureLabReviewTests : IDisposable
{
    private const string Server = "Windows Server 2022 Datacenter (Desktop Experience)";

    /// <summary>15:00 in Berlin: far from the automatic shutdown of the sample lab at 02:00.</summary>
    private readonly FixedClock _clock = new() { Now = new(2026, 12, 29, 14, 0, 0, TimeSpan.Zero) };

    private readonly InMemoryArm _azure = SampleAzure.Create();
    private readonly FakeAzureSession _session;
    private readonly AzureLimits _limits;
    private readonly AzurePrices _prices = new(new SamplePrices());
    private readonly AzureLabReviews _reviews;
    private readonly AzureLabPlans _plans;
    private readonly TestLabStore _store = new();

    public AzureLabReviewTests()
    {
        _session = new FakeAzureSession(_azure);
        _limits = new AzureLimits(_session);
        _reviews = new AzureLabReviews(_session, _limits, _prices, _store.Reader, () => Task.FromResult(SampleAzure.HostId), _clock);
        _plans = new AzureLabPlans(_session, _limits, _prices, new AzureMachinePlans(_session, _limits, _prices), _store.Reader);
    }

    public void Dispose() => _store.Dispose();

    private sealed class FixedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string Id(string type, string name) => InMemoryArm.Id("azlab1", type, name);

    private Lab Definition => _store.Definition;

    private async Task<LabOverview> LabAsync() => LabInventoryBuilder.Build([Definition], [],
        azure: (await AzureReader.ReadAsync(new ArmApi(_session.GetArmClient()), _session.Current)).ToMachineView()).Labs.Single();

    /// <summary>The sample lab as somebody would have made it with AutomatedLab alone.</summary>
    private void MadeElsewhere()
    {
        _store.ForgetId();
        _azure.AddGroup("azlab1", SampleAzure.Region, (AzureTags.AutomatedLab, "azlab1"));
    }

    /// <summary>A new lab: a domain controller, a database server from an image, and a client.</summary>
    private static LabDraft NewLab(Action<LabDraft>? change = null)
    {
        var draft = new LabDraft
        {
            Name = "azlab2", AdminUser = "labadmin", Domains = ["contoso.com"],
            Azure = new AzureDraft
            {
                SubscriptionId = InMemoryArm.Subscription, SubscriptionName = "Contoso labs", Region = SampleAzure.Region, RegionTitle = "West Europe",
                AddressSpace = "10.30.0.0/16", AllowedAddresses = ["203.0.113.10"], ShutdownTimeZone = "Arabian Standard Time",
            },
        };
        draft.AddNetwork("servers");
        draft.AddNetwork("clients");
        Add(draft, "azlab2-DC1", Server, "Standard_D2s_v5", "servers", "RootDC");
        Add(draft, "azlab2-SQL1", Server, "Standard_E2s_v5", "servers", "SQLServer2022").DiskGb = 64;
        Add(draft, "azlab2-CL1", "Windows 11 Enterprise", "Standard_D2s_v5", "clients");
        change?.Invoke(draft);
        return draft;
    }

    private static MachineDraft Add(LabDraft draft, string name, string os, string size, string subnet, params string[] roles)
    {
        var machine = new MachineDraft
        {
            Name = name, Os = os, AzureSize = size, DomainName = "contoso.com",
            Nics = [new NicDraft { Network = subnet }], Roles = [.. roles.Select(r => new RoleDraft { Name = r })],
        };
        draft.Machines.Add(machine);
        return machine;
    }

    private static string[] Expected(AzureLabJob job) => [.. ((IReadOnlyList<string>)job.Parameters["expected"]!)];

    /// <summary>The sample subscription answers this for a list of resources that is not what the test needs.</summary>
    private void Forbid(string action) => _azure.Answer("/providers/Microsoft.Authorization/permissions$",
        $$"""{"value":[{"actions":["*"],"notActions":["{{action}}"]}]}""");

    // ---- Deploying ----

    [Fact]
    public async Task ANewLab_ShowsEveryResourceWithItsCost_AndTheJobMayCreateExactlyThose()
    {
        var job = await _reviews.DeployAsync(NewLab());

        Assert.Equal("DeployAzureLab", job.Command);
        Assert.Empty(job.Review.Blockers);
        Assert.Equal(
        [
            "Create the resource group 'azlab2'", "Write the definition of the lab", "Create the network security group 'nsg'", "Create the virtual network 'azlab2'",
            "Create the public IP address 'lbip0'", "Create the load balancer 'lb0'",
            "Create the virtual machine 'azlab2-DC1'", "Create the virtual machine 'azlab2-SQL1'", "Create the disk 'azlab2-SQL1-D1'", "Create the virtual machine 'azlab2-CL1'",
            "Use the storage account 'automatedlabsourcesabcde' for LabSources", "Install the roles of the machines",
        ], job.Review.Steps.Select(s => s.Title));

        var expected = Expected(job);
        Assert.Equal(4 + 3 * 6 + 1, expected.Length); // the shared parts, then machine, adapter and four port rules for each, and one disk
        Assert.All(["microsoft.compute/virtualmachines/azlab2-dc1", "microsoft.network/networkinterfaces/azlab2-dc1nic0", "microsoft.compute/disks/azlab2-sql1-d1",
            "microsoft.network/loadbalancers/inboundnatrules/lb0/azlab2-dc1rdpin"], key => Assert.Contains(key, expected));

        // Machines, system disks and the data disk, the address and the load balancer. All of them have a price.
        Assert.Equal(3 * 2 + 1 + 2, job.Review.Cost!.Lines.Count);
        Assert.True(job.Review.Cost.IsComplete);
        Assert.Contains(job.Review.Steps[2].Changes, c => c is { Name: "Let in", After: "203.0.113.10" });
        PlanGuard.EnsureCanApply(job.Review, new PlanApproval(job.Review.Id), new FixedAccess());
        Assert.Equal([CapabilityArea.Azure, CapabilityArea.Labs], job.Review.Areas);
    }

    [Fact]
    public async Task ImagesAndSizes_AreTheOnesTheJobUses()
    {
        var job = await _reviews.DeployAsync(NewLab());

        var machines = System.Text.Json.JsonSerializer.SerializeToElement(job.Parameters["machines"]).EnumerateArray().ToList();
        string Of(int machine, string name) => machines[machine].GetProperty(name).GetString()!;

        Assert.Equal("sql2022-ws2022 sqldev-gen2", $"{Of(1, "offer")} {Of(1, "sku")}");
        Assert.Equal("win11-24h2-ent", Of(2, "sku")); // the region does not have the newest one
        Assert.Equal("20348.2700.240911 V2", $"{Of(0, "version")} {Of(0, "generation")}"); // by number, not by text
        Assert.Contains("Standard_D2s_v5: 2 vCPUs, 8 GB", job.Review.Steps.Single(s => s.Resource.Name == "azlab2-DC1").Changes[0].After);
        Assert.Contains("10.30.0.4 in the subnet 'servers'", job.Review.Steps.Single(s => s.Resource.Name == "azlab2-DC1").Changes.Single(c => c.Name == "Network adapter").After);
    }

    [Fact]
    public async Task EveryParameterTheJobReads_ComesFromAReview()
    {
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "azure.ps1"));
        var lists = ParameterLists().Matches(script).SelectMany(m => QuotedName().Matches(m.Groups[1].Value)).Select(m => m.Groups[1].Value);
        var read = SingleParameter().Matches(script).Select(m => m.Groups[1].Value).Concat(lists).ToHashSet();
        Assert.True(read.Count > 15, "The script reads its parameters in another way by now.");

        var lab = await LabAsync();
        var given = new[]
        {
            await _reviews.DeployAsync(NewLab()), await _reviews.FinishAsync(lab, ["Domains"], []), await _reviews.AddAsync(lab, Change(lab, d => AddTo(d, "azlab1-WEB2"))),
            await _reviews.RemoveAsync("azlab1"),
        }.SelectMany(j => j.Parameters.Keys).ToHashSet();

        Assert.Empty(read.Except(given).Except(["signIn", "installationPassword"])); // the app adds these two when the job starts
        Assert.Empty(given.Except(read).Except(["scope"]));
    }

    [GeneratedRegex(@"\$Parameters\['([A-Za-z]+)'\]")]
    private static partial Regex SingleParameter();

    [GeneratedRegex(@"foreach \(\$name in ((?:'[A-Za-z]+'(?:, )?)+)\) \{ (?:if \(-not \$Parameters|\$script:AzureJob)\[\$name\]")]
    private static partial Regex ParameterLists();

    [GeneratedRegex("'([A-Za-z]+)'")]
    private static partial Regex QuotedName();

    public static TheoryData<string, string> Blockers => new()
    {
        { "group", "already has a resource group named 'azlab2' that is not this lab's" },
        { "quota", "needs 20 of the quota \"Total Regional vCPUs\"" },
        { "size", "West Europe does not offer the size Standard_X1 (azlab2-DC1)" },
        { "permission", "Your account may not create virtual machines, run commands on virtual machines" },
        { "storage", "AutomatedLab cannot use the storage account 'automatedlabsourcesabcde'" },
        { "iso", "SharePoint2019 is installed from an ISO" },
        { "addresses", "does not say which addresses may reach its machines" },
        { "image", "West Europe does not offer an image for 'Windows Server 2022 Datacenter (Desktop Experience)'" },
        { "premium", "it does not take premium disks" },
        { "tpm", "it has no secure boot and no TPM" },
    };

    [Theory]
    [MemberData(nameof(Blockers))]
    public async Task WhatAzureWouldRefuse_IsSaidBeforeTheJob(string problem, string blocker)
    {
        var draft = NewLab();
        switch (problem)
        {
            case "group": _azure.AddGroup("azlab2", SampleAzure.Region, (AzureTags.AutomatedLab, "azlab2"), (AzureTags.Lab, "77777777-7777-7777-7777-777777777777")); break;
            case "quota": foreach (var i in Enumerable.Range(1, 7)) Add(draft, $"azlab2-E{i}", Server, i < 5 ? "Standard_E2s_v5" : "Standard_D2ds_v5", "servers"); break;
            case "size": draft.Machines[0].AzureSize = "Standard_X1"; break;
            case "permission": Forbid("Microsoft.Compute/virtualMachines/*"); break;
            case "storage":
                _azure.Add(InMemoryArm.Id("AutomatedLabSources", ArmTypes.StorageAccounts, "automatedlabsourcesabcde"), """{"location":"westeurope","properties":{"allowSharedKeyAccess":false}}""");
                break;
            case "iso": draft.Machines[0].Roles.Add(new RoleDraft { Name = "SharePoint2019" }); break;
            case "addresses": draft.Azure!.AllowedAddresses = []; break;
            case "image": _azure.Answer("/offers/WindowsServer/skus/2022-datacenter-g2/versions$", "[]"); break;
            case "premium": case "tpm":
                draft.Azure!.DiskType = "Premium_LRS";
                _azure.Answer("/Microsoft.Compute/skus$", """
                    {"value":[{"resourceType":"virtualMachines","name":"Standard_D2s_v5","family":"f","capabilities":[{"name":"HyperVGenerations","value":"V1,V2"},{"name":"TrustedLaunchDisabled","value":"True"}]},
                              {"resourceType":"virtualMachines","name":"Standard_E2s_v5","family":"f","capabilities":[{"name":"HyperVGenerations","value":"V1,V2"}]}]}
                    """);
                break;
        }

        var review = (await _reviews.DeployAsync(draft)).Review;

        Assert.Contains(review.Blockers, b => b.Contains(blocker));
        Assert.Throws<InvalidOperationException>(() => PlanGuard.EnsureCanApply(review, new PlanApproval(review.Id), new FixedAccess()));
    }

    [Fact]
    public async Task ASecondAttempt_UsesTheGroupOfTheFirst_AndOnlyCreatesWhatIsMissing()
    {
        var draft = NewLab();
        _azure.AddGroup("azlab2", SampleAzure.Region, (AzureTags.AutomatedLab, "azlab2"), (AzureTags.Lab, draft.Azure!.LabId.ToString()));
        var subnets = string.Join(',', draft.Networks.Select(n => $$$"""{"name":"{{{n.Name}}}","properties":{"addressPrefix":"{{{n.AddressSpace}}}"}}"""));
        _azure.Add(InMemoryArm.Id("azlab2", ArmTypes.VirtualNetworks, "azlab2"), $$$"""{"location":"westeurope","tags":{"AutomatedLab":"azlab2"},"properties":{"subnets":[{{{subnets}}}]}}""");
        _azure.Providers["Microsoft.DevTestLab"] = "NotRegistered";

        var job = await _reviews.DeployAsync(draft);

        Assert.Empty(job.Review.Blockers);
        Assert.Equal(ChangeAction.NoChange, job.Review.Steps[0].Action);
        Assert.Contains(job.Review.Steps, s => s.Title == "Turn on automatic shutdown in the subscription");
        Assert.DoesNotContain("microsoft.network/virtualnetworks/azlab2", Expected(job));
    }

    [Fact]
    public async Task AnotherSubscription_HasToBeChosenFirst()
    {
        var wrong = NewLab(d => d.Azure!.SubscriptionId = "66666666-6666-6666-6666-666666666666");

        Assert.Contains("Choose the other one on the Azure page first", (await Assert.ThrowsAsync<InvalidOperationException>(() => _reviews.DeployAsync(wrong))).Message);
    }

    [Fact]
    public async Task ARoleWithSettings_IsInstalledFromAnIso_WhichIsCopiedFirst()
    {
        var draft = NewLab(d => d.Machines[1].Roles[0].Properties["InstanceName"] = "LAB");
        draft.ChooseMedia([new(@"D:\LabSources\ISOs\sql_server_2022.iso", 1_500_000_000)]);

        var job = await _reviews.DeployAsync(draft);

        Assert.Empty(job.Review.Blockers);
        var copy = job.Review.Steps.Single(s => s.Resource.Kind == "File");
        Assert.Contains("1.4 GB", copy.Changes[0].After!.Replace(',', '.'));
        Assert.Single((IReadOnlyList<object>)job.Parameters["media"]!);
    }

    /// <summary>The assistant can fill in a draft. What the user agrees to has to be all that comes from it.</summary>
    [Fact]
    public async Task TheReview_ShowsEveryValueOfTheScript()
    {
        var draft = NewLab(d =>
        {
            d.Machines[1].Roles[0].Properties["InstanceName"] = "LAB";
            (d.Machines[2].Nics[0].Gateway, d.Machines[2].Nics[0].Dns) = ("10.30.9.9", "203.0.113.5");
        });
        draft.ChooseMedia([new(@"D:\LabSources\ISOs\sql_server_2022.iso", 1_500_000_000)]);

        var job = await _reviews.DeployAsync(draft);

        var shown = string.Join('\n', job.Review.Steps.SelectMany(s => s.Changes.SelectMany(c => new[] { c.Name, c.After }).Append(s.Title)).Append(job.Review.Title));
        bool Shows(string value) => shown.Contains(value.Split('/')[0], StringComparison.Ordinal);

        // The review has the names of the subscription and of the disk type, and the user has no use for the ID of the lab.
        Assert.Equal([draft.Azure!.LabId.ToString(), InMemoryArm.Subscription, "StandardSSD_LRS"],
            QuotedValue().Matches((string)job.Parameters["script"]!).Select(m => m.Groups[1].Value).Distinct().Where(v => !Shows(v) && !Shows(RoleDefaults.TitleOf(v))));
        Assert.All(["Contoso labs", "standard SSD", @"D:\LabSources\ISOs\sql_server_2022.iso", "(InstanceName = 'LAB')", ", gateway 10.30.9.9, DNS server 203.0.113.5"], text => Assert.True(Shows(text), text));
    }

    [GeneratedRegex("'((?:[^']|'')*)'")]
    private static partial Regex QuotedValue();

    // ---- Adding machines ----

    private static void AddTo(LabDraft draft, string name) => Add(draft, name, Server, "Standard_D2s_v5", "servers", "WebServer").DomainName = "";

    private static LabModifyPlan Change(LabOverview lab, Action<LabDraft> change)
    {
        var (baseline, draft) = (LabDraftFromDefinition.Create(lab), LabDraftFromDefinition.Create(lab));
        change(draft);
        return LabModifyPlanner.Plan(baseline, draft, new HostCapacity(), ModifyContext.From(lab));
    }

    [Fact]
    public async Task ANewMachine_IsAllThatChanges()
    {
        var lab = await LabAsync();

        var job = await _reviews.AddAsync(lab, Change(lab, d => AddTo(d, "azlab1-WEB2")));

        Assert.Empty(job.Review.Blockers);
        Assert.Equal(["Create the virtual machine 'azlab1-WEB2'", "Use the storage account 'automatedlabsourcesabcde' for LabSources", "Install the roles of the machines"],
            job.Review.Steps.Select(s => s.Title));
        Assert.All(Expected(job), key => Assert.Contains("azlab1-web2", key));
        Assert.Contains("Add-LabMachineDefinition", (string)job.Parameters["addScript"]!);
        Assert.Equal(SampleAzure.LabId, job.Parameters["labId"]);
        Assert.Equal(("0200", "W. Europe Standard Time"), (job.Parameters["shutdownTime"], job.Parameters["shutdownTimeZone"])); // like the other machines
        Assert.DoesNotContain(job.Review.Warnings, w => w.Contains("stopped automatically"));
    }

    [Fact]
    public async Task ANewMachine_NeedsItsSubnetTheWayTheLabDefinesIt()
    {
        var lab = await LabAsync();
        var change = Change(lab, d => AddTo(d, "azlab1-WEB2"));
        var subnet = $"{Id(ArmTypes.VirtualNetworks, "azlab1")}/subnets/servers";

        _azure.Add(subnet, """{"properties":{"addressPrefix":"10.20.9.0/24"}}""");
        Assert.Contains("has the range 10.20.9.0/24 by now, and 'azlab1-WEB2' gets", Assert.Single((await _reviews.AddAsync(lab, change)).Review.Blockers));

        _azure.Remove(subnet);
        Assert.Contains("has no subnet 'servers' for 'azlab1-WEB2'. Create it on the Azure networks page first, with the range 10.20.1.0/24.", Assert.Single((await _reviews.AddAsync(lab, change)).Review.Blockers));
    }

    [Theory]
    [InlineData(22, true)] // 22:59 in Berlin, three hours before the shutdown
    [InlineData(1, true)] // 01:59
    [InlineData(3, false)] // 03:59
    public async Task AShutdownDuringTheWork_IsAWarning(int utcHour, bool warns)
    {
        _clock.Now = new DateTimeOffset(2026, 12, 29, utcHour, 0, 0, TimeSpan.Zero).AddMinutes(-1);
        var lab = await LabAsync();

        var review = (await _reviews.AddAsync(lab, Change(lab, d => AddTo(d, "azlab1-WEB2")))).Review;

        Assert.Equal(warns, review.Warnings.Any(w => w.Contains("stopped automatically at 02:00")));
    }

    // ---- Finishing ----

    [Fact]
    public async Task FinishingALab_CreatesWhatIsMissing_WithTheDisksOfItsDefinition()
    {
        _store.Edit("Machines.xml", d => d.Descendants("Machine").First(m => (string?)m.Element("Name") == "azlab1-DC1")
            .Add(XElement.Parse("<Disks><Disk><Name>logs</Name><DiskSize>32</DiskSize></Disk></Disks>")));
        var lab = await LabAsync();
        _azure.Remove(Id(ArmTypes.VirtualMachines, "azlab1-DC1"));
        _azure.Remove(Id(ArmTypes.LoadBalancers, "lb0"));

        var job = await _reviews.FinishAsync(lab, ["Domains"], []);

        Assert.Empty(job.Review.Blockers);
        Assert.Contains("the machine that is missing", job.Review.Summary);
        Assert.Equal(["azlab1", "lb0", "azlab1-DC1", "logs", "automatedlabsourcesabcde", "azlab1"], job.Review.Steps.Select(s => s.Resource.Name));
        Assert.DoesNotContain("microsoft.network/networkinterfaces/azlab1-dc1nic0", Expected(job)); // the adapter is still there
        Assert.Equal(["Domains"], (IReadOnlyList<string>)job.Parameters["phases"]!);
    }

    [Fact]
    public async Task AMissingMachineWithoutASize_HasToGetOneFirst()
    {
        _store.Edit("Machines.xml", d => d.Descendants("Machine").First(m => (string?)m.Element("Name") == "azlab1-WEB1")
            .Element("AzureProperties")!.Elements("item").First(i => i.Element("key")!.Value == "RoleSize").Remove());
        _azure.Remove(Id(ArmTypes.VirtualMachines, "azlab1-WEB1"));
        var lab = await LabAsync();

        var blocker = Assert.Single((await _reviews.FinishAsync(lab, null, [])).Review.Blockers);

        Assert.Contains("which size 'azlab1-WEB1' gets. Choose Modify", blocker);
        Assert.StartsWith("Write the new size", Assert.Single((await _plans.ChangeAsync(lab, [], [("azlab1-WEB1", "Standard_B2ms")])).Steps).Title);
    }

    [Fact]
    public async Task ALabMadeElsewhere_CannotBeFinishedOrExtendedHere()
    {
        MadeElsewhere();
        var lab = await LabAsync();

        Assert.Contains("was not deployed by Lab Manager", Assert.Single((await _reviews.FinishAsync(lab, null, [])).Review.Blockers));
        Assert.Contains("was not deployed by Lab Manager", Assert.Single((await _reviews.AddAsync(lab, Change(lab, d => AddTo(d, "azlab1-WEB2")))).Review.Blockers));
    }

    // ---- Removing ----

    [Fact]
    public async Task RemovingALab_ListsEverythingInItsGroup_AndNeedsItsName()
    {
        var job = await _reviews.RemoveAsync("azlab1");

        // One machine is not in the definition. It carries the lab's tag, so it is the lab's all the same.
        Assert.Empty(job.Review.Blockers);
        Assert.Equal("azlab1", job.Review.ConfirmationName);
        Assert.Equal(["azlab1"], (IReadOnlyList<string>)job.Parameters["groups"]!);

        var all = _azure.Children(InMemoryArm.Group("azlab1")).Select(r => (string)r["id"]!).Order().ToList();
        Assert.Equal(all, ((IReadOnlyList<string>)job.Parameters["resources"]!).Order());

        // Each resource is in the review: as a step, or as a part of the machine it belongs to.
        var shown = job.Review.Steps.Select(s => s.Resource.Name).Concat(job.Review.Steps.SelectMany(s => s.Changes).Select(c => c.Before)).ToHashSet();
        Assert.All(all, id => Assert.Contains(ArmId.NameOf(id), shown));
        Assert.Equal(["Delete the resource group 'azlab1'", "Delete the definition of the lab"], job.Review.Steps.TakeLast(2).Select(s => s.Title));
        Assert.All(job.Review.Steps, s => Assert.True(s.IsDestructive));
        Assert.Contains(job.Review.Warnings, w => w.Contains("'hub' keeps a peering"));
    }

    public static TheoryData<string, string> RemovalBlockers => new()
    {
        { "stranger", "Nothing connects these resources in 'azlab1' to the lab: Storage account 'documents'" },
        { "disk", "Nothing connects these resources in 'azlab1' to the lab: Disk 'azlab1-DC1_OsDisk_old'" }, // a name proves nothing
        { "link", "A hybrid link uses the resource group 'azlab1': VPN gateway 'vpngw'" },
        { "gateway", "The virtual network 'azlab1' has a gateway" },
        { "lock", "The lock 'keep' in the resource group 'azlab1'" },
        { "id", "The group carries no ID of a lab" },
        { "other", "The group carries the ID of another lab" },
    };

    [Theory]
    [MemberData(nameof(RemovalBlockers))]
    public async Task WhatIsNotProvenToBeTheLabs_StopsTheRemoval(string what, string blocker)
    {
        switch (what)
        {
            case "stranger": _azure.Add(Id(ArmTypes.StorageAccounts, "documents"), """{"location":"westeurope"}"""); break;
            case "disk": _azure.Add(Id(ArmTypes.ManagedDisks, "azlab1-DC1_OsDisk_old"), """{"location":"westeurope","properties":{"diskSizeGB":127}}"""); break;
            case "link": _azure.Add(Id(ArmTypes.VpnGateways, "vpngw"), """{"location":"westeurope","tags":{"lab-manager-link":"lab1","AutomatedLab":"azlab1"}}"""); break;
            case "gateway":
                _azure.Add(Id(ArmTypes.Subnets.Replace("/subnets", ""), "azlab1") + "/subnets/GatewaySubnet",
                    $$$"""{"properties":{"addressPrefix":"10.20.255.0/27","ipConfigurations":[{"id":"{{{InMemoryArm.Id("rg-hub", ArmTypes.VpnGateways, "other")}}}/ipConfigurations/default"}]}}""");
                break;
            case "lock":
                _azure.Answer("/resourceGroups/azlab1/providers/Microsoft.Authorization/locks$",
                    $$$"""{"value":[{"id":"{{{InMemoryArm.Group("azlab1")}}}/providers/Microsoft.Authorization/locks/keep","name":"keep","properties":{"level":"CanNotDelete"}}]}""");
                break;
            case "id": _azure.AddGroup("azlab1", SampleAzure.Region, (AzureTags.AutomatedLab, "azlab1")); break;
            case "other": _azure.AddGroup("azlab1", SampleAzure.Region, (AzureTags.AutomatedLab, "azlab1"), (AzureTags.Lab, "77777777-7777-7777-7777-777777777777")); break;
        }

        Assert.Contains(blocker, Assert.Single((await _reviews.RemoveAsync("azlab1")).Review.Blockers));
    }

    [Fact]
    public async Task ALabMadeElsewhere_IsProvenByItsDefinition()
    {
        MadeElsewhere();

        // The third machine of the group is not in the definition.
        Assert.Contains("does not have these machines or networks: azlab1-CL1", Assert.Single((await _reviews.RemoveAsync("azlab1")).Review.Blockers));

        foreach (var part in _azure.Children(InMemoryArm.Group("azlab1")).Select(r => (string)r["id"]!).Where(id => id.Contains("azlab1-CL1"))) _azure.Remove(part);
        Assert.Empty((await _reviews.RemoveAsync("azlab1")).Review.Blockers);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(SampleAzure.LabId)] // whoever may set tags can copy it
    public async Task AnotherGroupWithTheNameOfTheLab_IsNeverDeletedWithIt(string? labId)
    {
        // AutomatedLab would delete both groups, because both carry the name.
        _azure.AddGroup("colleague", SampleAzure.Region, [(AzureTags.AutomatedLab, "azlab1"), .. labId is null ? [] : new[] { (AzureTags.Lab, labId) }]);
        _store.Edit("Lab.xml", d =>
        {
            var other = d.Descendants("AzureRmResourceGroup").Last();
            other.SetElementValue("ResourceGroupName", "colleague");
            other.Element("Tags")!.Add(XElement.Parse("<item><key><string>AutomatedLab</string></key><value><string>azlab1</string></value></item>"));
        });
        Assert.Equal(["azlab1", "colleague"], Definition.Azure!.ResourceGroups.Where(g => g.LabTag == "azlab1").Select(g => g.Name));

        var job = await _reviews.RemoveAsync("azlab1");

        Assert.Empty(job.Review.Blockers);
        Assert.Equal(["azlab1"], (IReadOnlyList<string>)job.Parameters["groups"]!);
        Assert.DoesNotContain(job.Review.Steps, s => s.Resource.Name == "colleague");
        Assert.Contains(job.Review.Warnings, w => w.Contains("The resource group 'colleague' also has the tag of a lab named 'azlab1'. It stays"));
    }

    [Fact]
    public async Task ADefinitionThatOthersCanChange_DecidesNothing()
    {
        var store = new LabStoreReader(_store.Root, _ => TrustedOpen.Untrusted("can be changed by everyone"));
        var reviews = new AzureLabReviews(_session, _limits, _prices, store, () => Task.FromResult(SampleAzure.HostId), _clock);
        var plans = new AzureLabPlans(_session, _limits, _prices, new AzureMachinePlans(_session, _limits, _prices), store);
        var lab = await LabAsync();

        foreach (var decide in new Func<Task>[] { () => reviews.RemoveAsync("azlab1"), () => plans.ChangeAsync(lab, ["azlab1-WEB1"], []) })
            Assert.Contains("is not used, because somebody besides administrators can change it", (await Assert.ThrowsAsync<InvalidOperationException>(decide)).Message);
    }

    // ---- Deleting and resizing machines of a lab ----

    private async Task<PlanResult> ApplyAsync(ChangePlan plan)
    {
        var executor = new AzureLabPlanExecutor(new ArmPlanExecutor(_session, client => new ArmApi(client, (_, _) => Task.CompletedTask)), new LabDefinitionEditor(_store.Root, path => File.Exists(path) ? new TrustedOpen(File.OpenRead(path)) : TrustedOpen.Missing));
        return await new PlanRunner(new FixedAccess()).RunAsync(plan, new PlanApproval(plan.Id, plan.ConfirmationName), executor);
    }

    [Fact]
    public async Task AMachineLeavesAzureAndTheDefinition_AndAnotherGetsItsNewSizeInBoth()
    {
        var plan = await _plans.ChangeAsync(await LabAsync(), ["azlab1-WEB1"], [("azlab1-DC1", "Standard_D4s_v5")]);

        Assert.Equal("Delete 'azlab1-WEB1' and change the size of 'azlab1-DC1' in 'azlab1'", plan.Title);
        Assert.Equal("azlab1-WEB1", plan.ConfirmationName);
        Assert.Empty(plan.Blockers);
        Assert.Equal(["definition:azlab1-web1", "definition:azlab1-dc1"], plan.Steps.TakeLast(2).Select(s => s.Id));

        var result = await ApplyAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(_azure.Get(Id(ArmTypes.VirtualMachines, "azlab1-WEB1")));
        Assert.Null(_azure.Get(Id(ArmTypes.LoadBalancers, "lb0") + "/inboundNatRules/azlab1-web1rdpin"));
        Assert.NotNull(_azure.Get(Id(ArmTypes.LoadBalancers, "lb0") + "/inboundNatRules/azlab1-dc1rdpin"));
        var left = Assert.Single(Definition.Machines);
        Assert.Equal(("azlab1-DC1", "Standard_D4s_v5"), (left.Name, left.AzureProperties["RoleSize"]));

        Assert.All((await ApplyAsync(plan)).Steps, s => Assert.Equal(StepStatus.AlreadyApplied, s.Status));
    }

    [Fact]
    public async Task AMachineThatIsNotInAzure_OnlyLeavesTheDefinition()
    {
        _azure.Remove(Id(ArmTypes.VirtualMachines, "azlab1-WEB1"));

        var plan = await _plans.ChangeAsync(await LabAsync(), ["azlab1-WEB1"], []);

        Assert.Equal("definition:azlab1-web1", Assert.Single(plan.Steps).Id);
        Assert.True((await ApplyAsync(plan)).Succeeded);
        Assert.Single(Definition.Machines);
    }

    [Fact]
    public async Task AMachineWithoutTheTagOfTheLab_IsNotTakenForTheLabs()
    {
        var machine = _azure.Get(Id(ArmTypes.VirtualMachines, "azlab1-WEB1"))!;
        machine.Remove("tags");
        _azure.Add(Id(ArmTypes.VirtualMachines, "azlab1-WEB1"), machine.ToJsonString(), "running");

        Assert.Contains("has no tag that says it is a part of 'azlab1'", Assert.Single((await _plans.ChangeAsync(await LabAsync(), ["azlab1-WEB1"], [])).Blockers));
    }
}
