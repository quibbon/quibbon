<#
.SYNOPSIS
Moves the packages of a version from the folder publish to a folder outside of git, and lets "latest" point to the newest one.
.DESCRIPTION
After building:           .\store-packages.ps1 0.50.1
To delete old versions:   .\store-packages.ps1 -Keep 3
Each version gets its own folder there. "latest" is a link to the unpacked package for Windows of the newest version, so that
latest\view.cmd always opens that one. A version that lies there already is never replaced by a different build.
.PARAMETER Version
The version whose packages are in the folder publish. Without it, only the link is set again.
.PARAMETER Keep
How many of the newest versions stay. It shows the older ones and asks before it deletes them. Keep the version that runs on your
servers, and the one before it as the way back.
.PARAMETER From
Where the packages are now.
.PARAMETER To
The folder for all packages. Without it, quibbon-packages beside this repository.
#>
#Requires -Version 7.4
param(
    [Parameter(Position = 0)][ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version,
    [ValidateRange(1, 1000)][int] $Keep,
    [string] $From = (Join-Path $PSScriptRoot 'publish'),
    [string] $To = (Join-Path $PSScriptRoot '../quibbon-packages')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$To = [IO.Path]::GetFullPath($To, $PWD.Path)

if ($Version) {
    $own = "^quibbon-$([regex]::Escape($Version))-(linux|win)-[a-z0-9]+(\.(tar\.gz|zip)(\.sha256(\.sig)?)?)?$"
    $entries = @(Get-ChildItem $From | Where-Object Name -Match $own)
    $archives = @($entries | Where-Object Name -Match '\.(tar\.gz|zip)$')
    if ($archives.Count -eq 0) { throw "There are no packages of $Version in $From." }
    $target = Join-Path $To $Version

    # Everything is looked at before anything moves.
    foreach ($archive in $archives) {
        $hash = (Get-FileHash $archive.FullName -Algorithm SHA256).Hash
        $sum = "$($archive.FullName).sha256"
        if (-not (Test-Path $sum) -or [IO.File]::ReadAllText($sum).TrimEnd() -ne "$hash  $($archive.Name)") { throw "The checksum of $($archive.Name) is missing or wrong. Nothing was moved." }
        $there = Join-Path $target $archive.Name
        if ((Test-Path $there) -and (Get-FileHash $there -Algorithm SHA256).Hash -ne $hash) { throw "$there is a different build of $Version. Nothing was moved. Give the new build its own version." }
    }

    New-Item -ItemType Directory -Force $target | Out-Null
    foreach ($entry in $entries) {
        $there = Join-Path $target $entry.Name
        if (Test-Path $there) { Write-Host "$($entry.Name) is there already." } else { Move-Item $entry.FullName $there }
    }
    # The scripts that install belong to the release too. A copy, because other versions in publish may need them.
    foreach ($name in 'get.sh', 'get.ps1') { if (Test-Path (Join-Path $From $name)) { Copy-Item (Join-Path $From $name) $target } }
    [IO.File]::WriteAllText((Join-Path $target 'latest.txt'), "$Version`n")
    Write-Host "Stored $Version in $target"
}

$newest = Get-ChildItem $To -Directory | Where-Object Name -Match '^\d+\.\d+\.\d+$' | Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName "quibbon-$($_.Name)-win-x64" } | Where-Object { Test-Path (Join-Path $_ 'view.cmd') } | Select-Object -First 1
if (-not $newest) { throw "There is no unpacked package for Windows in $To, so there is nothing for the link." }
$link = Join-Path $To 'latest'
# Get-Item also finds a link whose target is gone.
$old = Get-Item $link -Force -ErrorAction SilentlyContinue
if ($old) {
    if (-not $old.LinkType) { throw "$link is not a link. It stays as it is." }
    # Only the link, and not what it points to.
    [IO.Directory]::Delete($link, $false)
}
# A junction, because a symbolic link needs an administrator.
New-Item -ItemType Junction -Path $link -Target $newest | Out-Null
Write-Host "latest is $newest"

if ($Keep) {
    # Only folders named like a version, and never the one that the link needs.
    $old = @(Get-ChildItem $To -Directory | Where-Object Name -Match '^\d+\.\d+\.\d+$' | Sort-Object { [version]$_.Name } -Descending |
        Select-Object -Skip $Keep | Where-Object FullName -NE (Split-Path $newest))
    if (-not $old) { Write-Host "There are no more than $Keep versions, so nothing to delete."; return }
    $size = ($old | Get-ChildItem -Recurse -File -Force | Measure-Object Length -Sum).Sum / 1MB
    Write-Host ("Older than the newest {0}: {1} ({2:N0} MB)" -f $Keep, ($old.Name -join ', '), $size)
    if ((Read-Host 'Delete them for good? [y/N]') -notin 'y', 'yes') { Write-Host 'Nothing was deleted.'; return }
    $old | Remove-Item -Recurse -Force
    Write-Host "Deleted $($old.Name -join ', ')."
}
