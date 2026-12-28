<#
.SYNOPSIS
Signs the packages of a release, so that installed servers accept them as an update.
.DESCRIPTION
Once, to make the key:    .\sign-release.ps1 -NewKey
For each release:         .\sign-release.ps1 0.45.0
It asks for the password of the key. Put the .sig files into the release, next to the packages.

Keep the private key off GitHub, and a copy of it and its password in a safe place: without it, servers take no more updates by themselves,
and each one needs the new version by hand. deploy\release-key.pem has the public half and belongs to the source code.
.PARAMETER Version
The version whose packages are in the folder publish.
.PARAMETER NewKey
Make a new key. Its public half is added to deploy\release-key.pem.
.PARAMETER KeyFile
Where the private key is.
#>
#Requires -Version 7.4
param(
    [Parameter(Mandatory, Position = 0, ParameterSetName = 'Sign')][ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version,
    [Parameter(Mandatory, ParameterSetName = 'New')][switch] $NewKey,
    [string] $KeyFile = (Join-Path $HOME 'release-signing-key.pem'),
    [string] $Folder = (Join-Path $PSScriptRoot 'publish')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$public = Join-Path $PSScriptRoot 'deploy/release-key.pem'
$sha256 = [Security.Cryptography.HashAlgorithmName]::SHA256

function Read-Password([string] $Question) { [Net.NetworkCredential]::new('', (Read-Host $Question -AsSecureString)).Password }

if ($NewKey) {
    if (Test-Path $KeyFile) { throw "$KeyFile exists already. Nothing was changed." }
    $password = Read-Password 'A new password for the key, at least 12 characters'
    if ($password.Length -lt 12) { throw 'The password is too short. Nothing was changed.' }
    if ($password -cne (Read-Password 'The same password again')) { throw 'The two are different. Nothing was changed.' }
    $key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $protection = [Security.Cryptography.PbeParameters]::new('Aes256Cbc', $sha256, 600000)
    [IO.File]::WriteAllText($KeyFile, $key.ExportEncryptedPkcs8PrivateKeyPem($password, $protection) + "`n")
    [IO.File]::AppendAllText($public, $key.ExportSubjectPublicKeyInfoPem() + "`n")
    Write-Host "The private key is $KeyFile. Keep a copy of it and the password in a safe place, and never put it on GitHub."
    Write-Host "The public key was added to $public. Commit that file."
    return
}

$sums = @(Get-ChildItem $Folder -File | Where-Object Name -Match "-$([regex]::Escape($Version))-(linux|win)-[a-z0-9]+\.(tar\.gz|zip)\.sha256$")
if ($sums.Count -eq 0) { throw "There are no packages of $Version in $Folder." }
$key = [Security.Cryptography.ECDsa]::Create()
$key.ImportFromEncryptedPem([IO.File]::ReadAllText($KeyFile), (Read-Password "The password of $KeyFile"))
if (-not [IO.File]::ReadAllText($public).ReplaceLineEndings("`n").Contains($key.ExportSubjectPublicKeyInfoPem())) { throw "The key in $KeyFile does not belong to $public, so servers would refuse the release." }
foreach ($sum in $sums) {
    # What is signed is what lies here, and not what somebody wrote into the checksum.
    $package = $sum.FullName -replace '\.sha256$'
    $line = "$((Get-FileHash $package -Algorithm SHA256).Hash.ToLowerInvariant())  $(Split-Path $package -Leaf)"
    if ([IO.File]::ReadAllText($sum.FullName).TrimEnd() -cne $line) { throw "$($sum.Name) does not belong to its package." }
    $signature = $key.SignData([IO.File]::ReadAllBytes($sum.FullName), $sha256, [Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence)
    [IO.File]::WriteAllText("$($sum.FullName).sig", [Convert]::ToBase64String($signature) + "`n")
    Write-Host "Signed $(Split-Path $package -Leaf)"
}
