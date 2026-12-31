#Requires -Version 7
<#
.SYNOPSIS
  Publishes Lab Manager (Release, win-x64, self-contained) and builds the MSI into artifacts/, signed for the updates of the app.
.DESCRIPTION
  Writes artifacts/LabManager-<version>.msi, .msi.sha256 and .msi.sig.
  The version comes from <Version> in Directory.Build.props. Does not install anything.

  Update signing: the app only installs an update whose .sig is a valid ECDSA P-256 signature
  (over the MSI's SHA-256 digest) for the public key built into the app. The private key lives
  OUTSIDE the repository, at %LOCALAPPDATA%\LabManager-release\update-signing-key.bin, protected
  with DPAPI (CurrentUser). It is created on first run. BACK THAT FILE UP: when it is lost, every
  installed copy of the app refuses all later updates, because the public key inside the app
  cannot be replaced remotely. The public key (not secret) is written to
  src/LabManager.App/update-public-key.txt and embedded in the app; commit that file when it changes.

  The MSI itself is not Authenticode-signed, so Windows SmartScreen warns on first run.
.EXAMPLE
  tools/build-installer.ps1
.EXAMPLE
  tools/build-installer.ps1 -WithoutSignature -Version 0.1.57
#>
param(
  # For trying it out: writes no .sig, and neither needs a key nor creates one. The app still has the public key of the
  # releases, so it installs the next one by itself.
  [switch] $WithoutSignature,

  # Instead of the one in Directory.Build.props.
  [string] $Version
)
$ErrorActionPreference = 'Stop'

$root      = Split-Path $PSScriptRoot -Parent
$artifacts = Join-Path $root 'artifacts'
$publish   = Join-Path $artifacts 'publish'
$wixOut    = Join-Path $artifacts 'wix'

Add-Type -AssemblyName System.Security.Cryptography.ProtectedData

$keyDir     = Join-Path $env:LOCALAPPDATA 'LabManager-release'
$keyFile    = Join-Path $keyDir 'update-signing-key.bin'
$publicFile = Join-Path $root 'src\LabManager.App\update-public-key.txt'
$scope      = [System.Security.Cryptography.DataProtectionScope]::CurrentUser

function Get-UpdateSigningKey {
  # Returns an ECDsa holding the private key. Creates and DPAPI-protects the key when it is missing.
  $ecdsa = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve]::CreateFromFriendlyName('nistP256'))

  if (Test-Path $keyFile) {
    $pkcs8 = [System.Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($keyFile), $null, $scope)
    $read = 0
    $ecdsa.ImportPkcs8PrivateKey($pkcs8, [ref]$read)
    [Array]::Clear($pkcs8)
    return $ecdsa
  }

  New-Item -ItemType Directory -Force -Path $keyDir | Out-Null
  $pkcs8 = $ecdsa.ExportPkcs8PrivateKey()
  [IO.File]::WriteAllBytes($keyFile, [System.Security.Cryptography.ProtectedData]::Protect($pkcs8, $null, $scope))
  [Array]::Clear($pkcs8)

  $pub = [Convert]::ToBase64String($ecdsa.ExportSubjectPublicKeyInfo())
  Write-Host ''
  Write-Host '################################################################' -ForegroundColor Red
  Write-Host ' A NEW UPDATE SIGNING KEY WAS CREATED.' -ForegroundColor Red
  Write-Host " BACK UP THIS FILE NOW: $keyFile" -ForegroundColor Red
  Write-Host ' It is DPAPI-protected for this Windows user: it opens only on this' -ForegroundColor Red
  Write-Host ' account on this machine. If you lose it, installed copies can never update.' -ForegroundColor Red
  Write-Host " Public key: $pub" -ForegroundColor Red
  Write-Host '################################################################' -ForegroundColor Red
  Write-Host ''
  return $ecdsa
}

if (-not $WithoutSignature) {
  $signer    = Get-UpdateSigningKey
  $publicKey = [Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo())
  $current   = if (Test-Path $publicFile) { (Get-Content $publicFile -Raw).Trim() } else { '' }
  if ($current -ne $publicKey) {
    [IO.File]::WriteAllText($publicFile, "$publicKey`n", [Text.UTF8Encoding]::new($false))
    Write-Host "Wrote the current public key to $publicFile. Commit it." -ForegroundColor Yellow
  }
}

if (Test-Path $artifacts) { Remove-Item $artifacts -Recurse -Force }
New-Item -ItemType Directory -Path $publish, $wixOut | Out-Null
$otherVersion = @(if ($Version) { "-p:Version=$Version" })

# Deterministic + ContinuousIntegrationBuild turn on the PathMap in Directory.Build.props, so no
# local paths end up in the binaries. DebugType=none keeps .pdb files out of the output.
# update-public-key.txt is embedded in the app by this build.
dotnet publish (Join-Path $root 'src\LabManager.App\LabManager.App.csproj') `
  -c Release -r win-x64 --self-contained true `
  -p:DebugType=none -p:DebugSymbols=false `
  -p:Deterministic=true -p:ContinuousIntegrationBuild=true `
  @otherVersion `
  -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

$pdbs = Get-ChildItem $publish -Recurse -Filter *.pdb
if ($pdbs) { throw "Publish output contains .pdb files: $($pdbs.Name -join ', ')" }

dotnet build (Join-Path $root 'installer\LabManager.Installer.wixproj') `
  -c Release `
  "-p:AppPublishDir=$publish\" `
  "-p:OutputPath=$wixOut\" `
  @otherVersion
if ($LASTEXITCODE -ne 0) { throw "MSI build failed ($LASTEXITCODE)" }

$built = Get-ChildItem $wixOut -Recurse -Filter 'LabManager-*.msi' | Select-Object -First 1
if (-not $built) { throw 'No MSI was produced.' }

$msi = Join-Path $artifacts $built.Name
Move-Item $built.FullName $msi

# sha256sum format ("<hash>  <file>"); the app's updater reads the first token.
$hash = (Get-FileHash $msi -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$msi.sha256", "$hash  $($built.Name)`n", [Text.UTF8Encoding]::new($false))

if (-not $WithoutSignature) {
  # Detached signature over the SHA-256 digest (the digest the app computes after it downloads the MSI).
  # SignHash returns the IEEE P1363 form (r then s, 64 bytes); the .sig file holds it as base64.
  $digest    = [Convert]::FromHexString($hash)
  $signature = $signer.SignHash($digest)
  [IO.File]::WriteAllText("$msi.sig", [Convert]::ToBase64String($signature) + "`n", [Text.UTF8Encoding]::new($false))

  # Self-check against the public key file that was embedded in this build.
  $check = [System.Security.Cryptography.ECDsa]::Create()
  $read = 0
  $check.ImportSubjectPublicKeyInfo([Convert]::FromBase64String((Get-Content $publicFile -Raw).Trim()), [ref]$read)
  if (-not $check.VerifyHash($digest, $signature)) { throw 'The new signature does not verify against src/LabManager.App/update-public-key.txt.' }
  $check.Dispose()
  $signer.Dispose()
}

Remove-Item $wixOut -Recurse -Force

Write-Host "MSI:    $msi ($([math]::Round((Get-Item $msi).Length / 1MB, 1)) MB)"
Write-Host "SHA256: $hash"
Write-Host $($WithoutSignature ? 'SIG:    none, so no installed copy takes this as an update' : "SIG:    $msi.sig (verified against the embedded public key)")
