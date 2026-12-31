using System.Text.Json;
using System.Text.RegularExpressions;
using LabManager.Core.Networking;
using LabManager.HyperV.Networking;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Runs the real script text in Windows PowerShell against stand-ins for the network cmdlets. Modules are not
/// loaded, so a cmdlet without a stand-in is unknown instead of changing this computer.
/// </summary>
public class NetworkScriptTests
{
    private const string Prelude = """
        Import-Module Microsoft.PowerShell.Utility, Microsoft.PowerShell.Management
        $PSModuleAutoLoadingPreference = 'None'
        function global:Say($text) { [Console]::Out.WriteLine('CALL ' + $text) }
        function global:RequireObject($object, $cmdlet) { if ($null -eq $object) { throw "$cmdlet without an object removes everything." } }
        function global:Start-Process($FilePath, $ArgumentList, $WindowStyle, [switch]$PassThru) {
            Say "$(Split-Path $FilePath -Leaf) $ArgumentList"
            New-Object psobject |
                Add-Member ScriptMethod WaitForExit { param($milliseconds) -not $global:DhcpServerIsSilent } -PassThru |
                Add-Member ScriptMethod Kill { Say 'end it' } -PassThru
        }

        """;

    private const string NatStandIns = """
        $global:Nats = New-Object System.Collections.ArrayList
        $global:Mappings = New-Object System.Collections.ArrayList
        function global:Get-NetNat { $global:Nats.ToArray() }
        function global:New-NetNat($Name, $InternalIPInterfaceAddressPrefix) {
            if ($InternalIPInterfaceAddressPrefix -eq $global:Refuse) { throw 'The parameter is incorrect.' }
            Say "New-NetNat $Name $InternalIPInterfaceAddressPrefix"
            $null = $global:Nats.Add([pscustomobject]@{ Name = $Name; Active = $true })
        }
        function global:Remove-NetNat($InputObject, [switch]$Confirm) {
            RequireObject $InputObject 'Remove-NetNat'
            Say "Remove-NetNat $($InputObject.Name)"
            $global:Nats.Remove($InputObject)
            # Like Windows: its port mappings stay and do nothing any more.
            foreach ($mapping in $global:Mappings) { if ($mapping.NatName -eq $InputObject.Name) { $mapping.Active = $false } }
        }
        function global:Get-NetNatStaticMapping { $global:Mappings.ToArray() }
        function global:Add-NetNatStaticMapping($NatName, $Protocol, $ExternalIPAddress, [uint16]$ExternalPort, $InternalIPAddress, [uint16]$InternalPort, $RemoteExternalIPAddressPrefix) {
            if ($InternalIPAddress -eq $global:Refuse) { throw 'The parameter is incorrect.' }
            Say "Add-NetNatStaticMapping $NatName $Protocol ${ExternalIPAddress}:$ExternalPort ${InternalIPAddress}:$InternalPort $RemoteExternalIPAddressPrefix"
        }
        function global:Remove-NetNatStaticMapping($InputObject, [switch]$Confirm) {
            RequireObject $InputObject 'Remove-NetNatStaticMapping'
            Say "Remove-NetNatStaticMapping $($InputObject.StaticMappingID)"
            $global:Mappings.Remove($InputObject)
        }
        function global:HaveMapping($Id, $Nat, $Protocol, $Port, $Active = $true) {
            $null = $global:Mappings.Add([pscustomobject]@{
                StaticMappingID = $Id; NatName = $Nat; ExternalIPAddress = '0.0.0.0'; ExternalPort = $Port; Active = $Active
                CimInstanceProperties = @{ Protocol = [pscustomobject]@{ Value = $Protocol } } })
        }

        """;

    private const string RouteStandIns = """
        $global:Routes = @(
            [pscustomobject]@{ Store = 'ActiveStore'; DestinationPrefix = '10.1.0.0/16'; NextHop = '192.168.100.9'; InterfaceIndex = [uint32]20 }
            [pscustomobject]@{ Store = 'PersistentStore'; DestinationPrefix = '10.1.0.0/16'; NextHop = '192.168.100.9'; InterfaceIndex = [uint32]20 }
            [pscustomobject]@{ Store = 'ActiveStore'; DestinationPrefix = '0.0.0.0/0'; NextHop = '192.168.1.1'; InterfaceIndex = [uint32]5 }
        )
        function global:Get-NetRoute($AddressFamily, $PolicyStore) { $global:Routes | Where-Object { $_.Store -eq $PolicyStore } }
        function global:Remove-NetRoute($InputObject, [switch]$Confirm) {
            RequireObject $InputObject 'Remove-NetRoute'
            Say "Remove-NetRoute $($InputObject.Store) $($InputObject.DestinationPrefix)"
        }
        function global:New-NetRoute($AddressFamily, $DestinationPrefix, [uint32]$InterfaceIndex, $NextHop, [uint16]$RouteMetric) {
            if ($NextHop -eq $global:Refuse) { throw 'The parameter is incorrect.' }
            Say "New-NetRoute $DestinationPrefix $NextHop $InterfaceIndex $RouteMetric"
        }

        """;

    /// <summary>Runs a script and returns the calls it made and its result.</summary>
    private static async Task<(List<string> Calls, HyperVOperationResult Result)> RunAsync(string standIns, string body, object parameters)
    {
        var output = await new PowerShellProcessRunner().RunAsync(
            new HyperVInvocation("Test", Prelude + standIns + NetworkScripts.Compose(body), JsonSerializer.Serialize(parameters), TimeSpan.FromSeconds(60)),
            CancellationToken.None);

        var calls = output.StdOut.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("CALL ")).Select(l => l["CALL ".Length..]).ToList();
        return (calls, HyperVOperationResult.FromOutput("Test", output));
    }

    private static object Mapping(string nat, int port, string address) => new
    {
        NatName = nat, Protocol = "TCP", ProtocolNumber = 6, ExternalAddress = "0.0.0.0", ExternalPort = port,
        InternalAddress = address, InternalPort = 80, RemoteRange = "0.0.0.0/0",
    };

    private static object SharedNat(params object[] restoredMappings) => new
    {
        Names = new[] { "lab1", "LabManager-NAT" },
        Remove = new[] { "lab1" },
        Create = new { Name = "LabManager-NAT", Range = "192.168.100.0/23" },
        NatName = "LabManager-NAT",
        Mappings = new[] { Mapping("LabManager-NAT", 8080, "192.168.100.40") },
        Restore = new[] { new { Name = "lab1", Range = "192.168.100.0/24", Mappings = restoredMappings } },
    };

    private const string Lab1Exists = "$null = $global:Nats.Add([pscustomobject]@{ Name = 'lab1'; Active = $true })\n";

    [Fact]
    public async Task SetNat_ReplacesTheNetworkAndAddsItsPortMappings()
    {
        var (calls, result) = await RunAsync(NatStandIns + Lab1Exists, NetworkScripts.SetNat, SharedNat());

        Assert.True(result.Success, result.Error);
        Assert.Equal(
        [
            "Remove-NetNat lab1",
            "New-NetNat LabManager-NAT 192.168.100.0/23",
            "Add-NetNatStaticMapping LabManager-NAT TCP 0.0.0.0:8080 192.168.100.40:80 0.0.0.0/0",
        ], calls);
    }

    [Fact]
    public async Task SetNat_DeletesThePortMappingsThatWindowsWouldKeep_AndNoOthers()
    {
        const string existing = """
            HaveMapping 1 'lab1' 6 8080
            HaveMapping 2 'LabManager-NAT' 6 8080 $false
            HaveMapping 3 'other' 6 8080 $false

            """;

        var (calls, result) = await RunAsync(NatStandIns + Lab1Exists + existing, NetworkScripts.SetNat, SharedNat());

        Assert.True(result.Success, result.Error);
        Assert.Equal(["Remove-NetNat lab1", "Remove-NetNatStaticMapping 1", "Remove-NetNatStaticMapping 2"], calls[..3]);
        Assert.DoesNotContain("Remove-NetNatStaticMapping 3", calls);
    }

    [Fact]
    public async Task RemoveLeftoverMappings_LeavesThemAlone_WhileTheServiceIsStopped()
    {
        const string existing = """
            $null = $global:Nats.Add([pscustomobject]@{ Name = 'stopped'; Active = $false })
            HaveMapping 1 'stopped' 6 8080 $false
            HaveMapping 2 'deleted' 6 8080 $false

            """;

        var (calls, _) = await RunAsync(NatStandIns + existing, NetworkScripts.RemoveLeftoverMappings, new { NatNames = new[] { "stopped", "deleted" } });

        Assert.Equal(["Remove-NetNatStaticMapping 2"], calls);
    }

    [Theory]
    [InlineData("192.168.100.0/23")] // the new network is refused
    [InlineData("192.168.100.40")] // its port mapping is refused, after the network was made
    public async Task SetNat_PutsTheEarlierNetworkBack_WhenTheNewOneCannotBeMade(string refuse)
    {
        var (calls, result) = await RunAsync(NatStandIns + Lab1Exists + $"$global:Refuse = '{refuse}'\n", NetworkScripts.SetNat,
            SharedNat(Mapping("lab1", 443, "192.168.100.41")));

        Assert.Equal("The parameter is incorrect. The earlier NAT network was put back.", result.Error);
        Assert.Equal(["New-NetNat lab1 192.168.100.0/24", "Add-NetNatStaticMapping lab1 TCP 0.0.0.0:443 192.168.100.41:80 0.0.0.0/0"], calls[^2..]);
        Assert.Equal(calls.Count(c => c.StartsWith("New-NetNat LabManager")), calls.Count(c => c == "Remove-NetNat LabManager-NAT"));
    }

    [Fact]
    public async Task SetNat_WithNothingToDo_CallsNothing()
    {
        var (calls, result) = await RunAsync(NatStandIns + Lab1Exists, NetworkScripts.SetNat,
            new { Names = new[] { "lab1" }, Remove = Array.Empty<string>(), Create = (object?)null, NatName = (string?)null, Mappings = Array.Empty<object>(), Restore = Array.Empty<object>() });

        Assert.True(result.Success, result.Error);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task SetPortMapping_RemovesOnlyTheMappingItReplaces_AndPutsItBackOnFailure()
    {
        const string existing = """
            HaveMapping 1 'lab1' 6 8080
            HaveMapping 2 'lab1' 17 8080
            HaveMapping 3 'lab1' 6 8081
            HaveMapping 4 'other' 6 8080
            HaveMapping 5 'lab1' 6 8082 $false

            """;
        var change = new { Remove = Mapping("lab1", 8080, "192.168.100.40"), Add = Mapping("lab1", 8080, "192.168.100.41") };

        var (calls, _) = await RunAsync(NatStandIns + existing, NetworkScripts.SetPortMapping, change);
        Assert.Equal(["Remove-NetNatStaticMapping 1", "Remove-NetNatStaticMapping 5", "Add-NetNatStaticMapping lab1 TCP 0.0.0.0:8080 192.168.100.41:80 0.0.0.0/0"], calls);

        var (failed, result) = await RunAsync(NatStandIns + existing + "$global:Refuse = '192.168.100.41'\n", NetworkScripts.SetPortMapping, change);
        Assert.Equal("Add-NetNatStaticMapping lab1 TCP 0.0.0.0:8080 192.168.100.40:80 0.0.0.0/0", failed[^1]);
        Assert.Contains("put back", result.Error);
    }

    [Fact]
    public async Task SetRoute_RemovesTheRouteFromBothStores_AndTouchesNoOther()
    {
        var old = new { Destination = "10.1.0.0/16", NextHop = "192.168.100.9", InterfaceIndex = 20, Metric = 256 };
        var change = new { Remove = new[] { old }, Add = new { Destination = "10.1.0.0/16", NextHop = "192.168.100.4", InterfaceIndex = 20, Metric = 100 } };

        var (calls, result) = await RunAsync(RouteStandIns, NetworkScripts.SetRoute, change);

        Assert.True(result.Success, result.Error);
        Assert.Equal(
        [
            "Remove-NetRoute ActiveStore 10.1.0.0/16", "Remove-NetRoute PersistentStore 10.1.0.0/16",
            "New-NetRoute 10.1.0.0/16 192.168.100.4 20 100",
        ], calls);

        var (failed, refused) = await RunAsync(RouteStandIns + "$global:Refuse = '192.168.100.4'\n", NetworkScripts.SetRoute, change);
        Assert.Equal("New-NetRoute 10.1.0.0/16 192.168.100.9 20 256", failed[^1]);
        Assert.Contains("put back", refused.Error);
    }

    [Fact]
    public async Task SetNameRule_AddsTheNewRuleBeforeItRemovesTheOldOne()
    {
        const string standIns = """
            function global:Add-DnsClientNrptRule([string[]]$Namespace, [string[]]$NameServers, $DisplayName, $Comment) { Say "Add $($Namespace -join ',') $($NameServers -join ',') '$DisplayName' '$Comment'" }
            function global:Remove-DnsClientNrptRule($Name, [switch]$Force) { if (-not $Name) { throw 'No name.' }; Say "Remove $Name" }
            function global:Clear-DnsClientCache { Say 'Clear' }

            """;

        var (calls, result) = await RunAsync(standIns, NetworkScripts.SetNameRule, new
        {
            Remove = new[] { "{old}" },
            Add = new { Namespaces = new[] { ".contoso.com", "contoso.com" }, Servers = new[] { "192.168.100.10" }, DisplayName = "Lab Manager: contoso.com", Comment = "Created by Lab Manager" },
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal(["Add .contoso.com,contoso.com 192.168.100.10 'Lab Manager: contoso.com' 'Created by Lab Manager'", "Remove {old}", "Clear"], calls);
    }

    // ---- adapters of the host ----

    private const string SwitchStandIns = """
        $global:Lab1 = [guid]'0A1B5A75-A539-485E-8897-2C419875132C'
        $global:HostAdapters = New-Object System.Collections.ArrayList
        function global:HaveAdapter($Name, $SwitchId) { $null = $global:HostAdapters.Add([pscustomobject]@{ Name = $Name; SwitchId = $SwitchId; Key = "$Name on $($SwitchId.ToString().Substring(0, 4))" }) }
        function global:Get-VMSwitch([guid]$Id, $Name) { [pscustomobject]@{ Name = 'lab1'; Id = $global:Lab1 } }
        function global:Get-VMNetworkAdapter([switch]$ManagementOS) { $global:HostAdapters.ToArray() }
        function global:Add-VMNetworkAdapter([switch]$ManagementOS, $SwitchName, $Name) { Say "Add $Name to $SwitchName"; HaveAdapter $Name $global:Lab1 }
        function global:Remove-VMNetworkAdapter($VMNetworkAdapter) { Say "Remove $($VMNetworkAdapter.Key)" }
        function global:Set-VMNetworkAdapterVlan($VMNetworkAdapter, [switch]$Access, $VlanId, [switch]$Untagged) { Say "Vlan $($VMNetworkAdapter.Key) $(if ($Untagged) { 'none' } else { $VlanId })" }
        HaveAdapter 'backup' ([guid]'7B0C6E32-0000-4000-8000-0000000000E1')

        """;

    [Fact]
    public async Task SetHostAdapter_NeverTouchesAnAdapterWithTheSameNameOnAnotherSwitch()
    {
        object Change(bool create = false, bool remove = false, int? vlan = null) =>
            new { SwitchId = "0A1B5A75-A539-485E-8897-2C419875132C", Name = "backup", Create = create, Remove = remove, VlanId = vlan };

        var (created, _) = await RunAsync(SwitchStandIns, NetworkScripts.SetHostAdapter, Change(create: true, vlan: 20));
        Assert.Equal(["Add backup to lab1", "Vlan backup on 0a1b 20"], created);

        var (removed, result) = await RunAsync(SwitchStandIns, NetworkScripts.SetHostAdapter, Change(remove: true));
        Assert.Empty(removed);
        Assert.Contains("0 adapters named 'backup'", result.Error);

        var (untagged, _) = await RunAsync(SwitchStandIns + "HaveAdapter 'backup' $global:Lab1\n", NetworkScripts.SetHostAdapter, Change());
        Assert.Equal(["Vlan backup on 0a1b none"], untagged);
    }

    /// <summary>An adapter with index 5 that has an address and a default route from DHCP.</summary>
    private const string AddressStandIns = """
        $global:Addresses = New-Object System.Collections.ArrayList
        function global:HaveAddress($Store, $IPAddress, $Origin) { $null = $global:Addresses.Add([pscustomobject]@{ Store = $Store; IPAddress = $IPAddress; PrefixLength = 24; PrefixOrigin = $Origin; AddressState = 'Preferred' }) }
        HaveAddress 'ActiveStore' '192.168.1.10' 'Dhcp'
        $global:Routes = New-Object System.Collections.ArrayList
        $null = $global:Routes.Add([pscustomobject]@{ Store = 'ActiveStore'; DestinationPrefix = '0.0.0.0/0'; NextHop = '192.168.1.1'; InterfaceIndex = [uint32]5 })
        $null = $global:Routes.Add([pscustomobject]@{ Store = 'ActiveStore'; DestinationPrefix = '0.0.0.0/0'; NextHop = '10.0.0.1'; InterfaceIndex = [uint32]7 })
        function global:Set-NetIPInterface([uint32]$InterfaceIndex, $AddressFamily, $Dhcp) {
            Say "Dhcp $Dhcp"
            if ($Dhcp -eq 'Enabled' -and -not $global:DhcpServerIsSilent) { HaveAddress 'ActiveStore' '192.168.1.50' 'Dhcp' }
        }
        function global:Get-NetIPInterface([uint32]$InterfaceIndex, $AddressFamily) { [pscustomobject]@{ InterfaceAlias = 'Ethernet' } }
        function global:Get-NetIPAddress([uint32]$InterfaceIndex, $AddressFamily, $IPAddress, $PolicyStore) {
            if ($IPAddress -and $IPAddress -eq $global:Taken) { $global:Asked++; return [pscustomobject]@{ AddressState = $(if ($global:Asked -lt 3) { 'Tentative' } else { 'Duplicate' }) } }
            $global:Addresses.ToArray() | Where-Object { $_.Store -eq $PolicyStore -and (-not $IPAddress -or $_.IPAddress -eq $IPAddress) }
        }
        function global:Remove-NetIPAddress($InputObject, [switch]$Confirm) { RequireObject $InputObject 'Remove-NetIPAddress'; Say "Remove $($InputObject.IPAddress) $($InputObject.Store)"; $global:Addresses.Remove($InputObject) }
        function global:New-NetIPAddress([uint32]$InterfaceIndex, $AddressFamily, $IPAddress, [byte]$PrefixLength) {
            if ($IPAddress -eq $global:Refuse) { throw 'The object already exists.' }
            Say "Add $IPAddress/$PrefixLength"
            foreach ($store in 'ActiveStore', 'PersistentStore') { HaveAddress $store $IPAddress 'Manual' }
        }
        function global:Get-NetRoute($AddressFamily, $PolicyStore) { $global:Routes.ToArray() | Where-Object { $_.Store -eq $PolicyStore } }
        function global:Remove-NetRoute($InputObject, [switch]$Confirm) { RequireObject $InputObject 'Remove-NetRoute'; Say "Remove route $($InputObject.NextHop) $($InputObject.Store)"; $global:Routes.Remove($InputObject) }
        function global:New-NetRoute([uint32]$InterfaceIndex, $AddressFamily, $DestinationPrefix, $NextHop) {
            Say "Add route $NextHop"
            foreach ($store in 'ActiveStore', 'PersistentStore') { $null = $global:Routes.Add([pscustomobject]@{ Store = $store; DestinationPrefix = $DestinationPrefix; NextHop = $NextHop; InterfaceIndex = $InterfaceIndex }) }
        }

        """;

    private static object Ipv4(bool dhcp, string? gateway = null, params string[] addresses) => new { UseDhcp = dhcp, Addresses = addresses, Gateway = gateway };

    [Fact]
    public async Task SetIpv4_CanKeepTheAddressThatCameFromDhcp_AndLeavesOtherAdaptersAlone()
    {
        var (calls, result) = await RunAsync(AddressStandIns, NetworkScripts.SetIpv4,
            new { InterfaceIndex = 5, After = Ipv4(false, "192.168.1.1", "192.168.1.10/24"), Before = Ipv4(true) });

        Assert.True(result.Success, result.Error);
        Assert.Equal(["Dhcp Disabled", "Remove 192.168.1.10 ActiveStore", "Remove route 192.168.1.1 ActiveStore", "Add 192.168.1.10/24", "Add route 192.168.1.1"], calls);
    }

    [Fact]
    public async Task SetIpv4_ChangesOnlyWhatDiffers()
    {
        // Set by hand before: one address and a saved gateway.
        const string byHand = """
            $global:Addresses[0].PrefixOrigin = 'Manual'
            HaveAddress 'PersistentStore' '192.168.1.10' 'Manual'
            $null = $global:Routes.Add([pscustomobject]@{ Store = 'PersistentStore'; DestinationPrefix = '0.0.0.0/0'; NextHop = '192.168.1.1'; InterfaceIndex = [uint32]5 })

            """;

        var (calls, _) = await RunAsync(AddressStandIns + byHand, NetworkScripts.SetIpv4,
            new { InterfaceIndex = 5, After = Ipv4(false, "192.168.1.1", "192.168.1.10/24", "192.168.1.11/24"), Before = (object?)null });

        Assert.Equal(["Dhcp Disabled", "Add 192.168.1.11/24"], calls);

        var (toDhcp, _) = await RunAsync(AddressStandIns + byHand, NetworkScripts.SetIpv4,
            new { InterfaceIndex = 5, After = Ipv4(true), Before = (object?)null });

        Assert.Equal(
            ["Remove 192.168.1.10 PersistentStore", "Remove 192.168.1.10 ActiveStore", "Remove route 192.168.1.1 PersistentStore", "Remove route 192.168.1.1 ActiveStore", "Dhcp Enabled"],
            toDhcp);

        // In use, but not saved: it would be gone after a restart.
        var (saved, _) = await RunAsync(AddressStandIns + "$global:Addresses[0].PrefixOrigin = 'Manual'\n", NetworkScripts.SetIpv4,
            new { InterfaceIndex = 5, After = Ipv4(false, null, "192.168.1.10/24"), Before = (object?)null });

        Assert.Equal(["Dhcp Disabled", "Remove 192.168.1.10 ActiveStore", "Remove route 192.168.1.1 ActiveStore", "Add 192.168.1.10/24"], saved);
    }

    /// <summary>What asks must not go on afterwards: the next change can delete the adapter.</summary>
    [Fact]
    public async Task SetIpv4_AsksForAnAddressAgain_WhenTheDhcpServerDoesNotAnswerInTime_AndLeavesNothingBehind()
    {
        var (calls, _) = await RunAsync(AddressStandIns + "$global:DhcpServerIsSilent = $true\n", NetworkScripts.SetIpv4,
            new { InterfaceIndex = 5, After = Ipv4(true), Before = (object?)null });

        Assert.Equal(["Dhcp Enabled", "ipconfig.exe /renew \"Ethernet\"", "end it"], calls[^3..]);
    }

    [Theory]
    [InlineData("$global:Refuse", "The object already exists.")]
    [InlineData("$global:Taken", "Another computer on this network has the address 192.168.1.99 already.")]
    public async Task SetIpv4_PutsTheEarlierSettingsBack_WhenTheNewAddressCannotBeUsed(string problem, string message)
    {
        var (calls, result) = await RunAsync(AddressStandIns + $"{problem} = '192.168.1.99'\n", NetworkScripts.SetIpv4,
            new { InterfaceIndex = 5, After = Ipv4(false, null, "192.168.1.99/24"), Before = Ipv4(true) });

        Assert.Equal("Dhcp Enabled", calls[^1]);
        Assert.Equal(calls.Count(c => c.StartsWith("Add 192.168.1.99")) * 2, calls.Count(c => c.StartsWith("Remove 192.168.1.99")));
        Assert.Equal($"{message} The earlier address was put back.", result.Error);
    }

    [Fact]
    public async Task SetDnsClient_SetsOnlyWhatItIsGiven()
    {
        const string standIns = """
            function global:Get-DnsClientServerAddress([uint32]$InterfaceIndex, $AddressFamily) { "$AddressFamily servers of $InterfaceIndex" }
            function global:Set-DnsClientServerAddress($InputObject, [string[]]$ServerAddresses, [switch]$ResetServerAddresses) { Say "$InputObject $(if ($ResetServerAddresses) { 'reset' } else { $ServerAddresses -join ',' })" }
            function global:Set-DnsClient([uint32]$InterfaceIndex, $ConnectionSpecificSuffix, $RegisterThisConnectionsAddress) { Say "client $($PSBoundParameters.Keys -join ',')" }
            function global:Clear-DnsClientCache { }

            """;

        var (servers, _) = await RunAsync(standIns, NetworkScripts.SetDnsClient,
            new { InterfaceIndex = 5, SetServers = true, Servers = new[] { "192.168.100.10", "192.168.1.1" }, Suffix = (string?)null, Registers = (bool?)null });
        Assert.Equal(["IPv4 servers of 5 192.168.100.10,192.168.1.1"], servers);

        var (reset, _) = await RunAsync(standIns, NetworkScripts.SetDnsClient,
            new { InterfaceIndex = 5, SetServers = true, Servers = (string[]?)null, Suffix = "", Registers = (bool?)false });
        Assert.Equal(["IPv4 servers of 5 reset", "client InterfaceIndex,ConnectionSpecificSuffix", "client InterfaceIndex,RegisterThisConnectionsAddress"], reset);
    }

    [Fact]
    public async Task EnableAdapter_TurnsOnExactlyTheAdapterItIsGiven()
    {
        const string standIns = """
            function global:Get-NetAdapter([switch]$IncludeHidden) { foreach ($i in 5, 20, 21) { [pscustomobject]@{ InterfaceIndex = [uint32]$i } } }
            function global:Enable-NetAdapter($InputObject, [switch]$Confirm) { RequireObject $InputObject 'Enable-NetAdapter'; Say "Enable $($InputObject.InterfaceIndex)" }

            """;

        Assert.Equal(["Enable 20"], (await RunAsync(standIns, NetworkScripts.EnableAdapter, new { InterfaceIndex = 20 })).Calls);
        Assert.Contains("gone", (await RunAsync(standIns, NetworkScripts.EnableAdapter, new { InterfaceIndex = 99 })).Result.Error);
    }

    // ---- DHCP server ----

    private const string DhcpStandIns = """
        $global:Scopes = New-Object System.Collections.ArrayList
        $global:Options = @{}
        function global:Get-Service($Name) { if ($global:Installed) { [pscustomobject]@{ Name = $Name } } }
        function global:Install-WindowsFeature($Name, [switch]$IncludeManagementTools) { Say "Install $Name"; [pscustomobject]@{ Success = $true; RestartNeeded = $(if ($global:NeedsRestart) { 'Yes' } else { 'No' }) } }
        function global:Get-DhcpServerv4Binding { foreach ($a in 'Ethernet', 'vEthernet (lab1)', 'vEthernet (lab2)') { [pscustomobject]@{ InterfaceAlias = $a; BindingState = $a -ne 'vEthernet (lab2)' } } }
        function global:Set-DhcpServerv4Binding($InterfaceAlias, [bool]$BindingState) { Say "Bind $InterfaceAlias $BindingState" }
        function global:Get-DhcpServerv4Scope { $global:Scopes.ToArray() }
        function global:HaveScope { $null = $global:Scopes.Add([pscustomobject]@{ ScopeId = [ipaddress]'192.168.100.0'; SubnetMask = [ipaddress]'255.255.255.0'; Name = 'lab1'; StartRange = [ipaddress]'192.168.100.100'; EndRange = [ipaddress]'192.168.100.199'; State = 'Active' }) }
        function global:Add-DhcpServerv4Scope($Name, $StartRange, $EndRange, $SubnetMask, $State) { Say "Add $Name $StartRange-$EndRange $SubnetMask $State" }
        function global:Set-DhcpServerv4Scope($ScopeId, $Name, $StartRange, $EndRange, $State) { Say "Set $ScopeId $Name $StartRange-$EndRange $State" }
        function global:Remove-DhcpServerv4Scope($ScopeId, [switch]$Force) { Say "Remove $ScopeId" }
        function global:Get-DhcpServerv4OptionValue($ScopeId, $OptionId) { foreach ($id in $global:Options.Keys) { if (-not $OptionId -or $OptionId -eq $id) { [pscustomobject]@{ OptionId = $id; Value = $global:Options[$id] } } } }
        function global:Set-DhcpServerv4OptionValue($ScopeId, $OptionId, [string[]]$Value, [switch]$Force) { Say "Option $OptionId $($Value -join ',')" }
        function global:Remove-DhcpServerv4OptionValue($ScopeId, $OptionId) { Say "Remove option $OptionId" }

        """;

    [Fact]
    public async Task SetDhcpServer_TurnsItOffEverywhereElse_AfterItIsInstalled()
    {
        var wanted = new { Adapters = new[] { "vEthernet (lab2)" } };

        Assert.Equal(["Install DHCP", "Bind Ethernet False", "Bind vEthernet (lab1) False", "Bind vEthernet (lab2) True"], (await RunAsync(DhcpStandIns, NetworkScripts.SetDhcpServer, wanted)).Calls);
        Assert.DoesNotContain("Install DHCP", (await RunAsync(DhcpStandIns + "$global:Installed = $true\n", NetworkScripts.SetDhcpServer, wanted)).Calls);
        Assert.Contains("Restart this host", (await RunAsync(DhcpStandIns + "$global:NeedsRestart = $true\n", NetworkScripts.SetDhcpServer, wanted)).Result.Error);
    }

    [Fact]
    public async Task SetDhcpScope_SwitchesANewScopeOnLast_AndClearsOptionsThatAreNoLongerWanted()
    {
        object Wanted(string? router, params string[] dns) => new
        {
            ScopeId = "192.168.100.0",
            After = new { Name = "lab1", First = "192.168.100.100", Last = "192.168.100.199", SubnetMask = "255.255.255.0", IsActive = true, Router = router, DnsServers = dns, DnsSuffix = "contoso.com" },
        };

        var (created, result) = await RunAsync(DhcpStandIns, NetworkScripts.SetDhcpScope, Wanted("192.168.100.1", "192.168.100.10", "192.168.100.11"));
        Assert.True(result.Success, result.Error);
        Assert.Equal(["Add lab1 192.168.100.100-192.168.100.199 255.255.255.0 InActive", "Option 3 192.168.100.1", "Option 6 192.168.100.10,192.168.100.11", "Option 15 contoso.com", "Set 192.168.100.0  - Active"], created);

        var (changed, _) = await RunAsync(DhcpStandIns + "HaveScope; $global:Options[3] = @('192.168.100.1')\n", NetworkScripts.SetDhcpScope, Wanted(null));
        Assert.Equal(["Set 192.168.100.0 lab1 192.168.100.100-192.168.100.199", "Remove option 3", "Option 15 contoso.com", "Set 192.168.100.0  - Active"], changed);

        Assert.Equal(["Remove 192.168.100.0"], (await RunAsync(DhcpStandIns, NetworkScripts.SetDhcpScope, new { ScopeId = "192.168.100.0", After = (object?)null })).Calls);
    }

    [Fact]
    public async Task ReadDhcp_GivesScopesWithTheirOptions_AlsoWhenSomeAreNotSet()
    {
        var (_, full) = await RunAsync(DhcpStandIns + "HaveScope; $global:Options[6] = @('192.168.100.10'); $global:Options[15] = @('contoso.com')\n", NetworkScripts.ReadDhcp, new { });
        var rows = full.GetData<DhcpRows>()!;

        Assert.Equal(["Ethernet", "vEthernet (lab1)"], rows.Adapters);
        Assert.Equal(new DhcpScope
        {
            Network = Ipv4Prefix.Parse("192.168.100.0/24"), Name = "lab1", First = Ipv4Address.Parse("192.168.100.100"), Last = Ipv4Address.Parse("192.168.100.199"),
            DnsServers = [Ipv4Address.Parse("192.168.100.10")], DnsSuffix = "contoso.com",
        }, HostNetworkAssembler.ToScope(Assert.Single(rows.Scopes)));

        var (_, empty) = await RunAsync(DhcpStandIns, NetworkScripts.ReadDhcp, new { });
        Assert.Empty(empty.GetData<DhcpRows>()!.Scopes);

        var (_, bare) = await RunAsync(DhcpStandIns + "HaveScope\n", NetworkScripts.ReadDhcp, new { });
        Assert.Empty(HostNetworkAssembler.ToScope(bare.GetData<DhcpRows>()!.Scopes[0]).DnsServers);
    }

    /// <summary>Every script of the class, so a new one is covered without a change here.</summary>
    public static IEnumerable<object[]> Scripts() =>
        typeof(NetworkScripts).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            .Where(f => f is { IsLiteral: true, IsAssembly: true }).Select(f => new object[] { f.Name, (string)f.GetRawConstantValue()! });

    [Theory]
    [MemberData(nameof(Scripts))]
    public void NothingIsPipedIntoACmdletThatRemovesEverythingWithoutAFilter(string name, string script)
    {
        Assert.NotEmpty(name);

        foreach (Match call in Regex.Matches(script, @"Remove-Net\w+[^\r\n]*"))
            Assert.StartsWith("-InputObject $", call.Value[(call.Value.IndexOf(' ') + 1)..]);

        Assert.DoesNotMatch(@"\|\s*(Remove|Set|Disable)-", script);
    }
}
