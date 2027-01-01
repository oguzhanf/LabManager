using LabManager.Core.Networking;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Tests;

/// <summary>The real scripts, called by the real code, with stand-ins for Windows' commands.</summary>
public abstract class ScriptTests : IDisposable
{
    private protected readonly ScriptSandbox _sandbox = new();
    private protected LinkMachines Machines => new(_sandbox);

    /// <summary>The ports of a Routing and Remote Access that nobody has set up.</summary>
    private protected const string OnlyForClients = """
        function Get-ChildItem { 'a port' }
        function Get-ItemProperty { [pscustomobject]@{ VirtualMachineId = $sandboxInput.ownId; ComponentId = 'ms_agilevpnminiport'; EnableForRas = 1; EnableForRouting = 0 } }

        """;

    public void Dispose() => _sandbox.Dispose();
}

public class ReadingScriptTests : ScriptTests
{
    /// <summary>A Windows Server with one adapter on the lab's switch, behind the host's NAT.</summary>
    private const string Server = """
        function Get-CimInstance { [pscustomobject]@{ Caption = 'Microsoft Windows Server 2022 Datacenter'; BuildNumber = '20348'; ProductType = 3 } }
        function Get-NetAdapter { [pscustomobject]@{ Name = 'Ethernet'; ifIndex = 5; MacAddress = '00-15-5D-0A-0B-01' } }
        function Get-NetIPAddress { [pscustomobject]@{ IPAddress = '192.168.100.4'; PrefixLength = 24 }; [pscustomobject]@{ IPAddress = '169.254.7.7'; PrefixLength = 16 } }
        function Get-DnsClientServerAddress { [pscustomobject]@{ ServerAddresses = @('192.168.100.10') } }
        function Get-NetRoute { [pscustomobject]@{ NextHop = '192.168.100.1'; RouteMetric = 256; InterfaceMetric = 15 } }
        function Get-ScheduledTask($TaskPath, $TaskName) {
            [pscustomobject]@{ TaskName = 'Lab Manager keeps Azure-hub open'; State = 'Ready'; Actions = @([pscustomobject]@{ Arguments = '-n 24 -w 5000 10.0.0.4' }) }
            [pscustomobject]@{ TaskName = 'Lab Manager keeps Azure-old open'; State = 'Disabled'; Actions = @([pscustomobject]@{ Arguments = '-n 24 -w 5000 10.0.0.4' }) }
        }
        """;

    private const string NoVpn = """
        function Get-WindowsFeature($Name) { foreach ($n in $Name) { [pscustomobject]@{ Name = $n; InstallState = if ($n -eq 'Routing') { 'Installed' } else { 'Available' } } } }
        function Get-Service { }
        """;

    private const string Vpn = """
        function Get-WindowsFeature($Name) { foreach ($n in $Name) { [pscustomobject]@{ Name = $n; InstallState = 'Installed' } } }
        function Get-Service { [pscustomobject]@{ Status = 'Running'; StartType = 'Automatic' } }
        function Get-RemoteAccess { [pscustomobject]@{ VpnS2SStatus = 'Installed' } }
        function Get-ChildItem { }
        function Get-VpnS2SInterfaceStatistics { [pscustomobject]@{ BytesReceived = 700; BytesTransmitted = 300 } }
        function Get-VpnS2SInterface($Name) {
            [pscustomobject]@{ Name = 'Azure-hub'; Destination = @('203.0.113.10'); AdminStatus = $true; ConnectionState = 'Disconnected'; LastError = 13805
                IPv4Subnet = @('10.0.0.0/16:100'); Protocol = 'Ikev2'; AuthenticationMethod = 'PSKOnly'; IdleDisconnect = 0; Persistent = $true; CustomPolicy = $true
                EncryptionMethod = 'AES256'; IntegrityCheckMethod = 'SHA256'; DHGroup = 'Group14'; CipherTransformConstants = 'GCMAES256'
                AuthenticationTransformConstants = 'GCMAES256'; PfsGroup = 'PFS2048'; SALifeTime = 27000; SADataSizeForRenegotiation = 102400000 }
        }
        """;

    [Fact]
    public async Task AServerWithoutTheVpnRole_ShowsWhatIsMissing()
    {
        _sandbox.StandIns = Server + NoVpn;

        var machine = await Machines.ReadGatewayAsync(ScriptSandbox.Machine, azureGateway: null, default);

        Assert.True(machine.IsWindowsServer);
        Assert.Equal(["DirectAccess-VPN", "RSAT-RemoteAccess-PowerShell"], machine.Service.MissingFeatures);
        Assert.Null(machine.Service.ServiceState);
        Assert.Empty(machine.Interfaces);

        var adapter = Assert.Single(machine.Adapters);
        Assert.Equal(("Ethernet", "00155D0A0B01", 5), (adapter.Name, adapter.MacAddress, adapter.Index));
        Assert.Equal(Ipv4HostAddress.Parse("192.168.100.4/24"), Assert.Single(adapter.Addresses));
        Assert.Equal(Ipv4Address.Parse("192.168.100.1"), machine.DefaultGateway);
    }

    [Fact]
    public async Task AVpnInterface_IsReadWithItsSettingsAndTheReasonItFailed()
    {
        _sandbox.StandIns = Server + Vpn + """
            function Get-WinEvent {
                [pscustomobject]@{ Id = 20169; TimeCreated = [datetime]'2026-12-29T10:01:00Z'; Message = 'Unable to contact a DHCP server.' }
                [pscustomobject]@{ Id = 20138; TimeCreated = [datetime]'2026-12-29T10:00:00Z'; Message = 'A demand dial connection failed.' }
            }
            function netsh.exe {
                if ("$args" -eq 'routing ip nat dump') { '# NAT'; 'install'; 'add interface name="Ethernet" mode=FULL'; 'add interface name="Ethernet 2" mode=PRIVATE'; return }
                Record "netsh $args"
                $file = @($args | Where-Object { $_ -like 'file=*' })[0].Substring(5)
                Set-Content -LiteralPath $file -Value '<netEvents><item><header><timeStamp>2026-12-29T10:00:01Z</timeStamp></header><type>FWPM_NET_EVENT_TYPE_IKEEXT_MM_FAILURE</type><ikeMmFailure><failureErrorCode>ERROR_IPSEC_IKE_TIMED_OUT</failureErrorCode><mmState>IKEEXT_MM_SA_STATE_SA_SENT</mmState></ikeMmFailure></item></netEvents>'
            }
            """;

        var machine = await Machines.ReadGatewayAsync(ScriptSandbox.Machine, "203.0.113.10", default);

        var vpn = machine.FindInterface("azure-HUB")!;
        Assert.Equal(EncryptionSettings.Strong, vpn.Encryption);
        Assert.Equal((13805, 700, 300, true), (vpn.LastError, vpn.BytesIn, vpn.BytesOut, vpn.StaysConnected));
        Assert.Equal([Ipv4Prefix.Parse("10.0.0.0/16")], vpn.Routes);
        Assert.Equal(Ipv4Address.Parse("10.0.0.4"), machine.PingOf("azure-HUB"));
        Assert.Null(machine.PingOf("Azure-old"));
        Assert.Equal(AttemptProgress.NoAnswerOn500, machine.LastAttempt);
        Assert.Equal(20138, Assert.Single(machine.Events).Id);
        Assert.True(Assert.Single(machine.Adapters).HasNat);
        Assert.Contains("remoteaddr=203.0.113.10", Assert.Single(_sandbox.Calls));
    }

    [Fact]
    public async Task ThePhoneBook_DecidesWhetherAnInterfaceStaysConnected()
    {
        _sandbox.WritePhoneBook("[Other]\r\nIdleDisconnectSeconds=0\r\nRedialOnLinkFailure=1\r\n\r\n[Azure-hub]\r\nIdleDisconnectSeconds=300\r\nRedialOnLinkFailure=0\r\n");
        _sandbox.StandIns = Server + Vpn;

        var machine = await Machines.ReadGatewayAsync(ScriptSandbox.Machine, null, default);

        Assert.False(machine.FindInterface("Azure-hub")!.StaysConnected);
    }

    [Fact]
    public async Task WhileTheServiceIsStopped_ThePhoneBookStillNamesTheInterfaces()
    {
        _sandbox.WritePhoneBook("[Azure-hub]\r\nMEDIA=rastapi\r\nPhoneNumber=203.0.113.10\r\nIdleDisconnectSeconds=0\r\n\r\n[Local]\r\nMEDIA=rastapi\r\nPhoneNumber=\r\n");
        _sandbox.StandIns = Server + Vpn.Replace("Status = 'Running'", "Status = 'Stopped'");

        var machine = await Machines.ReadGatewayAsync(ScriptSandbox.Machine, null, default);

        Assert.Empty(machine.Interfaces);
        Assert.Equal(new SavedInterfaceFacts("Azure-hub", "203.0.113.10"), Assert.Single(machine.SavedInterfaces));
        Assert.Equal("Azure-hub", machine.FindInterfaceTo("203.0.113.10"));
    }

    [Theory]
    [InlineData("*\\PackagesPending", 2)]
    [InlineData("*Pending", 0)] // the installation still waits for the restart
    public async Task EveryScript_WaitsUntilWindowsHasFinishedAnInstallation(string keys, int waits)
    {
        _sandbox.StandIns = $$"""
            $script:looks = 2
            function Get-Item($LiteralPath) { if ($LiteralPath -like '{{keys}}' -and ($LiteralPath -notlike '*PackagesPending' -or $script:looks-- -gt 0)) { 'a key' } }
            function Start-Sleep { Record 'wait' }
            """;

        await Machines.AnswerAsync(ScriptSandbox.Machine, default);

        Assert.Equal(waits, _sandbox.Calls.Count);
    }

    [Theory]
    [InlineData("Disconnected", true)]
    [InlineData("Connected", false)]
    public async Task AServiceThatWasOnlyStarted_LacksPortsForTunnels_UnlessOneIsUp(string state, bool lacksThem)
    {
        _sandbox.StandIns = Server + Vpn.Replace("'Disconnected'", $"'{state}'") + OnlyForClients;

        var service = (await Machines.ReadGatewayAsync(ScriptSandbox.Machine, null, default)).Service;

        Assert.Equal((true, true, lacksThem), (service.IsRunning, service.IsSiteToSiteOn, service.LacksTunnelPorts));
    }

    [Fact]
    public async Task SettingsThatWindowsReportsInAnotherForm_AreUnclearInsteadOfWrong()
    {
        _sandbox.StandIns = Server + Vpn.Replace("DHGroup = 'Group14'", "DHGroup = 3");

        var vpn = (await Machines.ReadGatewayAsync(ScriptSandbox.Machine, null, default)).FindInterface("Azure-hub")!;

        Assert.Null(vpn.Encryption);
        Assert.True(vpn.IsEncryptionUnclear);
    }

    [Fact]
    public async Task ALabMachine_ShowsWhereItSendsTrafficForAzure()
    {
        _sandbox.StandIns = """
            function Get-NetIPAddress { [pscustomobject]@{ IPAddress = '192.168.100.10'; PrefixLength = 24 } }
            function Get-NetRoute($DestinationPrefix, $AddressFamily, $PolicyStore) {
                $all = @(
                    [pscustomobject]@{ DestinationPrefix = '0.0.0.0/0'; NextHop = '192.168.100.1'; RouteMetric = 256; InterfaceMetric = 15; Store = 'PersistentStore' }
                    [pscustomobject]@{ DestinationPrefix = '192.168.100.0/24'; NextHop = '0.0.0.0'; RouteMetric = 256; InterfaceMetric = 15; Store = 'ActiveStore' }
                    [pscustomobject]@{ DestinationPrefix = '10.0.0.0/16'; NextHop = '192.168.100.4'; RouteMetric = 256; InterfaceMetric = 15; Store = 'PersistentStore' }
                    [pscustomobject]@{ DestinationPrefix = '10.1.0.0/27'; NextHop = '192.168.100.9'; RouteMetric = 1; InterfaceMetric = 15; Store = 'ActiveStore' }
                )
                $all | Where-Object { (-not $DestinationPrefix -or $_.DestinationPrefix -eq $DestinationPrefix) -and ($PolicyStore -ne 'PersistentStore' -or $_.Store -eq 'PersistentStore') }
            }
            function Get-Service { [pscustomobject]@{ Status = 'Running' } }
            function Get-DnsServerZone {
                [pscustomobject]@{ ZoneName = 'contoso.com'; ZoneType = 'Primary' }
                [pscustomobject]@{ ZoneName = 'azure.contoso.com'; ZoneType = 'Forwarder'; MasterServers = @([System.Net.IPAddress]'10.0.1.5', [System.Net.IPAddress]'10.0.1.6') }
                [pscustomobject]@{ ZoneName = 'other.contoso.com'; ZoneType = 'Forwarder'; MasterServers = @([System.Net.IPAddress]'10.0.1.7') }
            }
            function New-Object($TypeName, $ArgumentList) {
                if ($TypeName -ne 'System.Net.Sockets.UdpClient') { return Microsoft.PowerShell.Utility\New-Object $TypeName $ArgumentList }
                $client = [pscustomobject]@{ Client = [pscustomobject]@{ ReceiveTimeout = 0 }; Server = '' }
                $client | Add-Member ScriptMethod Connect { param($server, $port) $this.Server = $server }
                $client | Add-Member ScriptMethod Send {
                    param($bytes, $length)
                    $at = 12; $name = while ($bytes[$at]) { [Text.Encoding]::ASCII.GetString($bytes, $at + 1, $bytes[$at]); $at += $bytes[$at] + 1 }
                    Record "ask $($this.Server) for $($name -join '.')$(if ($bytes[2]) { ', with recursion' })"
                }
                $client | Add-Member ScriptMethod Receive { param($from) if ($this.Server -eq '10.0.1.5') { throw 'No answer.' }; 1..40 }
                $client | Add-Member ScriptMethod Close { }
                $client
            }
            """;

        var machine = await Machines.ReadMachineAsync(ScriptSandbox.Machine, default, ask: ["azure.contoso.com"]);

        // The network that it is in, and the way to the internet, are no routes to another network.
        Assert.Equal(
        [
            new MachineRouteFacts(Ipv4Prefix.Parse("10.0.0.0/16"), Ipv4Address.Parse("192.168.100.4"), SurvivesRestart: true, 271),
            new MachineRouteFacts(Ipv4Prefix.Parse("10.1.0.0/27"), Ipv4Address.Parse("192.168.100.9"), SurvivesRestart: false, 16),
        ], machine.Routes);
        Assert.Equal(Ipv4Address.Parse("192.168.100.1"), machine.DefaultGateway);
        Assert.True(machine.IsDnsServer);
        Assert.Equal(["azure.contoso.com: 10.0.1.5, 10.0.1.6", "other.contoso.com: 10.0.1.7"], machine.Forwarders.Select(f => $"{f.Zone}: {string.Join(", ", f.Servers)}"));
        string[] inTurn = ["ask 10.0.1.5 for azure.contoso.com", "ask 10.0.1.5 for azure.contoso.com, with recursion"];
        Assert.Equal(["ask 192.168.100.10 for 127.in-addr.arpa", .. inTurn, .. inTurn, "ask 10.0.1.6 for azure.contoso.com"], _sandbox.Calls);
        Assert.False(machine.IsDnsSilent);
        Assert.Equal(["10.0.1.5"], machine.Forwarders.SelectMany(f => f.Silent));
    }
}

public class ChangingScriptTests : ScriptTests
{
    [Fact]
    public async Task AScriptInTheWrongMachine_ChangesNothing()
    {
        _sandbox.StandIns = "function Get-VpnS2SInterface { Record 'looked' }";

        var error = await Assert.ThrowsAsync<GuestException>(() =>
            Machines.RemoveInterfaceAsync(ScriptSandbox.Machine with { Id = Guid.NewGuid() }, "Azure-hub", default));

        Assert.Equal("This is not the machine the plan was made for.", error.Message);
        Assert.Empty(_sandbox.Calls);
    }

    [Fact]
    public async Task TheSharedKey_ArrivesInTheCommandAndNowhereElse()
    {
        const string key = "A-Key-For-This-Test-1234567890";
        _sandbox.WritePhoneBook("[Azure-hub]\r\nIdleDisconnectSeconds=300\r\nRedialOnLinkFailure=0\r\n");
        _sandbox.StandIns = """
            $module = [pscustomobject]@{ LogPipelineExecutionDetails = $true; NestedModules = @([pscustomobject]@{ LogPipelineExecutionDetails = $true; NestedModules = @() }) }
            function Get-Module { $module }
            function Get-VpnS2SInterface { }
            function Restart-Service($Name, [switch]$Force) { Record "restart $Name" }
            function Add-VpnS2SInterface($Name, $Destination, $IPv4Subnet, $AdminStatus, $AuthenticationMethod, $ResponderAuthenticationMethod, $InitiateConfigPayload,
                [switch]$Persistent, $NumberOfTries, $IdleDisconnectSeconds, [switch]$CustomPolicy, $EncryptionMethod, $IntegrityCheckMethod, $DHGroup, $CipherTransformConstants,
                $AuthenticationTransformConstants, $PfsGroup, $SALifeTimeSeconds, $SADataSizeForRenegotiationKilobytes, $SharedSecret, $Protocol) {
                Record "add $Name to $Destination, $IPv4Subnet, $Protocol, $DHGroup, $CipherTransformConstants, persistent $Persistent, tries $NumberOfTries"
                Record "key $SharedSecret"
                Record "logging $($module.LogPipelineExecutionDetails) $($module.NestedModules[0].LogPipelineExecutionDetails)"
            }
            """;

        await Machines.SetInterfaceAsync(ScriptSandbox.Machine,
            new VpnInterfaceSettings("Azure-hub", "203.0.113.10", [Ipv4Prefix.Parse("10.0.0.0/16"), Ipv4Prefix.Parse("10.1.0.0/27")], EncryptionSettings.Strong),
            key, default);

        Assert.Equal(
        [
            "add Azure-hub to 203.0.113.10, 10.0.0.0/16:100 10.1.0.0/27:100, IKEv2, Group14, GCMAES256, persistent True, tries 0",
            $"key {key}",
            "logging False False",
            "restart RemoteAccess",
        ], _sandbox.Calls);
        Assert.DoesNotContain(key, _sandbox.Input.ToString());

        var phoneBook = File.ReadAllText(_sandbox.PhoneBook);
        Assert.Contains("IdleDisconnectSeconds=0", phoneBook);
        Assert.Contains("RedialOnLinkFailure=1", phoneBook);
    }

    [Fact]
    public async Task ThePingThatKeepsATunnelOpen_IsATaskOfWindows_AndGoesWithTheInterface()
    {
        _sandbox.StandIns = """
            function New-ScheduledTaskAction($Execute, $Argument) { "ping.exe $Argument" }
            function New-ScheduledTaskTrigger([switch]$Once, $At, $RepetitionInterval) { "every $($RepetitionInterval.TotalMinutes) minutes" }
            function New-ScheduledTaskPrincipal($UserId, $LogonType) { $UserId }
            function New-ScheduledTaskSettingsSet([switch]$StartWhenAvailable, [switch]$AllowStartIfOnBatteries, [switch]$DontStopIfGoingOnBatteries, $MultipleInstances, $ExecutionTimeLimit) { "$MultipleInstances" }
            function Register-ScheduledTask($TaskPath, $TaskName, $Description, $Action, $Trigger, $Principal, $Settings, [switch]$Force) { Record "$TaskName`: $Action, $Trigger, $Settings, $Principal" }
            function Get-ScheduledTask($TaskPath, $TaskName) { $TaskName }
            function Unregister-ScheduledTask([Parameter(ValueFromPipeline)]$InputObject, $Confirm) { process { Record "unregister $InputObject" } }
            function Get-VpnS2SInterface { [pscustomobject]@{ Name = 'Azure: hub'; ConnectionState = 'Disconnected' } }
            function Remove-VpnS2SInterface($Name, [switch]$Force) { Record "remove $Name" }
            """;

        await Machines.KeepOpenAsync(ScriptSandbox.Machine, "Azure: hub", Ipv4Address.Parse("10.0.0.4"), default);
        await Machines.RemoveInterfaceAsync(ScriptSandbox.Machine, "Azure: hub", default);

        Assert.Equal(
        [
            "Lab Manager keeps Azure_ hub open: ping.exe -n 24 -w 5000 10.0.0.4, every 2 minutes, Parallel, S-1-5-19",
            "unregister Lab Manager keeps Azure_ hub open", "remove Azure: hub",
        ], _sandbox.Calls);
    }

    [Fact]
    public async Task ChangingAnInterface_LeavesTheKeyAndTheEncryptionAlone()
    {
        _sandbox.StandIns = """
            function Get-Module { }
            function Add-VpnS2SInterface { }
            function Get-VpnS2SInterface { [pscustomobject]@{ Name = 'Azure-hub' } }
            function Set-VpnS2SInterface { $names = @($args | Where-Object { $_ -is [string] -and $_ -like '-*:' }); Record "set $($names -join ' ')" }
            """;

        await Machines.SetInterfaceAsync(ScriptSandbox.Machine,
            new VpnInterfaceSettings("Azure-hub", "203.0.113.11", [Ipv4Prefix.Parse("10.0.0.0/16")], Encryption: null), null, default);

        var call = Assert.Single(_sandbox.Calls);
        Assert.Contains("-Destination:", call);
        Assert.DoesNotContain("SharedSecret", call);
        Assert.DoesNotContain("CustomPolicy", call);
    }

    [Theory]
    [InlineData(true, "Connected", new[] { "disconnect", "connect" })]
    [InlineData(false, "Connected", new string[0])]
    [InlineData(false, "Disconnected", new[] { "connect" })]
    public async Task Connecting_DisconnectsFirstOnlyWhenSettingsChanged(bool reconnect, string state, string[] expected)
    {
        _sandbox.StandIns = $$"""
            $script:state = '{{state}}'
            function Get-VpnS2SInterface { [pscustomobject]@{ ConnectionState = $script:state; LastError = 0 } }
            function Disconnect-VpnS2SInterface { Record 'disconnect'; $script:state = 'Disconnected' }
            function Connect-VpnS2SInterface { Record 'connect'; $script:state = 'Connected'; [pscustomobject]@{ State = 'Completed' } }
            """;

        var result = await Machines.ConnectAsync(ScriptSandbox.Machine, "Azure-hub", reconnect, default);

        Assert.True(result.IsConnected);
        Assert.Equal(expected, _sandbox.Calls);
    }

    [Fact]
    public async Task AConnectionThatCannotStart_SaysWhy()
    {
        _sandbox.StandIns = """
            function Get-VpnS2SInterface { [pscustomobject]@{ ConnectionState = 'Disconnected'; LastError = 13801 } }
            function Connect-VpnS2SInterface { [pscustomobject]@{ State = 'Failed' } }
            function Receive-Job { throw 'IKE authentication credentials are unacceptable.' }
            """;

        var result = await Machines.ConnectAsync(ScriptSandbox.Machine, "Azure-hub", false, default);

        Assert.Equal(new ConnectResult("Disconnected", 13801, "IKE authentication credentials are unacceptable."), result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurningOnSiteToSite_WaitsUntilItAnswers_AndPutsLostNatSettingsBack_OrFailsWithWhatIsMissing(bool isAccepted)
    {
        // netsh reports no error when it does not accept a line of a file.
        _sandbox.StandIns = $$"""
            $script:accepts = ${{isAccepted}}
            $script:installed = $false
            function Get-RemoteAccess { [pscustomobject]@{ VpnS2SStatus = if ($script:installed) { 'Installed' } else { 'Uninstalled' } } }
            function Install-RemoteAccess($VpnType) { Record "install $VpnType"; $script:installed = $true }
            function Set-Service($Name, $StartupType) { Record "set $Name $StartupType" }
            function Get-Service { [pscustomobject]@{ Status = 'Stopped' } }
            function Start-Service($Name) { Record "start $Name"; $script:started = $true }
            function Get-VpnS2SInterface { if ($script:started) { $script:started = $false; Record 'not ready'; throw 'Routing and Remote access server is either not configured or not running.' } }
            function Start-Sleep { }
            function netsh.exe {
                if ($args[0] -eq '-f') { Record "netsh $((Get-Content -LiteralPath $args[1]) -join '; ')"; $script:restored = $script:accepts }
                else { '# NAT'; 'install'; 'set global tcptimeoutmins=1440'; if (-not $script:installed -or $script:restored) { 'add interface name="External" mode=FULL' } }
            }
            """;

        if (isAccepted) Assert.True(await Machines.TurnOnSiteToSiteAsync(ScriptSandbox.Machine, default));
        else Assert.EndsWith("add interface name=\"External\" mode=FULL", (await Assert.ThrowsAsync<GuestException>(() => Machines.TurnOnSiteToSiteAsync(ScriptSandbox.Machine, default))).Message);

        Assert.Equal(
        [
            "install VpnS2S", "set RemoteAccess Automatic", "start RemoteAccess", "not ready",
            "netsh pushd routing ip nat; install; add interface name=\"External\" mode=FULL; popd",
        ], _sandbox.Calls);
    }

    [Fact]
    public async Task NatSettings_OutliveACrashWhileTheServiceIsSetUp()
    {
        const string windows = """
            function Get-RemoteAccess { [pscustomobject]@{ VpnS2SStatus = if ($script:installed) { 'Installed' } } }
            function Set-Service { }
            function Get-Service { [pscustomobject]@{ Status = 'Running' } }
            function Get-VpnS2SInterface { }
            function netsh.exe {
                if ($args[0] -eq '-f') { Record "netsh $((Get-Content -LiteralPath $args[1]) -join '; ')"; $script:hasNat = $true }
                elseif ($script:hasNat) { 'add interface name="Büro" mode=FULL' }
            }

            """;
        _sandbox.StandIns = windows + "$script:hasNat = $true; function Install-RemoteAccess { [Environment]::Exit(1) }";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Machines.TurnOnSiteToSiteAsync(ScriptSandbox.Machine, default));

        _sandbox.StandIns = windows + "function Install-RemoteAccess { $script:installed = $true }";
        Assert.True(await Machines.TurnOnSiteToSiteAsync(ScriptSandbox.Machine, default));
        Assert.Equal(["netsh pushd routing ip nat; install; add interface name=\"Büro\" mode=FULL; popd"], _sandbox.Calls);

        // Once it is back, nobody brings it back again.
        Assert.False(await Machines.TurnOnSiteToSiteAsync(ScriptSandbox.Machine, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAdapterLeavesTheNat_OrTheScriptFails(bool isAccepted)
    {
        _sandbox.StandIns = $$"""
            $script:nat = 'add interface name="Ethernet 2" mode=FULL', 'add interface name="Ethernet" mode=FULL'
            function netsh.exe {
                if ("$args" -eq 'routing ip nat dump') { $script:nat; return }
                Record "netsh $args"
                if (${{isAccepted}}) { $script:nat = $script:nat[1] }
            }
            """;

        var leaving = Machines.LeaveNatAsync(ScriptSandbox.Machine, "Ethernet 2", default);

        if (isAccepted) await leaving;
        else await Assert.ThrowsAsync<GuestException>(() => leaving);
        Assert.Equal(["netsh routing ip nat delete interface name=Ethernet 2"], _sandbox.Calls);
    }

    [Fact]
    public async Task AServiceThatWasOnlyStarted_IsSetUpAgainWhenItHasStopped_WithMoreThanOneAttempt()
    {
        _sandbox.StandIns = OnlyForClients + """
            $script:status = 'Installed'; $script:looks = 2; $script:isBusy = $true
            function Get-RemoteAccess { [pscustomobject]@{ VpnS2SStatus = $script:status } }
            function Uninstall-RemoteAccess([switch]$Force) { Record 'uninstall'; $script:status = 'Uninstalled'; throw 'The binding handle is invalid.' }
            function Get-Service { [pscustomobject]@{ Status = if ($script:looks-- -gt 0) { Record 'still stopping'; 'StopPending' } else { 'Stopped' } } }
            function Install-RemoteAccess($VpnType) {
                Record "install $VpnType"
                if ($script:isBusy) { $script:isBusy = $false; throw 'This operation returned because the timeout period expired.' }
                $script:status = 'Installed'
            }
            function Set-Service($Name, $StartupType) { Record "set $Name $StartupType" }
            function Start-Service($Name) { Record "start $Name" }
            function Get-VpnS2SInterface { }
            function netsh.exe { }
            """;

        Assert.False(await Machines.TurnOnSiteToSiteAsync(ScriptSandbox.Machine, default));

        Assert.Equal(["uninstall", "still stopping", "still stopping", "install VpnS2S", "install VpnS2S", "set RemoteAccess Automatic", "start RemoteAccess"], _sandbox.Calls);
    }

    [Fact]
    public async Task AnAdapterThatGoes_LosesItsAddressesFirst()
    {
        _sandbox.StandIns = """
            function Get-NetAdapter { [pscustomobject]@{ ifIndex = 5; MacAddress = '00-15-5D-0A-0B-01' }; [pscustomobject]@{ ifIndex = 7; MacAddress = '00-15-5D-0A-0B-02' } }
            function Get-NetIPAddress($InterfaceIndex, $AddressFamily, $PolicyStore) { [pscustomobject]@{ IPAddress = "192.168.110.$InterfaceIndex" } }
            function Remove-NetIPAddress($InterfaceIndex, $IPAddress, [switch]$Confirm) { Record "remove $IPAddress from $InterfaceIndex" }
            """;

        await Machines.ClearAddressesAsync(ScriptSandbox.Machine, "00155D0A0B02", default);

        Assert.Equal(["remove 192.168.110.7 from 7"], _sandbox.Calls);
    }

    private const string Routes = """
        $script:routes = @(ROUTES)
        function Get-NetRoute($DestinationPrefix, $PolicyStore) {
            $script:routes | Where-Object { $_.DestinationPrefix -eq $DestinationPrefix -and ($PolicyStore -ne 'PersistentStore' -or $_.Persistent) }
        }
        function Remove-NetRoute($InputObject, [switch]$Confirm) {
            Record "remove $($InputObject.DestinationPrefix) to $($InputObject.NextHop)"
            $script:routes = @($script:routes | Where-Object { $_ -ne $InputObject })
        }
        function New-NetRoute($DestinationPrefix, $InterfaceIndex, $NextHop) { Record "add $DestinationPrefix to $NextHop on $InterfaceIndex" }
        function Find-NetRoute($RemoteIPAddress) { [pscustomobject]@{ IPAddress = '192.168.100.10' }; [pscustomobject]@{ NextHop = '0.0.0.0'; InterfaceIndex = 5 } }
        """;

    [Fact]
    public async Task ARoute_IsAddedOnce_AndReplacesOnlyTheOneThePlanShowed()
    {
        const string old = "[pscustomobject]@{ DestinationPrefix = '10.0.0.0/16'; NextHop = '192.168.100.9'; Persistent = $true }";
        var range = Ipv4Prefix.Parse("10.0.0.0/16");
        var hop = Ipv4Address.Parse("192.168.100.4");

        _sandbox.StandIns = Routes.Replace("ROUTES", "");
        await Machines.SetRouteAsync(ScriptSandbox.Machine, range, hop, null, default);
        Assert.Equal(["add 10.0.0.0/16 to 192.168.100.4 on 5"], _sandbox.Calls);

        _sandbox.Calls.Clear();
        _sandbox.StandIns = Routes.Replace("ROUTES", old.Replace("100.9", "100.4"));
        await Machines.SetRouteAsync(ScriptSandbox.Machine, range, hop, null, default);
        Assert.Empty(_sandbox.Calls);

        _sandbox.StandIns = Routes.Replace("ROUTES", old);
        await Assert.ThrowsAsync<GuestException>(() => Machines.SetRouteAsync(ScriptSandbox.Machine, range, hop, null, default));
        Assert.Empty(_sandbox.Calls);

        await Machines.SetRouteAsync(ScriptSandbox.Machine, range, hop, Ipv4Address.Parse("192.168.100.9"), default);
        Assert.Equal(["remove 10.0.0.0/16 to 192.168.100.9", "add 10.0.0.0/16 to 192.168.100.4 on 5"], _sandbox.Calls);
    }

    [Theory]
    [InlineData(2, "", "add azure.contoso.com 10.0.1.5 Forest")]
    [InlineData(3, "", "add azure.contoso.com 10.0.1.5 ")]
    [InlineData(2, "[pscustomobject]@{ ZoneType = 'Forwarder' }", "set azure.contoso.com 10.0.1.5")]
    public async Task AForwarder_IsAddedForTheWholeForestOnADomainController_OrChanged(int productType, string zone, string expected)
    {
        _sandbox.StandIns = $$"""
            function Get-CimInstance { [pscustomobject]@{ ProductType = {{productType}} } }
            function Get-DnsServerZone { {{zone}} }
            function Add-DnsServerConditionalForwarderZone($Name, $MasterServers, $ReplicationScope) { Record "add $Name $MasterServers $ReplicationScope" }
            function Set-DnsServerConditionalForwarderZone($Name, $MasterServers) { Record "set $Name $MasterServers" }
            """;

        await Machines.SetForwarderAsync(ScriptSandbox.Machine, "azure.contoso.com", [Ipv4Address.Parse("10.0.1.5")], default);

        Assert.Equal([expected], _sandbox.Calls);
    }

    [Theory]
    [InlineData("10.0.1.5", new[] { "removed azure.contoso.com" })]
    [InlineData("10.0.1.77", new string[0])]
    public async Task AForwarder_IsRemovedOnlyWithTheServersThatTheLinkGaveIt(string server, string[] expected)
    {
        _sandbox.StandIns = $$"""
            function Get-DnsServerZone { [pscustomobject]@{ ZoneType = 'Forwarder'; MasterServers = @([System.Net.IPAddress]'{{server}}') } }
            function Remove-DnsServerZone($Name, [switch]$Force) { Record "removed $Name" }
            """;

        await Machines.RemoveForwarderAsync(ScriptSandbox.Machine, "azure.contoso.com", [Ipv4Address.Parse("10.0.1.5")], default);

        Assert.Equal(expected, _sandbox.Calls);
    }

    [Fact]
    public async Task AZoneOfItsOwn_IsNeverTurnedIntoAForwarder()
    {
        _sandbox.StandIns = """
            function Get-DnsServerZone { [pscustomobject]@{ ZoneType = 'Primary' } }
            function Remove-DnsServerZone { Record 'removed' }
            """;

        await Assert.ThrowsAsync<GuestException>(() =>
            Machines.SetForwarderAsync(ScriptSandbox.Machine, "contoso.com", [Ipv4Address.Parse("10.0.1.5")], default));
        await Machines.RemoveForwarderAsync(ScriptSandbox.Machine, "contoso.com", [Ipv4Address.Parse("10.0.1.5")], default);

        Assert.Empty(_sandbox.Calls);
    }

    [Fact]
    public async Task ANewAdapter_GetsAFixedAddressAndStaysOutOfDns()
    {
        _sandbox.StandIns = """
            function Get-NetAdapter { [pscustomobject]@{ Name = 'Ethernet'; ifIndex = 5; MacAddress = '00-15-5D-0A-0B-01' }; [pscustomobject]@{ Name = 'Ethernet 2'; ifIndex = 8; MacAddress = '00-15-5D-0A-0B-02' } }
            function Get-NetIPAddress { }
            function Set-NetIPInterface($InterfaceIndex, $AddressFamily, $Dhcp) { Record "dhcp $InterfaceIndex $Dhcp" }
            function New-NetIPAddress($InterfaceIndex, $IPAddress, $PrefixLength) { Record "address $InterfaceIndex $IPAddress/$PrefixLength" }
            function Set-DnsClient($InterfaceIndex, $RegisterThisConnectionsAddress) { Record "register $InterfaceIndex $RegisterThisConnectionsAddress" }
            """;

        await Machines.SetAddressAsync(ScriptSandbox.Machine, "00155D0A0B02", Ipv4Address.Parse("192.168.110.4"), 24, default);

        Assert.Equal(["dhcp 8 Disabled", "address 8 192.168.110.4/24", "register 8 False"], _sandbox.Calls);
    }
}
