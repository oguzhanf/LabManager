using LabManager.Core.Builder;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Core.Tests;

/// <summary>A lab on a switch of this host needs its addresses, this host as the gateway, and what others there have already.</summary>
public class SwitchFactsTests
{
    private static SwitchFacts Find(NetworkOverview host, string name) => SwitchFacts.From(host).Single(s => s.Name == name);

    /// <summary>A lab for a switch that machines of others are on.</summary>
    private static LabDraft DraftOn(SwitchFacts known, DraftSwitchType type = DraftSwitchType.Internal)
    {
        var draft = new LabDraft { Name = "lab2" };
        draft.UseSwitches([known]);
        draft.AddExistingNetwork(known.Name, type);
        return draft;
    }

    private static readonly SwitchFacts WithNat = new("lab-net") { Range = P("192.168.64.0/24"), Gateway = A("192.168.64.1"), InUse = [A("192.168.64.1"), A("192.168.64.4")] };

    [Fact]
    public void ASwitchWithNat_HasAGateway_AndKnowsWhatIsTaken()
    {
        var network = Host.WithDefaultSwitch().WithSwitch("lab1", "192.168.100.1/24").WithNat("shared", "192.168.100.0/23") with
        {
            DhcpScopes = [new DhcpScope { Network = P("192.168.100.0/24"), First = A("192.168.100.200"), Last = A("192.168.100.201") }],
        };
        var known = Find(new NetworkOverview(network, Deployed(Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10")))), "lab1");

        Assert.Equal(P("192.168.100.0/24"), known.Range);
        Assert.Equal(A("192.168.100.1"), known.Gateway);
        Assert.Equal(new[] { "192.168.100.1", "192.168.100.10", "192.168.100.200", "192.168.100.201" }.Select(A), known.InUse);
        Assert.False(known.GivesAddresses);
    }

    [Fact]
    public void WithoutNat_ThereIsNoGateway_AndAnswersOfWindowsAreNotOurs()
    {
        var host = new NetworkOverview(Host.WithDefaultSwitch().WithSwitch("lab1", "192.168.100.1/24"), new());

        Assert.Null(Find(host, "lab1").Gateway);
        Assert.Equal(P("192.168.100.0/24"), Find(host, "lab1").Range);

        // Windows changes its range after a restart, and gives out the addresses itself.
        Assert.Equal(new SwitchFacts("Default Switch") { GivesAddresses = true }, Find(host, "Default Switch"));
    }

    [Fact]
    public void Machines_GetAFreeAddress_AndThisHostAsTheirGateway()
    {
        var draft = DraftOn(WithNat);
        draft.AddMachine("Windows Server 2025 Datacenter");
        draft.AddMachine("Windows Server 2025 Datacenter");

        var script = LabScriptGenerator.Generate(draft);

        Assert.Contains("Add-LabVirtualNetworkDefinition -Name 'lab-net' -AddressSpace '192.168.64.0/24'", script);
        Assert.Contains("-Ipv4Address '192.168.64.5/24' -Ipv4Gateway '192.168.64.1'", script);
        Assert.Contains("-Ipv4Address '192.168.64.6/24' -Ipv4Gateway '192.168.64.1'", script);
        Assert.All(draft.Machines, m => Assert.Contains(DnsOf(m) + "(Get-LabConfigurationItem -Name DefaultDnsForwarder1), (Get-LabConfigurationItem -Name DefaultDnsForwarder2))", script));
        Assert.Contains("192.168.64.5/24, gateway 192.168.64.1",
            HostLabReview.Deploy(draft, LabDraftValidator.Validate(draft, new HostCapacity(), "Example-Passw0rd"), DateTimeOffset.UnixEpoch).Steps.SelectMany(s => s.Changes).Select(c => c.After).Single(t => t?.Contains(".64.5") == true));

        // AutomatedLab would replace the first DNS server by a router of the lab, which is not connected to the outside here.
        var router = draft.AddMachine("Windows Server 2025 Datacenter", "Routing");
        Assert.All(draft.Machines, m => Assert.Contains(DnsOf(m) + "(Get-LabConfigurationItem -Name DefaultDnsForwarder2))", LabScriptGenerator.Generate(draft)));
        draft.Machines.Remove(router);

        // The domain controller of a lab answers for names, and AutomatedLab knows it.
        draft.AddMachine("Windows Server 2025 Datacenter", "RootDC");
        Assert.DoesNotContain("DefaultDnsForwarder", LabScriptGenerator.Generate(draft));
    }

    /// <summary>AutomatedLab adds an address of its own to the servers of an adapter, so the script sets them when the machine is defined.</summary>
    private static string DnsOf(MachineDraft machine) => $"(Get-LabMachineDefinition -ComputerName '{machine.Name}').NetworkAdapters[0].Ipv4DnsServers = [AutomatedLab.IPAddress[]](";

    [Fact]
    public void AMachine_HasOnlyOneWayOut()
    {
        var draft = DraftOn(WithNat);
        draft.AddExistingNetwork("Uplink", DraftSwitchType.External, "Ethernet");
        draft.AddNetwork("inside", "192.168.90.0/24");
        var machine = draft.AddMachine("Windows Server 2025 Datacenter");
        var inside = draft.Connect(new NicDraft(), "inside");
        var nat = draft.Connect(new NicDraft(), "lab-net");
        machine.Nics.AddRange([inside, nat]);

        Assert.Equal(["", "192.168.64.1"], machine.Nics.Select(n => draft.GatewayOf(machine, n)));

        // What the user chooses for one adapter counts for the machine.
        inside.Gateway = "192.168.90.254";
        Assert.Equal(["192.168.90.254", ""], machine.Nics.Select(n => draft.GatewayOf(machine, n)));
        inside.Gateway = "";

        // A router of the lab comes before this host. AutomatedLab gives it to the others.
        var router = draft.AddMachine("Windows Server 2025 Datacenter", "Routing");
        router.Nics.AddRange([draft.Connect(new NicDraft(), "Uplink"), draft.Connect(new NicDraft(), "lab-net")]);
        Assert.Equal([NicAddressing.Dhcp, NicAddressing.Auto], router.Nics.Select(n => n.Addressing));
        Assert.All(draft.Machines, m => Assert.All(m.Nics, n => Assert.Equal("", draft.GatewayOf(m, n))));
    }

    [Fact]
    public void ChosenDnsServers_AreSetAfterwards_BecauseAutomatedLabReplacesThem()
    {
        var draft = DraftOn(WithNat);
        draft.Domains.Add("contoso.com");
        var controller = draft.AddMachine("Windows Server 2025 Datacenter", "RootDC");
        var member = draft.AddMachine("Windows Server 2025 Datacenter");
        controller.DomainName = member.DomainName = "contoso.com";
        member.Nics[0].Dns = "192.168.64.10, 192.168.64.1";

        var lines = LabScriptGenerator.Generate(draft).Split(Environment.NewLine);
        Assert.Equal($"(Get-LabMachineDefinition -ComputerName '{member.Name}').NetworkAdapters[0].Ipv4DnsServers = [AutomatedLab.IPAddress[]]('192.168.64.10', '192.168.64.1')",
            lines[Array.LastIndexOf(lines, "Add-LabMachineDefinition @machine") + 2]);
        Assert.Single(lines, l => l.Contains("NetworkAdapters["));

        // Whether these know the domain can only be said when the controller has one of the addresses.
        IEnumerable<ValidationIssue> Issues() => LabDraftValidator.Validate(draft, new HostCapacity(), "Example-Passw0rd").Issues.Where(i => i.Message.Contains("DNS servers"));
        Assert.Equal(IssueSeverity.Warning, Assert.Single(Issues()).Severity);
        (controller.Nics[0].Addressing, controller.Nics[0].Ipv4) = (NicAddressing.Static, "192.168.64.10/24");
        Assert.Empty(Issues());
    }

    [Fact]
    public void AnAddressThatSomebodyElseHas_IsRefused()
    {
        var draft = DraftOn(WithNat);
        var machine = draft.AddMachine("Windows Server 2025 Datacenter");
        (machine.Nics[0].Addressing, machine.Nics[0].Ipv4) = (NicAddressing.Static, "192.168.64.4/24");

        Assert.Contains(LabDraftValidator.Validate(draft, new HostCapacity(), "Example-Passw0rd").Errors, e => e.Message.Contains("192.168.64.4 is already used on 'lab-net'"));
    }
}
