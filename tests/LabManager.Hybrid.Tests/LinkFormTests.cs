using LabManager.Core.Inventory;
using LabManager.Core.Networking;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using static LabManager.Core.Tests.SampleNetwork;
using static LabManager.Hybrid.Tests.SampleLink;

namespace LabManager.Hybrid.Tests;

/// <summary>What the pages work with: the form for a link, the state of a link from both ends, and the items on Home.</summary>
public class LinkFormTests : IDisposable
{
    private static readonly MachineRef Router = new(Guid.Parse("6f1c8a52-0c1b-4b6e-9f1e-0a5d6c1f0031"), "lab1-RT1", "lab1");

    private readonly SimulatedWorld _world = new();

    private static LabChoice Lab1 { get; } = new()
    {
        Name = "lab1", Networks = [new LabNetworkFacts { Lab = "lab1", Name = "lab1", Range = LabRange }],
        Machines = [new(Router, "Windows Server 2022", true, true, null), new(ScriptSandbox.Machine, "Windows Server 2022", true, false, null)],
        DnsServers = [new DnsServerChoice("lab1-DC1", "contoso.com", A("192.168.100.10"), Machine: Dc)],
    };

    private static LabChoice Lab2 { get; } = new()
    {
        Name = "lab2", Networks = [new LabNetworkFacts { Lab = "lab2", Name = "lab2", Range = P("192.168.110.0/24") }],
        Machines = [new(new MachineRef(Guid.NewGuid(), "lab2-CL1", "lab2"), "Windows 11", true, false, "It does not run Windows Server.")],
    };

    private static NetworkChoice Network { get; } = new()
    {
        Network = Unlinked.Network.Value!,
        Adapters =
        [
            new AzureAdapterFacts { Id = "nic-dns1", Name = "nic-dns1", SubnetId = "s", MachineId = "/machines/hub-dns1", Addresses = [A("10.0.1.5")] },
            new AzureAdapterFacts { Id = "nic-web1", Name = "nic-web1", SubnetId = "s", MachineId = "/machines/hub-web1", Addresses = [A("10.0.1.6")] },
        ],
    };

    public void Dispose() => _world.Dispose();

    // ---- the form ----

    [Fact]
    public void ANewLink_StartsWithTheBestMachine_AndSaysWhatIsStillMissing()
    {
        var form = new LinkForm([Lab1, Lab2]);
        Assert.Equal("Choose a virtual network.", form.Missing);
        form.Network = Network;
        Assert.Equal("Choose at least one lab.", form.Missing);

        // A lab without a server can be linked by a router of the user, or by a machine of another lab.
        form.Choose(Lab2, true);
        Assert.Equal("None of the chosen labs has a machine that can end the tunnel.", form.Missing);
        form.UsesOwnRouter = true;
        Assert.StartsWith("The public address of this side is not known.", form.Missing);
        form.UsesOwnRouter = false;
        form.Choose(Lab1, true);
        Assert.Equal(Router, form.Machine!.Machine);

        form.Seen = new PublicAddressFacts { Addresses = [A("198.51.100.7"), A("198.51.100.8")], Source = PublicAddressSource.Machine };
        Assert.Contains("198.51.100.7 or 198.51.100.8", form.Missing);
        form.EndpointChoice = EndpointChoice.Address;
        form.AddressText = "198.51.100";
        Assert.Equal("Enter the public address of this side.", form.Missing);
        form.EndpointChoice = EndpointChoice.DnsName;
        form.DnsNameText = "lab.contoso.com ";
        Assert.Null(form.Missing);
        Assert.Equal("lab.contoso.com", form.ToChoices().PublicEndpoint.DnsName);

        // The choice of a machine lasts as long as its lab is chosen.
        form.ChooseMachine(form.Machines.Single(m => m.Machine == ScriptSandbox.Machine));
        Assert.Equal(ScriptSandbox.Machine, form.ToChoices().Gateway);
        form.Choose(Lab1, false);
        Assert.Null(form.Machine);
    }

    [Fact]
    public void ALabThatCannotBeLinked_SaysWhyBeforeThePlanIsMade()
    {
        var form = new LinkForm([Lab1]) { Network = Network with { Network = Network.Network with { AddressSpace = [P("192.168.0.0/16")] } } };
        form.Choose(Lab1, true);

        Assert.StartsWith("192.168.100.0/24 overlaps 192.168.0.0/16 in Azure.", form.FindObstacle(Lab1));
        Assert.Equal(form.FindObstacle(Lab1), form.Missing);

        var damaged = new LinkForm([new LabChoice { Name = "lab1", Networks = [], Problem = "The definition of lab 'lab1' cannot be read." }]) { Network = Network };
        damaged.Choose(damaged.Labs[0], true);
        Assert.Equal("The definition of lab 'lab1' cannot be read.", damaged.Missing);
    }

    [Fact]
    public void Names_AreOfferedForWhatIsKnown_AndForADnsServerThatTheUserAdds()
    {
        var form = new LinkForm([Lab1]) { Network = Network, EndpointChoice = EndpointChoice.Address, AddressText = "198.51.100.7" };
        form.Choose(Lab1, true);

        // Nothing is known about the network, so its machines can only use the DNS servers of the lab. That is not done unasked.
        Assert.Equal([(NameDirection.AzureUsesLab, false), (NameDirection.AzureUsesLab, false)], form.Names.Select(n => (n.Direction, n.IsOn)));
        Assert.Equal("'hub-web1' in Azure asks 192.168.100.10 for all names", form.Names[1].Text);

        form.AddDnsServer("azure.contoso.com", A("10.0.1.5"), Network.Adapters[0]);
        Assert.Equal([(NameDirection.LabAsksAzure, true), (NameDirection.AzureAsksLab, true), (NameDirection.AzureUsesLab, false)], form.Names.Select(n => (n.Direction, n.IsOn)));

        form.SetName(form.Names[1].Id, false);
        form.SetName("nic-web1", true);
        var names = form.ToChoices().Names;
        Assert.Equal(("azure.contoso.com", A("10.0.1.5")), (names.Lab.Single().Zone, names.Lab.Single().Servers.Single()));
        Assert.Empty(names.Azure);
        Assert.Equal(("nic-web1", A("192.168.100.10")), (names.AzureAdapters.Single().AdapterId, names.AzureAdapters.Single().Servers.Single()));

        // The server belongs to its network.
        form.Network = Network with { Network = Network.Network with { Id = Network.Network.Id + "2" } };
        Assert.DoesNotContain(form.Names, n => n.Direction == NameDirection.LabAsksAzure);
    }

    [Fact]
    public void AChange_StartsFromTheLink_AndKeepsWhatTheFormDoesNotShow()
    {
        var behindTheLab = P("172.16.0.0/24");
        var forwarder = new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")]);
        var link = Link with { Names = new NameResolution { Lab = [forwarder] }, HyperV = Link.HyperV with { Networks = [LabRange, behindTheLab] } };
        var form = new LinkForm([Lab1, Lab2], new LinkEntry { Link = link, Record = KnownLink with { Link = link }, Origin = LinkOrigin.LabManager }) { Network = Network };

        Assert.Equal((ScriptSandbox.Machine, "198.51.100.7"), (form.Machine!.Machine, form.Endpoint!.ToString()));
        Assert.True(form.Names.Single(n => n.Direction == NameDirection.LabAsksAzure).IsOn);

        // Meanwhile someone changed the address and the encryption in Azure.
        var now = link with { Encryption = EncryptionSettings.Strong, HyperV = link.HyperV with { PublicEndpoint = new PublicEndpoint { Address = A("198.51.100.99") } } };
        form.Choose(Lab2, true);
        var changed = form.ApplyTo(now);
        Assert.Equal(["lab1", "lab2"], changed.Labs);
        Assert.Equal([LabRange, behindTheLab, P("192.168.110.0/24")], changed.HyperV.Networks);
        Assert.Equal((now.HyperV.PublicEndpoint, now.Encryption, now.Azure, now.HyperV.InterfaceName), (changed.HyperV.PublicEndpoint, changed.Encryption, changed.Azure, changed.HyperV.InterfaceName));
        Assert.Equal(forwarder, changed.Names.Lab.Single());

        form.Choose(Lab2, false);
        form.UsesOwnRouter = true;
        form.EndpointChoice = EndpointChoice.DnsName;
        form.DnsNameText = "lab.contoso.com";
        changed = form.ApplyTo(changed);
        Assert.Equal([LabRange, behindTheLab], changed.HyperV.Networks);
        Assert.Equal((null, "", "lab.contoso.com"), (changed.HyperV.Gateway, changed.HyperV.InterfaceName, changed.HyperV.PublicEndpoint.ToString()));
    }

    [Fact]
    public async Task AChange_LeavesAloneWhatSomeoneChangedInAzure()
    {
        await _world.LinkedAsync();
        _world.Azure.Arm[Hub.LocalGateway]!["properties"]!["localNetworkAddressSpace"]!["addressPrefixes"]!.AsArray().Add("172.16.0.0/24");
        var entry = Assert.Single((await _world.Service.ListAsync(default)).Links);

        var plan = await _world.Service.PlanChangeAsync(entry, link => link with { HostUsesLink = true }, null, default);

        Assert.Equal("Change the link 'lab1 to hub'", plan.Title);
        Assert.Equal([LabRange, P("172.16.0.0/24")], plan.Payload().Link.HyperV.Networks);
        Assert.Equal(["link", "route:10.0.0.0/16"], plan.Changing());
    }

    // ---- the state from both ends ----

    [Fact]
    public async Task TheGatewayMachine_KnowsBetterThanAzureWhetherTheTunnelIsUp()
    {
        await _world.LinkedAsync();
        var (service, updates) = (_world.Service, 0);
        service.Updated += (_, _) => updates++;

        Assert.True((await service.ListAsync(default)).Links[0].IsUp);
        _world.Gateway.Interfaces["Azure-hub"].IsConnected = false;
        _world.Gateway.Interfaces["Azure-hub"].LastError = 809;
        var link = (await service.ReadTunnelsAsync(null, default)).Links[0];
        Assert.Equal((false, "Not connected", true), (link.IsUp, link.StatusText, link.Connection!.IsConnected));

        // Reading only Azure again does not bring back what Azure still believes.
        Assert.False((await service.ListAsync(default)).Links[0].IsUp);
        Assert.Equal(3, updates);

        var item = Assert.Single(LinkAttention.Find(service.Latest, _ => false));
        Assert.Equal((AttentionLevel.Problem, "The link 'lab1 to hub' is down", link.Link.Id.ToString()), (item.Level, item.Title, item.PageParameter));
        Assert.Contains("UDP 500 or 4500", item.Message);
        Assert.Empty(LinkAttention.Find(service.Latest, _ => true));
    }

    [Fact]
    public void ALinkThatWorksOnARetiredGateway_AndOneThatIsNotFinished_AreListedToo()
    {
        LinkEntry entry = new() { Link = Link, Record = KnownLink, Origin = LinkOrigin.LabManager, Connection = Healthy.Connection.Value, Gateway = Healthy.Gateway.Value! with { Size = "VpnGw1" } };
        AttentionItem Only(LinkEntry e) => Assert.Single(LinkAttention.Find(new LinkList { ReadAt = Now, Links = [e] }, _ => false));

        Assert.Contains("until it has moved from VpnGw1 to VpnGw1AZ", Only(entry).Message);
        Assert.Contains("already costs money", Only(entry with { Connection = null, Gateway = Healthy.Gateway.Value }).Message);
        Assert.Empty(LinkAttention.Find(new LinkList { ReadAt = Now, Links = [entry with { Origin = LinkOrigin.Other, Record = null, Link = Link with { Labs = [] } }] }, _ => false));
    }
}
