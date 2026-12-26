#Requires -RunAsAdministrator
<#
.SYNOPSIS
Installs Guardkeep and its helper as Windows services, or updates them and keeps the settings. Run it from the unpacked package.
.PARAMETER Yes
Ask nothing, and set no LLM.
#>
param([string] $Source = $PSScriptRoot, [switch] $Yes)
$ErrorActionPreference = 'Stop'

$program = Join-Path $env:ProgramFiles 'guardkeep'
$data = Join-Path $env:ProgramData 'guardkeep'
$settings = Join-Path $data 'guardkeep.json'

if (-not (Test-Path (Join-Path $Source 'guardkeep.exe'))) { throw "There is no guardkeep.exe in $Source." }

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
$new = Join-Path $Source 'guardkeep.exe'
if (Test-Path $settings) { & $new $settings --check }
elseif ($Yes) { & $new $settings --setup --yes }
else { & $new $settings --setup }
if ($LASTEXITCODE -ne 0) { throw "Nothing was installed. Correct $settings, then run this script again." }

foreach ($name in 'guardkeep', 'guardkeep-helper') { if (Get-Service $name -ErrorAction SilentlyContinue) { Stop-Service $name -Force } }
Copy-Item (Join-Path $Source '*') $program -Recurse -Force

$exe = Join-Path $program 'guardkeep.exe'

function Invoke-Checked([string] $what, [scriptblock] $command) {
    & $command | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$what failed with code $LASTEXITCODE." }
}

# The helper has the rights and listens only on a pipe for the service. The service talks to the network and the LLM.
if (-not (Get-Service guardkeep-helper -ErrorAction SilentlyContinue)) {
    New-Service -Name guardkeep-helper -DisplayName 'guardkeep helper' -BinaryPathName "`"$exe`" `"$settings`" --helper" -StartupType Automatic | Out-Null
}
if (-not (Get-Service guardkeep -ErrorAction SilentlyContinue)) {
    New-Service -Name guardkeep -DisplayName 'guardkeep server care' -BinaryPathName "`"$exe`" `"$settings`" --use-helper" -StartupType Automatic -DependsOn guardkeep-helper | Out-Null
    # An account that exists only for this service and has no rights of its own.
    Invoke-Checked 'Setting the account of guardkeep' { sc.exe config guardkeep obj= 'NT SERVICE\guardkeep' }
}
# With this the service keeps its identity, and so its access to the helper, if you let it log on as another account.
Invoke-Checked 'Setting the identity of guardkeep' { sc.exe sidtype guardkeep unrestricted }
foreach ($name in 'guardkeep', 'guardkeep-helper') { Invoke-Checked "Setting the restarts of $name" { sc.exe failure $name reset= 86400 actions= restart/5000/restart/30000/restart/60000 } }

# The service may read the settings and write its own data, and has no access to the helper's.
Invoke-Checked 'Granting access to the settings' { icacls $settings /grant:r 'NT SERVICE\guardkeep:(R)' }
# What a kit names runs with full rights, so only administrators may write it. The service may read it.
New-Item -ItemType Directory -Force (Join-Path $data 'kits') | Out-Null
Invoke-Checked 'Granting access to the kits' { icacls (Join-Path $data 'kits') /grant:r 'NT SERVICE\guardkeep:(OI)(CI)R' }
Invoke-Checked 'Granting access to the data' { icacls (Join-Path $data 'data') /grant:r 'NT SERVICE\guardkeep:(OI)(CI)M' }

# Only an administrator can register the name under which both write to the event log.
if (-not [Diagnostics.EventLog]::SourceExists('guardkeep')) { [Diagnostics.EventLog]::CreateEventSource('guardkeep', 'Application') }

Start-Service guardkeep-helper
Start-Service guardkeep
Write-Host "`nGuardkeep $(& $exe --version) is running. This is what works:"
& $exe $settings --use-helper --test
Write-Host @"

Next:
  1. Open http://127.0.0.1:5088 on this server. The token is in $(Join-Path $data 'data\dashboard-token').
  2. Look through the settings in $settings, and run this script again after a change.
  3. When what Guardkeep proposes looks right, set "dryRun" to false there.
"@
# The check has shown what does not work. The installation itself succeeded.
exit 0
