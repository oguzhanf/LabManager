# Temporary: what takes WSL's way out away, and what brings it back.
param([Parameter(Mandatory)] [string] $Part)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This script changes the computer it runs on. It only runs on a machine of GitHub.' }
Set-Location (Split-Path (Split-Path $PSScriptRoot))

function Show-Wsl([string] $When) {
    $server = @([Net.Dns]::GetHostAddresses('example.com') | Where-Object AddressFamily -EQ InterNetwork)[0].ToString()
    $answer = wsl.exe -d linux -u root sh -c "nc -z -w 5 $server 80 && echo yes || echo no"
    Write-Host "##[notice]$When, WSL reaches the internet: $answer"
    $interfaces = Get-NetIPInterface -AddressFamily IPv4 | Where-Object InterfaceAlias -NotLike 'Loopback*' | ForEach-Object { "$($_.InterfaceAlias) forwards: $($_.Forwarding)" }
    $networks = Get-HnsNetwork | ForEach-Object { "$($_.Name) $($_.Type) $($_.Subnets.AddressPrefix)" }
    $services = Get-Service WinNat, SharedAccess, hns | ForEach-Object { "$($_.Name) $($_.Status)" }
    Write-Host "   $($interfaces -join '; ')`n   $($networks -join '; ')`n   $($services -join '; ')"
}

# Docker makes its network when it starts.
Start-Service docker
for ($i = 0; $i -lt 30 -and -not (Get-HnsNetwork | Where-Object Name -EQ nat); $i++) { Start-Sleep -Seconds 2 }

function Show-Container([string] $When) {
    # A container of Windows needs an image of several GB. Its network alone says whether it could reach something.
    $nat = Get-HnsNetwork | Where-Object Name -EQ nat
    $address = Get-NetIPAddress -AddressFamily IPv4 | Where-Object InterfaceAlias -EQ 'vEthernet (nat)'
    Write-Host "##[notice]$When, Docker has the network: $($nat.Name) $($nat.Subnets.AddressPrefix), its gateway on this host: $($address.IPAddress); docker says: $((docker network ls --format '{{.Name}} {{.Driver}}') -join ', ')"
}

Show-Wsl 'At first'; Show-Container 'At first'
switch ($Part) {
    'dhcp' {
        .github/scripts/build.ps1 -Tests HyperV -Named DhcpServerLiveTests
        Show-Wsl 'After the DHCP server was installed and used'; Show-Container 'After the DHCP server was installed and used'
    }
    'wsl-service' {
        Stop-Service WinNat -Force; Start-Service WinNat
        Show-Wsl 'After WinNat was stopped and started'; Show-Container 'After WinNat was stopped and started'
        Restart-Service hns -Force
        Start-Sleep -Seconds 5
        Show-Wsl 'After hns was restarted'; Show-Container 'After hns was restarted'
        wsl.exe --shutdown
        Show-Wsl 'After WSL has started again'
        wsl.exe --shutdown
        Get-HnsNetwork | Where-Object Name -Like 'WSL*' | Remove-HnsNetwork
        Show-Wsl 'After WSL has made its network again'
        Restart-Service docker -Force
        Start-Sleep -Seconds 10
        Show-Container 'After docker was restarted'
    }
}
exit 0
