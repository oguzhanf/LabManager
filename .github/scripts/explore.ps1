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

Show-Wsl 'At first'
switch ($Part) {
    'dhcp' {
        .github/scripts/build.ps1 -Tests HyperV -Named DhcpServerLiveTests
        Show-Wsl 'After the DHCP server was installed and used'
    }
    'wsl-steps' {
        foreach ($name in 'TheDnsSettingsOfAnAdapter', 'ASwitch_IsMade', 'Networks_ShareOneNat', 'AnAdapterAndAService', 'AnAddressThatAnotherComputerHas',
            'Addresses_AreUsedAndSaved', 'ANameRule', 'PortMappingsThat', 'TheReader_Says', 'AMachineBehind') {
            .github/scripts/build.ps1 -Tests HyperV -Named "HostNetworkLiveTests.$name"
            Show-Wsl "After $name"
        }
    }
    'wsl-service' {
        Stop-Service WinNat -Force; Start-Service WinNat
        Show-Wsl 'After WinNat was stopped and started'
        wsl.exe --shutdown
        Show-Wsl 'After WSL has started again'
        Restart-Service SharedAccess -Force
        Show-Wsl 'After SharedAccess was restarted'
        wsl.exe --shutdown
        Show-Wsl 'After WSL has started again'
        Restart-Service hns -Force
        Show-Wsl 'After hns was restarted'
        wsl.exe --shutdown
        Show-Wsl 'After WSL has started again'
    }
}
exit 0
