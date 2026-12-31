using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Core.Tests;

/// <summary>Each check finds its problem, stays quiet on a healthy host, and offers a repair that can be planned.</summary>
public class NetworkDiagnosisTests
{
    private static readonly Lab Lab1 = Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10"), ("SRV1", "192.168.100.11"));

    /// <summary>A host with one lab that works.</summary>
    private static readonly HostNetwork Healthy = Host.WithDefaultSwitch().WithSwitch("lab1", "192.168.100.1/24").WithNat("lab1", "192.168.100.0/24");

    private static IReadOnlyList<NetworkFinding> Run(HostNetwork network, HostOverview? labs = null, params AddressContribution[] others)
    {
        var view = View(network, labs);
        return NetworkDiagnosis.Run(view, new AddressPlan([HostAddresses.From(view), .. others]));
    }

    private static NetworkOverview View(HostNetwork network, HostOverview? labs = null) => new(network with { Parts = HostNetworkParts.Picture }, labs ?? Deployed(Lab1));

    /// <summary>The only finding, and what its first repair would do on the same host.</summary>
    private static (NetworkFinding Finding, string Repair) Single(HostNetwork network, HostOverview? labs = null)
    {
        var finding = Assert.Single(Run(network, labs));
        var part = finding.Repairs.FirstOrDefault()?.Plan(View(network, labs));
        return (finding, part is null ? "" : part.Blockers.Count > 0 ? string.Join(" ", part.Blockers) : string.Join(", ", part.Steps.Select(s => $"{s.Action} {s.Id}")));
    }

    private static HostNetwork WithAdapter(HostNetwork network, string name, Func<HostInterface, HostInterface> change) =>
        network with { Interfaces = network.Interfaces.Select(i => i.Name == name ? change(i) : i).ToList() };

    [Fact]
    public void AHealthyHost_HasNoFindings() => Assert.Empty(Run(Healthy));

    [Fact]
    public void ALabInAzure_IsNoConcernOfThisHost()
    {
        // The same network name and addresses as lab1, which works as long as nothing links the two.
        var labs = Deployed(Lab1, AzureLab("lab1", "192.168.100.0/24", ("AZDC1", "192.168.100.10"), ("AZDC2", "192.168.100.1")));
        Assert.Empty(Run(Healthy, labs));

        // Its domain still belongs to a lab, so a rule for it is not left over from one.
        var rule = new NameRule { Id = "{1}", Namespaces = NameRuleChange.NamespacesOf("azure.contoso.com"), Servers = ["10.10.1.4"], Comment = NameRule.OwnComment };
        Assert.Empty(Run(Healthy with { NameRules = [rule] }, labs));
    }

    // ---- NAT and addresses ----

    [Fact]
    public void ALabSwitchThatLostItsAddress_GetsBackTheOneItShouldHave()
    {
        var now = WithAdapter(Healthy, "vEthernet (lab1)", i => i with { UsesDhcp = true, Addresses = [new InterfaceAddress(Ipv4HostAddress.Parse("169.254.10.20/16"), AddressOrigin.LinkLocal)] });

        var (finding, repair) = Single(now);

        Assert.Equal(("lab.address:lab1", FindingSeverity.Problem), (finding.Id, finding.Severity));
        Assert.Contains(finding.Evidence, e => e.Value == "192.168.100.1/24");
        Assert.Contains(finding.Evidence, e => e.Value == "169.254.10.20/16");
        Assert.Equal("Update address:vEthernet (lab1), NoChange nat", repair);
    }

    [Fact]
    public void ALabThatNeedsNat_AndIsNotCovered_GetsIt()
    {
        var (finding, repair) = Single(Host.WithSwitch("lab1", "192.168.100.1/24"));

        Assert.Equal("lab.nat:lab1", finding.Id);
        Assert.Equal("NoChange address:vEthernet (lab1), Create nat", repair);
    }

    [Fact]
    public void SeveralNatNetworks_AreCombined()
    {
        var labs = Deployed(Lab1, Lab("lab2", "192.168.101.0/24", ("SRV2", "192.168.101.10")));

        var (finding, repair) = Single(Healthy.WithSwitch("lab2", "192.168.101.1/24").WithNat("lab2", "192.168.101.0/24"), labs);

        Assert.Equal("nat.several", finding.Id);
        Assert.Equal("Update nat", repair);
    }

    [Fact]
    public void ANatNetworkThatServesNothing_StandsInTheWay_UnlessALabIsGoingToUseIt()
    {
        var now = Host.WithNat("old", "192.168.50.0/24");

        var (finding, repair) = Single(now, new HostOverview());
        Assert.Equal(("nat.unused:old", FindingSeverity.Warning, "Delete nat"), (finding.Id, finding.Severity, repair));

        Assert.Empty(Run(now, LabInventoryBuilder.Build([Lab("lab5", "192.168.50.0/24")], [])));
    }

    [Fact]
    public void ANatRangeThatCoversTheOffice_IsLimitedToTheLabs()
    {
        var (finding, repair) = Single(Host.WithSwitch("lab1", "192.168.100.1/24").WithNat("lab1", "192.168.0.0/16"));

        Assert.Equal(FindingSeverity.Problem, finding.Severity);
        Assert.Equal("Limit NAT to 192.168.100.0/24", finding.Repairs[0].Title);
        Assert.Equal("Update nat", repair);
    }

    [Fact]
    public void TwoLabsWithTheSameAddresses_AreReportedWithAFreeNetwork()
    {
        var labs = LabInventoryBuilder.Build([Lab1, Lab("lab2", "192.168.100.0/24", ("X", "192.168.100.50"))], Deployed(Lab1).DistinctMachines.Select(m => m.Host!).ToList());

        var finding = Assert.Single(Run(Healthy, labs));

        Assert.Equal(FindingSeverity.Warning, finding.Severity); // lab2 is not deployed yet
        Assert.Contains("192.168.101.0/24 is free", finding.ManualAction);
        Assert.Empty(finding.Repairs);
    }

    [Fact]
    public void AnAzureNetworkThatIsLinked_AndHasTheAddressesOfALab_IsAProblem()
    {
        var azure = new AddressContribution
        {
            Claims = [new AddressClaim { Network = "azure:hub", Zone = "azure:hub", Range = P("192.168.0.0/17"), Owner = "virtual network 'hub'" }],
            Links = [new AddressLink("azure:hub", AddressClaim.HostZone)],
        };

        // It holds both the lab and the network of the host.
        Assert.All(Run(Healthy, null, azure), f => Assert.Contains("are linked", f.Title));
        Assert.Equal(2, Run(Healthy, null, azure).Count);
    }

    // ---- machines ----

    [Fact]
    public void AGatewayThatNobodyHas_IsGivenToThisHost()
    {
        // Someone gave the host another address in the lab.
        var (finding, repair) = Single(Host.WithSwitch("lab1", "192.168.100.77/24").WithNat("lab1", "192.168.100.0/24"));

        Assert.Equal("DC1, SRV1 use the gateway 192.168.100.1, and nothing has that address.", finding.Title);
        Assert.Equal("Update address:vEthernet (lab1)", repair);
    }

    [Fact]
    public void AMachineInAnotherVlanThanItsLab_IsMoved_AndSoIsTheHost()
    {
        HostOverview Labs(params int[] vlans)
        {
            var next = 0;
            return LabInventoryBuilder.Build([Lab1], Deployed(Lab1).DistinctMachines.Select(m => m.Host! with
            {
                NetworkAdapters = m.Host!.NetworkAdapters.Select(a => new HostNetworkAdapter { Id = a.Id, Name = a.Name, SwitchId = a.SwitchId, VlanId = vlans[next], VlanMode = vlans[next++] > 0 ? VlanMode.Access : VlanMode.Untagged }).ToList(),
            }).ToList());
        }

        var (finding, repair) = Single(Healthy, Labs(30, 0));
        Assert.Equal(("machine.vlan:DC1/lab1", "Update vlan:DC1/nic"), (finding.Id, repair));

        // All machines moved together, so this host is the one that is apart.
        var findings = Run(Healthy, Labs(30, 30));
        Assert.Equal(["host.vlan:lab1", "machine.vlan:DC1/lab1", "machine.vlan:SRV1/lab1"], findings.Select(f => f.Id));
        Assert.Equal("Set this host to VLAN 30", findings[0].Repairs[0].Title);
    }

    [Fact]
    public void TheSameAddressTwice_IsFound_AndTheHostGetsAnotherOne()
    {
        var router = Lab("lab1", "192.168.100.0/24", ("ROUTER", "192.168.100.1"));
        var finding = Assert.Single(Run(Healthy, Deployed(router)));
        Assert.Equal("This host and 'ROUTER' both have the address 192.168.100.1.", finding.Title);
        Assert.Equal("Give this host 192.168.100.2/24", finding.Repairs[0].Title);

        var twins = Lab("lab1", "192.168.100.0/24", ("A", "192.168.100.10"), ("B", "192.168.100.10"));
        Assert.Equal("A, B have the same address 192.168.100.10.", Assert.Single(Run(Healthy, Deployed(twins))).Title);
    }

    // ---- switches, adapters and services ----

    [Fact]
    public void AnExternalSwitchWithoutItsAdapter_IsConnectedToAFreeOne()
    {
        var now = Healthy with
        {
            Switches = [.. Healthy.Switches, new HostSwitch { Id = IdOf("switch office"), Name = "office", Type = SwitchType.External, Uplinks = [new SwitchUplink(IdOf("old"), "")] }],
            Interfaces = [.. Healthy.Interfaces, Adapter("Ethernet 2", index: 9)],
        };

        var (finding, repair) = Single(now);

        Assert.Equal(FindingSeverity.Warning, finding.Severity); // no machine uses it
        Assert.Equal(["Connect it to 'Ethernet'", "Connect it to 'Ethernet 2'"], finding.Repairs.Select(r => r.Title));
        Assert.Contains("Keep this host on the switch", repair); // that adapter connects the host
        Assert.Empty(finding.Repairs[1].Plan(View(now)).Blockers);
    }

    [Fact]
    public void AnAdapterWithoutACable_AndOneThatIsOff_AreToldApart()
    {
        var office = Healthy.WithExternalSwitch();

        Assert.Equal("switch.cable:office", Assert.Single(Run(WithAdapter(office, "Ethernet", i => i with { IsConnected = false }))).Id);

        var (finding, repair) = Single(WithAdapter(office, "Ethernet", i => i with { IsEnabled = false, IsConnected = false }));
        Assert.Equal(("adapter.off:Ethernet", "Update enable:Ethernet"), (finding.Id, repair));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void AStoppedServiceThatALabNeeds_IsStarted_UnlessSomeoneDisabledIt(bool disabled, int repairs)
    {
        var now = Healthy with { Services = [new HostService(HostService.WinNat, HostServiceState.Stopped, disabled), new HostService(HostService.ConnectionSharing, HostServiceState.Stopped)] };

        // Nothing here uses the Default Switch, so its service does not matter.
        var finding = Assert.Single(Run(now));

        Assert.Equal("service:WinNat", finding.Id);
        Assert.Equal(repairs, finding.Repairs.Count);
        Assert.Equal(disabled, finding.ManualAction is not null);
    }

    // ---- port mappings, routes and names ----

    [Fact]
    public void APortAndARoute_ThatLeadToNoMachine_AreFound()
    {
        var now = Healthy with
        {
            PortMappings = [Port(8080, "192.168.100.10", 80) with { NatName = "lab1" }, Port(8443, "192.168.100.45", 443) with { NatName = "lab1" }],
            Routes =
            [
                .. Healthy.Routes,
                new HostRoute { Destination = P("10.40.0.0/16"), NextHop = A("192.168.100.30"), InterfaceId = IdOf("vEthernet (lab1)"), IsSaved = true },
                new HostRoute { Destination = P("10.50.0.0/16"), NextHop = A("192.168.100.11"), InterfaceId = IdOf("vEthernet (lab1)"), IsSaved = true },
            ],
        };

        var findings = Run(now);

        Assert.Equal(["port:TCP 8443", "route:10.40.0.0/16"], findings.Select(f => f.Id));
        Assert.Equal(["Delete port:tcp:8443", "Delete route:10.40.0.0/16"], findings.Select(f => f.Repairs[0].Plan(View(now)).Steps[0]).Select(s => $"{s.Action} {s.Id}"));
    }

    [Fact]
    public void PortMappingsOfADeletedNatNetwork_AreFound_AlsoWhenTheirMachineIsThere()
    {
        var (finding, repair) = Single(Healthy with { LeftoverMappings = [Port(8080, "192.168.100.10", 80) with { NatName = "lab0" }] });

        Assert.Equal(("port.leftover", FindingSeverity.Suggestion, "Delete leftover-ports"), (finding.Id, finding.Severity, repair));
        Assert.Contains("lab0", Assert.Single(finding.Evidence).Value);
    }

    [Fact]
    public void NamesOfALab_AreAskedFromItsDomainController_WhichCanMove()
    {
        var domain = new Lab
        {
            Name = "lab1", DirectoryPath = Lab1.DirectoryPath, Networks = Lab1.Networks,
            Machines = [new LabMachine { Name = "DC1", DomainName = "contoso.com", Roles = [new MachineRole { Name = "RootDC" }], NetworkAdapters = Lab1.Machines[0].NetworkAdapters }],
        };
        NameRule Rule(string server) => new() { Id = "{1}", Namespaces = NameRuleChange.NamespacesOf("contoso.com"), Servers = [server], Comment = NameRule.OwnComment };

        var (missing, repair) = Single(Healthy, Deployed(domain));
        Assert.Equal(("name.missing:contoso.com", FindingSeverity.Suggestion, "Create name:contoso.com"), (missing.Id, missing.Severity, repair));

        Assert.Empty(Run(Healthy with { NameRules = [Rule("192.168.100.10")] }, Deployed(domain)));

        (var stale, repair) = Single(Healthy with { NameRules = [Rule("192.168.100.99")] }, Deployed(domain));
        Assert.Equal(("name.server:contoso.com", FindingSeverity.Problem, "Update name:contoso.com"), (stale.Id, stale.Severity, repair));

        Assert.Equal("name.policy:contoso.com", Assert.Single(Run(Healthy with { NameRules = [Rule("192.168.100.10")], NameRulesComeFromPolicy = true }, Deployed(domain))).Id);
    }

    /// <summary>A machine on the switch of lab1 that belongs to no lab.</summary>
    private static HostOverview WithStranger(params string[] reports)
    {
        var labs = Deployed(Lab1);
        var stranger = new HostVirtualMachine
        {
            Id = "stranger", Name = "ROUTER", GuestIpAddresses = reports,
            NetworkAdapters = [new HostNetworkAdapter { Id = "n", Name = "nic", SwitchId = IdOf("switch lab1") }],
        };
        return LabInventoryBuilder.Build([Lab1], [.. labs.DistinctMachines.Select(m => m.Host!), stranger]);
    }

    [Fact]
    public void AMachineThatDoesNotTellItsAddress_MayBeTheOneAPortLeadsTo()
    {
        var now = Healthy with { PortMappings = [Port(8443, "192.168.100.45", 443) with { NatName = "lab1" }] };

        Assert.Single(Run(now));
        Assert.Empty(Run(now, WithStranger()));
        Assert.Empty(Run(now, WithStranger("192.168.100.45")));
        Assert.Single(Run(now, WithStranger("192.168.100.46")));

        // On another switch it cannot have an address of this one.
        Assert.Single(Run(now.WithSwitch("lab2", "192.168.101.1/24"), WithStranger("192.168.101.9")));

        // Someone else says that it has another address. That is no reason to delete the port.
        var rumor = Untrusted(Lab("lab1", "192.168.100.0/24", ("ROUTER", "192.168.100.99")), "guest");
        Assert.Empty(Run(now, LabInventoryBuilder.Build([Lab1, rumor], WithStranger().DistinctMachines.Select(m => m.Host!).ToList())));
    }

    [Fact]
    public void WithoutTheLabs_NothingIsCalledUnused()
    {
        var now = Host.WithNat("old", "192.168.50.0/24", Port(8443, "192.168.50.45", 443)) with { Parts = HostNetworkParts.Picture };
        var view = new NetworkOverview(now, new HostOverview(), labProblem: "The lab definitions could not be read.");

        var finding = Assert.Single(NetworkDiagnosis.Run(view, new AddressPlan([HostAddresses.From(view)])));

        Assert.Equal(("unknown:labs", FindingSeverity.NotChecked), (finding.Id, finding.Severity));
    }

    [Fact]
    public void ANameRuleForAServerBehindAVpn_IsNotDoubted_ButOneThatALabLeftBehindIs()
    {
        var rule = new NameRule { Id = "{1}", Namespaces = NameRuleChange.NamespacesOf("fabrikam.com"), Servers = ["10.10.0.4"], Comment = NameRule.OwnComment };
        var now = Healthy with { NameRules = [rule] };

        var (finding, repair) = Single(now);
        Assert.Equal(("name.server:fabrikam.com", FindingSeverity.Warning, "Delete name:fabrikam.com"), (finding.Id, finding.Severity, repair));

        Assert.Empty(Run(now with
        {
            Routes = [.. now.Routes, new HostRoute { Destination = P("10.10.0.0/16"), NextHop = A("192.168.100.11"), InterfaceId = IdOf("vEthernet (lab1)"), IsSaved = true }],
        }));
    }

    [Fact]
    public void AnAddressThatAMachineNoLongerHas_IsNotCountedTwice_AndNotGivenToTheHost()
    {
        var twins = Lab("lab1", "192.168.100.0/24", ("A", "192.168.100.10"), ("B", "192.168.100.10"));
        var solved = LabInventoryBuilder.Build([twins], Deployed(twins).DistinctMachines.Select(m => m.Host! with
        {
            GuestIpAddresses = [m.Name == "A" ? "192.168.100.10" : "192.168.100.1"],
        }).ToList());

        Assert.DoesNotContain(Run(Healthy.WithSwitch("other", null), solved), f => f.Id.StartsWith("address.machines"));

        // B took the first address of the network, which the host would have had.
        var view = View(Healthy, solved);
        Assert.Equal("192.168.100.2/24", view.FindHostAddress(view.LabNetworks[0]).ToString());
    }

    // ---- what a lab file says ----

    private static readonly NameRule StaleRule =
        new() { Id = "{1}", Namespaces = NameRuleChange.NamespacesOf("contoso.com"), Servers = ["192.168.100.99"], Comment = NameRule.OwnComment };

    /// <summary>The findings whose repairs take values from the definition of a lab, with a host that has the problem and what the repair does.</summary>
    private static readonly Dictionary<string, (HostNetwork Host, string Repair)> FromLabFiles = new()
    {
        ["lab.address:lab1"] = (Host.WithSwitch("lab1", null), "Update address:vEthernet (lab1), Create nat"),
        ["lab.nat:lab1"] = (Host.WithSwitch("lab1", "192.168.100.1/24"), "NoChange address:vEthernet (lab1), Create nat"),
        ["machine.gateway:lab1/192.168.100.1"] = (Host.WithSwitch("lab1", "192.168.100.77/24"), "Update address:vEthernet (lab1)"),
        ["address.host:192.168.100.11"] = (Host.WithSwitch("lab1", "192.168.100.11/24"), "Update address:vEthernet (lab1)"),
        ["machine.vlan:DC1/lab1"] = (Healthy, "Update vlan:DC1/nic"),
        ["name.missing:contoso.com"] = (Healthy, "Create name:contoso.com"),
        ["name.server:contoso.com"] = (Healthy with { NameRules = [StaleRule] }, "Update name:contoso.com"),
    };

    public static TheoryData<string> FindingsFromLabFiles => [.. FromLabFiles.Keys];

    [Theory]
    [MemberData(nameof(FindingsFromLabFiles))]
    public void ARepairTakesItsValuesFromALabAsItIsNow_AndOnlyWhenOthersCannotChangeIt(string id)
    {
        var (network, expected) = FromLabFiles[id];
        var lab = new Lab
        {
            Name = "lab1", DirectoryPath = "", Networks = Lab1.Networks,
            Machines =
            [
                new LabMachine
                {
                    Name = "DC1", DomainName = "contoso.com", Roles = [new MachineRole { Name = "RootDC" }],
                    NetworkAdapters = [new LabNetworkAdapter { SwitchName = "lab1", Ipv4Address = "192.168.100.10", Ipv4PrefixLength = 24, Ipv4Gateway = "192.168.100.1", AccessVlanId = 30 }],
                },
                Lab1.Machines[1],
            ],
        };
        var machines = Deployed(lab).DistinctMachines.Select(m => m.Host! with { GuestIpAddresses = [m.Definition!.NetworkAdapters[0].Ipv4Address] }).ToList();

        // Finds the problem in the first labs, and plans the repair when there are the second ones.
        string Repair(Lab[] found, Lab[] now)
        {
            var finding = Assert.Single(Run(network, LabInventoryBuilder.Build(found, machines)), f => f.Id == id);
            var part = finding.Repairs[0].Plan(View(network, LabInventoryBuilder.Build(now, machines)));
            return part.Blockers.Count > 0 ? string.Join(" ", part.Blockers) : string.Join(", ", part.Steps.Select(s => $"{s.Action} {s.Id}"));
        }

        Assert.Equal(expected, Repair([lab], [lab]));
        Assert.Contains("somebody besides administrators can change it. Lab.xml", Repair([Untrusted(lab)], [Untrusted(lab)]));

        // Nothing is left of the values when the lab is gone. Otherwise, a file that was there for a moment would be enough.
        Assert.Matches("There is no lab|The labs have changed", Repair([Untrusted(lab)], []));

        // A copy that others can change is in nobody's way.
        Assert.Equal(expected, Repair([Untrusted(lab, "a"), lab], [Untrusted(lab, "a"), lab]));
    }

    [Fact]
    public void ALabThatOthersCanChange_DoesNotSetTheRangeForNat()
    {
        var labs = Deployed(Lab1, Untrusted(Lab("guest", "192.168.104.0/24")));

        var (finding, _) = Single(Host.WithSwitch("lab1", "192.168.100.1/24").WithNat("lab1", "192.168.0.0/16"), labs);

        Assert.Equal("Limit NAT to 192.168.100.0/24", finding.Repairs[0].Title);
    }

    [Fact]
    public void ALabThatNamesTheDomainOfAnotherOne_AddsNoServerToIt()
    {
        static Lab WithDomain(Lab lab) => new()
        {
            Name = lab.Name, DirectoryPath = "", Networks = lab.Networks,
            Machines = lab.Machines.Select(m => new LabMachine { Name = m.Name, DomainName = "contoso.com", Roles = [new MachineRole { Name = "RootDC" }], NetworkAdapters = m.NetworkAdapters }).ToList(),
        };

        var lab1 = WithDomain(Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10")));
        var guest = Untrusted(WithDomain(Lab("a", "192.168.110.0/24", ("ROGUE", "192.168.110.66"))));

        var domain = Assert.Single(View(Healthy, Deployed(guest, lab1)).Domains);

        Assert.Equal("lab1", domain.LabName);
        Assert.Equal([A("192.168.100.10")], domain.Servers);
        Assert.Equal("a", Assert.Single(View(Healthy, Deployed(guest)).Domains).LabName);
    }

    // ---- what is not known ----

    [Fact]
    public void WhatCouldNotBeRead_IsAFinding_AndNothingIsConcludedFromIt()
    {
        // Without the switches, every lab would look as if it had lost its network.
        var now = Healthy with
        {
            Switches = [], NatNetworks = [],
            Problems = [new HostNetworkProblem(HostNetworkParts.Switches, "The virtual switches could not be read."), new HostNetworkProblem(HostNetworkParts.Nat, "The NAT networks could not be read.")],
        };

        var findings = Run(now, LabInventoryBuilder.Build([Lab1], [], hostStateKnown: false));

        Assert.All(findings, f => Assert.Equal(FindingSeverity.NotChecked, f.Severity));
        Assert.Equal(3, findings.Count);
    }
}
