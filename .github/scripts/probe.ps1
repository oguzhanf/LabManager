# One-time: how the Host Network Service lists Hyper-V switches and container networks.
$ErrorActionPreference = 'Continue'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'Only for a machine of GitHub.' }
Set-Location (Split-Path (Split-Path $PSScriptRoot))
"PowerShell $($PSVersionTable.PSVersion), .NET $([Environment]::Version)"
dotnet build src/LabManager.HyperV -v quiet -clp:NoSummary
$dll = Get-ChildItem src\LabManager.HyperV\bin -Recurse -Filter LabManager.HyperV.dll | Select-Object -First 1
$read = [Reflection.Assembly]::LoadFrom($dll.FullName).GetType('LabManager.HyperV.Networking.HostComputeNetworks').GetMethod('ReadDocuments')

function Show([string] $Title) {
    Write-Host "::group::$Title"
    "The service is $((Get-Service hns).Status)"
    try { $read.Invoke($null, @()) | ForEach-Object { "HCN $_" } } catch { "HCN failed: $_" }
    "The service is $((Get-Service hns).Status)"
    Get-VMSwitch | Sort-Object Name | ForEach-Object { "switch $($_.Name) $($_.Id) $($_.SwitchType)" }
    Get-NetIPAddress -AddressFamily IPv4 | ForEach-Object { "address $($_.IPAddress)/$($_.PrefixLength) on $($_.InterfaceAlias)" }
    Get-NetNat | ForEach-Object { "nat $($_.Name) $($_.InternalIPInterfaceAddressPrefix)" }
    Write-Host '::endgroup::'
}

Show 'At the start'
New-VMSwitch -Name probe-internal -SwitchType Internal | Out-Null
New-VMSwitch -Name probe-private -SwitchType Private | Out-Null
Start-Sleep -Seconds 5
Show 'After two new switches'
New-NetIPAddress -InterfaceAlias 'vEthernet (probe-internal)' -IPAddress 192.168.77.1 -PrefixLength 24 | Out-Null
New-VM -Name empty -Generation 2 -MemoryStartupBytes 1GB -NoVHD -SwitchName probe-internal | Out-Null
Start-VM -Name empty
Start-Sleep -Seconds 10
Show 'With an address, and with a machine that runs on one of them'
Restart-Service hns -Force
Start-Sleep -Seconds 5
Show 'After a restart of the service'
Get-HnsNetwork | ConvertTo-Json -Depth 8
docker network create -d internal docker-internal
docker network create -d private docker-private
docker network create -d nat --subnet 172.30.1.0/24 docker-nat
Start-Sleep -Seconds 3
Show 'With more container networks'
docker network ls
New-VMSwitch -Name probe-later -SwitchType Internal | Out-Null
Start-Sleep -Seconds 5
Show 'With a switch that is newer than the service'
Stop-VM -Name empty -TurnOff -Force
Remove-VM -Name empty -Force
Remove-VMSwitch -Name probe-private -Force
Show 'Without one of the switches'
hnsdiag list all
exit 0
