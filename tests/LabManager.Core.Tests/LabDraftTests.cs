using LabManager.Core.Builder;
using LabManager.Core.Networking;
using LabManager.Core.Roles;

namespace LabManager.Core.Tests;

public class LabDraftTests
{
    private const string Os = "Windows Server 2019 Datacenter (Desktop Experience)";

    [Fact]
    public void Two_sql_versions_get_distinct_names()
    {
        var draft = new LabDraft { Name = "lab" };
        var a = draft.AddMachine(Os, "SQLServer2016");
        var b = draft.AddMachine(Os, "SQLServer2019");

        Assert.NotEqual(a.Name, b.Name);
        Assert.Equal("lab-SQL1601", a.Name);
        Assert.Equal("lab-SQL1901", b.Name);
    }

    [Fact]
    public void Same_role_twice_counts_up()
    {
        var draft = new LabDraft { Name = "lab" };
        Assert.Equal("lab-FS01", draft.AddMachine(Os, "FileServer").Name);
        Assert.Equal("lab-FS02", draft.AddMachine(Os, "FileServer").Name);
    }

    [Fact]
    public void Generated_names_skip_host_names_and_fit_NetBIOS()
    {
        var draft = new LabDraft { Name = "averyveryverylonglabname" };
        var m = draft.AddMachine(Os, "CaSubordinate", reservedNames: ["averyvery-CASUB01"]);

        Assert.True(m.Name.Length <= 15, m.Name);
        Assert.EndsWith("CASUB01", m.Name);

        var again = new LabDraft { Name = "lab" };
        var n = again.AddMachine(Os, "RootDC", reservedNames: ["LAB-DC01"]);
        Assert.Equal("lab-DC02", n.Name);
    }

    [Fact]
    public void Every_assignable_role_gets_a_valid_unique_short_name()
    {
        var draft = new LabDraft { Name = "lab" };
        foreach (var role in RoleCatalog.Assignable) draft.AddMachine(Os, role.Name);

        Assert.Equal(draft.Machines.Count, draft.Machines.Select(m => m.Name.ToLowerInvariant()).Distinct().Count());
        Assert.All(draft.Machines, m => Assert.InRange(m.Name.Length, 3, 15));
    }

    [Fact]
    public void A_machine_joins_the_only_network_automatically()
    {
        var draft = new LabDraft { Name = "lab" };
        Assert.Empty(draft.AddMachine(Os).Nics);

        draft.AddNetwork("net1");
        Assert.Equal("net1", draft.AddMachine(Os).Nics.Single().Network);
    }

    [Fact]
    public void Dropping_a_machine_into_a_network_attaches_moves_or_adds_a_nic()
    {
        var draft = new LabDraft { Name = "lab" };
        draft.AddNetwork("a");
        draft.AddNetwork("b");
        var m = draft.AddMachine(Os);

        draft.AttachToNetwork(m, "a");
        Assert.Equal(["a"], m.Nics.Select(n => n.Network));

        draft.AttachToNetwork(m, "b");           // single NIC moves
        Assert.Equal(["b"], m.Nics.Select(n => n.Network));

        draft.AttachToNetwork(m, "a");           // already on b, one NIC: moves again
        draft.Machines[0].Nics.Add(new NicDraft { Network = "b" });
        draft.AttachToNetwork(m, "b");           // already there: no change
        Assert.Equal(2, m.Nics.Count);

        var third = draft.AddNetwork("c");
        draft.AttachToNetwork(m, third.Name);    // several NICs: adds one
        Assert.Equal(3, m.Nics.Count);
    }

    [Fact]
    public void A_machine_can_have_several_roles_and_sizing_follows_the_heaviest()
    {
        var draft = new LabDraft { Name = "lab" };
        var m = draft.AddMachine(Os, "RootDC");

        Assert.True(draft.AddRole(m, "DHCP"));
        Assert.False(draft.AddRole(m, "DHCP"));
        Assert.True(draft.AddRole(m, "SharePoint2019"));

        Assert.Equal(3, m.Roles.Count);
        Assert.Equal(8192, m.MemoryMb);
        Assert.Equal(4, m.Processors);
    }

    [Fact]
    public void Stamping_copies_gives_fresh_names_and_drops_static_addresses_and_root_dc()
    {
        var draft = new LabDraft { Name = "lab" };
        draft.AddNetwork("net", "192.168.90.0/24");
        var dc = draft.AddMachine(Os, "RootDC");
        dc.Nics[0].Addressing = NicAddressing.Static;
        dc.Nics[0].Ipv4 = "192.168.90.10/24";

        var copies = draft.Duplicate(dc, 3);

        Assert.Equal(3, copies.Count);
        Assert.Equal(4, draft.Machines.Select(m => m.Name.ToLowerInvariant()).Distinct().Count());
        Assert.All(copies, c =>
        {
            Assert.Equal("DC", c.Roles.Single().Name);
            Assert.Equal(NicAddressing.Auto, c.Nics.Single().Addressing);
            Assert.Equal("", c.Nics.Single().Ipv4);
        });
        Assert.Equal("192.168.90.10/24", dc.Nics[0].Ipv4);
    }

    [Fact]
    public void Removing_and_renaming_networks_keeps_nics_consistent()
    {
        var draft = new LabDraft { Name = "lab" };
        var net = draft.AddNetwork("old");
        var m = draft.AddMachine(Os);

        draft.RenameNetwork(net, "new");
        Assert.Equal("new", m.Nics.Single().Network);

        draft.RemoveNetwork(net);
        Assert.Equal("", m.Nics.Single().Network);

        draft.RemoveMachines([m]);
        Assert.Empty(draft.Machines);
    }

    [Fact]
    public void New_networks_get_distinct_address_spaces()
    {
        var draft = new LabDraft();
        var a = draft.AddNetwork();
        var b = draft.AddNetwork();

        Assert.NotEqual(a.AddressSpace, b.AddressSpace);
        Assert.NotEqual(a.Name, b.Name);
    }

    [Fact]
    public void New_networks_stay_clear_of_what_is_in_use()
    {
        var plan = new AddressPlan([new AddressContribution
        {
            Claims =
            [
                new AddressClaim { Network = "switch:lab1", Range = Ipv4Prefix.Parse("192.168.64.0/23"), Owner = "lab 'lab1'" },
                new AddressClaim { Network = "azure:hub", Zone = "azure:hub", Range = Ipv4Prefix.Parse("10.64.0.0/16"), Owner = "virtual network 'hub'" },
            ],
        }]);
        var draft = new LabDraft { Networks = [new NetworkDraft { Name = "a" }, new NetworkDraft { Name = "b", AddressSpace = "192.168.66.0/24" }, new NetworkDraft { Name = "host", IsExisting = true }] };
        var azure = new LabDraft { Azure = new AzureDraft(), Networks = [new NetworkDraft { Name = "servers" }] };

        draft.UseAddresses(plan);
        azure.UseAddresses(plan);

        // An existing switch stays without addresses, because AutomatedLab reads them from this host.
        Assert.Equal(["192.168.67.0/24", "192.168.66.0/24", ""], draft.Networks.Select(n => n.AddressSpace));
        Assert.Equal("192.168.68.0/24", draft.AddNetwork().AddressSpace);
        Assert.Equal(("10.65.0.0/16", "10.65.0.0/24"), (azure.Azure.AddressSpace, azure.Networks[0].AddressSpace));
    }

    [Fact]
    public void Templates_cover_dc_member_and_client()
    {
        Assert.Equal(["dc", "member", "client"], RoleDefaults.Templates.Select(t => t.Key));
        Assert.Equal("RootDC", RoleDefaults.Templates[0].Role);
        Assert.True(RoleDefaults.Templates[2].IsClient);
    }
}

public class IsoCacheRulesTests
{
    private static IsoStamp Stamp(string path, long size, int seconds = 0) =>
        new(path, size, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds));

    [Fact]
    public void Unchanged_isos_are_valid_and_changed_missing_or_unstamped_ones_are_stale()
    {
        var current = new Dictionary<string, IsoStamp>
        {
            ["a.iso"] = Stamp("a.iso", 100),
            ["b.iso"] = Stamp("b.iso", 999),                // size changed
            ["c.iso"] = Stamp("c.iso", 100, seconds: 3600), // modified
            ["e.iso"] = Stamp("e.iso", 100),
        };

        var (valid, stale) = IsoCacheRules.Partition(
            [Stamp("a.iso", 100), Stamp("b.iso", 100), Stamp("c.iso", 100), Stamp("d.iso", 100), Stamp("e.iso", 0)],
            p => current.GetValueOrDefault(p));

        Assert.Equal(["a.iso"], valid);
        Assert.Equal(["b.iso", "c.iso", "d.iso", "e.iso"], stale);
    }

    [Fact]
    public void A_new_iso_on_disk_triggers_a_refresh_and_a_fully_known_set_does_not()
    {
        Assert.False(IsoCacheRules.NeedsRefresh(["a.iso"], [], ["A.ISO"]));
        Assert.True(IsoCacheRules.NeedsRefresh(["a.iso"], [], ["a.iso", "new.iso"]));
        Assert.True(IsoCacheRules.NeedsRefresh(["a.iso"], ["b.iso"], ["a.iso"]));
    }
}
