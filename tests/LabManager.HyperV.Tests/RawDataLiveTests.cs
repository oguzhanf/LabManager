using LabManager.HyperV.Networking;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>Collects raw data for the fixes. Not for keeping.</summary>
[Collection("Real host")]
public sealed class RawDataLiveTests(ITestOutputHelper output)
{
    private async Task ShowAsync(string title, string script)
    {
        output.WriteLine($"===== {title}");
        try { foreach (var line in await RealHost.AskAsync(script)) output.WriteLine(line); }
        catch (Exception ex) { output.WriteLine(ex.Message); }
    }

    private void ShowDocuments(string title)
    {
        output.WriteLine($"===== HCN documents: {title}");
        foreach (var document in HostComputeNetworks.ReadDocuments()) output.WriteLine(document);
    }

    [ThrowawayHostFact]
    public async Task Networks()
    {
        await ShowAsync("make switches in every way", """
            $null = New-VMSwitch -Name net-internal -SwitchType Internal
            $null = New-VMSwitch -Name net-private -SwitchType Private
            Add-VMNetworkAdapter -ManagementOS -SwitchName net-internal -Name net-second
            docker network create --driver internal docker-internal
            docker network create --driver private docker-private
            Start-Sleep -Seconds 5
            docker network ls
            """);
        ShowDocuments("two of Hyper-V, three of Docker");

        const string switches = """
            Get-VMSwitch | ForEach-Object { "SWITCH $($_.Name) | $($_.Id) | $($_.SwitchType) | notes '$($_.Notes)'" }
            Get-CimInstance -Namespace root/virtualization/v2 -ClassName Msvm_VirtualEthernetSwitch | ForEach-Object { "WMI SWITCH $($_.ElementName) | $($_.Name) | $($_.Description) | caption $($_.Caption) | owner '$($_.PrimaryOwnerName)' '$($_.PrimaryOwnerContact)' | roles $($_.Roles -join ',') | other $($_.OtherIdentifyingInfo -join ',')" }
            Get-CimInstance -Namespace root/virtualization/v2 -ClassName Msvm_VirtualEthernetSwitchSettingData | ForEach-Object { "WMI SETTINGS $($_.ElementName) | $($_.InstanceID) | notes $($_.Notes -join '/') | $($_.VirtualSystemSubType) | extensions $($_.ExtensionOrder.Count)" }
            Get-VMNetworkAdapter -ManagementOS | ForEach-Object { "HOST ADAPTER $($_.Name) | $($_.SwitchName) | $($_.MacAddress) | device $($_.DeviceId) | $($_.AdapterId)" }
            Get-CimInstance -Namespace root/virtualization/v2 -ClassName Msvm_InternalEthernetPort | ForEach-Object { "WMI HOST PORT $($_.ElementName) | $($_.DeviceID) | $($_.PermanentAddress) | $($_.Name)" }
            Get-CimInstance -Namespace root/virtualization/v2 -ClassName Msvm_EthernetPortAllocationSettingData | ForEach-Object { "WMI ALLOCATION $($_.ElementName) | $($_.InstanceID) | $($_.Address) | $($_.HostResource -join ',')" }
            Get-NetAdapter -IncludeHidden | Where-Object { $_.InterfaceDescription -like 'Hyper-V Virtual Ethernet*' } | ForEach-Object { "NET ADAPTER $($_.Name) | $($_.InterfaceGuid) | $($_.MacAddress) | hidden $($_.Hidden)" }
            """;
        await ShowAsync("Hyper-V", switches);
        await ShowAsync("HNS, the older form", "Get-HnsNetwork | ForEach-Object { $_ | ConvertTo-Json -Depth 6 -Compress }");
        await ShowAsync("HNS in the registry", """
            Get-ChildItem HKLM:\SYSTEM\CurrentControlSet\Services\hns\State -Recurse -Depth 3 -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Name.Replace('HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\hns\State', '')) : $($_.GetValueNames() -join ', ')" } | Select-Object -First 80
            """);
        await ShowAsync("clean", """
            docker network rm docker-internal docker-private
            Get-VMSwitch | Where-Object { $_.Name -like 'net-*' } | Remove-VMSwitch -Force
            """);
    }

    [ThrowawayHostFact]
    public async Task PortMappings()
    {
        const string list = """Get-NetNat | ForEach-Object { "NAT $($_.Name) $($_.InternalIPInterfaceAddressPrefix) active $($_.Active)" }; Get-NetNatStaticMapping | ForEach-Object { "MAPPING $($_.StaticMappingID) of $($_.NatName): $($_.ExternalIPAddress):$($_.ExternalPort) to $($_.InternalIPAddress):$($_.InternalPort), active $($_.Active)" }""";
        const string map = "$null = Add-NetNatStaticMapping -NatName NAME -Protocol TCP -ExternalIPAddress 0.0.0.0 -ExternalPort 8080 -InternalIPAddress 192.168.150.10 -InternalPort 80";

        await ShowAsync("a NAT network with a mapping", "$null = New-NetNat -Name one -InternalIPInterfaceAddressPrefix 192.168.150.0/24; " + map.Replace("NAME", "one") + "; " + list);
        await ShowAsync("the NAT network is removed", "Get-NetNat -Name one | Remove-NetNat -Confirm:$false; " + list);
        await ShowAsync("another one with the same port", "$null = New-NetNat -Name two -InternalIPInterfaceAddressPrefix 192.168.150.0/24; " + map.Replace("NAME", "two") + "; " + list);
        await ShowAsync("removed too, and the first one made again", "Get-NetNat -Name two | Remove-NetNat -Confirm:$false; $null = New-NetNat -Name one -InternalIPInterfaceAddressPrefix 192.168.150.0/24; " + list);
        await ShowAsync("the same mapping again", map.Replace("NAME", "one") + "; " + list);
        await ShowAsync("clean", "Get-NetNatStaticMapping | Remove-NetNatStaticMapping -Confirm:$false; Get-NetNat | Remove-NetNat -Confirm:$false; " + list);
    }

    [ThrowawayHostFact]
    public async Task NameRules()
    {
        const string key = @"HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig";
        const string show = """
            Clear-DnsClientCache
            Get-DnsClientNrptRule | ForEach-Object { "LOCAL $($_.Namespace -join ',') to $($_.NameServers -join ',')" }
            Get-DnsClientNrptPolicy -Effective | ForEach-Object { "EFFECTIVE $($_.Namespace) to $($_.NameServers -join ',')" }
            """;
        await ShowAsync("a rule of this computer", "Add-DnsClientNrptRule -Namespace '.local.contoso.com' -NameServers 192.168.150.1 -Comment 'Created by Lab Manager'; " + show);
        await ShowAsync("the key of a policy alone", $"$null = New-Item -Path '{key}' -Force; " + show);
        await ShowAsync("after gpupdate", "gpupdate /target:computer /force | Out-Null; " + show);
        await ShowAsync("a rule in it", $$"""
            $rule = New-Item -Path '{{key}}\{0F1E2D3C-0000-0000-0000-000000000001}' -Force
            $null = New-ItemProperty -Path $rule.PSPath -Name Name -PropertyType MultiString -Value '.policy.contoso.com'
            $null = New-ItemProperty -Path $rule.PSPath -Name GenericDNSServers -PropertyType String -Value '192.168.150.2'
            $null = New-ItemProperty -Path $rule.PSPath -Name ConfigOptions -PropertyType DWord -Value 8
            $null = New-ItemProperty -Path $rule.PSPath -Name Version -PropertyType DWord -Value 2
            """ + "\n" + show);
        await ShowAsync("after gpupdate", "gpupdate /target:computer /force | Out-Null; " + show);
        await ShowAsync("what a rule of this computer looks like in the registry", """
            Get-ChildItem HKLM:\SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig | ForEach-Object { $k = $_; $k.GetValueNames() | ForEach-Object { "$_ = $($k.GetValue($_) -join ',')" } }
            """);
        await ShowAsync("clean", $"Remove-Item -Path '{key}' -Recurse -Force; Get-DnsClientNrptRule | ForEach-Object {{ Remove-DnsClientNrptRule -Name $_.Name -Force }}; gpupdate /target:computer /force | Out-Null; " + show);
    }
}
