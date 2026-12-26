#Requires -RunAsAdministrator
<#
.SYNOPSIS
Removes Guardkeep. The settings and data stay, unless you ask for more.
.PARAMETER Purge
Also remove the settings and the data.
#>
param([switch] $Purge)
$ErrorActionPreference = 'Stop'

$program = Join-Path $env:ProgramFiles 'guardkeep'
$data = Join-Path $env:ProgramData 'guardkeep'
$exe = Join-Path $program 'guardkeep.exe'

# Without Guardkeep nothing would end the blocks, so they are removed while it still runs.
if (Get-Service guardkeep-helper -ErrorAction SilentlyContinue) {
    & $exe (Join-Path $data 'guardkeep.json') --unblock-all
    if ($LASTEXITCODE -ne 0) { throw 'Guardkeep stays installed, because its firewall blocks could not be removed.' }
}
foreach ($name in 'guardkeep', 'guardkeep-helper') {
    if (Get-Service $name -ErrorAction SilentlyContinue) {
        Stop-Service $name -Force
        # Remove-Service needs PowerShell 7, and Windows Server comes with 5.1.
        sc.exe delete $name | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The service $name could not be removed (code $LASTEXITCODE)." }
    }
}
if (Test-Path $program) { Remove-Item -LiteralPath $program -Recurse -Force }
if ($Purge) {
    if (Test-Path $data) { Remove-Item -LiteralPath $data -Recurse -Force }
    Write-Host 'Guardkeep, its settings and its data are gone.'
}
else { Write-Host "Guardkeep is gone. Its settings and data are still in $data." }
