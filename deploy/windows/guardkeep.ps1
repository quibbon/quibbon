#Requires -RunAsAdministrator
<#
.SYNOPSIS
The commands of Guardkeep for administrators.
.PARAMETER Command
check: tries the settings. kits: lists the kits, and checks those in C:\ProgramData\guardkeep\kits. restart: restarts Guardkeep after a change of the settings. id: shows the line for the dashboard of a hub.
join-hub: trusts the hub with the given id. leave-hub: trusts no hub any more.
add-device: lets the viewer on a PC open the dashboard. add-phone: shows a QR code for a phone. remove-device: takes that back.
update: downloads and installs the newest version, if this is not it.
.PARAMETER Value
For join-hub what the hub's dashboard shows, and for the devices the name of the PC or phone.
.PARAMETER Id
For add-device the id that the viewer shows.
.PARAMETER For
For add-phone the account whose role counts for the phone. Without it, the phone may do everything that phones can.
.PARAMETER Manage
The hub may also approve the actions in the settings of this server, and not only look.
#>
param([Parameter(Mandatory)] [ValidateSet('check', 'kits', 'restart', 'id', 'join-hub', 'leave-hub', 'add-device', 'add-phone', 'remove-device', 'update')] [string] $Command, [string] $Value, [string] $Id, [string] $For, [switch] $Manage)
$ErrorActionPreference = 'Stop'

$exe = Join-Path $PSScriptRoot 'guardkeep.exe'
$data = Join-Path $env:ProgramData 'guardkeep'
$settings = Join-Path $data 'guardkeep.json'
$fleet = Join-Path $data 'guardkeep.fleet.json'

function Invoke-Guardkeep([string[]] $options) {
    & $exe $settings @options
    if ($LASTEXITCODE -ne 0) { throw "Guardkeep $Command did not work." }
}

function Restart-Guardkeep {
    Invoke-Guardkeep '--check'
    # The service depends on the helper, so it stops first and starts last.
    Stop-Service guardkeep
    Restart-Service guardkeep-helper
    Start-Service guardkeep
}

# Only administrators may say whom this server trusts. The service may read it.
function Grant-Fleet {
    icacls $fleet /grant:r 'NT SERVICE\guardkeep:(R)' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "The access rights of $fleet could not be set." }
}

switch ($Command) {
    'update' { & ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'get.ps1')))) }
    'check' { Invoke-Guardkeep '--use-helper', '--test' }
    'kits' { Invoke-Guardkeep '--kits' }
    'restart' { Restart-Guardkeep }
    'id' { Invoke-Guardkeep '--id' }
    'join-hub' {
        if (-not $Value) { throw 'Give the id that the hub''s dashboard shows.' }
        if ($Manage) { Invoke-Guardkeep "--join-hub=$Value", '--manage' } else { Invoke-Guardkeep "--join-hub=$Value" }
        Grant-Fleet
        Restart-Guardkeep
        Invoke-Guardkeep '--id'
    }
    'add-device' {
        if (-not $Value -or -not $Id) { throw 'Give a name for the PC, and the id that its viewer shows.' }
        Invoke-Guardkeep "--add-device=$Value=$Id"
        Grant-Fleet
        Restart-Guardkeep
        Invoke-Guardkeep '--id'
    }
    'add-phone' {
        if (-not $Value) { throw 'Give a name for the phone.' }
        if ($For) { Invoke-Guardkeep "--add-phone=$Value", "--for=$For" } else { Invoke-Guardkeep "--add-phone=$Value" }
        Grant-Fleet
        Restart-Guardkeep
    }
    'remove-device' {
        if (-not $Value) { throw 'Give the name of the PC or phone.' }
        # The restart also ends its open connections.
        Invoke-Guardkeep "--remove-device=$Value"
        Restart-Guardkeep
    }
    'leave-hub' {
        if (Test-Path $fleet) { Invoke-Guardkeep '--leave-hub' }
        Restart-Guardkeep
    }
}
