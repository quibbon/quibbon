<#
.SYNOPSIS
Downloads the newest Guardkeep for this server, checks it, and installs it, or updates the one that is there.
.DESCRIPTION
In an administrator PowerShell:
    irm https://github.com/algiro/guardkeep/releases/latest/download/get.ps1 | iex
With options:
    & ([scriptblock]::Create((irm https://github.com/algiro/guardkeep/releases/latest/download/get.ps1))) -Hub ID
$env:GUARDKEEP_TOKEN is a GitHub token that may read the repository. It is only needed while the repository is private.
$env:GUARDKEEP_FROM is another place that has the files of a release, such as a server of your own.
.PARAMETER Yes
Ask nothing, and set no LLM.
.PARAMETER Hub
Also let the hub with this id look at this server. Its dashboard shows the id under "Add a server".
.PARAMETER Manage
With -Hub: the hub may also approve actions.
#>
param([switch] $Yes, [string] $Hub, [switch] $Manage)

# In a block of its own, so that iex changes nothing in the window it runs in. No "exit", because that would close the window.
& {
    param([hashtable] $Options)
    Set-StrictMode -Version Latest
    $ErrorActionPreference = 'Stop'
    # Windows PowerShell shows the progress of a download so eagerly that the download takes many times as long.
    $ProgressPreference = 'SilentlyContinue'
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $api = 'https://api.github.com/repos/algiro/guardkeep'
    $program = Join-Path $env:ProgramFiles 'guardkeep'
    $data = Join-Path $env:ProgramData 'guardkeep'
    $kept = Join-Path $data 'download-token'
    $nothing = 'Nothing was changed.'

    function Test-Administrator { ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }

    # The token goes to GitHub's API only, and not to the place that it sends us to for a file.
    function Get-FromGitHub([string] $Address, [string] $Type, [string] $File) {
        $request = [Net.WebRequest]::Create($Address)
        $request.AllowAutoRedirect = $false
        $request.UserAgent = 'guardkeep-installer'
        $request.Accept = $Type
        if ($token) { $request.Headers['Authorization'] = "Bearer $token" }
        $answer = $request.GetResponse()
        try {
            $next = $answer.Headers['Location']
            if (-not $next) {
                $to = [IO.File]::Create($File)
                try { $answer.GetResponseStream().CopyTo($to) } finally { $to.Dispose() }
            }
        }
        finally { $answer.Dispose() }
        if ($next) { Invoke-WebRequest $next -OutFile $File -UseBasicParsing }
    }

    function Get-ReleaseFile([string] $Name) {
        $file = Join-Path $folder $Name
        if ($env:GUARDKEEP_FROM) { Invoke-WebRequest "$env:GUARDKEEP_FROM/$Name" -OutFile $file -UseBasicParsing; return }
        $asset = @($release.assets | Where-Object { $_.name -eq $Name })
        if ($asset.Count -ne 1 -or -not $asset[0].url.StartsWith("$api/releases/assets/")) { throw "The release $version has no $Name. $nothing" }
        Get-FromGitHub $asset[0].url 'application/octet-stream' $file
    }

    if (-not (Test-Administrator)) { throw 'Run this in a PowerShell that was started as administrator.' }
    if (-not [Environment]::Is64BitOperatingSystem) { throw 'Guardkeep needs a 64 bit Windows.' }

    # In the folder of the programs only administrators can write, so nobody can exchange a file between the check and the installation.
    $folder = Join-Path $env:ProgramFiles "guardkeep-download-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory $folder | Out-Null
    try {
        $token = $null
        if ($env:GUARDKEEP_FROM) {
            Get-ReleaseFile 'latest.txt'
            $version = [IO.File]::ReadAllText((Join-Path $folder 'latest.txt')).Trim()
        }
        else {
            $token = $env:GUARDKEEP_TOKEN
            if (-not $token -and (Test-Path $kept)) { $token = [IO.File]::ReadAllText($kept).Trim() }
            $list = Join-Path $folder 'release.json'
            while ($true) {
                try { Get-FromGitHub "$api/releases/latest" 'application/vnd.github+json' $list; break }
                catch {
                    # GitHub gives the same answer when the repository is private and when it has no release.
                    Write-Host "GitHub shows no release of Guardkeep$(if ($token) { ' with this token' }): $($_.Exception.GetBaseException().Message)"
                    if ($Options.ContainsKey('Yes')) { throw "While the repository is private, set GUARDKEEP_TOKEN to a token that may read it. $nothing" }
                    $typed = Read-Host 'The repository may be private. A GitHub token that may read it (Enter to stop)' -AsSecureString
                    $token = (New-Object Net.NetworkCredential('', $typed)).Password
                    if (-not $token) { throw $nothing }
                }
            }
            $release = [IO.File]::ReadAllText($list) | ConvertFrom-Json
            $version = $release.tag_name -replace '^v'
        }
        # It becomes a part of file names.
        if ($version -notmatch '\A\d+\.\d+\.\d+\z') { throw "The newest version could not be read. $nothing" }

        $exe = Join-Path $program 'guardkeep.exe'
        $installed = ''
        if (Test-Path $exe) {
            $installed = "$(& $exe --version)".Trim()
            if ($installed -match '\A\d+\.\d+\.\d+\z') {
                if ([version] $installed -gt [version] $version) { throw "This server has Guardkeep $installed, and the newest release is $version. $nothing" }
                $service = Get-Service guardkeep -ErrorAction SilentlyContinue
                # With an option there is something to do, also when the version stays.
                if ($installed -eq $version -and $Options.Count -eq 0 -and $service -and $service.Status -eq 'Running') { Write-Host "This server already runs the newest version, $version."; return }
            }
        }

        $package = "guardkeep-$version-win-x64"
        Write-Host "Downloading $package"
        Get-ReleaseFile "$package.zip"
        Get-ReleaseFile "$package.zip.sha256"
        # From the same place, so this finds a broken download. For the first installation, that the place is the right one is what https is for.
        $wanted = ([IO.File]::ReadAllText((Join-Path $folder "$package.zip.sha256")).Trim() -split '\s+')[0]
        if ((Get-FileHash (Join-Path $folder "$package.zip") -Algorithm SHA256).Hash -ne $wanted) { throw "The download is damaged. $nothing" }
        # An update has to be signed with a key that the installed program knows, so that nobody else can give one out, also not on GitHub.
        if (Test-Path $exe) {
            try { Get-ReleaseFile "$package.zip.sha256.sig" } catch { Remove-Item (Join-Path $folder "$package.zip.sha256.sig") -ErrorAction SilentlyContinue }
            # Windows PowerShell makes an error of what a program writes there.
            $ErrorActionPreference = 'Continue'
            $problem = (& $exe "--verify-release=$(Join-Path $folder "$package.zip")" 2>&1 | ForEach-Object { "$_" }) -join ' '
            $signed = $LASTEXITCODE
            $ErrorActionPreference = 'Stop'
            if ($signed -eq 0) { Write-Host 'The signature is right.' }
            elseif ($signed -in 2, 3) { Write-Host "The installed Guardkeep $installed has no key to check the signature with, so this update is not checked." }
            else { throw "$problem $nothing Whoever made this release does not have the key. If it was announced that the key changed, install the package by hand." }
        }
        $unpacked = Join-Path $folder $package
        Expand-Archive (Join-Path $folder "$package.zip") $unpacked

        # In a process of its own, because many servers let no script files run, and only this one is meant to.
        $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $unpacked 'install.ps1'))
        if ($Options['Yes']) { $arguments += '-Yes' }
        if ($Options['Hub']) { $arguments += '-Hub', $Options['Hub'] }
        if ($Options['Manage']) { $arguments += '-Manage' }
        & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') @arguments
        if ($LASTEXITCODE -ne 0) { throw 'The installation did not work. See above.' }

        # For the next update. Only administrators can read what is new in this folder.
        if ($token) { [IO.File]::WriteAllText($kept, $token) }
    }
    finally { Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue }
} $PSBoundParameters
