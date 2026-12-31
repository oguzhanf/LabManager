using System.Text.RegularExpressions;
using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Core.Roles;

namespace LabManager.Core.Tests;

/// <summary>What the builder does with a draft as a whole: begin with one, move it to Azure and back, and show what a job will do.</summary>
public partial class LabBuilderTests
{
    private const string Server = "Windows Server 2022 Datacenter (Desktop Experience)";
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);

    /// <summary>The systems of the evaluation ISOs that most labs on a host use.</summary>
    private static readonly string[] HostSystems =
    [
        "Windows 11 Enterprise Evaluation", "Windows Server 2022 Standard Evaluation (Desktop Experience)", "Windows Server 2022 Datacenter Evaluation",
        "Windows Server 2022 Datacenter Evaluation (Desktop Experience)", "Windows Server 2025 Datacenter Evaluation (Desktop Experience)",
    ];

    private static LabDraft Draft()
    {
        var draft = new LabDraft { Name = "demo", Domains = ["contoso.com"] };
        draft.AddNetwork("lab net", "192.168.90.0/24");
        draft.AddExistingNetwork("Default Switch", DraftSwitchType.Internal);
        var dc = draft.AddMachine("Windows Server 2022 Datacenter Evaluation (Desktop Experience)", "RootDC");
        dc.DomainName = "contoso.com";
        dc.Nics = [new NicDraft { Network = "lab net", Addressing = NicAddressing.Static, Ipv4 = "192.168.90.10/24", Dns = "192.168.90.10" }, new NicDraft { Network = "Default Switch", Addressing = NicAddressing.Dhcp }];
        draft.AddMachine("Windows 11 Enterprise Evaluation").Nics = [new NicDraft { Network = "lab net" }];
        return draft;
    }

    // ---- Starters ----

    [Fact]
    public void EveryStarter_HasRolesThatExist_AndThatAzureCanHave() => Assert.All(LabStarters.All.SelectMany(s => s.Machines).Select(m => m.Role).OfType<string>(), role =>
    {
        Assert.NotNull(RoleCatalog.Find(role));
        Assert.Null(LabDraftValidator.WhyNot(role, isAzure: true));
    });

    // ---- The place ----

    [Fact]
    public void ADraft_MovesToAzure_AndKeepsWhatFitsThere()
    {
        var draft = Draft();
        draft.Addresses = new AddressPlan([]);

        DraftPlatform.MoveToAzure(draft, new AzureDraft { Region = "westeurope" }, [.. AzureImages.Systems]);

        // Subnets have no spaces in their names. Both lie in the new virtual network.
        Assert.Equal(["lab-net", "Default-Switch"], draft.Networks.Select(n => n.Name));
        Assert.All(draft.Networks, n => Assert.False(n.IsExisting));
        Assert.All(draft.Networks, n => Assert.True(Ipv4Prefix.Parse(draft.Azure!.AddressSpace).Contains(Ipv4Prefix.Parse(n.AddressSpace))));

        var (dc, client) = (draft.Machines[0], draft.Machines[1]);
        Assert.Equal((Server, "Windows 11 Enterprise"), (dc.Os, client.Os));
        Assert.True(dc.HasRole("RootDC"));
        Assert.Equal("contoso.com", dc.DomainName);
        var nic = Assert.Single(dc.Nics); // Azure routes between the subnets
        Assert.Equal(("lab-net", NicAddressing.Auto, "", ""), (nic.Network, nic.Addressing, nic.Ipv4, nic.Dns));
        Assert.Equal("labadmin", draft.AdminUser); // Azure refuses "Administrator"
    }

    [Fact]
    public void ADraft_ComesBackFromAzure()
    {
        var draft = Draft();
        DraftPlatform.MoveToAzure(draft, new AzureDraft(), [.. AzureImages.Systems]);
        draft.Machines[0].AzureSize = "Standard_D2s_v5";

        DraftPlatform.MoveToHost(draft, HostSystems);

        Assert.Null(draft.Azure);
        Assert.Equal(("Administrator", "", HostSystems[3]), (draft.AdminUser, draft.Machines[0].AzureSize, draft.Machines[0].Os));
    }

    [Theory]
    [InlineData("Windows Server 2022 Datacenter", "Windows Server 2022 Datacenter Evaluation")] // no desktop
    [InlineData("Windows Server 2019 Datacenter (Desktop Experience)", "Windows Server 2025 Datacenter Evaluation (Desktop Experience)")] // the newest
    [InlineData("Windows 10 Pro", "Windows 11 Enterprise Evaluation")]
    public void TheClosestSystem_IsOfTheSameKindAndVersion(string os, string expected) => Assert.Equal(expected, DraftPlatform.FindClosest(os, HostSystems));

    [Theory]
    [InlineData("Windows Server 2022 Datacenter Evaluation (Desktop Experience)", "Windows Server 2022", "Datacenter Evaluation, with desktop")]
    [InlineData("Windows Server 2012 R2 Standard", "Windows Server 2012 R2 Core", "Standard, no desktop")]
    [InlineData("Windows 11 Enterprise", "Windows 11", "Enterprise")]
    [InlineData("Ubuntu 24.04 LTS", "Ubuntu 24.04 LTS", "")]
    public void ASystem_HasAShortName(string os, string title, string edition) => Assert.Equal((title, edition), DraftPlatform.Split(os));

    [Fact]
    public void Machines_AreNamedAfterWhatTheyAre()
    {
        var draft = new LabDraft { Name = "demo" };
        draft.AddMachine(Server, "SQLServer2022");
        draft.Duplicate(draft.AddMachine("Windows 11 Enterprise"), 1);

        Assert.Equal(["demo-SQL2201", "demo-CL01", "demo-CL02"], draft.Machines.Select(m => m.Name));
        Assert.Equal(("SQL Server 2022", "Domain controller"), (RoleDefaults.TitleOf("SQLServer2022"), RoleDefaults.ShortTitleOf("RootDC")));
    }

    [Fact]
    public void AServer_NeverBecomesAClient() => Assert.Null(DraftPlatform.FindClosest(Server, ["Windows 11 Enterprise"]));

    // ---- Reviews ----

    [Fact]
    public void ANewLab_IsShownWithEverythingItCreates_BeforeTheJob()
    {
        var draft = Draft();

        var plan = HostLabReview.Deploy(draft, new ValidationResult([new(IssueSeverity.Warning, "It is tight.")], 2, 4, 0), Now, @"D:\AutomatedLab-VMs");

        Assert.Null(PlanGuard.FindDefect(plan));
        Assert.Equal([CapabilityArea.Labs], plan.Areas);
        Assert.Equal(["Create demo", "Create lab net", "NoChange Default Switch", $"Create {draft.Machines[0].Name}", $"Create {draft.Machines[1].Name}", "Create demo"], plan.Steps.Select(s => $"{s.Action} {s.Resource.Name}"));
        Assert.Contains(plan.Steps[3].Changes, c => c is { Name: "Network", After: "lab net, 192.168.90.10/24, DNS server 192.168.90.10" });
        Assert.Equal(RoleDefaults.TitleOf("RootDC"), plan.Steps[^1].Changes[0].After);
        Assert.Equal(["It is tight."], plan.Warnings);
        Assert.Contains(@"in 'D:\AutomatedLab-VMs'", plan.Summary);
        Assert.False(plan.IsDestructive);
    }

    /// <summary>The assistant can fill in a draft. What the user agrees to has to be all that comes from it.</summary>
    [Fact]
    public void TheReview_ShowsEveryValueOfTheScript()
    {
        var draft = new LabDraft { Name = "demo", AdminUser = "labadmin", OsDiskGb = 77, VmPath = @"D:\Machines", Domains = ["contoso.com"] };
        draft.UseSwitches([new SwitchFacts("lab-net") { Range = Ipv4Prefix.Parse("192.168.64.0/24"), Gateway = Ipv4Address.Parse("192.168.64.1") }]);
        draft.AddExistingNetwork("lab-net", DraftSwitchType.Internal);
        draft.AddNetwork("inside", "192.168.90.0/24");
        draft.Networks.Add(new NetworkDraft { Name = "outside", SwitchType = DraftSwitchType.External, AddressSpace = "192.168.80.0/24" });
        draft.Media["SQLServer2022"] = new MediaFile(@"D:\ISOs\sql.iso", 1);
        draft.Machines.AddRange(
        [
            new MachineDraft
            {
                Name = "SQL1", Os = Server, OsVersion = "10.0.20348.1", DynamicMemory = true, MinMemoryMb = 1024, MemoryMb = 2048, MaxMemoryMb = 4096, DiskGb = 33, DomainName = "contoso.com",
                Roles = [new RoleDraft { Name = "SQLServer2022", Properties = { ["InstanceName"] = "LAB", ["Collation"] = "it's, X = 'y'" } }, new RoleDraft { Name = "WebServer" }],
                Nics = [new NicDraft { Network = "inside", Addressing = NicAddressing.Static, Ipv4 = "192.168.90.10/24", Gateway = "192.168.90.254", Dns = "203.0.113.5; 203.0.113.6" }],
            },
            new MachineDraft { Name = "WEB1", Os = Server, Nics = [new NicDraft { Network = "lab-net" }] },
        ]);

        var plan = HostLabReview.Deploy(draft, new ValidationResult([], 2, 4, 0), Now, draft.VmPath);
        var shown = string.Join('\n', plan.Steps.SelectMany(s => s.Changes.SelectMany(c => new[] { c.Name, c.After }).Append(s.Title).Append(PlanText.WhereOf(s.Resource))).Append(plan.Summary));
        bool Shows(string value) => shown.Contains(value, StringComparison.Ordinal);

        Assert.Equal(["SQL1-D1"], // AutomatedLab's name for the data disk of SQL1
            QuotedValue().Matches(LabScriptGenerator.Generate(draft)).Select(m => m.Groups[1].Value).Distinct().Where(v => !Shows(v) && !Shows(RoleDefaults.TitleOf(v))));
        Assert.All(["77 GB each", "1 GB to 4 GB of memory, 2 GB at the start", "33 GB", "192.168.64.4/24, gateway 192.168.64.1, DNS servers of AutomatedLab's settings"], text => Assert.True(Shows(text), text));
    }

    [GeneratedRegex("'((?:[^']|'')*)'")]
    private static partial Regex QuotedValue();

    [Fact]
    public void AChange_ShowsWhatGoesWhatStaysAndWhatAutomatedLabAddsOnItsOwn()
    {
        var plan = HostLabReview.Modify(new LabModifyPlan
        {
            LabName = "demo", Lab = Draft(),
            Add = [new MachineDraft { Name = "WEB1", Os = Server, Roles = [new RoleDraft { Name = "WebServer", Properties = { ["Site"] = "x" } }], Nics = [new NicDraft { Network = "lab net", Gateway = "192.168.90.1" }] }],
            Remove = [new PlannedRemoval("SRV1", HasVm: true), new PlannedRemoval("CL1", HasVm: false)],
            Resize =
            [
                new PlannedResize("DC1", 2, 4, 2048, 2048, ResizeDisposition.ApplyNow),
                new PlannedResize("SQL1", 2, 4, 4096, 4096, ResizeDisposition.PendingUntilOff),
            ],
        }, undeployed: ["CL1", "CL2"], Now);

        Assert.Null(PlanGuard.FindDefect(plan));
        Assert.Equal(["Delete SRV1 True", "Delete CL1 False", "Update DC1 False", "Create WEB1 False", "Create CL2 False", "Create demo False"], plan.Steps.Select(s => $"{s.Action} {s.Resource.Name} {s.IsDestructive}"));
        Assert.Equal(new PropertyChange("Processors", "2", "4"), Assert.Single(plan.Steps[2].Changes));
        Assert.Contains(plan.Steps[3].Changes, c => c.After == "lab net, gateway 192.168.90.1");
        Assert.Equal("Web Server (IIS) (Site = 'x')", Assert.Single(plan.Steps[^1].Changes).After);
        Assert.Contains("'SQL1' keeps its size", Assert.Single(plan.Warnings));
        Assert.Equal("demo", plan.ConfirmationName);
    }
}
