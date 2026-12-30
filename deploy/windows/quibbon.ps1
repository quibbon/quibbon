#Requires -RunAsAdministrator
<#
.SYNOPSIS
The commands of Quibbon for administrators.
.PARAMETER Command
check: tries the settings. kits: lists the kits, and checks those in C:\ProgramData\quibbon\kits. restart: restarts Quibbon after a change of the settings. id: shows the line for the dashboard of a hub.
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
.PARAMETER Owner
For join-hub, in place of -Manage: the lines that the approval page shows for the passkeys of the owners. The hub may only pass on what one of them signed.

.PARAMETER Approver
Together with -Owner: the same for people who may only approve and decline fixes.

.PARAMETER List
Together with -Owner: the oldest list of people that counts. The approval page writes this one and the next two into its command.

.PARAMETER Act
Together with -Owner: what an owner approves is really done, and not only simulated.

.PARAMETER Link
Together with -Owner: adds the server to those of the owner.
#>
param([Parameter(Mandatory)] [ValidateSet('check', 'kits', 'restart', 'id', 'join-hub', 'leave-hub', 'add-device', 'add-phone', 'remove-device', 'update')] [string] $Command, [string] $Value, [string] $Id, [string] $For, [switch] $Manage, [string[]] $Owner, [string[]] $Approver, [int] $List, [switch] $Act, [string] $Link)
$ErrorActionPreference = 'Stop'

$exe = Join-Path $PSScriptRoot 'quibbon.exe'
$data = Join-Path $env:ProgramData 'quibbon'
$settings = Join-Path $data 'quibbon.json'
$fleet = Join-Path $data 'quibbon.fleet.json'

function Invoke-Quibbon([string[]] $options) {
    & $exe $settings @options
    if ($LASTEXITCODE -ne 0) { throw "Quibbon $Command did not work." }
}

function Restart-Quibbon {
    Invoke-Quibbon '--check'
    # The service depends on the helper, so it stops first and starts last.
    Stop-Service quibbon
    Restart-Service quibbon-helper
    Start-Service quibbon
}

# Only administrators may say whom this server trusts. The service may read it.
function Grant-Fleet {
    icacls $fleet /grant:r 'NT SERVICE\quibbon:(R)' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "The access rights of $fleet could not be set." }
}

switch ($Command) {
    'update' { & ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'get.ps1')))) }
    'check' { Invoke-Quibbon '--use-helper', '--test' }
    'kits' { Invoke-Quibbon '--kits' }
    'restart' { Restart-Quibbon }
    'id' { Invoke-Quibbon '--id' }
    'join-hub' {
        if (-not $Value) { throw 'Give the id that the hub''s dashboard shows.' }
        $options = @("--join-hub=$Value")
        if ($Manage) { $options += '--manage' }
        foreach ($line in $Owner) { $options += "--owner=$line" }
        foreach ($line in $Approver) { $options += "--approver=$line" }
        if ($List) { $options += "--list=$List" }
        if ($Act) { $options += '--act' }
        Invoke-Quibbon $options
        Grant-Fleet
        Restart-Quibbon
        if ($Link) { Invoke-Quibbon '--id', "--link=$Link" } else { Invoke-Quibbon '--id' }
    }
    'add-device' {
        if (-not $Value -or -not $Id) { throw 'Give a name for the PC, and the id that its viewer shows.' }
        Invoke-Quibbon "--add-device=$Value=$Id"
        Grant-Fleet
        Restart-Quibbon
        Invoke-Quibbon '--id'
    }
    'add-phone' {
        if (-not $Value) { throw 'Give a name for the phone.' }
        if ($For) { Invoke-Quibbon "--add-phone=$Value", "--for=$For" } else { Invoke-Quibbon "--add-phone=$Value" }
        Grant-Fleet
        Restart-Quibbon
    }
    'remove-device' {
        if (-not $Value) { throw 'Give the name of the PC or phone.' }
        # The restart also ends its open connections.
        Invoke-Quibbon "--remove-device=$Value"
        Restart-Quibbon
    }
    'leave-hub' {
        if (Test-Path $fleet) { Invoke-Quibbon '--leave-hub' }
        Restart-Quibbon
    }
}
