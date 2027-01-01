using System.Text.Json.Nodes;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Core.Tests;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using static LabManager.Core.Tests.SampleNetwork;
using static LabManager.Hybrid.Tests.SampleLink;

namespace LabManager.Hybrid.Tests;

/// <summary>What the diagnosis concludes from facts.</summary>
public class LinkDiagnoserTests
{
    private static LinkCheck Check(LinkFacts facts, string id, LinkDefinition? link = null) => LinkDiagnoser.Diagnose(link ?? Link, facts).Checks.Single(c => c.Id == id);

    private static LinkFacts Down(LinkFacts facts, long error = 809, AttemptProgress attempt = AttemptProgress.Unknown) => facts
        .WithInterface(i => i with { State = "Disconnected", LastError = error })
        .With((GatewayMachineFacts m) => m with { LastAttempt = attempt })
        .With((ConnectionFacts c) => c with { Status = "NotConnected" });

    [Fact]
    public void AHealthyLinkBehindNat_HasNoFinding()
    {
        var diagnosis = LinkDiagnoser.Diagnose(Link, Healthy);

        Assert.True(diagnosis.IsConnected);
        Assert.All(diagnosis.Checks, c => Assert.True(c.Result is CheckResult.Fine or CheckResult.NotUsed, $"{c.Id}: {c.Result} {c.Text}"));
        Assert.Equal("The tunnel is up, and no problem was found.", diagnosis.Summary);
        Assert.Equal(LinkAspects.None, diagnosis.Repair);
        Assert.Equal("'lab1-GW1' reaches the internet through the NAT of this host.", diagnosis.Checks.Single(c => c.Id == "way-out").Text);
    }

    [Fact]
    public void WhatCouldNotBeLookedAt_IsSaid_AndNeverCountsAsFine()
    {
        var facts = Healthy with
        {
            Machine = Reading.Unknown<GatewayMachineFacts>("Running a script in 'lab1-GW1' needs Manage access to Guest access, which is set to View."),
            PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.7")], Source = PublicAddressSource.Host }), LabMachines = [],
        };

        var diagnosis = LinkDiagnoser.Diagnose(Link, facts);

        // Azure says that the tunnel is up, so the parts that this proves are fine.
        Assert.True(diagnosis.IsConnected);
        Assert.Equal(["machine", "way-out", "vpn-service", "interface", "encryption", "ranges", "lab-routes"], diagnosis.Checks.Where(c => c.Result == CheckResult.NotChecked).Select(c => c.Id));
        Assert.False(diagnosis.IsComplete);
        Assert.Equal("The tunnel is up. No problem was found, but 7 checks could not be made.", diagnosis.Summary);
        Assert.Contains("needs Manage access to Guest access", diagnosis.Checks.Single(c => c.Id == "machine").Text);

        var azure = Healthy with { Connection = Reading.Unknown<ConnectionFacts>("Sign in to Azure first."), LocalGateway = Reading.Unknown<LocalGatewayFacts>("Sign in to Azure first.") };
        Assert.Equal((CheckResult.NotChecked, "Sign in to Azure first."), (Check(azure, "azure-end").Result, Check(azure, "azure-end").Text));
    }

    // ---- where the packets stop ----

    [Fact]
    public void SilenceFromAzure_IsFollowedToWhereThePacketsStop()
    {
        HostFacts Host(params int[] passed) => new() { Network = HostWithNat, NatPorts = passed };

        var inTheLab = Check(Down(Healthy, 13805, AttemptProgress.NoAnswerOn500).With((HostFacts _) => Host()), "ports");
        Assert.Contains("the packets do not even leave this host", inTheLab.Text);
        Assert.StartsWith("Something in 'lab1-GW1' or on this host drops UDP 500.", inTheLab.Advice);

        var behindTheHost = Check(Down(Healthy, 13805, AttemptProgress.NoAnswerOn4500).With((HostFacts _) => Host(500, 4500)), "ports");
        Assert.Equal("Azure does not answer on UDP 4500.", behindTheHost.Text);
        Assert.Contains(behindTheHost.Evidence, e => e.Contains("has sent packets to the gateway in Azure on UDP 500 and 4500"));

        // It uses 4500 only after an answer on 500, so either of the two can be blocked, in different places.
        var unclear = Check(Down(Healthy).With((HostFacts _) => Host(500)), "ports");
        Assert.Equal("Azure does not answer on UDP 500 or 4500.", unclear.Text);
        Assert.StartsWith("Something between this host and Azure drops the packets.", unclear.Advice);
        Assert.EndsWith("something in 'lab1-GW1' or on this host drops UDP 4500.", unclear.Advice);

        var rule = "Rule 'DenyUdp' of the security group 'nsg-host' blocks UDP 4500 from this host.";
        var inAzure = Check(Down(Healthy).With((HostFacts h) => h with { IsInAzure = true, Azure = new AzureHostFacts { MachineId = "m", Blocks = [rule] } }), "ports");
        Assert.Equal((CheckResult.Problem, rule), (inAzure.Result, inAzure.Text));
    }

    [Fact]
    public void AnAnswerFromAzure_ProvesThePorts_AndAWrongAddressMakesThemUnknown()
    {
        Assert.Equal(CheckResult.Fine, Check(Down(Healthy, 13801), "ports").Result);
        Assert.Equal(CheckResult.Fine, Check(Down(Healthy, 0, AttemptProgress.Answered), "ports").Result);

        // Azure does not answer an address it does not know, so the ports are not to blame.
        var moved = Down(Healthy) with { PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.20")], Source = PublicAddressSource.Machine }) };
        Assert.Equal(CheckResult.NotChecked, Check(moved, "ports").Result);
        Assert.Equal("public-address", LinkDiagnoser.Diagnose(Link, moved).Cause!.Id);

        // Where something answers such an address, it answers with the key and the settings of nobody.
        foreach (var (error, id) in ((long, string)[])[(13801, "shared-key"), (13868, "encryption")])
        {
            var stranger = Down(Healthy, error) with { PublicAddress = moved.PublicAddress };
            Assert.Equal(CheckResult.NotChecked, Check(stranger, id).Result);
            Assert.Equal(["public-address", LinkDiagnosis.TunnelId], LinkDiagnoser.Diagnose(Link, stranger).Problems.Select(p => p.Id));
        }

        // The same for an interface that connects to another server: what happens there says nothing about Azure.
        foreach (var (error, id) in ((long, string)[])[(809, "ports"), (13801, "shared-key"), (13868, "encryption")])
        {
            var elsewhere = Down(Healthy, error).With((GatewayMachineFacts m) => m with { Interfaces = [m.Interfaces[0] with { Destinations = ["203.0.113.250"] }] });
            Assert.Equal(CheckResult.NotChecked, Check(elsewhere, id).Result);
            Assert.Equal(["interface", LinkDiagnosis.TunnelId], LinkDiagnoser.Diagnose(Link, elsewhere).Problems.Select(p => p.Id));
        }
    }

    // ---- causes that only the user can solve ----

    [Fact]
    public void AMachineThatIsOffOrGone_IsTheCause()
    {
        HostVirtualMachine machine = new() { Id = ScriptSandbox.Machine.Id.ToString("D"), Name = "lab1-GW1", State = VmState.Off };
        LinkFacts With(params HostVirtualMachine[] machines) => Healthy.WithHost(HostWithNat with { Parts = HostNetworkParts.Machines, Machines = machines }) with
        {
            Machine = Reading.Unknown<GatewayMachineFacts>("It is not running."), Connection = Reading.Of(Healthy.Connection.Value! with { Status = "NotConnected" }),
        };

        Assert.Equal("The gateway machine 'lab1-GW1' is not running (Off).", LinkDiagnoser.Diagnose(Link, With(machine)).Cause!.Text);
        Assert.Contains("no longer exists", LinkDiagnoser.Diagnose(Link, With()).Cause!.Text);
    }

    [Fact]
    public void AnAddressThatChangesFromRequestToRequest_CannotBeRepairedHere()
    {
        var facts = Down(Healthy) with { PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.7"), A("198.51.100.8")], Source = PublicAddressSource.Machine }) };

        var check = Check(facts, "public-address");

        Assert.Equal((CheckResult.Problem, LinkAspects.None), (check.Result, check.Repair));
        Assert.Contains("one address that stays", check.Advice);
    }

    [Fact]
    public void AnAddressThatMayBeRight_IsQuestioned_ButNotCorrected()
    {
        static Reading<PublicAddressFacts> SeenFrom(PublicAddressSource source) => Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.20")], Source = source });
        static void AssertOnlyQuestioned(LinkFacts facts, LinkDefinition link)
        {
            var diagnosis = LinkDiagnoser.Diagnose(link, facts);
            var check = diagnosis.Checks.Single(c => c.Id == "public-address");
            Assert.Equal((CheckResult.Warning, LinkAspects.None), (check.Result, check.Repair));
            Assert.Equal(A("198.51.100.7"), diagnosis.Wanted.HyperV.PublicEndpoint.Address);
        }

        // The user knows that the VPN leaves through another address than web requests.
        var entered = Link with { HyperV = Link.HyperV with { PublicEndpoint = new PublicEndpoint { Address = A("198.51.100.7"), Source = PublicAddressSource.Entered } } };
        AssertOnlyQuestioned(Down(Healthy) with { PublicAddress = SeenFrom(PublicAddressSource.Machine) }, entered);

        // Only this host could be asked, and nobody knows whether the machine leaves through it.
        AssertOnlyQuestioned(Healthy.With((ConnectionFacts c) => c with { Status = "NotConnected" }) with
        {
            Machine = Reading.Unknown<GatewayMachineFacts>("No credential is stored."), PublicAddress = SeenFrom(PublicAddressSource.Host),
        }, Link);

        // With the NAT of this host, its address is the right one.
        Assert.Equal(LinkAspects.LocalGateway, Check(Down(Healthy) with { PublicAddress = SeenFrom(PublicAddressSource.Host) }, "public-address").Repair);
    }

    [Fact]
    public void AnAddressThatChangesUnderATunnel_IsNamedBeforeWindowsNoticesIt_UnlessTheUserEnteredIt()
    {
        var facts = Healthy with { PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.20")], Source = PublicAddressSource.Machine }) };
        var diagnosis = LinkDiagnoser.Diagnose(Link, facts);
        var check = diagnosis.Checks.Single(c => c.Id == "public-address");

        Assert.Equal((CheckResult.Warning, LinkAspects.LocalGateway), (check.Result, check.Repair));
        Assert.Equal(A("198.51.100.20"), diagnosis.Wanted.HyperV.PublicEndpoint.Address);

        var entered = Link with { HyperV = Link.HyperV with { PublicEndpoint = new PublicEndpoint { Address = A("198.51.100.7"), Source = PublicAddressSource.Entered } } };
        Assert.Equal(CheckResult.Fine, Check(facts, "public-address", entered).Result);
    }

    [Fact]
    public void ADnsNameThatLeadsElsewhere_IsNamed()
    {
        var facts = Down(Healthy).With((LocalGatewayFacts l) => l with { Address = null, DnsName = "lab.contoso.com" }) with
        {
            DnsNameAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.99")], Source = PublicAddressSource.Entered }),
        };

        Assert.Equal("The name lab.contoso.com leads to 198.51.100.99, but the public address is 198.51.100.7.", Check(facts, "public-address").Text);
    }

    [Fact]
    public void ARealOverlap_NamesBothRanges_AndNoPlanPretendsToSolveIt()
    {
        var check = Check(Healthy.With((NetworkFacts n) => n with { AddressSpace = [AzureRange, P("192.168.100.0/26")] }), "overlap");

        Assert.Equal((CheckResult.Problem, LinkAspects.None), (check.Result, check.Repair));
        Assert.Contains("192.168.100.0/24 (the lab network 'lab1') overlaps 192.168.100.0/26 (the virtual network 'vnet-hub')", check.Text);
    }

    [Fact]
    public void TheRangeOfALabThatIsGone_CanLeaveTheLink_ButNotThatOfALabWhoseDefinitionIsNotUsed()
    {
        // Azure uses addresses of 'lab1', and only 'lab2' is known.
        var link = Link with { Labs = ["lab1", "lab2"], HyperV = Link.HyperV with { Networks = [LabRange, P("192.168.110.0/24")] } };
        var gone = Healthy.With((LocalGatewayFacts l) => l with { Networks = link.HyperV.Networks })
            .With((NetworkFacts n) => n with { AddressSpace = [AzureRange, P("192.168.100.0/26")] }) with { LabNetworks = [Healthy.LabNetworks[1]] };
        Assert.Equal(LinkAspects.LocalGateway, Check(gone, "overlap", link).Repair);

        LinkFacts Damaged(string lab) => gone with { LabProblems = new Dictionary<string, string> { [lab] = $"The definition of lab '{lab}' cannot be read." } };
        Assert.Equal(LinkAspects.None, Check(Damaged("lab1"), "overlap", link).Repair);
        Assert.Equal(CheckResult.Warning, Check(Damaged("lab1"), "lab-definition", link).Result);

        // One that has nothing to do with the link changes nothing.
        Assert.Equal(LinkAspects.LocalGateway, Check(Damaged("lab3"), "overlap", link).Repair);
        Assert.DoesNotContain(LinkDiagnoser.Diagnose(link, Damaged("lab3")).Checks, c => c.Id == "lab-definition");
    }

    [Fact]
    public void AHostInAzureWithoutAnAddressOfItsOwn_IsAWarningOnly()
    {
        var facts = Healthy.With((HostFacts h) => h with { IsInAzure = true, Azure = new AzureHostFacts { MachineId = "m", WayOut = AzureWayOut.Default } });

        Assert.Equal(CheckResult.Warning, Check(facts, "way-out").Result);
        Assert.Null(LinkDiagnoser.Diagnose(Link, facts).Cause);
    }

    [Fact]
    public void ANetworkThatOnlyAsksTheLabForNames_IsAWarning_BecauseAzureCannotMaintainTheGateway()
    {
        Assert.Equal(CheckResult.Warning, Check(Healthy.With((NetworkFacts n) => n with { DnsServers = ["192.168.100.10"] }), "network-dns").Result);
        Assert.Equal(CheckResult.Fine, Check(Healthy.With((NetworkFacts n) => n with { DnsServers = ["192.168.100.10", "10.0.1.5"] }), "network-dns").Result);
    }

    [Fact]
    public void ADnsServerInAzureThatCannotBeAsked_IsNamed()
    {
        var link = Link with { Names = new NameResolution { Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")])] } };
        var group = SimulatedAzure.Id("networkSecurityGroups", "nsg-dns");
        var facts = (Healthy with { LabMachines = [DcFacts with { Forwarders = [new ForwarderFacts("azure.contoso.com", ["10.0.1.5"])] }] })
            .With((NetworkFacts n) => n with { Subnets = [n.Subnets[0] with { SecurityGroupId = group }, .. n.Subnets.Skip(1)] })
            .With((AccessFacts a) => a with
            {
                SecurityGroups = [new SecurityGroupFacts { Id = group, Name = "nsg-dns", Rules = [new SecurityRuleFacts { Name = "DenyDns", Priority = 200, IsInbound = true, Allows = false, Protocol = "Udp", Sources = ["*"], Destinations = ["*"], SourcePorts = ["*"], DestinationPorts = ["53"] }] }],
            });

        Assert.Equal("Rule 'DenyDns' of the security group 'nsg-dns' blocks DNS requests from 192.168.100.0/24 to 10.0.1.5.", Check(facts, "names", link).Text);
        Assert.Contains("no range of the virtual network", Check(facts, "names", link with { Names = new NameResolution { Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("172.16.0.5")])] } }).Evidence.Concat([Check(facts, "names", link with { Names = new NameResolution { Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("172.16.0.5")])] } }).Text]).Aggregate((a, b) => a + b));
    }

    [Fact]
    public void ADnsServerThatGivesNoAnswer_IsNamed()
    {
        var link = Link with { Names = new NameResolution { Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")])] } };
        var stopped = Check(Healthy with { LabMachines = [DcFacts with { IsDnsSilent = true, Forwarders = [] }] }, "names", link);
        Assert.Equal((CheckResult.Problem, LinkAspects.None, "The DNS server of 'lab1-DC1' does not answer."), (stopped.Result, stopped.Repair, stopped.Text));

        // The one in Azure can only answer through the tunnel.
        var facts = Healthy with { LabMachines = [DcFacts with { Forwarders = [new ForwarderFacts("azure.contoso.com", ["10.0.1.5"]) { Silent = ["10.0.1.5"] }] }] };

        var check = Check(facts, "names", link);
        Assert.Equal((CheckResult.Problem, LinkAspects.None, "The DNS server 10.0.1.5 in Azure does not answer 'lab1-DC1'."), (check.Result, check.Repair, check.Text));
        Assert.NotEqual(CheckResult.Problem, Check(Down(facts), "names", link).Result);
    }

    [Fact]
    public void AUsersOwnRouter_IsJudgedByWhatAzureKnows()
    {
        var link = Link with { HyperV = Link.HyperV with { Gateway = null } };
        var facts = Healthy.With((ConnectionFacts c) => c with { Status = "NotConnected" }) with
        {
            Machine = Reading.Of<GatewayMachineFacts>(null), PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.20")], Source = PublicAddressSource.Host }),
        };

        var diagnosis = LinkDiagnoser.Diagnose(link, facts);

        Assert.DoesNotContain(diagnosis.Checks, c => c.Id is "machine" or "vpn-service" or "interface" or "lab-routes" or "ports");
        Assert.Equal(CheckResult.Warning, diagnosis.Checks.Single(c => c.Id == "public-address").Result);
        Assert.Contains("Compare the settings of your router", diagnosis.Cause!.Advice);
    }

    [Fact]
    public void ATunnelThatNothingExplains_SaysSo_WithWhatWindowsLogged()
    {
        var facts = Down(Healthy, 720).With((GatewayMachineFacts m) => m with { LastAttempt = AttemptProgress.Answered, Events = [new VpnEventFacts(20271, Now, "The connection was\r\nclosed.")] });

        var cause = LinkDiagnoser.Diagnose(Link, facts).Cause!;

        Assert.Equal((LinkDiagnosis.TunnelId, "The tunnel is down, and no check explains it."), (cause.Id, cause.Text));
        Assert.Contains(cause.Evidence, e => e.EndsWith("The connection was closed. (event 20271)"));
        Assert.Contains("Windows: Windows reports the error 720.", cause.Evidence);
    }

    [Fact]
    public void AMachineThatCannotBeLookedAt_LeavesTheCauseOpen()
    {
        var facts = Down(Healthy) with { Machine = Reading.Unknown<GatewayMachineFacts>("'lab1-GW1' cannot be reached. It has just started.") };

        var cause = LinkDiagnoser.Diagnose(Link, facts).Cause!;

        Assert.Equal((LinkDiagnosis.TunnelId, "The tunnel is down. The cause is not known, because 'lab1-GW1' could not be looked at."), (cause.Id, cause.Text));
        Assert.Contains("'lab1-GW1' cannot be reached. It has just started.", cause.Evidence);
    }

    [Fact]
    public void AMachineThatAzureAnswers_HasAWayOut_AlsoWhenTheAddressServiceIsBlocked()
    {
        var facts = Healthy with { PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.7")], Source = PublicAddressSource.Host, MachineProblem = "The operation has timed out." }) };
        string? CauseOf(long error, AttemptProgress attempt) => LinkDiagnoser.Diagnose(Link, Down(facts, error, attempt)).Cause?.Id;

        Assert.Equal("shared-key", CauseOf(13801, AttemptProgress.Unknown));
        Assert.Equal("ports", CauseOf(809, AttemptProgress.NoAnswerOn4500));
        Assert.Equal("way-out", CauseOf(809, AttemptProgress.NoAnswerOn500));
        Assert.Equal(CheckResult.Fine, Check(facts with { PublicAddress = Reading.Unknown<PublicAddressFacts>("Something answered in its place.") }, "way-out").Result);
    }

    [Fact]
    public void ATunnelThatNothingKeepsOpen_IsAWarning_BecauseAzureLosesTheLabInSilence()
    {
        var check = Check(Healthy.With((GatewayMachineFacts m) => m with { Pings = [] }), "interface");

        Assert.Equal((CheckResult.Warning, LinkAspects.Interface), (check.Result, check.Repair));
        Assert.StartsWith("Nothing keeps 'Azure-hub' open.", check.Text);
    }

    /// <param name="isLinked">The lab lists the network to the outside with its range, so the link has it too.</param>
    [Theory]
    [InlineData(false, true, CheckResult.Fine)]
    [InlineData(true, false, CheckResult.Fine)]
    [InlineData(true, true, CheckResult.Warning)]
    public void ANatThatTheLabNeedsForTheInternet_Stays(bool isLinked, bool hasOtherMachines, CheckResult expected)
    {
        var link = isLinked ? Link with { HyperV = Link.HyperV with { Networks = [LabRange, P("192.168.1.0/24")] } } : Link;
        var outside = new MachineAdapterFacts { Name = "External", Index = 9, Addresses = [Ipv4HostAddress.Parse("192.168.1.60/24")], HasNat = true };
        var facts = Healthy.With((GatewayMachineFacts m) => m with { Adapters = [.. m.Adapters, outside], DefaultGateway = A("192.168.1.1") });
        if (hasOtherMachines) facts = facts with { LabMachines = [.. facts.LabMachines, new LabMachineFacts { Machine = new(Guid.NewGuid(), "lab1-SRV1", "lab1"), Addresses = [Ipv4HostAddress.Parse("192.168.1.70/24")] }] };

        Assert.Equal(expected, Check(facts, "vpn-service", link).Result);
        Assert.DoesNotContain(LinkPlanner.Plan(Request(facts, KnownLink, link)).Steps, s => s.Id.StartsWith("machine:nat", StringComparison.Ordinal));
    }

    [Fact]
    public void ARepair_KeepsWhatSomeoneChangedInAzure()
    {
        // Someone resized the gateway and added a range since the link was made.
        var facts = Healthy.With((GatewayFacts g) => g with { Size = "VpnGw2AZ" }).With((LocalGatewayFacts l) => l with { Networks = [LabRange, P("192.168.120.0/24")] });

        var wanted = LinkDiagnoser.Diagnose(Link, facts).Wanted;

        Assert.Equal("VpnGw2AZ", wanted.Azure.GatewaySize);
        Assert.Equal([LabRange, P("192.168.120.0/24")], wanted.HyperV.Networks);
        Assert.DoesNotContain(LinkPlanner.Plan(Request(facts, KnownLink, wanted)).Changing(), id => id.StartsWith("azure:"));
    }
}

/// <summary>Breaks a working link in every way that a plan can repair, and repairs it.</summary>
public class LinkRepairTests : IDisposable
{
    private readonly SimulatedWorld _world = new();
    private ArmSimulator Arm => _world.Azure.Arm;
    private SimulatedInterface Tunnel => _world.Gateway.Interfaces["Azure-hub"];

    public void Dispose() => _world.Dispose();

    public static TheoryData<string, string> Causes => new()
    {
        { "the public address changed", "public-address" },
        { "the keys differ", "shared-key" },
        { "the VPN role is gone", "vpn-service" },
        { "the service is stopped", "vpn-service" },
        { "the service was never set up", "vpn-service" },
        { "the router has NAT on its adapter in the lab", "vpn-service" },
        { "the interface is gone", "interface" },
        { "the interface connects to another address", "interface" },
        { "a lab network is missing in Azure", "ranges" },
        { "an Azure range is missing in the tunnel", "ranges" },
        { "another network shares the gateway since", "ranges" },
        { "a lab machine lost its route", "lab-routes" },
        { "the encryption settings differ", "encryption" },
        { "Windows does not have Azure's encryption", "encryption" },
        { "the connection uses IKEv1", "connection" },
        { "only Azure may start", "connection" },
        { "the host's NAT is gone", "way-out" },
        { "the machine has no default gateway", "way-out" },
        { "the host lost its address in the lab", "way-out" },
        { "a range that no lab uses overlaps", "overlap" },
        { "the gateway failed", "gateway" },
        { "a security group is on the GatewaySubnet", "gateway-subnet" },
        { "a route table and a rule block the lab", "azure-access" },
        { "a forwarder is gone", "names" },
        { "the connection was deleted", "azure-end" },
        { "the lab was built again with another network", "ranges" },
    };

    private void Break(string what)
    {
        JsonNode Properties(string id) => Arm[id]!["properties"]!;
        JsonNode Subnet(string name) => Properties(Hub.Network)["subnets"]!.AsArray().Single(s => (string)s!["name"]! == name)!["properties"]!;

        switch (what)
        {
            case "the public address changed": _world.PublicAddress = "198.51.100.20"; break;
            case "the keys differ": Tunnel.Key = "another-key-of-this-test"; break;
            case "the VPN role is gone": _world.Gateway.HasVpnRole = _world.Gateway.HasSiteToSite = false; _world.Gateway.Interfaces.Clear(); break;
            case "the service is stopped": _world.Gateway.IsServiceStopped = true; break;
            case "the service was never set up": _world.Gateway.LacksTunnelPorts = true; break;
            case "the router has NAT on its adapter in the lab": _world.Gateway.NatAdapters.Add("Ethernet"); break;
            case "the interface is gone": _world.Gateway.Interfaces.Clear(); break;
            case "the interface connects to another address": Tunnel.Destination = "203.0.113.250"; break;
            case "a lab network is missing in Azure": Properties(Hub.LocalGateway)["localNetworkAddressSpace"]!["addressPrefixes"] = new JsonArray("192.168.77.0/24"); break;
            case "an Azure range is missing in the tunnel": Tunnel.Routes = []; break;
            case "another network shares the gateway since": AddPeer(usesGateway: true); break;
            case "a lab machine lost its route": _world.Dc.Routes.Clear(); break;
            case "the encryption settings differ":
                Properties(Hub.Gateway)["sku"]!["name"] = "VpnGw1AZ";
                Properties(Hub.Connection)["ipsecPolicies"] = Policy("AES256", "DHGroup14");
                break;
            case "Windows does not have Azure's encryption":
                Properties(Hub.Gateway)["sku"]!["name"] = "VpnGw1AZ";
                Properties(Hub.Connection)["ipsecPolicies"] = Policy("GCMAES256", "DHGroup14");
                break;
            case "the connection uses IKEv1": Properties(Hub.Connection)["connectionProtocol"] = "IKEv1"; break;
            case "only Azure may start": Properties(Hub.Connection)["connectionMode"] = "InitiatorOnly"; break;
            case "the host's NAT is gone": _world.Network = _world.Network with { NatNetworks = [] }; break;
            case "the machine has no default gateway": _world.Gateway.DefaultGateway = null; break;
            case "the host lost its address in the lab": _world.Network = Host.WithSwitch("lab1", null).WithNat("LabManager-NAT", "192.168.0.0/16"); break;
            case "a range that no lab uses overlaps": Properties(Hub.LocalGateway)["localNetworkAddressSpace"]!["addressPrefixes"] = new JsonArray("192.168.100.0/24", "10.0.4.0/24"); break;
            case "the gateway failed": Properties(Hub.Gateway)["provisioningState"] = "Failed"; break;
            case "a security group is on the GatewaySubnet":
                Arm.Add("networkSecurityGroups", "nsg-all", """{ "location": "westeurope", "properties": {} }""");
                Subnet("GatewaySubnet")["networkSecurityGroup"] = new JsonObject { ["id"] = SimulatedAzure.Id("networkSecurityGroups", "nsg-all") };
                break;
            case "a route table and a rule block the lab":
                Arm.Add("networkSecurityGroups", "nsg-web", """
                    { "location": "westeurope", "properties": { "securityRules": [ { "name": "DenyAll", "properties": { "priority": 4000, "direction": "Inbound", "access": "Deny", "protocol": "*",
                      "sourceAddressPrefix": "*", "sourcePortRange": "*", "destinationAddressPrefix": "*", "destinationPortRange": "*" } } ] } }
                    """);
                Arm.Add("routeTables", "rt-web", """
                    { "location": "westeurope", "properties": { "disableBgpRoutePropagation": true, "routes": [ { "name": "to-firewall", "properties": { "addressPrefix": "192.168.100.0/24", "nextHopType": "VirtualAppliance", "nextHopIpAddress": "10.0.0.4" } } ] } }
                    """);
                Subnet("machines")["networkSecurityGroup"] = new JsonObject { ["id"] = SimulatedAzure.Id("networkSecurityGroups", "nsg-web") };
                Subnet("machines")["routeTable"] = new JsonObject { ["id"] = SimulatedAzure.Id("routeTables", "rt-web") };
                break;
            case "a forwarder is gone": _world.Dc.Forwarders.Clear(); break;
            case "the connection was deleted": Arm.Remove(Hub.Connection); break;
            case "the lab was built again with another network":
                _world.LabRange = "192.168.150.0/24";
                _world.Network = Host.WithSwitch("lab1", "192.168.150.1/24").WithNat("LabManager-NAT", "192.168.0.0/16");
                foreach (var machine in _world.Machines)
                {
                    machine.Adapters[0] = machine.Adapters[0] with { Addresses = [machine.Adapters[0].Addresses[0].Replace(".100.", ".150.")] };
                    machine.DefaultGateway = "192.168.150.1";
                    machine.Routes.Clear();
                }
                break;
            default: throw new ArgumentException(what);
        }
    }

    /// <summary>Peers 'vnet-hub-lab' with the hub, which allows it to use its gateway.</summary>
    private void AddPeer(bool usesGateway, string more = "")
    {
        Arm[Hub.Network]!["properties"]!["virtualNetworkPeerings"] = new JsonArray(JsonNode.Parse($$"""
            { "name": "to-lab", "properties": { "remoteVirtualNetwork": { "id": "{{Hub.Network}}-lab" }, "peeringState": "Connected", "allowGatewayTransit": true,
              "remoteVirtualNetworkAddressSpace": { "addressPrefixes": ["10.9.0.0/16"] } } }
            """));
        Arm.Add("virtualNetworks", $"{ResourceIds.NameOf(Hub.Network)}-lab", $$"""
            { "location": "westeurope", "properties": { "addressSpace": { "addressPrefixes": ["10.9.0.0/16"] }, "virtualNetworkPeerings": [
              { "name": "to-hub", "properties": { "remoteVirtualNetwork": { "id": "{{Hub.Network}}" }, "peeringState": "Connected", "useRemoteGateways": {{(usesGateway ? "true" : "false")}} } }{{more}} ] } }
            """);
    }

    [Fact]
    public async Task APeeredNetwork_IsReachedOnlyWhenItsOwnSideUsesTheGateway()
    {
        await _world.LinkedAsync();
        LinkCheck? Shared(LinkDiagnosis diagnosis) => diagnosis.Checks.SingleOrDefault(c => c.Id == "shared-gateway");

        // One side allows it. That is what the owner of the other network forgets.
        AddPeer(usesGateway: false);
        var (diagnosis, facts) = await DiagnoseAsync();
        Assert.Equal([AzureRange], facts.Network.Value!.LinkedRanges);
        Assert.Equal((CheckResult.Warning, LinkAspects.None), (Shared(diagnosis)!.Result, Shared(diagnosis)!.Repair));
        Assert.StartsWith("Set the peering 'to-hub' of 'vnet-hub-lab' to use the gateway", Shared(diagnosis)!.Advice);

        // It uses the gateway of a third network, and Azure allows one.
        AddPeer(usesGateway: false, more: """, { "name": "to-other", "properties": { "remoteVirtualNetwork": { "id": "/x/virtualNetworks/other" }, "useRemoteGateways": true } }""");
        Assert.Null(Shared((await DiagnoseAsync()).Diagnosis));

        AddPeer(usesGateway: true);
        (diagnosis, _) = await DiagnoseAsync();
        Assert.Equal(CheckResult.Fine, Shared(diagnosis)!.Result);
        Assert.Equal("ranges", diagnosis.Cause?.Id);
    }

    [Fact]
    public async Task APeeredNetworkThatCannotBeRead_IsNotCalledReached_AndKeepsTheRoutesItHas()
    {
        await _world.LinkedAsync();
        AddPeer(usesGateway: true);
        var link = _world.Links[Link.Id].Link;
        Assert.True((await _world.RunAsync(await _world.PlanAsync(link))).Succeeded);
        Assert.Contains("10.9.0.0/16", _world.Dc.Routes.Keys);

        Arm.Refuse[$"GET {Hub.Network}-lab"] = (System.Net.HttpStatusCode.Forbidden, "AuthorizationFailed", "No permission.");
        var (diagnosis, facts) = await DiagnoseAsync();

        Assert.Equal([AzureRange], facts.Network.Value!.LinkedRanges);
        var check = diagnosis.Checks.Single(c => c.Id == "shared-gateway");
        Assert.Equal(CheckResult.NotChecked, check.Result);
        Assert.StartsWith("It is not known whether the link reaches 'vnet-hub-lab'.", check.Text);
        Assert.Empty((await _world.PlanAsync(link)).Changing());
    }

    [Fact]
    public async Task APublicRangeThatSomebodyAdded_IsNoProblemOfTheLink_AndNoRepairSendsTrafficThere()
    {
        await _world.LinkedAsync();
        Arm[Hub.Network]!["properties"]!["addressSpace"]!["addressPrefixes"]!.AsArray().Add("20.0.0.0/8");
        async Task<LinkEntry> FindAsync() => Assert.Single((await _world.Service.ListAsync(default)).Links);
        async Task<LinkDiagnosis> LookAsync() => (await _world.Service.DiagnoseAsync(await FindAsync(), null, default)).Diagnosis;
        static LinkCheck Public(LinkDiagnosis diagnosis) => diagnosis.Checks.Single(c => c.Id == "public-ranges");

        var now = await LookAsync();
        Assert.Empty(now.Problems);
        Assert.Equal((CheckResult.Warning, LinkAspects.None), (Public(now).Result, Public(now).Repair));
        Assert.StartsWith("The virtual network 'vnet-hub' has the range 20.0.0.0/8, which is not private. The link does not use it", Public(now).Text);

        _world.Dc.Routes.Clear();
        Assert.True((await _world.RunAsync(await _world.Service.PlanRepairAsync(await FindAsync(), LinkAspects.Link, KeySource.Generated, null, default))).Succeeded);
        Assert.Equal(["10.0.0.0/16"], _world.Dc.Routes.Keys);
        Assert.Equal(["10.0.0.0/16:100"], _world.Gateway.Interfaces.Values.Single().Routes);

        // Only the user decides that the lab goes there. After that, a lost route is a problem like any other.
        Assert.True((await _world.RunAsync(await _world.Service.PlanChangeAsync(await FindAsync(), link => link, null, default))).Succeeded);
        Assert.Equal(["10.0.0.0/16", "20.0.0.0/8"], _world.Dc.Routes.Keys.Order());
        Assert.Equal(CheckResult.Fine, Public(await LookAsync()).Result);
        _world.Dc.Routes.Remove("20.0.0.0/8");
        Assert.Equal("lab-routes", (await LookAsync()).Cause?.Id);
    }

    private static JsonArray Policy(string ike, string group) => new(new JsonObject
    {
        ["saLifeTimeSeconds"] = 27000, ["saDataSizeKilobytes"] = 102400000, ["ipsecEncryption"] = "GCMAES256", ["ipsecIntegrity"] = "GCMAES256",
        ["ikeEncryption"] = ike, ["ikeIntegrity"] = "SHA256", ["dhGroup"] = group, ["pfsGroup"] = "None",
    });

    private async Task<(LinkDiagnosis Diagnosis, LinkFacts Facts)> DiagnoseAsync()
    {
        var link = _world.Links[Link.Id].Link;
        var facts = await _world.ReadAsync(link);
        return (LinkDiagnoser.Diagnose(link, facts), facts);
    }

    [Theory]
    [MemberData(nameof(Causes))]
    public async Task ACause_IsFound_AndAfterTheRepairTheLinkIsHealthy(string what, string cause)
    {
        var link = Link with { Names = new NameResolution { Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")])] } };
        Assert.True((await _world.RunAsync(await _world.PlanAsync(link))).Succeeded);

        Break(what);
        _world.Redial();
        var (diagnosis, facts) = await DiagnoseAsync();

        Assert.True(cause == diagnosis.Cause?.Id, $"{diagnosis.Cause?.Id}: {diagnosis.Summary}");
        Assert.NotEqual(LinkAspects.None, diagnosis.Cause!.Repair);

        var plan = LinkPlanner.Plan(Request(facts, _world.Links[Link.Id], diagnosis.Wanted) with { Aspects = diagnosis.Repair });
        Assert.Empty(plan.Blockers);
        var result = await _world.RunAsync(plan);
        Assert.True(result.Succeeded, result.Error);

        var (after, _) = await DiagnoseAsync();
        Assert.True(after.IsConnected);
        Assert.Empty(after.Problems.Select(p => $"{p.Id}: {p.Text}"));
    }

    [Fact]
    public async Task ADiagnosisDuringAnAttempt_WaitsForItsResult_ButNotForEver()
    {
        await _world.LinkedAsync();
        Tunnel.Key = "another-key-of-this-test";
        _world.Redial();
        var entry = Assert.Single((await _world.Service.ListAsync(default)).Links);

        Tunnel.LooksUntilResult = 3;
        Assert.Equal("shared-key", (await _world.Service.DiagnoseAsync(entry, null, default)).Diagnosis.Cause?.Id);

        Tunnel.LooksUntilResult = 100;
        var cause = (await _world.Service.DiagnoseAsync(entry, null, default)).Diagnosis.Cause!;
        Assert.Equal((LinkDiagnosis.TunnelId, "The tunnel is down, and Windows is still trying to connect."), (cause.Id, cause.Text));
        Assert.StartsWith("Check it again in a minute.", cause.Advice);
        Assert.DoesNotContain(cause.Evidence, e => e.Contains("910"));
    }

    [Fact]
    public async Task AMachineThatGetsNoAnswerFromTheInternet_SaysWhatWindowsSaidThere()
    {
        await _world.LinkedAsync();
        _world.Gateway.DefaultGateway = null;
        _world.Redial();

        var check = (await DiagnoseAsync()).Diagnosis.Checks.Single(c => c.Id == "way-out");
        Assert.Equal(["Default gateway: none.", "It asked api.ipify.org for its public address, and Windows said: No answer."], check.Evidence);
    }

    [Fact]
    public async Task WithoutTheListOfMachines_ALabDoesNotLookEmpty()
    {
        await _world.LinkedAsync();
        _world.MachinesProblem = "Hyper-V did not answer in time.";

        var check = (await DiagnoseAsync()).Diagnosis.Checks.Single(c => c.Id == "lab-routes");

        Assert.Equal(CheckResult.NotChecked, check.Result);
        Assert.Equal("'lab1-DC1' was not looked at: The machines of this host could not be read. Hyper-V did not answer in time.", Assert.Single(check.Evidence));
    }

    [Theory]
    [InlineData(LinkAspects.Key, "shared-key")]
    [InlineData(LinkAspects.Gateway, "gateway")]
    public async Task WhatShouldChangeAlthoughTheLinkWorks_IsAWarning(LinkAspects repair, string id)
    {
        await _world.LinkedAsync();
        if (id == "shared-key") Arm.Keys[Hub.Connection] = Tunnel.Key = "Somepass1";
        else Arm[Hub.Gateway]!["properties"]!["sku"]!["name"] = "VpnGw1";

        var (diagnosis, facts) = await DiagnoseAsync();
        var check = diagnosis.Checks.Single(c => c.Id == id);

        Assert.Equal((CheckResult.Warning, repair), (check.Result, check.Repair));
        Assert.Null(diagnosis.Cause);
        Assert.True((await _world.RunAsync(LinkPlanner.Plan(Request(facts, _world.Links[Link.Id], diagnosis.Wanted) with { Aspects = check.Repair }))).Succeeded);
        Assert.Equal(CheckResult.Fine, (await DiagnoseAsync()).Diagnosis.Checks.Single(c => c.Id == id).Result);
    }
}
