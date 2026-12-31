<#
.SYNOPSIS
    Updates Quibbon on your Linux servers, one after the other.
.DESCRIPTION
    Runs "sudo quibbon update" on one server after the other. Each server downloads the newest release from GitHub and checks its
    signature. It asks for your sudo password there and ends with "quibbon check". When a server fails, the ones after it stay as they
    are. Run the same command again afterwards: servers that already have this version are skipped.

    With -FromThisPC, it copies the package from this PC to every server instead, before the first one changes. That is for trying a
    build that is not published. Only its checksum is looked at there, and not a signature.

    The names of your servers belong into update.json next to this script. That file stays out of git:
        { "wsl": true, "servers": ["home-server", "web-server"] }
    Put the hub first. With "wsl", the ssh inside WSL and its settings are used, otherwise the ssh of Windows. "sshOptions" is a list
    of further options for ssh and scp, such as ["-F", "C:/keys/config"]. "byHand" is a list of servers that this script cannot
    update, such as those with Windows. It only reminds you of them.
.PARAMETER Version
    The version that the servers should have. Without it, the newest release. "quibbon update" installs no other one, so another
    version is only possible with -FromThisPC. Without it there, the version of the source code.
.PARAMETER Servers
    Only these servers, in this order, instead of those in update.json.
.PARAMETER FromThisPC
    Copies the package from the folder "publish", or from where store-packages.ps1 puts it.
.PARAMETER Force
    With -FromThisPC: installs also where this version already runs.
.EXAMPLE
    .\update.ps1
.EXAMPLE
    .\update.ps1 0.56.0 -FromThisPC -Servers test-server
#>
param(
    [Parameter(Position = 0)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string[]]$Servers,
    [string]$Settings = (Join-Path $PSScriptRoot 'update.json'),
    [switch]$FromThisPC,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# The exit codes are looked at here, one by one.
$PSNativeCommandUseErrorActionPreference = $false

function Stop-Update([string]$Text) {
    Write-Host $Text -ForegroundColor Red
    exit 1
}

$source = [xml](Get-Content (Join-Path $PSScriptRoot 'Directory.Build.props') -Raw)
$folder = $PSScriptRoot
if ($FromThisPC) {
    if (-not $Version) { $Version = $source.SelectSingleNode('//Version').InnerText }
    $folder = Join-Path $PSScriptRoot 'publish'
    $name = "quibbon-$Version-linux-x64"
    $stored = Join-Path $PSScriptRoot "../quibbon-packages/$Version"
    if (-not (Test-Path (Join-Path $folder "$name.tar.gz")) -and (Test-Path (Join-Path $stored "$name.tar.gz"))) { $folder = $stored }
    $package = Join-Path $folder "$name.tar.gz"
    if (-not (Test-Path $package)) { Stop-Update "There is no $package. Build it with: dotnet publish src/Quibbon -r linux-x64 -c Release" }
}
else {
    if ($Force) { Stop-Update '-Force only works together with -FromThisPC.' }
    $repository = $source.SelectSingleNode('//RepositoryUrl').InnerText -replace '^https://github\.com/' -replace '(\.git)?/?$'
    try { $newest = (Invoke-RestMethod "https://api.github.com/repos/$repository/releases/latest" -TimeoutSec 30).tag_name -replace '^v' }
    catch { Stop-Update "GitHub does not tell the newest release: $($_.Exception.Message)" }
    if ($newest -notmatch '^\d+\.\d+\.\d+$') { Stop-Update "GitHub calls the newest release '$newest', which is no version." }
    if ($Version -and $Version -ne $newest) { Stop-Update "The newest release is $newest, and `"quibbon update`" installs no other one. For a build on this PC, add -FromThisPC." }
    $Version = $newest
}

$options = @()
$useWsl = $false
$byHand = @()
if (Test-Path $Settings) {
    $read = Get-Content $Settings -Raw | ConvertFrom-Json
    if ($read.PSObject.Properties['wsl']) { $useWsl = [bool]$read.wsl }
    if ($read.PSObject.Properties['sshOptions']) { $options = @($read.sshOptions) }
    if (-not $Servers -and $read.PSObject.Properties['byHand']) { $byHand = @($read.byHand) }
    if (-not $Servers -and $read.PSObject.Properties['servers']) { $Servers = @($read.servers) }
}
if (-not $Servers) { Stop-Update "Name your servers in $Settings, for example: { `"wsl`": true, `"servers`": [`"home-server`", `"web-server`"] }" }
foreach ($server in $Servers) { if ($server -notmatch '^[A-Za-z0-9_][A-Za-z0-9_.@-]*$') { Stop-Update "'$server' is not a name for ssh." } }

# With -FromThisPC in the folder of the packages, so that no path of Windows has to be translated for WSL. Without a shell in between.
function Invoke-Ssh([string]$Program, [string[]]$Arguments) {
    Push-Location $folder
    try { if ($useWsl) { & wsl.exe --exec $Program @options @Arguments } else { & "$Program.exe" @options @Arguments } }
    finally { Pop-Location }
}

# Before version 0.46.0, Quibbon was called Guardkeep. Its installer renames an old installation.
$InstalledCommand = 'if [ -x /opt/quibbon/quibbon ]; then /opt/quibbon/quibbon --version && systemctl is-active quibbon; else /opt/guardkeep/guardkeep --version && systemctl is-active guardkeep; fi'

function Get-Installed([string]$Server) {
    $answer = Invoke-Ssh ssh @('-n', $Server, $InstalledCommand)
    if ($LASTEXITCODE -eq 255) { Stop-Update "$Server cannot be reached." }
    return (@($answer) -join ' ').Trim()
}

$wanted = "$Version active"
$waiting = @(foreach ($server in $Servers) {
    $installed = Get-Installed $server
    if ($installed -eq $wanted -and -not $Force) { Write-Host "$server already runs $Version." } else { $server }
})

if ($FromThisPC) {
    # All of them get the package before the first one changes, because a server that is away should be noticed now.
    foreach ($server in $waiting) {
        Write-Host "Copying $Version to $server"
        Invoke-Ssh scp @("$name.tar.gz", "${server}:")
        if ($LASTEXITCODE -ne 0) { Stop-Update "The package could not be copied to $server. Nothing was installed." }
    }
    $hash = (Get-FileHash $package -Algorithm SHA256).Hash.ToLowerInvariant()
    $install = "echo '$hash  $name.tar.gz' | sha256sum --check --quiet && tar xzf $name.tar.gz && sudo sh $name/install.sh"
}
else { $install = 'sudo quibbon update' }

for ($i = 0; $i -lt $waiting.Count; $i++) {
    $server = $waiting[$i]
    $rest = @($waiting | Select-Object -Skip ($i + 1))
    $untouched = if ($rest) { " Not updated: $($rest -join ', ')." } else { '' }
    Write-Host "`nInstalling $Version on $server" -ForegroundColor Cyan
    Invoke-Ssh ssh @('-t', $server, $install)
    $result = $LASTEXITCODE
    # 3: it is installed, but "quibbon check" found something.
    if ($result -notin 0, 3) { Stop-Update "`nThe installation on $server failed.$untouched Correct what it says above, then run this again." }
    if ((Get-Installed $server) -ne $wanted) { Stop-Update "`n$Version does not run on $server.$untouched Look there at: sudo journalctl -u quibbon -u quibbon-helper" }
    if ($result -eq 3 -and $rest) {
        if ((Read-Host "`n$server runs $Version, but the check above found something. Go on with $($rest -join ', ')? [y/N]") -notin 'y', 'yes') { Stop-Update "Stopped.$untouched" }
    }
}

Write-Host "`nWhat runs now:" -ForegroundColor Green
$other = @(foreach ($server in $Servers) {
    $installed = Get-Installed $server
    Write-Host "  ${server}: $installed"
    if ($installed -ne $wanted) { $server }
})
foreach ($server in $byHand) { Write-Host "  ${server}: not looked at. Update it there. On Windows, as administrator: & `"`$env:ProgramFiles\quibbon\quibbon.ps1`" update" -ForegroundColor Yellow }
if ($other) { Stop-Update "`n$Version does not run on $($other -join ', ')." }
