using LabManager.Core.Models;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Adapter and switch-count rules, against rows recorded from a real host
/// (identifiers shortened to the ones that matter).
/// </summary>
public class NetworkAdapterAssemblerTests
{
    private const string Vm = "02308452-92FB-432B-A339-39845DE5123C";
    private const string Port = "5AA804C2-8F04-4CB2-BB03-14B99E2AB1FC";
    private const string Checkpoint = "7E1A33F0-0000-4000-8000-000000000001";
    private const string SwitchId = "0A1B5A75-A539-485E-8897-2C419875132C";

    private static string PortId(string owner, string port) => $@"Microsoft:{owner}\{port}";

    private static string ParentRef(string portInstanceId) =>
        $@"\\HOST\root\virtualization\v2:Msvm_SyntheticEthernetPortSettingData.InstanceID=""{portInstanceId.Replace(@"\", @"\\")}""";

    private static string[] SwitchRef(string switchId) =>
        [$@"\\HOST\root\virtualization\v2:Msvm_VirtualEthernetSwitch.CreationClassName=""Msvm_VirtualEthernetSwitch"",Name=""{switchId}"""];

    private static readonly string[] HostRef =
        [@"\\HOST\root\virtualization\v2:Msvm_ComputerSystem.CreationClassName=""Msvm_ComputerSystem"",Name=""HOST"""];

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        [SwitchId] = "externalswitch",
    };

    private static readonly HashSet<string> Realized = new(StringComparer.OrdinalIgnoreCase) { Vm };

    private static Dictionary<string, List<HostNetworkAdapter>> Assemble(
        PortRow[] ports, AllocationRow[] allocations, VlanRow[]? vlans = null) =>
        NetworkAdapterAssembler.Assemble(ports, allocations, vlans ?? [], Names, Realized);

    [Fact]
    public void ConnectedAdapter_ResolvesSwitchNameAndMac()
    {
        var id = PortId(Vm, Port);
        var result = Assemble(
            [new PortRow(id, "externalswitch", "0017FB000004", false)],
            [new AllocationRow(id + @"\C", ParentRef(id), SwitchRef(SwitchId))]);

        var nic = Assert.Single(result[Vm]);
        Assert.Equal("externalswitch", nic.SwitchName);
        Assert.Equal(SwitchId, nic.SwitchId);
        Assert.Equal(SwitchBinding.Connected, nic.Binding);
        Assert.Equal("0017FB000004", nic.MacAddress);
        Assert.Equal(Port, nic.AdapterId);
    }

    [Fact]
    public void DisconnectedAdapter_IsNotTheSameAsAnUnresolvableBinding()
    {
        var disconnectedId = PortId(Vm, "11111111-0000-4000-8000-000000000001");
        var unresolvedId = PortId(Vm, "22222222-0000-4000-8000-000000000002");

        var result = Assemble(
            [
                new PortRow(disconnectedId, "A", "", false),
                new PortRow(unresolvedId, "B", "", false),
            ],
            [
                // Not connected to anything: HostResource is empty.
                new AllocationRow(disconnectedId + @"\C", ParentRef(disconnectedId), []),
                // Bound to a switch id the inventory has no name for.
                new AllocationRow(unresolvedId + @"\C", ParentRef(unresolvedId),
                    SwitchRef("99999999-0000-4000-8000-000000000009")),
            ]);

        var nics = result[Vm].ToDictionary(n => n.Name);
        Assert.Equal(SwitchBinding.Disconnected, nics["A"].Binding);
        Assert.Equal(SwitchBinding.Unresolved, nics["B"].Binding);
        Assert.False(nics["A"].IsConnected);
        Assert.False(nics["B"].IsConnected);
        Assert.Equal("99999999-0000-4000-8000-000000000009", nics["B"].SwitchId);
    }

    [Fact]
    public void LegacyAdapter_IsMarkedLegacy()
    {
        var id = PortId(Vm, Port);
        var result = Assemble([new PortRow(id, "Legacy Network Adapter", "0017FB000005", true)], []);

        Assert.True(Assert.Single(result[Vm]).IsLegacy);
    }

    [Fact]
    public void CheckpointAndPlannedPorts_AreIgnored()
    {
        var result = Assemble(
            [
                new PortRow(PortId(Checkpoint, Port), "from checkpoint", "", false),
                new PortRow(PortId(Vm, Port), "real", "", false),
            ],
            []);

        Assert.Equal("real", Assert.Single(result[Vm]).Name);
        Assert.Single(result);
    }

    [Fact]
    public void AccessVlan_IsReadFromTheFeatureSettingOfTheSamePort()
    {
        var id = PortId(Vm, Port);
        var vlan = new VlanRow(id + @"\C\C885BFD1-ABB7-418F-8163-9F379C9F7166\D5CBAC25-D1CD-4B51-800C-4B93E1CA32C9",
            OperationMode: 1, AccessVlanId: 42, NativeVlanId: 0, TrunkAllowedVlanIds: "");

        var nic = Assert.Single(Assemble([new PortRow(id, "n", "", false)], [], [vlan])[Vm]);

        Assert.Equal(VlanMode.Access, nic.VlanMode);
        Assert.Equal(42, nic.VlanId);
    }

    [Fact]
    public void TrunkVlan_ReportsNativeIdAndAllowedList()
    {
        var id = PortId(Vm, Port);
        var vlan = new VlanRow(id + @"\C\FEATURE\X", OperationMode: 2, AccessVlanId: 0, NativeVlanId: 5,
            TrunkAllowedVlanIds: "10-12,30");

        var nic = Assert.Single(Assemble([new PortRow(id, "n", "", false)], [], [vlan])[Vm]);

        Assert.Equal(VlanMode.Trunk, nic.VlanMode);
        Assert.Equal(5, nic.VlanId);
        Assert.Equal("10-12,30", nic.TrunkAllowedVlanIds);
    }

    [Fact]
    public void TemplateVlanRow_DoesNotApplyToAnyPort()
    {
        var id = PortId(Vm, Port);
        var template = new VlanRow(@"Microsoft:Definition\952C5004-4465-451C-8CB8-FA9AB382B773\Default", 1, 7, 0, "");

        Assert.Equal(VlanMode.Untagged,
            Assert.Single(Assemble([new PortRow(id, "n", "", false)], [], [template])[Vm]).VlanMode);
    }

    [Fact]
    public void ConnectionCount_CountsOnlyRealVmAdapters()
    {
        AllocationRow[] rows =
        [
            // A real VM adapter on the switch.
            new(PortId(Vm, Port) + @"\C", null, SwitchRef(SwitchId)),
            // The same adapter as copied into a checkpoint.
            new(PortId(Checkpoint, Port) + @"\C", null, SwitchRef(SwitchId)),
            // The switch's own port allocation points at the host, not at a switch.
            new(PortId(SwitchId, "3CA2D19E-187B-494E-8CCE-57D89431092F"), null, HostRef),
            // A template row.
            new(@"Microsoft:Definition\72027ECE-E44A-446E-AF2B-8D8C4B8A2279\Default", null, null),
        ];

        var counts = NetworkAdapterAssembler.CountVmConnections(rows, Realized);

        Assert.Equal(1, counts[SwitchId]);
        Assert.Single(counts);
    }

    [Theory]
    [InlineData(new[] { 10 }, "10")]
    [InlineData(new[] { 12, 10, 11, 30 }, "10-12,30")]
    [InlineData(new[] { 1, 3, 5 }, "1,3,5")]
    [InlineData(new int[0], "")]
    public void FormatVlanList_CompressesRanges(int[] ids, string expected) =>
        Assert.Equal(expected, NetworkAdapterAssembler.FormatVlanList(ids));
}
