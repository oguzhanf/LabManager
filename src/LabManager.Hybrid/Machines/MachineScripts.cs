namespace LabManager.Hybrid.Machines;

/// <summary>
/// The scripts that run inside machines, in Windows PowerShell 5.1. They are constant: everything that varies arrives
/// in <c>$Params</c> as data, so no name or address can become code. A script that changes something first looks
/// whether it still has to, so running it twice is harmless.
/// </summary>
internal static class MachineScripts
{
    /// <summary>Marks the one line that holds the result, next to whatever else commands print.</summary>
    public const string ResultMarker = "LABMANAGER-RESULT ";

    /// <summary>What Windows needs to end a site-to-site tunnel.</summary>
    private const string Features = "'DirectAccess-VPN', 'Routing', 'RSAT-RemoteAccess-PowerShell'";

    /// <summary>
    /// The start of every script. After a restart, Windows goes on with what it was installing, and a session that begins or ends
    /// then can make it undo that: see <see cref="HyperV.Guest.GuestPrerequisites.Quiet"/>. So a session that finds Windows busy
    /// stays until it is ready.
    /// </summary>
    /// <remarks>After a start, the clock of a machine can be hours off for a moment, so nothing waits until a time of day.</remarks>
    private const string Head = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'

        # A name can be given to another machine between the plan and now. The id cannot.
        if ($Params.machineId) {
            $own = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters' -ErrorAction SilentlyContinue).VirtualMachineId
            if ($own -and $own -ne $Params.machineId) { throw 'This is not the machine the plan was made for.' }
        }

        # An installation that still waits for the restart has the second key as well. Sessions do no harm then.
        function Test-Servicing([string]$key) {
            [bool](Get-Item -LiteralPath "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\$key" -ErrorAction SilentlyContinue)
        }
        $clock = [System.Diagnostics.Stopwatch]::StartNew()
        while ((Test-Servicing 'PackagesPending') -and -not (Test-Servicing 'RebootPending')) {
            if ($clock.Elapsed.TotalSeconds -gt $(if ($Params.patience) { $Params.patience } else { 90 })) { throw 'Windows is finishing an installation in this machine. Try it again in a few minutes.' }
            Start-Sleep -Seconds 2
        }

        function Write-Result($data) { 'LABMANAGER-RESULT ' + (ConvertTo-Json -InputObject $data -Compress -Depth 6) }

        # Some properties have another name in another version of Windows.
        function Get-First($object, [string[]]$names) {
            foreach ($name in $names) {
                $property = $object.PSObject.Properties[$name]
                if ($property -and $null -ne $property.Value) { return $property.Value }
            }
        }

        """;

    /// <summary>
    /// Whether an interface stays connected is in the phone book of Routing and Remote Access. Microsoft's own sample
    /// for Azure sets it there too.
    /// </summary>
    private const string PhoneBook = """
        $phoneBook = Join-Path $env:windir 'System32\ras\router.pbk'
        function Read-PhoneBookEntries {
            $entries = @()
            if (Test-Path -LiteralPath $phoneBook) {
                foreach ($line in @(Get-Content -LiteralPath $phoneBook)) {
                    if ($line -match '^\[(.+)\]\s*$') { $entries += @{ name = $Matches[1]; values = @{} } }
                    elseif ($entries.Count -and $line -match '^([^=]+)=(.*)$') { $entries[-1].values[$Matches[1]] = $Matches[2] }
                }
            }
            $entries
        }
        function Read-PhoneBook([string]$name) {
            $entry = @(Read-PhoneBookEntries | Where-Object { $_.name -eq $name }) | Select-Object -First 1
            if ($entry) { $entry.values } else { @{} }
        }
        function Test-StaysConnected($interface) {
            $entry = Read-PhoneBook $interface.Name
            if ($entry.Count) { return ($entry['IdleDisconnectSeconds'] -eq '0' -and $entry['RedialOnLinkFailure'] -eq '1') }
            $idle = Get-First $interface 'IdleDisconnect', 'IdleDisconnectSeconds'
            return ($idle -eq 0 -and [bool]$interface.Persistent)
        }

        """;

    /// <summary>
    /// The service says that it runs some seconds before Routing and Remote Access answers. After a restart of the machine
    /// that can take a minute.
    /// </summary>
    private const string WaitForRemoteAccess = """
        function Wait-RemoteAccess {
            $clock = [System.Diagnostics.Stopwatch]::StartNew()
            while ($true) {
                try { Get-VpnS2SInterface -ErrorAction Stop | Out-Null; return }
                catch { if ($clock.Elapsed.TotalSeconds -gt 60) { throw } }
                Start-Sleep -Seconds 2
            }
        }

        """;

    /// <summary>
    /// AutomatedLab's role Routing starts Routing and Remote Access without setting it up. Windows then says that site-to-site
    /// VPN is installed, but keeps the ports for clients that dial in, and a tunnel gets the error 633.
    /// </summary>
    private const string TunnelPorts = """
        function Test-TunnelPorts {
            $ports = @(Get-ChildItem -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}' -ErrorAction SilentlyContinue |
                Get-ItemProperty -ErrorAction SilentlyContinue | Where-Object { $_.ComponentId -eq 'ms_agilevpnminiport' })
            return ($ports.Count -eq 0 -or @($ports | Where-Object { $_.EnableForRouting }).Count -gt 0)
        }

        """;

    /// <summary>
    /// The NAT of Routing and Remote Access, as commands for netsh. Without the tools for the service, netsh does not know these
    /// commands, and there is nothing to read.
    /// </summary>
    private const string Nat = """
        function Read-Nat { & netsh.exe routing ip nat dump 2>$null | Where-Object { $_ -match '^\s*(add|set) ' } | ForEach-Object { ([string]$_).Trim() } }
        function Get-NatAdapters { Read-Nat | ForEach-Object { if ($_ -match '^add interface name="(.+)" mode=(?!PRIVATE)') { $Matches[1] } } }

        """;

    // --- Reading ---------------------------------------------------------------------

    /// <summary>
    /// The gateway machine: Windows, adapters, Routing and Remote Access and its VPN interfaces. With
    /// <c>remote</c>, the address of the Azure gateway, also what Windows recorded about failed attempts.
    /// </summary>
    public const string ReadGateway = Head + PhoneBook + WaitForRemoteAccess + TunnelPorts + Nat + $$"""
        $os = Get-CimInstance -ClassName Win32_OperatingSystem
        $result = [ordered]@{
            os = [string]$os.Caption; build = [int]$os.BuildNumber; isServer = ($os.ProductType -ne 1)
            adapters = @(); gateway = $null
            missing = @(); needsRestart = $false; siteToSite = $false; tunnelPorts = $true; nat = @(); service = $null; startType = $null
            interfaces = @(); saved = @(); pings = @(); attempts = $null; events = @()
        }

        $result.adapters = @(foreach ($a in @(Get-NetAdapter -ErrorAction SilentlyContinue)) {
            $addresses = @(Get-NetIPAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                Where-Object { $_.IPAddress -notlike '169.254.*' } | ForEach-Object { "$($_.IPAddress)/$($_.PrefixLength)" })
            $dns = @(Get-DnsClientServerAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | ForEach-Object { $_.ServerAddresses })
            [ordered]@{ name = [string]$a.Name; index = [int]$a.ifIndex; mac = ([string]$a.MacAddress -replace '[-:]', ''); addresses = $addresses; dns = $dns }
        })

        $default = @(Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue) |
            Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1
        if ($default -and $default.NextHop -ne '0.0.0.0') { $result.gateway = [string]$default.NextHop }

        if ($result.isServer) {
            $features = @(Get-WindowsFeature -Name {{Features}})
            $result.missing = @($features | Where-Object { [string]$_.InstallState -notin 'Installed', 'InstallPending' } | ForEach-Object { [string]$_.Name })
            $result.needsRestart = @($features | Where-Object { [string]$_.InstallState -eq 'InstallPending' }).Count -gt 0
        }

        $service = Get-Service -Name RemoteAccess -ErrorAction SilentlyContinue
        if ($service) { $result.service = [string]$service.Status; $result.startType = [string]$service.StartType }

        if (Get-Command -Name Get-VpnS2SInterface -ErrorAction SilentlyContinue) {
            try { $result.siteToSite = [string](Get-RemoteAccess).VpnS2SStatus -eq 'Installed' } catch { }
            $result.tunnelPorts = [bool](Test-TunnelPorts)
            $result.nat = @(Get-NatAdapters)

            if ($result.siteToSite -and $result.service -eq 'Running') {
                Wait-RemoteAccess
                $result.interfaces = @(foreach ($i in @(Get-VpnS2SInterface)) {
                    $traffic = Get-VpnS2SInterfaceStatistics -Name $i.Name -ErrorAction SilentlyContinue
                    [ordered]@{
                        name = [string]$i.Name; destinations = @($i.Destination | ForEach-Object { [string]$_ })
                        enabled = [bool]$i.AdminStatus; state = [string]$i.ConnectionState; lastError = [long]$i.LastError
                        routes = @($i.IPv4Subnet | Where-Object { $_ } | ForEach-Object { [string]$_ })
                        protocol = [string]$i.Protocol; authentication = [string]$i.AuthenticationMethod
                        stays = [bool](Test-StaysConnected $i); custom = [bool]$i.CustomPolicy
                        encryptionMethod = [string]$i.EncryptionMethod; integrityCheckMethod = [string]$i.IntegrityCheckMethod
                        dhGroup = [string]$i.DHGroup; cipherTransformConstants = [string]$i.CipherTransformConstants
                        authenticationTransformConstants = [string]$i.AuthenticationTransformConstants; pfsGroup = [string]$i.PfsGroup
                        lifetimeSeconds = [int](Get-First $i 'SALifeTime', 'SALifeTimeSeconds')
                        lifetimeKilobytes = [long](Get-First $i 'SADataSizeForRenegotiation', 'SADataSizeForRenegotiationKilobytes')
                        bytesIn = [long]$traffic.BytesReceived; bytesOut = [long]$traffic.BytesTransmitted
                    }
                })
            }
        }

        # Windows only shows its interfaces while the service runs. The phone book has them at any time.
        $result.saved = @(Read-PhoneBookEntries | Where-Object { $_.values['PhoneNumber'] } |
            ForEach-Object { [ordered]@{ name = [string]$_.name; destination = [string]$_.values['PhoneNumber'] } })

        $result.pings = @(Get-ScheduledTask -TaskPath '\' -TaskName 'Lab Manager keeps * open' -ErrorAction SilentlyContinue | Where-Object { [string]$_.State -ne 'Disabled' } |
            ForEach-Object { [ordered]@{ task = [string]$_.TaskName; arguments = [string]@($_.Actions)[0].Arguments } })

        # Extra evidence for a diagnosis. Nothing else depends on it, so a failure here is not reported as one.
        if ($Params.remote) {
            try {
                # Event 20169 comes every three minutes: no DHCP server gives addresses to dial-in clients. A link has none.
                $result.events = @(Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'RemoteAccess'; Level = 1, 2, 3; StartTime = (Get-Date).AddDays(-1) } -MaxEvents 500 |
                    Where-Object { $_.Id -ne 20169 } | Select-Object -First 20 |
                    ForEach-Object { [ordered]@{ id = [int]$_.Id; time = $_.TimeCreated.ToUniversalTime().ToString('o'); message = [string]$_.Message } })
            } catch { }

            $file = Join-Path $env:TEMP ('labmanager-' + [guid]::NewGuid().ToString('N') + '.xml')
            try {
                & netsh.exe wfp show netevents "file=$file" "remoteaddr=$($Params.remote)" 'timewindow=3600' | Out-Null
                $log = New-Object System.Xml.XmlDocument
                $log.Load($file)
                $result.attempts = @(foreach ($e in $log.SelectNodes('//item[*/failureErrorCode]')) {
                    [ordered]@{ time = [string]$e.header.timeStamp; type = [string]$e.type
                        error = [string]$e.SelectSingleNode('*/failureErrorCode').InnerText
                        state = [string]$e.SelectSingleNode('*/mmState').InnerText }
                })
            } catch { } finally { Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue }
        }

        Write-Result $result
        """;

    /// <summary>
    /// Asks an address service which address this machine has on the internet, over several new connections. It
    /// connects by address, because an isolated lab may not resolve the name. The certificates go back with the
    /// answer: such a machine often has no current root certificates, so the host checks them.
    /// </summary>
    public const string FindPublicAddress = Head + """
        $answers = @(); $problem = $null
        for ($n = 0; $n -lt $Params.count; $n++) {
            $client = New-Object System.Net.Sockets.TcpClient
            try {
                $address = @($Params.addresses)[$n % @($Params.addresses).Count]
                if (-not $client.ConnectAsync($address, 443).Wait(8000)) { throw "No answer from $address." }
                $client.ReceiveTimeout = 8000; $client.SendTimeout = 8000

                $certificates = New-Object System.Collections.ArrayList
                $collect = [System.Net.Security.RemoteCertificateValidationCallback] {
                    param($connection, $certificate, $chain, $errors)
                    foreach ($element in $chain.ChainElements) { [void]$certificates.Add([Convert]::ToBase64String($element.Certificate.RawData)) }
                    foreach ($other in $chain.ChainPolicy.ExtraStore) { [void]$certificates.Add([Convert]::ToBase64String($other.RawData)) }
                    $true
                }
                $tls = New-Object System.Net.Security.SslStream($client.GetStream(), $false, $collect)
                $tls.AuthenticateAsClient($Params.service, $null, [System.Security.Authentication.SslProtocols]::Tls12, $false)

                $request = [Text.Encoding]::ASCII.GetBytes("GET / HTTP/1.0`r`nHost: $($Params.service)`r`nUser-Agent: LabManager`r`n`r`n")
                $tls.Write($request, 0, $request.Length)
                $text = (New-Object System.IO.StreamReader($tls)).ReadToEnd()

                if ($text -notmatch '\n\s*(\d{1,3}(?:\.\d{1,3}){3})\s*$') { throw "$($Params.service) sent no address." }
                $answers += [ordered]@{ address = $Matches[1]; certificates = @($certificates) }
            }
            catch {
                $cause = $_.Exception
                while ($cause.InnerException) { $cause = $cause.InnerException }
                $problem = $cause.Message
                break
            }
            finally { $client.Close() }
        }
        Write-Result ([ordered]@{ answers = $answers; problem = $problem })
        """;

    /// <summary>
    /// A lab machine: all its routes to other networks, and its conditional forwarders if it is a DNS server. A route has
    /// the next hop 0.0.0.0 for a network that the machine is in, and for a tunnel that it ends itself. With zones in
    /// <c>ask</c>, it asks its own DNS server for a zone that each one of Windows has, and then the servers of the forwarders.
    /// </summary>
    public const string ReadMachine = Head + """
        # Any answer counts. Resolve-DnsName always asks with recursion. A DNS server of Windows then also looks for the host that the
        # zone names as its primary server, and without a way to the internet it answers later than anybody waits.
        function Test-Answer([string]$zone, [string]$server) {
            $name = [byte[]]@(foreach ($label in $zone.Split('.')) { [byte]$label.Length; [Text.Encoding]::ASCII.GetBytes($label) }; [byte]0)
            $client = New-Object System.Net.Sockets.UdpClient
            try {
                $client.Client.ReceiveTimeout = 2000
                $client.Connect($server, 53)
                foreach ($recursion in 0, 1, 0, 1) {
                    $question = [byte[]](@(0x4C, 0x4D, $recursion, 0, 0, 1, 0, 0, 0, 0, 0, 0) + $name + @(0, 6, 0, 1))
                    $from = New-Object System.Net.IPEndPoint ([System.Net.IPAddress]::Any, 0)
                    try { [void]$client.Send($question, $question.Length); if ($client.Receive([ref]$from).Length -ge 12) { return $true } } catch { }
                }
                return $false
            } finally { $client.Close() }
        }

        $result = [ordered]@{ addresses = @(); gateway = $null; routes = @(); dnsServer = $false; dnsAnswers = $true; forwarders = @() }
        $default = @(Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue) |
            Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1
        if ($default -and $default.NextHop -ne '0.0.0.0') { $result.gateway = [string]$default.NextHop }

        $result.addresses = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' } | ForEach-Object { "$($_.IPAddress)/$($_.PrefixLength)" })

        $lasting = @(Get-NetRoute -AddressFamily IPv4 -PolicyStore PersistentStore -ErrorAction SilentlyContinue | ForEach-Object { "$($_.DestinationPrefix) $($_.NextHop)" })
        $result.routes = @(Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
            Where-Object { $_.NextHop -ne '0.0.0.0' -and $_.DestinationPrefix -ne '0.0.0.0/0' } | ForEach-Object {
                [ordered]@{ prefix = [string]$_.DestinationPrefix; nextHop = [string]$_.NextHop; metric = [int]($_.RouteMetric + $_.InterfaceMetric)
                    persistent = ($lasting -contains "$($_.DestinationPrefix) $($_.NextHop)") }
            })

        if ((Get-Service -Name DNS -ErrorAction SilentlyContinue) -and (Get-Command -Name Get-DnsServerZone -ErrorAction SilentlyContinue)) {
            $result.dnsServer = $true
            if ($Params.ask) { $result.dnsAnswers = @($result.addresses | Where-Object { Test-Answer '127.in-addr.arpa' ($_ -split '/')[0] }).Count -gt 0 }
            # Windows cannot list the zones of a server that does not run.
            $zones = @(try { Get-DnsServerZone } catch { })
            $result.forwarders = @($zones | Where-Object { [string]$_.ZoneType -eq 'Forwarder' } | ForEach-Object {
                $zone = [string]$_.ZoneName; $servers = @($_.MasterServers | ForEach-Object { [string]$_ })
                [ordered]@{ zone = $zone; servers = $servers; silent = @(if (@($Params.ask) -contains $zone) { $servers | Where-Object { -not (Test-Answer $zone $_) } }) }
            })
        }
        Write-Result $result
        """;

    /// <summary>Does nothing. An answer means that scripts can run in the machine.</summary>
    public const string Answer = Head + """
        Write-Result ([ordered]@{ ready = $true })
        """;

    // --- The VPN role ------------------------------------------------------------------

    public const string InstallRole = Head + $$"""
        $names = {{Features}}
        $missing = @(Get-WindowsFeature -Name $names | Where-Object { [string]$_.InstallState -notin 'Installed', 'InstallPending' } | ForEach-Object { [string]$_.Name })
        $restart = $false
        if ($missing.Count) { $restart = [string](Install-WindowsFeature -Name $missing).RestartNeeded -eq 'Yes' }
        $waiting = @(Get-WindowsFeature -Name $names | Where-Object { [string]$_.InstallState -eq 'InstallPending' })
        Write-Result ([ordered]@{ needsRestart = ($restart -or $waiting.Count -gt 0) })
        """;

    public const string Restart = Head + """
        & shutdown.exe /r /t 3 /d p:2:4 /c 'Lab Manager is finishing the installation of Routing and Remote Access.' | Out-Null
        Write-Result ([ordered]@{ restarting = $true })
        """;

    /// <summary>
    /// Turns on site-to-site VPN next to what Routing and Remote Access already does. In many labs the same machine
    /// also gives the lab its internet access, so its NAT settings are put back if they were lost. netsh does not say
    /// whether that worked, so the script looks again.
    /// </summary>
    public const string TurnOnSiteToSite = Head + WaitForRemoteAccess + TunnelPorts + Nat + """
        Import-Module -Name RemoteAccess
        function Test-SiteToSite { try { [string](Get-RemoteAccess).VpnS2SStatus -eq 'Installed' } catch { $false } }

        # The NAT is written down until it is back: Windows can crash meanwhile, and the next run has to know it. Only administrators write there.
        $note = Join-Path $env:windir 'LabManager-nat.txt'
        $before = @(@(Read-Nat) + @(if (Test-Path -LiteralPath $note) { Get-Content -LiteralPath $note }) | Select-Object -Unique)
        if ($before.Count) {
            [IO.File]::WriteAllLines($note, [string[]]$before, [Text.Encoding]::UTF8)
            $file = [IO.File]::OpenWrite($note)
            try { $file.Flush($true) } finally { $file.Close() }
        }

        # Only a new setup of all of it gives it ports for tunnels. The service takes up to some minutes to stop before that.
        if ((Test-SiteToSite) -and -not (Test-TunnelPorts)) {
            # It can lose the connection to the service that it stops, and report an error although it is done.
            try { Uninstall-RemoteAccess -Force | Out-Null } catch { if (Test-SiteToSite) { throw } }
            $clock = [System.Diagnostics.Stopwatch]::StartNew()
            while ([string](Get-Service -Name RemoteAccess).Status -ne 'Stopped' -and $clock.Elapsed.TotalMinutes -lt 5) { Start-Sleep -Seconds 2 }
        }

        # Windows can still be busy with what was there before, and then says that the time is over.
        foreach ($attempt in 1..3) {
            if (Test-SiteToSite) { break }
            try { Install-RemoteAccess -VpnType VpnS2S | Out-Null }
            catch { if ($attempt -eq 3) { throw }; Start-Sleep -Seconds 30 }
        }

        Set-Service -Name RemoteAccess -StartupType Automatic
        if ([string](Get-Service -Name RemoteAccess).Status -ne 'Running') { Start-Service -Name RemoteAccess }
        Wait-RemoteAccess

        $now = @(Read-Nat)
        $lost = @($before | Where-Object { $now -notcontains $_ })
        if ($lost.Count) {
            $file = Join-Path $env:TEMP ('labmanager-' + [guid]::NewGuid().ToString('N') + '.txt')
            try {
                Set-Content -LiteralPath $file -Value (@('pushd routing ip nat', 'install') + $lost + @('popd')) -Encoding Default
                & netsh.exe -f $file | Out-Null
            } finally { Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue }

            $now = @(Read-Nat)
            $missing = @($lost | Where-Object { $now -notcontains $_ })
            if ($missing.Count) {
                throw "Site-to-site VPN is on, but turning it on removed NAT settings of this machine, and they could not be put back. Set them again with 'netsh routing ip nat': $($missing -join '; ')"
            }
        }
        Remove-Item -LiteralPath $note -Force -ErrorAction SilentlyContinue
        Write-Result ([ordered]@{ restoredNat = ($lost.Count -gt 0) })
        """;

    /// <summary>Takes an adapter out of the NAT. netsh does not say whether that worked, so the script looks again.</summary>
    public const string LeaveNat = Head + Nat + """
        & netsh.exe routing ip nat delete interface "name=$($Params.adapter)" | Out-Null
        if (@(Get-NatAdapters) -contains $Params.adapter) { throw "'$($Params.adapter)' is still part of the NAT of this machine." }
        Write-Result ([ordered]@{ left = $true })
        """;

    // --- The VPN interface ----------------------------------------------------------------

    /// <summary>
    /// Makes a key pair for handing over the shared key once. PowerShell can log the parameters of commands, on this
    /// host and in the machine, so the shared key only travels encrypted. The private key cannot be exported and is
    /// deleted when it was used; one that was left over is overwritten here.
    /// </summary>
    public const string NewKeyPair = Head + """
        function New-Key([string]$store) {
            $options = New-Object System.Security.Cryptography.CngKeyCreationParameters
            $options.ExportPolicy = [System.Security.Cryptography.CngExportPolicies]::None
            $options.KeyCreationOptions = [System.Security.Cryptography.CngKeyCreationOptions]"$store, OverwriteExistingKey"
            $options.Provider = [System.Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider
            $size = New-Object System.Security.Cryptography.CngProperty('Length', [BitConverter]::GetBytes(3072), [System.Security.Cryptography.CngPropertyOptions]::None)
            $options.Parameters.Add($size)
            [System.Security.Cryptography.CngKey]::Create([System.Security.Cryptography.CngAlgorithm]::Rsa, $Params.keyName, $options)
        }

        # The machine's store works without a user profile, which such a session may not have.
        $store = 'MachineKey'
        try { $key = New-Key $store } catch { $store = 'None'; $key = New-Key $store }

        $public = (New-Object System.Security.Cryptography.RSACng($key)).ExportParameters($false)
        Write-Result ([ordered]@{ modulus = [Convert]::ToBase64String($public.Modulus); exponent = [Convert]::ToBase64String($public.Exponent); store = $store })
        """;

    /// <summary>
    /// Creates or changes the VPN interface. Without <c>key</c> and <c>encryption</c>, an existing interface keeps
    /// its own.
    /// </summary>
    public const string SetInterface = Head + PhoneBook + WaitForRemoteAccess + """
        Import-Module -Name RemoteAccess

        # Turns off parameter logging for the module whose command gets the shared key.
        function Stop-ParameterLog($module) {
            if ($module) { $module.LogPipelineExecutionDetails = $false; foreach ($m in $module.NestedModules) { Stop-ParameterLog $m } }
        }
        Stop-ParameterLog (Get-Module -Name RemoteAccess)
        Stop-ParameterLog (Get-Command -Name Add-VpnS2SInterface).Module

        Wait-RemoteAccess
        $existing = @(Get-VpnS2SInterface | Where-Object { $_.Name -eq $Params.name }) | Select-Object -First 1
        if ($existing -and $Params.replace) {
            Remove-VpnS2SInterface -Name $Params.name -Force
            $existing = $null
        }

        $settings = @{
            Name = [string]$Params.name; Destination = [string]$Params.destination; IPv4Subnet = [string[]]@($Params.routes); AdminStatus = $true
            AuthenticationMethod = 'PSKOnly'; ResponderAuthenticationMethod = 'PSKOnly'; InitiateConfigPayload = $false
            Persistent = $true; NumberOfTries = 0; IdleDisconnectSeconds = 0
        }
        if ($Params.encryption) {
            $settings.CustomPolicy = $true
            foreach ($p in $Params.encryption.PSObject.Properties) { $settings[$p.Name] = $p.Value }
        }

        $private = $null
        try {
            if ($Params.key) {
                $private = [System.Security.Cryptography.CngKey]::Open($Params.keyName, [System.Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider, [System.Security.Cryptography.CngKeyOpenOptions]$Params.keyStore)
                $rsa = New-Object System.Security.Cryptography.RSACng($private)
                $settings.SharedSecret = [Text.Encoding]::UTF8.GetString($rsa.Decrypt([Convert]::FromBase64String($Params.key), [System.Security.Cryptography.RSAEncryptionPadding]::OaepSHA256))
            }
            if ($existing) { Set-VpnS2SInterface @settings -Force }
            else { Add-VpnS2SInterface @settings -Protocol IKEv2 }
        }
        finally {
            $settings.Remove('SharedSecret')
            if ($private) { $private.Delete() }
        }

        $entry = Read-PhoneBook $Params.name
        if ($entry.Count -and ($entry['IdleDisconnectSeconds'] -ne '0' -or $entry['RedialOnLinkFailure'] -ne '1')) {
            Add-Type -Namespace LabManager -Name PhoneBook -MemberDefinition '[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool WritePrivateProfileString(string section, string key, string value, string file);'
            [void][LabManager.PhoneBook]::WritePrivateProfileString($Params.name, 'IdleDisconnectSeconds', '0', $phoneBook)
            [void][LabManager.PhoneBook]::WritePrivateProfileString($Params.name, 'RedialOnLinkFailure', '1', $phoneBook)
            Restart-Service -Name RemoteAccess -Force
            Wait-RemoteAccess
        }
        Write-Result ([ordered]@{ created = (-not $existing) })
        """;

    /// <summary>
    /// Connects the interface, after disconnecting it when changed settings have to take effect. The interface tries
    /// forever, and the command could wait as long, so it runs as a job and this script stops looking after a while.
    /// </summary>
    public const string Connect = Head + """
        $now = Get-VpnS2SInterface -Name $Params.name
        if ($Params.reconnect -and [string]$now.ConnectionState -eq 'Connected') {
            Disconnect-VpnS2SInterface -Name $Params.name -Force
            $now = Get-VpnS2SInterface -Name $Params.name
        }

        $problem = $null
        if ([string]$now.ConnectionState -ne 'Connected') {
            $job = Connect-VpnS2SInterface -Name $Params.name -AsJob
            $clock = [System.Diagnostics.Stopwatch]::StartNew()
            do {
                Start-Sleep -Seconds 2
                $now = Get-VpnS2SInterface -Name $Params.name
            } while ([string]$now.ConnectionState -ne 'Connected' -and [string]$job.State -ne 'Failed' -and $clock.Elapsed.TotalSeconds -lt $Params.wait)

            if ([string]$job.State -eq 'Failed') { try { Receive-Job -Job $job -ErrorAction Stop | Out-Null } catch { $problem = $_.Exception.Message } }
        }
        Write-Result ([ordered]@{ state = [string]$now.ConnectionState; lastError = [long]$now.LastError; problem = $problem })
        """;

    /// <summary>Lets Windows send pings into the tunnel, with an account that has few rights.</summary>
    public const string KeepOpen = Head + """
        $action = New-ScheduledTaskAction -Execute (Join-Path $env:windir 'System32\ping.exe') -Argument $Params.arguments
        $trigger = New-ScheduledTaskTrigger -Once -At ([datetime]'2020-01-01') -RepetitionInterval (New-TimeSpan -Minutes $Params.minutes) # it has begun, whatever the clock says
        $account = New-ScheduledTaskPrincipal -UserId 'S-1-5-19' -LogonType ServiceAccount
        # A machine on a portable computer sees its battery, and a task does not start then by itself. Each run overlaps with the next.
        $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances Parallel -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
        Register-ScheduledTask -TaskPath '\' -TaskName $Params.task -Description $Params.description -Action $action -Trigger $trigger -Principal $account -Settings $settings -Force | Out-Null
        Write-Result ([ordered]@{ set = $true })
        """;

    public const string RemoveInterface = Head + """
        Get-ScheduledTask -TaskPath '\' -TaskName $Params.task -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false
        $existing = @(Get-VpnS2SInterface -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq $Params.name }) | Select-Object -First 1
        if ($existing) {
            if ([string]$existing.ConnectionState -eq 'Connected') { Disconnect-VpnS2SInterface -Name $Params.name -Force }
            Remove-VpnS2SInterface -Name $Params.name -Force
        }
        Write-Result ([ordered]@{ removed = [bool]$existing })
        """;

    // --- Addresses, routes and names ----------------------------------------------------------

    /// <summary>Gives the adapter with this MAC address a fixed address, and no default gateway.</summary>
    public const string SetAddress = Head + """
        $adapter = @(Get-NetAdapter | Where-Object { ([string]$_.MacAddress -replace '[-:]', '') -eq $Params.mac }) | Select-Object -First 1
        if (-not $adapter) { throw 'Windows does not show the new network adapter yet.' }

        $has = @(Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -eq $Params.address })
        if (-not $has.Count) {
            Set-NetIPInterface -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -Dhcp Disabled
            New-NetIPAddress -InterfaceIndex $adapter.ifIndex -IPAddress $Params.address -PrefixLength $Params.length | Out-Null
            # The other lab's names must not lead to this address.
            Set-DnsClient -InterfaceIndex $adapter.ifIndex -RegisterThisConnectionsAddress $false
        }
        Write-Result ([ordered]@{ name = [string]$adapter.Name })
        """;

    /// <summary>Takes the fixed addresses from the adapter with this MAC address. Windows remembers them when the adapter is gone.</summary>
    public const string ClearAddresses = Head + """
        $adapter = @(Get-NetAdapter | Where-Object { ([string]$_.MacAddress -replace '[-:]', '') -eq $Params.mac }) | Select-Object -First 1
        $had = @(if ($adapter) { Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -PolicyStore PersistentStore -ErrorAction SilentlyContinue | ForEach-Object { [string]$_.IPAddress } })
        foreach ($address in $had) { Remove-NetIPAddress -InterfaceIndex $adapter.ifIndex -IPAddress $address -Confirm:$false }
        Write-Result ([ordered]@{ cleared = $had.Count })
        """;

    /// <summary>
    /// Sets the next hop for a range, also "0.0.0.0/0". A route to another next hop is replaced only when it is the
    /// one the plan showed.
    /// </summary>
    public const string SetRoute = Head + """
        $existing = @(Get-NetRoute -DestinationPrefix $Params.prefix -ErrorAction SilentlyContinue)
        foreach ($r in $existing | Where-Object { $_.NextHop -ne $Params.nextHop }) {
            if ($r.NextHop -ne $Params.replaces) { throw "There is another route for $($Params.prefix), to $($r.NextHop)." }
            Remove-NetRoute -InputObject $r -Confirm:$false
        }

        $kept = @(Get-NetRoute -DestinationPrefix $Params.prefix -PolicyStore PersistentStore -ErrorAction SilentlyContinue | Where-Object { $_.NextHop -eq $Params.nextHop })
        if (-not $kept.Count) {
            # An active route that does not survive a restart is in the way of the lasting one.
            $existing | Where-Object { $_.NextHop -eq $Params.nextHop } | ForEach-Object { Remove-NetRoute -InputObject $_ -Confirm:$false }
            $path = @(Find-NetRoute -RemoteIPAddress $Params.nextHop | Where-Object { $_.NextHop }) | Select-Object -First 1
            if (-not $path -or $path.NextHop -ne '0.0.0.0') { throw "This machine has no adapter in the network of $($Params.nextHop)." }
            New-NetRoute -DestinationPrefix $Params.prefix -InterfaceIndex $path.InterfaceIndex -NextHop $Params.nextHop | Out-Null
        }
        Write-Result ([ordered]@{ set = $true })
        """;

    public const string RemoveRoute = Head + """
        $existing = @(Get-NetRoute -DestinationPrefix $Params.prefix -ErrorAction SilentlyContinue | Where-Object { $_.NextHop -eq $Params.nextHop })
        foreach ($r in $existing) { Remove-NetRoute -InputObject $r -Confirm:$false }
        Write-Result ([ordered]@{ removed = $existing.Count })
        """;

    /// <summary>Creates or changes a conditional forwarder. On a domain controller all DNS servers of the forest get it.</summary>
    public const string SetForwarder = Head + """
        Import-Module -Name DnsServer
        $servers = [System.Net.IPAddress[]]@($Params.servers)
        $zone = Get-DnsServerZone -Name $Params.zone -ErrorAction SilentlyContinue
        if ($zone -and [string]$zone.ZoneType -ne 'Forwarder') { throw "This DNS server already has a zone '$($Params.zone)' of its own." }

        if ($zone) { Set-DnsServerConditionalForwarderZone -Name $Params.zone -MasterServers $servers }
        else {
            $scope = @{}
            if ((Get-CimInstance -ClassName Win32_OperatingSystem).ProductType -eq 2) { $scope.ReplicationScope = 'Forest' }
            Add-DnsServerConditionalForwarderZone -Name $Params.zone -MasterServers $servers @scope
        }
        Write-Result ([ordered]@{ set = $true })
        """;

    public const string ReadForwarder = Head + """
        $zone = Get-DnsServerZone -Name $Params.zone -ErrorAction SilentlyContinue
        $servers = @()
        if ($zone -and [string]$zone.ZoneType -eq 'Forwarder') { $servers = @($zone.MasterServers | ForEach-Object { [string]$_ }) }
        Write-Result ([ordered]@{ servers = $servers })
        """;

    /// <summary>Removes a forwarder only while it still has the servers that the link gave it.</summary>
    public const string RemoveForwarder = Head + """
        $zone = Get-DnsServerZone -Name $Params.zone -ErrorAction SilentlyContinue
        $isOurs = $zone -and [string]$zone.ZoneType -eq 'Forwarder' -and
            -not (Compare-Object -ReferenceObject @($Params.servers) -DifferenceObject @($zone.MasterServers | ForEach-Object { [string]$_ }))
        if ($isOurs) { Remove-DnsServerZone -Name $Params.zone -Force }
        Write-Result ([ordered]@{ removed = [bool]$isOurs })
        """;

    /// <summary>
    /// The same script for Azure's Run Command, which hands over parameters as text on a command line. Base64 needs
    /// no quoting there. Only scripts without a secret run this way. It goes to Azure line by line, and the source has
    /// Windows' line endings or not, depending on how it was checked out.
    /// </summary>
    public static string ForRunCommand(string script) =>
        "param([string]$Data)\n" +
        "$Params = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Data)) | ConvertFrom-Json\n" +
        script.ReplaceLineEndings("\n");
}
