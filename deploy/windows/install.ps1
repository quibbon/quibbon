#Requires -RunAsAdministrator
<#
.SYNOPSIS
Installs Quibbon and its helper as Windows services, or updates them and keeps the settings. Run it from the unpacked package.
.PARAMETER Yes
Ask nothing, and set no LLM.
.PARAMETER Hub
Also trust the hub with this id, which may then look at this server.
.PARAMETER Manage
With -Hub: the hub may also approve actions.
#>
param([string] $Source = $PSScriptRoot, [switch] $Yes, [string] $Hub, [switch] $Manage)
$ErrorActionPreference = 'Stop'
if ($Manage -and -not $Hub) { throw '-Manage only works together with -Hub.' }

$program = Join-Path $env:ProgramFiles 'quibbon'
$data = Join-Path $env:ProgramData 'quibbon'
$settings = Join-Path $data 'quibbon.json'

if (Get-Service guardkeep -ErrorAction SilentlyContinue) { throw 'This server has a Guardkeep, as Quibbon was called before version 0.46.0. On Windows it is not taken over. Remove it with its uninstall.ps1 first. Nothing was changed.' }
if (-not (Test-Path (Join-Path $Source 'quibbon.exe'))) { throw "There is no quibbon.exe in $Source." }

# By default every user may create files in ProgramData. The settings decide what the helper does to this server, so only
# administrators and the system may write here. A folder that somebody else made first is not trusted.
if (Test-Path $data) {
    $owner = (Get-Acl $data).GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin 'S-1-5-32-544', 'S-1-5-18' -and $owner -ne [Security.Principal.WindowsIdentity]::GetCurrent().User.Value) {
        throw "$data already exists and belongs to somebody else. Look at what is in it, and remove it if it is not yours."
    }
}
New-Item -ItemType Directory -Force $program, $data, (Join-Path $data 'data'), (Join-Path $data 'helper') | Out-Null
icacls $data /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' | Out-Null
if ($LASTEXITCODE -ne 0) { throw "The access rights of $data could not be set." }

# The new version has to understand the settings before the old one is touched.
$new = Join-Path $Source 'quibbon.exe'
$first = -not (Test-Path $settings)
if (-not $first) { & $new $settings --check }
elseif ($Yes) { & $new $settings --setup --yes }
else { & $new $settings --setup }
if ($LASTEXITCODE -ne 0) { throw "Nothing was installed. Correct $settings, then run this script again." }

$exe = Join-Path $program 'quibbon.exe'

# A service counts as stopped a moment before its process ends, and until then Windows lets nobody replace or remove the program.
function Test-Free([string] $file, [int] $seconds = 30) {
    $end = [DateTime]::UtcNow.AddSeconds($seconds)
    while (Test-Path -LiteralPath $file) {
        try { [IO.File]::Open($file, 'Open', 'ReadWrite', 'None').Dispose(); return $true }
        catch { if ([DateTime]::UtcNow -ge $end) { return $false } }
        Start-Sleep -Milliseconds 250
    }
    return $true
}

foreach ($name in 'quibbon', 'quibbon-helper') { if (Get-Service $name -ErrorAction SilentlyContinue) { Stop-Service $name -Force } }
if (-not (Test-Free $exe)) {
    foreach ($name in 'quibbon-helper', 'quibbon') { if (Get-Service $name -ErrorAction SilentlyContinue) { Start-Service $name } }
    throw "$exe is still in use, so the version that was there runs again. Close other windows that use it, then run this again."
}
Copy-Item (Join-Path $Source '*') $program -Recurse -Force

function Invoke-Checked([string] $what, [scriptblock] $command) {
    & $command | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$what failed with code $LASTEXITCODE." }
}

# The helper has the rights and listens only on a pipe for the service. The service talks to the network and the LLM.
if (-not (Get-Service quibbon-helper -ErrorAction SilentlyContinue)) {
    New-Service -Name quibbon-helper -DisplayName 'quibbon helper' -BinaryPathName "`"$exe`" `"$settings`" --helper" -StartupType Automatic | Out-Null
}
if (-not (Get-Service quibbon -ErrorAction SilentlyContinue)) {
    New-Service -Name quibbon -DisplayName 'quibbon server care' -BinaryPathName "`"$exe`" `"$settings`" --use-helper" -StartupType Automatic -DependsOn quibbon-helper | Out-Null
    # An account that exists only for this service and has no rights of its own.
    Invoke-Checked 'Setting the account of quibbon' { sc.exe config quibbon obj= 'NT SERVICE\quibbon' }
}
# With this the service keeps its identity, and so its access to the helper, if you let it log on as another account.
Invoke-Checked 'Setting the identity of quibbon' { sc.exe sidtype quibbon unrestricted }
foreach ($name in 'quibbon', 'quibbon-helper') { Invoke-Checked "Setting the restarts of $name" { sc.exe failure $name reset= 86400 actions= restart/5000/restart/30000/restart/60000 } }

# The service may read the settings and write its own data, and has no access to the helper's.
Invoke-Checked 'Granting access to the settings' { icacls $settings /grant:r 'NT SERVICE\quibbon:(R)' }
# What a kit names runs with full rights, so only administrators may write it. The service may read it.
New-Item -ItemType Directory -Force (Join-Path $data 'kits') | Out-Null
Invoke-Checked 'Granting access to the kits' { icacls (Join-Path $data 'kits') /grant:r 'NT SERVICE\quibbon:(OI)(CI)R' }
Invoke-Checked 'Granting access to the data' { icacls (Join-Path $data 'data') /grant:r 'NT SERVICE\quibbon:(OI)(CI)M' }

# Only an administrator can register the name under which both write to the event log.
if (-not [Diagnostics.EventLog]::SourceExists('quibbon')) { [Diagnostics.EventLog]::CreateEventSource('quibbon', 'Application') }

Start-Service quibbon-helper
Start-Service quibbon
Write-Host "`nQuibbon $(& $exe --version) is running. This is what works:"
& $exe $settings --use-helper --test

$command = "& `"$(Join-Path $program 'quibbon.ps1')`""
$joined = $false
if ($Hub) {
    try {
        & (Join-Path $program 'quibbon.ps1') join-hub $Hub -Manage:$Manage
        $joined = $true
    }
    catch { Write-Warning "Quibbon is installed, but this server has not joined the hub: $($_.Exception.Message) Try again: $command join-hub ID" }
}
# An update needs no explanations.
if (-not $first) { exit 0 }
Write-Host @"

Next:
  1. Open http://127.0.0.1:5088 on this server. The token is in $(Join-Path $data 'data\dashboard-token').
  2. Look through the settings in $settings, and run this script again after a change.
  3. When what Quibbon proposes looks right, set "dryRun" to false there.
"@
if (-not $joined) {
    Write-Host @"

To add this server to your hub, the Quibbon whose dashboard shows all your servers:
  1. On the hub's dashboard, choose "Add a server". It shows the ID of the hub.
  2. Run this here, in an administrator PowerShell, with that ID. The hub may then look at this server:
       $command join-hub ID
     Or, if you also want to approve actions and choose what is watched from the hub:
       $command join-hub ID -Manage
  3. Let the hub in on TCP port 5089, here and in the firewall of your provider:
       New-NetFirewallRule -DisplayName quibbon -Direction Inbound -Protocol TCP -LocalPort 5089 -RemoteAddress ADDRESS-OF-THE-HUB -Action Allow
  4. The command from step 2 shows a line. Paste it into the hub's dashboard, and give the server a name.
Is this server behind a router? Set "acceptCalls": true for "hub" in the settings of the hub, and open port 5089 there instead. "Add a server"
then also shows a command with the address of the hub, for servers that call it.
"@
}
# The check has shown what does not work. The installation itself succeeded.
exit 0
