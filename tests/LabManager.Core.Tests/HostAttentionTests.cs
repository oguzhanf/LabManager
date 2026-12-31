using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

public class HostAttentionTests
{
    private static LabMachine Machine(string name, string ip = "") => new()
    {
        Name = name,
        NetworkAdapters = [new LabNetworkAdapter { SwitchName = "net", Ipv4Address = ip, Ipv4PrefixLength = 24 }],
    };

    private static Lab Lab(string name, params LabMachine[] machines) =>
        new() { Name = name, DirectoryPath = $@"C:\Labs\{name}", Machines = [.. machines] };

    private static HostVirtualMachine OnHost(string name, string ip = "", string id = "") => new()
    {
        Id = id.Length > 0 ? id : name,
        Name = name,
        State = VmState.Running,
        NetworkAdapters = [new HostNetworkAdapter { Name = "nic", SwitchName = "net", GuestIpAddresses = ip.Length > 0 ? [ip] : [] }],
    };

    private static IReadOnlyList<AttentionItem> Find(IReadOnlyList<Lab> labs, params HostVirtualMachine[] host) =>
        HostAttention.Find(LabInventoryBuilder.Build(labs, host));

    [Fact]
    public void AHealthyHost_HasNothingToSay()
    {
        Assert.Empty(Find([Lab("lab1", Machine("dc1", "10.0.0.1"))], OnHost("dc1", "10.0.0.1")));
    }

    [Fact]
    public void ProblemsComeFirst_AndHintsLast()
    {
        var found = Find(
        [
            Lab("lab3", Machine("never-deployed")),
            Lab("lab2", Machine("dc2"), Machine("gone")),
            new Lab { Name = "broken", DirectoryPath = @"C:\Labs\broken", ParseError = "bad xml" },
        ], OnHost("dc2"));

        Assert.Equal(["broken cannot be read", "lab2 is partly deployed", "lab3 may be a leftover"], found.Select(f => f.Title));
        Assert.Contains("gone", found[1].Message);
        Assert.Equal(("LabDetail", "lab2"), (found[1].PageTag, found[1].PageParameter));
    }

    /// <summary>Everything that works on labs refuses these, so the user has to hear of them before he tries.</summary>
    [Fact]
    public void LabsThatOthersCanChange_AreOneEntry_ThatLeadsToWhatHelps()
    {
        static Lab Foreign(string name) =>
            new() { Name = name, DirectoryPath = name, Machines = [Machine(name + "-dc1")], TrustProblem = "Lab.xml: everybody can write to it" };

        var one = Assert.Single(Find([Foreign("lab1")], OnHost("lab1-dc1")));
        Assert.Equal(("lab1 is not used", "Capabilities", TrustedDefinition.Capability), (one.Title, one.PageTag, one.PageParameter));

        var many = Assert.Single(Find([Foreign("lab1"), Foreign("lab2")], OnHost("lab1-dc1"), OnHost("lab2-dc1")));
        Assert.StartsWith("2 labs", many.Title);
        Assert.Contains("lab1, lab2", many.Message);
    }

    [Fact]
    public void ADifferentAddress_NamesBothAddresses_AndManyAreOneEntry()
    {
        var one = Assert.Single(Find([Lab("lab1", Machine("web1", "10.0.0.4"))], OnHost("web1", "10.0.0.87")));
        Assert.Contains("10.0.0.87", one.Message);
        Assert.Contains("10.0.0.4", one.Message);

        var names = Enumerable.Range(1, 5).Select(i => $"vm{i}").ToList();
        var many = Assert.Single(Find(
            [Lab("lab1", [.. names.Select(n => Machine(n, "10.0.0.4"))])], [.. names.Select(n => OnHost(n, "10.0.0.87"))]));
        Assert.StartsWith("5 machines", many.Title);
    }

    [Fact]
    public void WhenHyperVDoesNotAnswer_NothingIsCalledMissingOrALeftover()
    {
        var overview = LabInventoryBuilder.Build([Lab("lab1", Machine("dc1"))], [], hostStateKnown: false);

        Assert.Empty(HostAttention.Find(overview));
    }
}
