using LabManager.Core.Builder;

namespace LabManager.Core.Tests;

public class LabDraftJsonTests
{
    [Fact]
    public void Parse_ReadsANetworkAndMachines_IgnoringCase()
    {
        var draft = LabDraftJson.Parse("""
            {
              "name": "demo", "osDiskGb": 60, "domains": ["contoso.com"],
              "networks": [{ "name": "net1", "switchType": "internal", "addressSpace": "192.168.90.0/24" }],
              "machines": [{
                "name": "dc1", "os": "Windows Server 2019 Datacenter (Desktop Experience)", "processors": 2, "memoryMb": 2048,
                "domainName": "contoso.com",
                "roles": [{ "name": "RootDC", "properties": { "ForestFunctionalLevel": "WinThreshold" } }],
                "nics": [{ "network": "net1", "addressing": "static", "ipv4": "192.168.90.10/24" }]
              }]
            }
            """);

        Assert.Equal("demo", draft.Name);
        Assert.Equal(60, draft.OsDiskGb);
        Assert.Equal(DraftSwitchType.Internal, draft.Networks.Single().SwitchType);
        var dc = draft.Machines.Single();
        Assert.Equal("RootDC", dc.Roles.Single().Name);
        Assert.Equal(NicAddressing.Static, dc.Nics.Single().Addressing);
        Assert.Equal("WinThreshold", dc.Roles.Single().Properties["ForestFunctionalLevel"]);
    }

    [Fact]
    public void Parse_ToleratesMissingAndNullLists()
    {
        var draft = LabDraftJson.Parse("""{ "name": "x", "machines": [{ "name": "m", "roles": null, "nics": null }], "networks": null }""");

        Assert.Empty(draft.Networks);
        Assert.Empty(draft.Machines.Single().Roles);
        Assert.Empty(draft.Machines.Single().Nics);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("""{ "networks": [{ "switchType": "Banana" }] }""")]
    public void Parse_RejectsWhatIsNotADraft_WithAFormatException(string json) =>
        Assert.Throws<FormatException>(() => LabDraftJson.Parse(json));

    [Fact]
    public void ParsedDraft_GoesThroughTheValidator_AndMissingFieldsAreReported()
    {
        var draft = LabDraftJson.Parse("""{ "name": "demo", "machines": [{ "name": "a", "os": "Nope" }] }""");

        var result = LabDraftValidator.Validate(draft, new HostCapacity { OperatingSystems = ["Windows Server 2019"] }, null);

        Assert.False(result.CanDeploy);
        Assert.NotEmpty(result.Errors);
    }
}
