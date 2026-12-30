#Requires -RunAsAdministrator
<#
.SYNOPSIS
Removes Quibbon. The settings and data stay, unless you ask for more.
.PARAMETER Purge
Also remove the settings and the data.
#>
param([switch] $Purge)
$ErrorActionPreference = 'Stop'

$program = Join-Path $env:ProgramFiles 'quibbon'
$data = Join-Path $env:ProgramData 'quibbon'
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

# Without Quibbon nothing would end the blocks, so they are removed while it still runs.
if (Get-Service quibbon-helper -ErrorAction SilentlyContinue) {
    & $exe (Join-Path $data 'quibbon.json') --unblock-all
    if ($LASTEXITCODE -ne 0) { throw 'Quibbon stays installed, because its firewall blocks could not be removed.' }
}
foreach ($name in 'quibbon', 'quibbon-helper') {
    if (Get-Service $name -ErrorAction SilentlyContinue) {
        Stop-Service $name -Force
        # Remove-Service needs PowerShell 7, and Windows Server comes with 5.1.
        sc.exe delete $name | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The service $name could not be removed (code $LASTEXITCODE)." }
    }
}
if (-not (Test-Free $exe)) { throw "$exe is still in use. Close other windows that use it, then run this again." }
if (Test-Path $program) { Remove-Item -LiteralPath $program -Recurse -Force }
if ($Purge) {
    if (Test-Path $data) { Remove-Item -LiteralPath $data -Recurse -Force }
    Write-Host 'Quibbon, its settings and its data are gone.'
}
else { Write-Host "Quibbon is gone. Its settings and data are still in $data." }
