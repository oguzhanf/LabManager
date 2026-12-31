using LabManager.Core.Builder;
using LabManager.Core.Networking;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Core.Tests;

public class LabDraftValidatorTests
{
    private const string Os = "Windows Server 2019 Datacenter (Desktop Experience)";
    private const string Password = "Passw0rd!x";

    private static readonly HostCapacity Roomy = new()
    {
        TotalMemoryBytes = 192L << 30,
        AvailableMemoryBytes = 100L << 30,
        LogicalProcessors = 32,
        FreeBytesByVolume = new Dictionary<string, long> { ["C:"] = 500L << 30, ["D:"] = 200L << 30 },
        DefaultVmPath = "C:\\VMs",
    };

    private static LabDraft GoodDraft()
    {
        var draft = new LabDraft { Name = "demo" };
        draft.AddNetwork("demo-net", "192.168.90.0/24");
        draft.Domains.Add("contoso.com");
        var dc = draft.AddMachine(Os, "RootDC");
        dc.DomainName = "contoso.com";
        var srv = draft.AddMachine(Os);
        srv.DomainName = "contoso.com";
        return draft;
    }

    private static IEnumerable<string> ErrorsOf(LabDraft draft, HostCapacity? host = null, string? password = Password) =>
        LabDraftValidator.Validate(draft, host ?? Roomy, password).Errors.Select(e => e.Message);

    [Fact]
    public void A_sound_draft_can_deploy()
    {
        var result = LabDraftValidator.Validate(GoodDraft(), Roomy, Password);

        Assert.True(result.CanDeploy, string.Join("; ", result.Errors.Select(e => e.Message)));
        Assert.Equal(2, result.MachineCount);
    }

    [Theory]
    [InlineData("", "needs a name")]
    [InlineData("bad name", "only have letters and digits")]
    [InlineData("x'; drop", "only have letters and digits")]
    [InlineData("my-lab", "only have letters and digits")]
    public void Lab_names_are_checked(string name, string expected)
    {
        var draft = GoodDraft();
        draft.Name = name;
        Assert.Contains(ErrorsOf(draft), e => e.Contains(expected));
    }

    [Fact]
    public void Lab_name_may_not_collide_with_an_existing_lab()
    {
        var host = Roomy with { ExistingLabNames = ["Demo"] };
        Assert.Contains(ErrorsOf(GoodDraft(), host), e => e.Contains("already exists"));
    }

    [Theory]
    [InlineData("ABCDEFGHIJKLMNOP")]
    [InlineData("has space")]
    [InlineData("12345")]
    [InlineData("-lead")]
    [InlineData("bad_name")]
    [InlineData("q'uote")]
    public void Machine_names_follow_NetBIOS_rules(string name)
    {
        var draft = GoodDraft();
        draft.Machines[1].Name = name;
        Assert.Contains(ErrorsOf(draft), e => e.Contains("not a valid machine name"));
    }

    [Fact]
    public void Machine_names_must_be_unique_ignoring_case_and_not_clash_with_host_vms()
    {
        var draft = GoodDraft();
        draft.Machines[1].Name = draft.Machines[0].Name.ToUpperInvariant();
        Assert.Contains(ErrorsOf(draft), e => e.Contains("Two machines are named"));

        var clash = GoodDraft();
        var host = Roomy with { ExistingVmNames = [clash.Machines[0].Name.ToLowerInvariant()] };
        Assert.Contains(ErrorsOf(clash, host), e => e.Contains("already exists on this host"));
    }

    [Fact]
    public void A_new_network_cannot_reuse_a_host_switch_name_but_an_existing_one_must_exist()
    {
        var host = Roomy with { ExistingSwitchNames = ["Default Switch", "demo-net"] };
        Assert.Contains(ErrorsOf(GoodDraft(), host), e => e.Contains("already exists"));

        var draft = GoodDraft();
        draft.AddExistingNetwork("ghost", DraftSwitchType.Internal);
        Assert.Contains(ErrorsOf(draft, Roomy with { ExistingSwitchNames = ["Default Switch"] }),
            e => e.Contains("no virtual switch named 'ghost'"));
    }

    [Theory]
    [InlineData("192.168.90.0")]
    [InlineData("192.168.90.0/33")]
    [InlineData("300.1.1.0/24")]
    [InlineData("192.168.90.5/24")]
    [InlineData("a.b.c.d/24")]
    public void Address_spaces_must_be_valid_network_addresses(string space)
    {
        var draft = GoodDraft();
        draft.Networks[0].AddressSpace = space;
        Assert.Contains(ErrorsOf(draft), e => e.Contains("address space"));
    }

    [Fact]
    public void Overlapping_networks_are_rejected()
    {
        var draft = GoodDraft();
        draft.AddNetwork("other", "192.168.90.128/25");
        Assert.Contains(ErrorsOf(draft), e => e.Contains("overlapping"));
    }

    [Theory]
    [InlineData(DraftSwitchType.Internal, true, 1, 0)] // this host would reach only one of the two
    [InlineData(DraftSwitchType.Internal, false, 0, 1)] // the other lab is not deployed
    [InlineData(DraftSwitchType.Private, true, 0, 1)] // this host is not on the network
    [InlineData(DraftSwitchType.External, true, 0, 0)] // the physical network, which this host uses as well
    public void Addresses_in_use_are_refused_when_this_host_needs_both_networks(DraftSwitchType type, bool exists, int errors, int warnings)
    {
        var draft = GoodDraft();
        (draft.Networks[0].SwitchType, draft.Networks[0].AdapterName) = (type, "Ethernet");
        draft.Addresses = new AddressPlan([new AddressContribution
        {
            Claims =
            [
                new AddressClaim { Network = "switch:other", Range = Ipv4Prefix.Parse("192.168.90.0/25"), Owner = "lab 'other'", Exists = exists },
                // What a NAT network has left is there for new networks.
                new AddressClaim { Network = "nat:shared", Range = Ipv4Prefix.Parse("192.168.88.0/21"), Owner = "NAT network 'shared'", Use = AddressUse.Container, Holds = ["switch:other"], IsShared = true },
            ],
        }]);

        var result = LabDraftValidator.Validate(draft, Roomy, Password);

        Assert.Equal((errors, warnings), (result.Errors.Count(), result.Warnings.Count()));
        Assert.All(result.Issues, i => Assert.Equal(("demo-net", true), (i.Subject, i.Message.StartsWith("Network 'demo-net' (192.168.90.0/24) and lab 'other'"))));
    }

    [Theory]
    [InlineData("192.168.90.0/24", null)]
    [InlineData("192.168.100.0/24", "lab 'lab1'")]
    [InlineData("172.29.16.0/24", "WSL")]
    [InlineData("10.88.7.0/24", "NAT network 'containers'")]
    public void A_wide_nat_network_leaves_its_addresses_to_labs_but_others_keep_theirs(string range, string? owner)
    {
        var host = Host.WithSwitch("lab1", "192.168.100.1/24").WithNat("shared", "192.168.0.0/16").WithNat("containers", "10.88.0.0/16") with
        {
            SystemNetworks =
            [
                new SystemNetwork { Id = IdOf("wsl"), Name = "WSL (Hyper-V firewall)", Ranges = [P("172.29.16.0/20")] },
                new SystemNetwork { Id = IdOf("containers"), Name = "containers", Type = "NAT", Ranges = [P("10.88.0.0/24")] },
            ],
        };
        var draft = GoodDraft();
        draft.Networks[0].AddressSpace = range;
        draft.Addresses = new AddressPlan([HostAddresses.From(new NetworkOverview(host, Deployed(Lab("lab1", "192.168.100.0/24"))))]);

        var errors = ErrorsOf(draft).ToList();

        if (owner is null) Assert.Empty(errors);
        else Assert.Contains(owner, Assert.Single(errors));
    }

    [Fact]
    public void Static_addresses_must_be_inside_the_subnet_and_unique()
    {
        var draft = GoodDraft();
        foreach (var m in draft.Machines)
        {
            m.Nics[0].Addressing = NicAddressing.Static;
            m.Nics[0].Ipv4 = "192.168.90.10/24";
        }
        Assert.Contains(ErrorsOf(draft), e => e.Contains("already used by"));

        draft.Machines[1].Nics[0].Ipv4 = "192.168.91.10/24";
        Assert.Contains(ErrorsOf(draft), e => e.Contains("outside network"));

        draft.Machines[1].Nics[0].Ipv4 = "192.168.90.255/24";
        Assert.Contains(ErrorsOf(draft), e => e.Contains("broadcast"));

        draft.Machines[1].Nics[0].Ipv4 = "192.168.90.11/16";
        Assert.Contains(ErrorsOf(draft), e => e.Contains("different prefix"));

        draft.Machines[1].Nics[0].Ipv4 = "192.168.90.11";
        Assert.Contains(ErrorsOf(draft), e => e.Contains("not a valid address with prefix"));

        draft.Machines[1].Nics[0].Ipv4 = "192.168.90.11/24";
        Assert.DoesNotContain(ErrorsOf(draft), e => e.Contains("192.168.90.11"));
    }

    [Fact]
    public void Gateway_and_dns_must_be_ipv4_addresses()
    {
        var draft = GoodDraft();
        draft.Machines[0].Nics[0].Gateway = "gw";
        draft.Machines[0].Nics[0].Dns = "1.1.1.1, nope";

        var errors = ErrorsOf(draft).ToList();
        Assert.Contains(errors, e => e.Contains("gateway 'gw'"));
        Assert.Contains(errors, e => e.Contains("DNS server 'nope'"));
    }

    [Fact]
    public void Auto_addressing_on_a_network_without_an_address_space_is_an_error()
    {
        var draft = GoodDraft();
        var existing = draft.AddExistingNetwork("Host", DraftSwitchType.Internal);
        draft.AttachToNetwork(draft.Machines[1], existing.Name);

        Assert.Contains(ErrorsOf(draft, Roomy with { ExistingSwitchNames = ["Host"] }), e => e.Contains("has no address space"));

        draft.Machines[1].Nics[0].Addressing = NicAddressing.Dhcp;
        Assert.DoesNotContain(ErrorsOf(draft, Roomy with { ExistingSwitchNames = ["Host"] }), e => e.Contains("has no address space"));
    }

    /// <summary>One of these characters turns the order of the others around, so the review would show another value.</summary>
    [Theory]
    [InlineData("InstanceName", "LAB\u202E")]
    [InlineData("Instance\u200BName", "LAB")]
    [InlineData("InstanceName", "LAB\u2028")]
    public void Settings_of_roles_have_no_characters_that_cannot_be_seen(string name, string value)
    {
        var draft = GoodDraft();
        draft.Machines[1].Roles.Add(new RoleDraft { Name = "WebServer", Properties = { [name] = value } });

        Assert.Contains("cannot be seen", Assert.Single(ErrorsOf(draft)));
    }

    [Fact]
    public void A_domain_in_use_needs_a_domain_controller()
    {
        var draft = GoodDraft();
        draft.RemoveRole(draft.Machines[0], "RootDC");
        Assert.Contains(ErrorsOf(draft), e => e.Contains("has no domain controller"));
    }

    [Fact]
    public void A_machine_in_an_undefined_domain_is_an_error()
    {
        var draft = GoodDraft();
        draft.Machines[1].DomainName = "other.local";
        Assert.Contains(ErrorsOf(draft), e => e.Contains("does not define"));
    }

    [Fact]
    public void There_is_exactly_one_root_dc_and_child_dcs_need_their_properties()
    {
        var draft = GoodDraft();
        draft.AddRole(draft.Machines[1], "RootDC");
        Assert.Contains(ErrorsOf(draft), e => e.Contains("exactly one root"));

        var child = GoodDraft();
        child.AddRole(child.Machines[1], "FirstChildDC");
        var errors = ErrorsOf(child).ToList();
        Assert.Contains(errors, e => e.Contains("needs the property ParentDomain"));
        Assert.Contains(errors, e => e.Contains("needs the property NewDomain"));
    }

    [Fact]
    public void Composite_and_unknown_roles_are_rejected()
    {
        var draft = GoodDraft();
        draft.Machines[1].Roles.Add(new RoleDraft { Name = "SQLServer" });
        draft.Machines[1].Roles.Add(new RoleDraft { Name = "Nonsense" });

        Assert.Equal(2, ErrorsOf(draft).Count(e => e.Contains("not a role a machine can have")));
    }

    /// <summary>AutomatedLab installs nothing of a lab that breaks one of its rules.</summary>
    [Theory]
    [InlineData("a long domain", "can have at most 15 characters")]
    [InlineData("a machine named like its administrator", "has the name of its administrator")]
    [InlineData("DNS servers without the domain", "have to know the domain 'contoso.com'")]
    [InlineData("a router in a child domain", "not in the child domain 'sub.contoso.com'")]
    [InlineData("nine adapters", "at most 8 network adapters")]
    public void What_AutomatedLab_refuses_is_an_error(string what, string expected)
    {
        var draft = GoodDraft();
        var (dc, server) = (draft.Machines[0], draft.Machines[1]);
        switch (what)
        {
            case "a long domain": draft.Domains.Add("sixteencharacter.com"); break;
            case "a machine named like its administrator": draft.AdminUser = server.Name.ToUpperInvariant(); break;
            case "nine adapters": server.Nics = [.. Enumerable.Range(0, 9).Select(_ => new NicDraft { Network = "demo-net" })]; break;
            case "DNS servers without the domain":
                (dc.Nics[0].Addressing, dc.Nics[0].Ipv4) = (NicAddressing.Static, "192.168.90.10/24");
                server.Nics[0].Dns = "192.0.2.53";
                break;
            case "a router in a child domain":
                draft.Domains.Add("sub.contoso.com");
                draft.AddMachine(Os, "FirstChildDC").DomainName = server.DomainName = "sub.contoso.com";
                draft.AddRole(server, "Routing");
                break;
        }

        Assert.Contains(ErrorsOf(draft), e => e.Contains(expected));
    }

    /// <summary>AutomatedLab has the role DHCP, reports an error for it, and installs nothing.</summary>
    [Fact]
    public void A_role_that_would_do_nothing_is_rejected()
    {
        var draft = GoodDraft();
        draft.AddRole(draft.Machines[1], "DHCP");

        Assert.Contains("does not set it up", Assert.Single(ErrorsOf(draft)));
    }

    [Fact]
    public void A_role_is_installed_from_the_iso_that_fits_and_its_absence_is_an_error()
    {
        var draft = GoodDraft();
        draft.AddRole(draft.Machines[1], "SQLServer2019");
        MediaFile update = new(@"D:\LabSources\ISOs\sql_2019_cu.iso", 500), product = new(@"D:\LabSources\ISOs\en_sql_server_2019.iso", 1500), other = new(@"D:\LabSources\ISOs\sql_server_2022.iso", 9000);

        string[] Errors(params MediaFile[] files)
        {
            draft.ChooseMedia(files);
            return [.. LabDraftValidator.Validate(draft, Roomy with { LabSourcesMedia = files }, Password).Errors.Select(e => e.Message)];
        }

        Assert.Contains("SQLServer2019 is installed from an ISO", Assert.Single(Errors(other)));
        Assert.DoesNotContain("Add-LabIsoImageDefinition", LabScriptGenerator.Generate(draft));

        Assert.Empty(Errors(update, product, other));
        Assert.Contains(@"Add-LabIsoImageDefinition -Name 'SQLServer2019' -Path 'D:\LabSources\ISOs\en_sql_server_2019.iso' -NoDisplay", LabScriptGenerator.Generate(draft));

        draft.Media["SQLServer2019"] = update; // the user's choice
        Assert.Empty(Errors(update, product));
        Assert.Equal(update, draft.Media["SQLServer2019"]);

        draft.RemoveRole(draft.Machines[1], "SQLServer2019");
        Assert.Empty(Errors(update, product));
        Assert.Empty(draft.Media);
    }

    [Theory]
    [InlineData("ScomManagement", "Scom")]
    [InlineData("Scvmm2022", "Scvmm2022")]
    [InlineData("ConfigurationManager", null)] // downloaded by AutomatedLab
    [InlineData("TfsBuildWorker", null)]
    [InlineData("WebServer", null)]
    public void AutomatedLab_looks_for_the_iso_of_a_role_under_this_name(string role, string? name) => Assert.Equal(name, RoleMedia.NameFor(role));

    [Fact]
    public void Memory_beyond_what_is_free_is_an_error_and_cpu_oversubscription_a_warning()
    {
        var draft = GoodDraft();
        draft.Machines[0].MemoryMb = 90 * 1024;
        draft.Machines[1].MemoryMb = 20 * 1024;
        Assert.Contains(ErrorsOf(draft), e => e.Contains("startup memory"));

        var cpu = GoodDraft();
        cpu.Machines[0].Processors = 40;
        var result = LabDraftValidator.Validate(cpu, Roomy, Password);
        Assert.Contains(result.Warnings, w => w.Message.Contains("contend for CPU"));
        Assert.True(result.CanDeploy);
    }

    [Fact]
    public void Disk_is_checked_against_the_volume_the_vms_land_on()
    {
        var draft = GoodDraft();
        draft.VmPath = "D:\\Labs";
        draft.Machines[0].DiskGb = 800;
        var tight = Roomy with { FreeBytesByVolume = new Dictionary<string, long> { ["C:"] = 900L << 30, ["D:"] = 30L << 30 } };

        Assert.Contains(ErrorsOf(draft, tight), e => e.Contains("on D:"));

        draft.VmPath = "C:\\Labs";
        Assert.DoesNotContain(ErrorsOf(draft, tight), e => e.Contains("only") && e.Contains("free"));
    }

    [Fact]
    public void Dynamic_memory_bounds_are_ordered()
    {
        var draft = GoodDraft();
        var m = draft.Machines[0];
        m.DynamicMemory = true;
        m.MinMemoryMb = 4096;
        m.MemoryMb = 2048;
        m.MaxMemoryMb = 8192;

        Assert.Contains(ErrorsOf(draft), e => e.Contains("minimum <= startup <= maximum"));
    }

    [Fact]
    public void Password_user_and_vm_path_are_checked()
    {
        Assert.Contains(ErrorsOf(GoodDraft(), password: "short"), e => e.Contains("password"));
        Assert.Contains(ErrorsOf(GoodDraft(), password: null), e => e.Contains("password"));

        var draft = GoodDraft();
        draft.AdminUser = "a b";
        draft.VmPath = "relative\\path";
        var errors = ErrorsOf(draft).ToList();
        Assert.Contains(errors, e => e.Contains("user name"));
        Assert.Contains(errors, e => e.Contains("VM path"));

        // Nobody can protect a whole drive.
        draft.VmPath = "D:\\";
        Assert.Contains(ErrorsOf(draft), e => e.StartsWith("The machines cannot go to 'D:\\'. This is a whole drive."));
    }

    [Fact]
    public void Secret_role_properties_are_refused()
    {
        var draft = GoodDraft();
        draft.Machines[0].Roles[0].Properties["DsrmPassword"] = "x";
        Assert.Contains(ErrorsOf(draft), e => e.Contains("holds a secret"));
    }

    [Fact]
    public void Cidr_math()
    {
        Assert.True(Cidr.TryParse("10.0.0.0/8", out var a));
        Assert.True(Cidr.TryParse("10.1.2.3/24", out var b));
        Assert.True(a.Overlaps(b));
        Assert.Equal("10.1.2.255", Cidr.Format(b.Broadcast));
        Assert.False(Cidr.TryParse("10.0.0.0/", out _));
        Assert.False(Cidr.TryParse("10.0.0/24", out _));
        Assert.False(Cidr.TryParse("10.0.0.256/24", out _));
    }
}
