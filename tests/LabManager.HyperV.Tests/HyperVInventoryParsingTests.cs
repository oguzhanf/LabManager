using LabManager.Core.Models;
using LabManager.HyperV;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Unit tests for the WMI string parsing, which is where the fiddly logic lives.
/// These need no Hyper-V host.
/// </summary>
public class HyperVInventoryParsingTests
{
    [Theory]
    [InlineData(@"Microsoft:02308452-92FB-432B-A339-39845DE5123C\4764334D-D0DA-4E1D-B2C9-1D1C9C4E1E1C",
                "02308452-92FB-432B-A339-39845DE5123C")]
    [InlineData(@"Microsoft:02308452-92FB-432B-A339-39845DE5123C",
                "02308452-92FB-432B-A339-39845DE5123C")]
    public void VmIdFromInstanceId_ExtractsTheVmGuid(string instanceId, string expected) =>
        Assert.Equal(expected, HyperVInventory.VmIdFromInstanceId(instanceId));

    [Theory]
    [InlineData(@"Microsoft:Definition\6A45335D-4C3A-44B7-B61F-C9808BBDF8ED\Default")]
    [InlineData(@"Microsoft:Definition\B637F347-6A0E-4DEC-AF52-BD70CB80A21D\Maximum")]
    public void VmIdFromInstanceId_RejectsDefinitionTemplates(string instanceId)
    {
        // Hyper-V settings classes return template rows alongside real instances.
        // Treating a template as a VM would invent machines that do not exist.
        Assert.Null(HyperVInventory.VmIdFromInstanceId(instanceId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NotAMicrosoftInstanceId")]
    [InlineData(@"Microsoft:not-a-guid\thing")]
    public void VmIdFromInstanceId_RejectsMalformedInput(string? instanceId) =>
        Assert.Null(HyperVInventory.VmIdFromInstanceId(instanceId));

    [Fact]
    public void ExtractSwitchId_ReadsNameFromSwitchReference()
    {
        string[] hostResource =
        [
            @"\\HOST\root\virtualization\v2:Msvm_VirtualEthernetSwitch.CreationClassName=""Msvm_VirtualEthernetSwitch"",Name=""0A1B5A75-A539-485E-8897-2C419875132C""",
        ];

        Assert.Equal("0A1B5A75-A539-485E-8897-2C419875132C",
            HyperVInventory.ExtractSwitchId(hostResource));
    }

    [Fact]
    public void ExtractSwitchId_IgnoresNonSwitchReferences()
    {
        string[] hostResource =
        [
            @"\\HOST\root\virtualization\v2:Msvm_ExternalEthernetPort.DeviceID=""Ethernet""",
        ];

        Assert.Null(HyperVInventory.ExtractSwitchId(hostResource));
    }

    [Fact]
    public void ExtractSwitchId_HandlesEmptyInput()
    {
        Assert.Null(HyperVInventory.ExtractSwitchId(null));
        Assert.Null(HyperVInventory.ExtractSwitchId([]));
    }

    [Fact]
    public void ExtractQuotedValue_ReadsTheRequestedKey()
    {
        const string reference =
            @"Msvm_SyntheticEthernetPortSettingData.InstanceID=""Microsoft:ABC\DEF""";

        Assert.Equal(@"Microsoft:ABC\DEF",
            HyperVInventory.ExtractInstanceIdFromReference(reference));
    }

    [Fact]
    public void ExtractQuotedValue_ReturnsNullForMissingKey() =>
        Assert.Null(HyperVInventory.ExtractQuotedValue(@"Foo.Bar=""baz""", "Name"));

    [Fact]
    public void ExtractQuotedValue_DoesNotMatchALongerKeyEndingInTheSameText()
    {
        // A naive substring search for `Name="` also matches `CreationClassName="`,
        // which returned the class name where a switch id was expected.
        const string reference =
            @"Msvm_VirtualEthernetSwitch.CreationClassName=""Msvm_VirtualEthernetSwitch"",Name=""THE-ID""";

        Assert.Equal("THE-ID", HyperVInventory.ExtractQuotedValue(reference, "Name"));
    }

    [Fact]
    public void ExtractQuotedValue_ReturnsNullWhenOnlyALongerKeyMatches() =>
        Assert.Null(HyperVInventory.ExtractQuotedValue(
            @"Foo.CreationClassName=""Bar""", "Name"));

    [Theory]
    [InlineData(2, VmState.Running)]
    [InlineData(3, VmState.Off)]
    [InlineData(32768, VmState.Paused)]
    [InlineData(32769, VmState.Saved)]
    [InlineData(32770, VmState.Starting)]
    [InlineData(32771, VmState.SnapshotInProgress)]
    [InlineData(32772, VmState.Unknown)]
    [InlineData(32773, VmState.Saving)]
    [InlineData(32774, VmState.Stopping)]
    [InlineData(32775, VmState.Unknown)]
    [InlineData(32776, VmState.Pausing)]
    [InlineData(32777, VmState.Resuming)]
    [InlineData(99999, VmState.Unknown)]
    public void MapState_MapsHyperVEnabledStateValues(int enabledState, VmState expected) =>
        Assert.Equal(expected, HyperVInventory.MapState((ushort)enabledState));

    [Theory]
    [InlineData("Microsoft:Hyper-V:System:Realized", true)]
    [InlineData("Microsoft:Hyper-V:Snapshot:Realized", false)]
    [InlineData("Microsoft:Hyper-V:System:Planned", false)]
    [InlineData(null, false)]
    public void IsRealizedSystem_AcceptsOnlyTheRunningConfiguration(string? type, bool expected) =>
        Assert.Equal(expected, HyperVInventory.IsRealizedSystem(type));

    [Fact]
    public void MapState_HandlesNull() =>
        Assert.Equal(VmState.Unknown, HyperVInventory.MapState(null));
}
