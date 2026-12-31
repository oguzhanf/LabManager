namespace LabManager.HyperV.Networking;

/// <summary>
/// The PowerShell text of every change to host networking. The rules are those of <see cref="HyperVScripts"/>: each
/// script is a constant, parameters arrive as JSON on stdin in <c>$P</c>, and the result is one marked line.
///
/// One more rule: Remove-NetRoute, Remove-NetIPAddress and Remove-NetNat remove everything when they get no filter.
/// So nothing is ever piped into them. A script finds the objects first and passes them one by one with -InputObject.
/// </summary>
internal static class NetworkScripts
{
    private const string Head = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        function Write-LmResult($Ok, $Data, $Err, $Detail) {
            if ($Ok) { $o = @{ ok = $true; data = $Data } }
            else { $o = @{ ok = $false; error = [string]$Err; detail = [string]$Detail } }
            [Console]::Out.WriteLine('@@LM@@' + (ConvertTo-Json -InputObject $o -Compress -Depth 8))
        }
        try {
            $P = [Console]::In.ReadToEnd() | ConvertFrom-Json
            $global:LmResult = $null
            $null = & {
        """;

    private const string Tail = """
            }
            Write-LmResult $true $global:LmResult
            exit 0
        } catch {
            Write-LmResult $false $null $_.Exception.Message ($_ | Out-String)
            exit 1
        }
        """;

    internal static string Compose(string body) =>
        Head + "\n" + string.Join("\n", body.Trim().Split('\n').Select(l => "        " + l.TrimEnd('\r'))) + "\n" + Tail + "\n";

    // ---- NAT ----

    private const string NatFunctions = """
        function Add-LmMapping($natName, $m) {
            $splat = @{
                NatName = $natName
                Protocol = $m.Protocol
                ExternalIPAddress = $m.ExternalAddress
                ExternalPort = [uint16]$m.ExternalPort
                InternalIPAddress = $m.InternalAddress
                InternalPort = [uint16]$m.InternalPort
                RemoteExternalIPAddressPrefix = $m.RemoteRange
            }
            $null = Add-NetNatStaticMapping @splat
        }

        # Windows keeps the port mappings of a NAT network that was deleted. They do nothing any more, also when one with
        # that name is made again, and Windows can then refuse new ones. While the service is stopped, nothing is active.
        function Remove-LmLeftovers($natNames) {
            $stopped = @(Get-NetNat | Where-Object { -not $_.Active } | ForEach-Object { $_.Name })
            $old = @(Get-NetNatStaticMapping | Where-Object {
                -not $_.Active -and @($natNames) -contains $_.NatName -and $stopped -notcontains $_.NatName })
            foreach ($mapping in $old) { Remove-NetNatStaticMapping -InputObject $mapping -Confirm:$false }
        }

        """;

    /// <summary>
    /// Names: of all NAT networks this is about. Remove: names. Create: a name and a range, or null. Mappings: what to
    /// add to NatName. Restore: the removed NAT networks in full, to put back when the new one cannot be made.
    /// </summary>
    internal const string SetNat = NatFunctions + """
        function Remove-LmNat($name) {
            foreach ($nat in @(Get-NetNat | Where-Object { $_.Name -eq $name })) {
                Remove-NetNat -InputObject $nat -Confirm:$false
            }
        }
        foreach ($name in @($P.Remove)) { Remove-LmNat $name }
        Remove-LmLeftovers $P.Names
        try {
            if ($P.Create) { $null = New-NetNat -Name $P.Create.Name -InternalIPInterfaceAddressPrefix $P.Create.Range }
            foreach ($m in @($P.Mappings)) { Add-LmMapping $P.NatName $m }
        } catch {
            $problem = $_.Exception.Message
            if (@($P.Restore).Count -eq 0) { throw }
            try {
                if ($P.Create) { Remove-LmNat $P.Create.Name; Remove-LmLeftovers $P.Create.Name }
                foreach ($nat in @($P.Restore)) {
                    $null = New-NetNat -Name $nat.Name -InternalIPInterfaceAddressPrefix $nat.Range
                    foreach ($m in @($nat.Mappings)) { Add-LmMapping $nat.Name $m }
                }
            } catch {
                throw "$problem The earlier NAT network could not be put back: $($_.Exception.Message)"
            }
            throw "$problem The earlier NAT network was put back."
        }
        """;

    /// <summary>Remove and Add: a port mapping, or null.</summary>
    internal const string SetPortMapping = NatFunctions + """
        if ($P.Remove) {
            $found = @(Get-NetNatStaticMapping | Where-Object {
                $_.NatName -eq $P.Remove.NatName -and
                [int]$_.CimInstanceProperties['Protocol'].Value -eq [int]$P.Remove.ProtocolNumber -and
                $_.ExternalIPAddress -eq $P.Remove.ExternalAddress -and
                [int]$_.ExternalPort -eq [int]$P.Remove.ExternalPort })
            foreach ($mapping in $found) { Remove-NetNatStaticMapping -InputObject $mapping -Confirm:$false }
        }
        if ($P.Add) {
            Remove-LmLeftovers $P.Add.NatName
            try {
                Add-LmMapping $P.Add.NatName $P.Add
            } catch {
                $problem = $_.Exception.Message
                if (-not $P.Remove) { throw }
                Add-LmMapping $P.Remove.NatName $P.Remove
                throw "$problem The earlier port mapping was put back."
            }
        }
        """;

    /// <summary>NatNames: of the NAT networks that are gone.</summary>
    internal const string RemoveLeftoverMappings = NatFunctions + "Remove-LmLeftovers $P.NatNames";

    // ---- routes ----

    /// <summary>
    /// Remove: routes with their adapter index. Add: a route, or null. New-NetRoute saves a route and also uses it
    /// right away.
    /// </summary>
    internal const string SetRoute = """
        function Add-LmRoute($r) {
            $splat = @{
                AddressFamily = 'IPv4'
                DestinationPrefix = $r.Destination
                InterfaceIndex = [uint32]$r.InterfaceIndex
                NextHop = $r.NextHop
                RouteMetric = [uint16]$r.Metric
            }
            $null = New-NetRoute @splat
        }
        foreach ($r in @($P.Remove)) {
            foreach ($store in 'ActiveStore', 'PersistentStore') {
                $found = @(Get-NetRoute -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue | Where-Object {
                    $_.DestinationPrefix -eq $r.Destination -and $_.NextHop -eq $r.NextHop -and
                    [int]$_.InterfaceIndex -eq [int]$r.InterfaceIndex })
                foreach ($route in $found) { Remove-NetRoute -InputObject $route -Confirm:$false }
            }
        }
        if ($P.Add) {
            try {
                Add-LmRoute $P.Add
            } catch {
                $problem = $_.Exception.Message
                if (@($P.Remove).Count -eq 0) { throw }
                foreach ($r in @($P.Remove)) { Add-LmRoute $r }
                throw "$problem The earlier route was put back."
            }
        }
        """;

    // ---- adapters of the host ----

    /// <summary>
    /// The adapter of the host on a switch. Create and Remove: flags. VlanId: a number, or null for none.
    /// </summary>
    internal const string SetHostAdapter = """
        $switch = Get-VMSwitch -Id ([guid]$P.SwitchId)
        if ($P.Create) {
            # The cmdlet only takes a name, and Hyper-V allows several switches with one name.
            if (@(Get-VMSwitch -Name $switch.Name).Count -ne 1) { throw "This host has several switches named '$($switch.Name)'." }
            Add-VMNetworkAdapter -ManagementOS -SwitchName $switch.Name -Name $P.Name
        }
        $found = @(Get-VMNetworkAdapter -ManagementOS | Where-Object { $_.SwitchId -eq $switch.Id -and $_.Name -eq $P.Name })
        if ($found.Count -ne 1) { throw "This host has $($found.Count) adapters named '$($P.Name)' on the switch '$($switch.Name)'." }
        if ($P.Remove) { Remove-VMNetworkAdapter -VMNetworkAdapter $found[0] }
        elseif ($null -ne $P.VlanId) { Set-VMNetworkAdapterVlan -VMNetworkAdapter $found[0] -Access -VlanId ([int]$P.VlanId) }
        else { Set-VMNetworkAdapterVlan -VMNetworkAdapter $found[0] -Untagged }
        """;

    /// <summary>
    /// After: what to set. Before: what to put back when that fails, or null. Both have UseDhcp, Addresses as
    /// "address/length" and Gateway.
    /// </summary>
    internal const string SetIpv4 = """
        $index = [uint32]$P.InterfaceIndex
        function Set-LmIpv4($wanted) {
            if (-not $wanted.UseDhcp) { Set-NetIPInterface -InterfaceIndex $index -AddressFamily IPv4 -Dhcp Disabled }

            # Windows has every address twice: the one in use, and a saved one that comes back after a restart. One
            # from DHCP is only in use, and has to go before the same address can be set by hand.
            $stores = 'PersistentStore', 'ActiveStore'
            $kept = @($wanted.Addresses)
            foreach ($store in $stores) {
                $set = @(Get-NetIPAddress -InterfaceIndex $index -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue |
                    Where-Object { [string]$_.PrefixOrigin -eq 'Manual' } | ForEach-Object { "$($_.IPAddress)/$($_.PrefixLength)" })
                $kept = @($kept | Where-Object { $set -contains $_ })
            }
            foreach ($store in $stores) {
                foreach ($address in @(Get-NetIPAddress -InterfaceIndex $index -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue)) {
                    if ($kept -notcontains "$($address.IPAddress)/$($address.PrefixLength)") { Remove-NetIPAddress -InputObject $address -Confirm:$false }
                }
            }

            $saved = $false
            foreach ($store in $stores) {
                $defaults = @(Get-NetRoute -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue | Where-Object {
                    $_.DestinationPrefix -eq '0.0.0.0/0' -and [uint32]$_.InterfaceIndex -eq $index })
                foreach ($route in $defaults) {
                    if ($wanted.Gateway -and $route.NextHop -eq $wanted.Gateway -and ($store -eq 'PersistentStore' -or $saved)) { $saved = $true }
                    else { Remove-NetRoute -InputObject $route -Confirm:$false }
                }
            }

            if ($wanted.UseDhcp) {
                Set-NetIPInterface -InterfaceIndex $index -AddressFamily IPv4 -Dhcp Enabled

                # Windows asks for an address at once. When nobody answers within seconds, it waits for minutes before
                # it asks again. This host can be cut off until then, so it is told to ask now.
                $end = (Get-Date).AddSeconds(6)
                do {
                    $given = @(Get-NetIPAddress -InterfaceIndex $index -AddressFamily IPv4 -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
                        Where-Object { [string]$_.PrefixOrigin -eq 'Dhcp' })
                    if ($given.Count -eq 0) { Start-Sleep -Milliseconds 500 }
                } while ($given.Count -eq 0 -and (Get-Date) -lt $end)
                if ($given.Count -eq 0) {
                    $name = (Get-NetIPInterface -InterfaceIndex $index -AddressFamily IPv4).InterfaceAlias
                    $asking = Start-Process -FilePath (Join-Path ([Environment]::SystemDirectory) 'ipconfig.exe') -ArgumentList '/renew', "`"$name`"" -WindowStyle Hidden -PassThru

                    # A lab switch has nobody who answers, and the next change can delete its adapter. Nothing may go on then.
                    if (-not $asking.WaitForExit(10000)) { $asking.Kill() }
                }
            }

            foreach ($text in @($wanted.Addresses)) {
                if ($kept -contains $text) { continue }
                $address, $length = $text -split '/'
                $null = New-NetIPAddress -InterfaceIndex $index -AddressFamily IPv4 -IPAddress $address -PrefixLength ([byte]$length)

                # Windows first asks the network whether another computer has the address. Without a network it stays tentative.
                $end = (Get-Date).AddSeconds(8)
                do {
                    $state = [string](Get-NetIPAddress -InterfaceIndex $index -AddressFamily IPv4 -IPAddress $address -PolicyStore ActiveStore).AddressState
                    if ($state -eq 'Duplicate') { throw "Another computer on this network has the address $address already." }
                    if ($state -eq 'Tentative') { Start-Sleep -Milliseconds 250 }
                } while ($state -eq 'Tentative' -and (Get-Date) -lt $end)
            }
            if ($wanted.Gateway -and -not $saved) {
                $null = New-NetRoute -InterfaceIndex $index -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -NextHop $wanted.Gateway
            }
        }
        try {
            Set-LmIpv4 $P.After
        } catch {
            $problem = $_.Exception.Message
            if (-not $P.Before) { throw }
            try { Set-LmIpv4 $P.Before }
            catch { throw "$problem The earlier address could not be put back: $($_.Exception.Message)" }
            throw "$problem The earlier address was put back."
        }
        """;

    /// <summary>
    /// SetServers: a flag. Servers: addresses, or null to take them from DHCP. Suffix and Registers: null leaves the
    /// setting alone, because setting the same suffix by hand would make it independent of DHCP.
    /// </summary>
    internal const string SetDnsClient = """
        $index = [uint32]$P.InterfaceIndex
        if ($P.SetServers) {
            $dns = Get-DnsClientServerAddress -InterfaceIndex $index -AddressFamily IPv4
            if ($null -ne $P.Servers) { Set-DnsClientServerAddress -InputObject $dns -ServerAddresses ([string[]]@($P.Servers)) }
            else { Set-DnsClientServerAddress -InputObject $dns -ResetServerAddresses }
        }
        if ($null -ne $P.Suffix) { Set-DnsClient -InterfaceIndex $index -ConnectionSpecificSuffix $P.Suffix }
        if ($null -ne $P.Registers) { Set-DnsClient -InterfaceIndex $index -RegisterThisConnectionsAddress ([bool]$P.Registers) }
        Clear-DnsClientCache
        """;

    internal const string EnableAdapter = """
        $found = @(Get-NetAdapter -IncludeHidden | Where-Object { [uint32]$_.InterfaceIndex -eq [uint32]$P.InterfaceIndex })
        if ($found.Count -ne 1) { throw 'The adapter is gone.' }
        Enable-NetAdapter -InputObject $found[0] -Confirm:$false
        """;

    internal const string StartService = "Start-Service -Name $P.Name";

    // ---- name resolution ----

    /// <summary>Remove: ids of rules. Add: a rule, or null. The new rule comes first, so a failure loses nothing.</summary>
    internal const string SetNameRule = """
        if ($P.Add) {
            $splat = @{
                Namespace = [string[]]@($P.Add.Namespaces)
                NameServers = [string[]]@($P.Add.Servers)
                DisplayName = $P.Add.DisplayName
                Comment = $P.Add.Comment
            }
            Add-DnsClientNrptRule @splat
        }
        foreach ($id in @($P.Remove)) { Remove-DnsClientNrptRule -Name $id -Force }
        Clear-DnsClientCache
        """;

    // ---- DHCP server ----

    internal const string ReadDhcp = """
        $scopes = @(foreach ($scope in @(Get-DhcpServerv4Scope)) {
            $options = @{}
            foreach ($option in @(Get-DhcpServerv4OptionValue -ScopeId $scope.ScopeId -ErrorAction SilentlyContinue)) { $options[[int]$option.OptionId] = @($option.Value) }
            [ordered]@{
                ScopeId = [string]$scope.ScopeId
                SubnetMask = [string]$scope.SubnetMask
                Name = [string]$scope.Name
                First = [string]$scope.StartRange
                Last = [string]$scope.EndRange
                IsActive = [string]$scope.State -eq 'Active'
                Router = [string](@($options[3])[0])
                DnsServers = @(@($options[6]) | Where-Object { $_ } | ForEach-Object { [string]$_ })
                DnsSuffix = [string](@($options[15])[0])
            }
        })
        $adapters = @(Get-DhcpServerv4Binding | Where-Object { $_.BindingState } | ForEach-Object { [string]$_.InterfaceAlias })
        $global:LmResult = [ordered]@{ Scopes = $scopes; Adapters = $adapters }
        """;

    /// <summary>Adapters: the names of those on which the server answers. It is installed when it is not there.</summary>
    internal const string SetDhcpServer = """
        if (-not (Get-Service -Name DHCPServer -ErrorAction SilentlyContinue)) {
            $result = Install-WindowsFeature -Name DHCP -IncludeManagementTools
            if (-not $result.Success) { throw 'Windows could not install the DHCP Server role.' }
            if ([string]$result.RestartNeeded -eq 'Yes') { throw 'The DHCP Server role is installed. Restart this host, and then apply the plan again.' }
        }
        foreach ($binding in @(Get-DhcpServerv4Binding)) {
            $wanted = @($P.Adapters) -contains $binding.InterfaceAlias
            if ([bool]$binding.BindingState -ne $wanted) { Set-DhcpServerv4Binding -InterfaceAlias $binding.InterfaceAlias -BindingState $wanted }
        }
        """;

    /// <summary>ScopeId: the address of the network. After: the scope, or null to delete it.</summary>
    internal const string SetDhcpScope = """
        if (-not $P.After) { Remove-DhcpServerv4Scope -ScopeId $P.ScopeId -Force; return }
        $after = $P.After
        if (@(Get-DhcpServerv4Scope | Where-Object { [string]$_.ScopeId -eq $P.ScopeId }).Count -eq 0) {
            # It gives out nothing until everything is set.
            Add-DhcpServerv4Scope -Name $after.Name -StartRange $after.First -EndRange $after.Last -SubnetMask $after.SubnetMask -State InActive
        } else {
            Set-DhcpServerv4Scope -ScopeId $P.ScopeId -Name $after.Name -StartRange $after.First -EndRange $after.Last
        }
        foreach ($option in @(@{ Id = 3; Value = $after.Router }, @{ Id = 6; Value = $after.DnsServers }, @{ Id = 15; Value = $after.DnsSuffix })) {
            $value = @(@($option.Value) | Where-Object { $_ })
            # Force: the DNS server of a lab may be off right now.
            if ($value.Count -gt 0) { Set-DhcpServerv4OptionValue -ScopeId $P.ScopeId -OptionId $option.Id -Value $value -Force }
            elseif (@(Get-DhcpServerv4OptionValue -ScopeId $P.ScopeId -OptionId $option.Id -ErrorAction SilentlyContinue).Count -gt 0) {
                Remove-DhcpServerv4OptionValue -ScopeId $P.ScopeId -OptionId $option.Id
            }
        }
        Set-DhcpServerv4Scope -ScopeId $P.ScopeId -State $(if ($after.IsActive) { 'Active' } else { 'InActive' })
        """;
}
