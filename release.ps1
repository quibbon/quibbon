<#
.SYNOPSIS
Publishes the version of the source code: tests, builds, stores, signs, pushes main and makes the release on GitHub.
.DESCRIPTION
To prepare it on main:          .\prepare-release.ps1
To look whether all is ready:   .\release.ps1 0.55.0 -Check
To publish:                     .\release.ps1 0.55.0 -KeyFile E:\release-signing-key.pem

Everything that can be missing is looked at first, all at once: the tools, the sign-in at GitHub, the commit, the version, the release
notes, the signing key and its password. Then it works alone until everything is signed, and asks once before anything leaves this PC.
On GitHub, the release is a draft until all files are there with the right checksums. Servers do not see a draft.

When it stops, correct what it says and run the same command again. What is done already is kept. A signed version is never built again.

It needs GitHub's command line tool once: winget install GitHub.cli, and then: gh auth login
.PARAMETER Version
The version to publish. It has to be the one in Directory.Build.props. Without it, that one is taken.
.PARAMETER KeyFile
Where the private key is, that sign-release.ps1 -NewKey made.
.PARAMETER Notes
The text of the release. Without it, release-notes.md in the folder of this version in quibbon-packages.
.PARAMETER Check
Only looks whether all is ready. Builds, signs and publishes nothing.
#>
#Requires -Version 7.4
param(
    [Parameter(Position = 0)][ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version,
    [string] $KeyFile = (Join-Path $HOME 'release-signing-key.pem'),
    [string] $Notes,
    [string] $Packages = (Join-Path $PSScriptRoot '../quibbon-packages'),
    [switch] $Check
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# The exit codes are looked at here, one by one.
$PSNativeCommandUseErrorActionPreference = $false

function Stop-Release([string] $Text) {
    Write-Host "`n$Text" -ForegroundColor Red
    exit 1
}
function Write-Step([string] $Text) { Write-Host "`n$Text" -ForegroundColor Cyan }

$problems = [Collections.Generic.List[string]]::new()
# A check gives back nothing when all is well, and otherwise what to do about it.
function Test-Ready([string] $Name, [scriptblock] $Look) {
    $problem = try { (@(& $Look) -join ' ').Trim() } catch { $_.Exception.Message }
    if ($problem) { $problems.Add($problem); Write-Host "  missing  ${Name}: $problem" -ForegroundColor Red } else { Write-Host "  ok       $Name" }
}
function Invoke-Git {
    $answer = & git -C $PSScriptRoot @args 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git $($args[0]) did not work: $($answer -join ' ')" }
    ($answer | Where-Object { $_ -isnot [Management.Automation.ErrorRecord] }) -join "`n"
}
function Invoke-GitHub {
    $answer = & gh @args 2>&1
    if ($LASTEXITCODE -ne 0) { throw "gh $($args[0..1] -join ' ') did not work: $($answer -join ' ')" }
    ($answer | Where-Object { $_ -isnot [Management.Automation.ErrorRecord] }) -join "`n"
}
# Drafts too, which GitHub only shows to those who may write.
function Get-Release { Invoke-GitHub api "repos/$repository/releases?per_page=100" | ConvertFrom-Json | Where-Object tag_name -EQ $tag | Select-Object -First 1 }

$source = [xml](Get-Content (Join-Path $PSScriptRoot 'Directory.Build.props') -Raw)
$written = $source.SelectSingleNode('//Version').InnerText
$repository = $source.SelectSingleNode('//RepositoryUrl').InnerText -replace '^https://github\.com/' -replace '(\.git)?/?$'
if (-not $Version) { $Version = $written }
$tag = "v$Version"
$Packages = [IO.Path]::GetFullPath($Packages, $PWD.Path)
$KeyFile = [IO.Path]::GetFullPath($KeyFile, $PWD.Path)
$folder = Join-Path $Packages $Version
$Notes = if ($Notes) { [IO.Path]::GetFullPath($Notes, $PWD.Path) } else { Join-Path $folder 'release-notes.md' }
$archives = "quibbon-$Version-linux-x64.tar.gz", "quibbon-$Version-linux-arm64.tar.gz", "quibbon-$Version-win-x64.zip"
$files = @($archives | ForEach-Object { $_, "$_.sha256", "$_.sha256.sig" }) + 'get.sh', 'get.ps1', 'latest.txt'
$program = Join-Path $folder "quibbon-$Version-win-x64/quibbon.exe"

function Test-Stored([string[]] $Names) { -not ($Names | Where-Object { -not (Test-Path (Join-Path $folder $_) -PathType Leaf) }) }

Write-Step "Is everything ready for ${Version}?"
$missing = @('git', 'dotnet', 'npm', 'tar', 'gh' | Where-Object { -not (Get-Command $_ -CommandType Application, ExternalScript -ErrorAction SilentlyContinue) })
Test-Ready 'Tools' {
    if ('gh' -in $missing) { 'Install GitHub''s tool: winget install GitHub.cli. Then open a new terminal and sign in: gh auth login.' }
    $others = @($missing | Where-Object { $_ -ne 'gh' })
    if ($others) { "Not found: $($others -join ', ')." }
}
$commit = Invoke-Git rev-parse HEAD
Test-Ready 'Branch and commit' {
    $branch = Invoke-Git rev-parse --abbrev-ref HEAD
    if ($branch -ne 'main') { "This is the branch $branch. Releases are made from main." }
    if (Invoke-Git status --porcelain) { 'There are changes that are not committed.' }
}
Test-Ready 'Main on GitHub' {
    $origin = (Invoke-Git config remote.origin.url) -replace '^(https://([^@/]+@)?github\.com/|git@github\.com:)' -replace '(\.git)?/?$'
    if ($origin -ne $repository) { "origin is $origin, and Directory.Build.props says $repository."; return }
    $null = Invoke-Git fetch --quiet origin '+refs/heads/main:refs/remotes/origin/main'
    & git -C $PSScriptRoot merge-base --is-ancestor refs/remotes/origin/main HEAD
    if ($LASTEXITCODE -ne 0) { 'GitHub has commits that are not here. Get them first: git pull.' }
}
Test-Ready 'Version' { if ($written -ne $Version) { "The source code says $written. Prepare the release first: .\prepare-release.ps1 $Version" } }
Test-Ready 'Tag' {
    # A tag with a note has a second line for the commit that it means.
    $there = @((Invoke-Git ls-remote --tags origin "refs/tags/$tag" "refs/tags/$tag^{}") -split "`n" | Where-Object { $_ })
    if ($there -and ($there[-1] -split '\s')[0] -ne $commit) { "$tag is on GitHub already, at another commit. Raise the version." }
}
$release = $null
if ('gh' -notin $missing) {
    Test-Ready 'GitHub' {
        & gh auth status --hostname github.com *> $null
        if ($LASTEXITCODE -ne 0) { 'You are not signed in: gh auth login.'; return }
        if ((Invoke-GitHub api "repos/$repository" --jq .permissions.push) -ne 'true') { "Your account may not write to $repository."; return }
        $script:release = Get-Release
        if ($release -and -not $release.draft) { "$tag is published already. Raise the version."; return }
        $newest = Invoke-GitHub api "repos/$repository/releases?per_page=100" | ConvertFrom-Json |
            Where-Object { -not $_.draft -and $_.tag_name -match '^v\d+\.\d+\.\d+$' } | ForEach-Object { [version]$_.tag_name.Substring(1) } | Sort-Object | Select-Object -Last 1
        if ($newest -and $newest -ge [version]$Version) { "$newest is published already, and $Version is not newer." }
        if ($release) {
            $strange = @($release.assets | Where-Object name -NotIn $files | ForEach-Object name)
            if ($strange) { "The draft on GitHub has files that do not belong to it: $($strange -join ', '). Delete them there." }
        }
    }
}
Test-Ready 'Release notes' {
    if (-not (Test-Path $Notes -PathType Leaf) -or -not (Get-Content $Notes -Raw)?.Trim()) { "There are none in $Notes. Prepare the release first: .\prepare-release.ps1 $Version" }
}

# What is stored counts only when it was built from this very commit. The program knows which one that was.
$stored = Test-Stored ($archives + ($archives | ForEach-Object { "$_.sha256" }))
$signed = $stored -and (Test-Stored ($archives | ForEach-Object { "$_.sha256.sig" }))
Test-Ready 'Packages' {
    if (-not $stored) {
        if ($archives | Where-Object { Test-Path (Join-Path $folder $_) }) { "Only a part of $Version is in $folder. Look there, and delete that part or raise the version." }
        return
    }
    $from = if (Test-Path $program) { (Get-Item $program).VersionInfo.ProductVersion }
    if ($from -ne "$Version+$commit") { "$folder has packages of another commit ($from). Raise the version, or delete them if nobody has them yet." }
}
if ($signed) { Write-Host '  ok       Signing key: not needed, the packages are signed already' }
else {
    Test-Ready 'Signing key' {
        if (-not (Test-Path $KeyFile -PathType Leaf)) { "There is no $KeyFile. Say where the key is with -KeyFile PATH."; return }
        if ((Get-Content $KeyFile -Raw) -notmatch '-----BEGIN ENCRYPTED PRIVATE KEY-----') { "$KeyFile is not a private key with a password, as sign-release.ps1 -NewKey makes it."; return }
        if (([IO.Path]::GetFullPath($KeyFile)).StartsWith([IO.Path]::GetFullPath($PSScriptRoot) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { 'The key lies in the folder of the source code. Keep it somewhere else.' }
    }
}
if ($problems.Count) { Stop-Release "Nothing was changed. To correct first: $($problems.Count)." }

$password = $null
if (-not $signed) {
    # Asked now, so that a wrong password does not show only after the build.
    $password = Read-Host "`nThe password of $KeyFile" -AsSecureString
    try { & (Join-Path $PSScriptRoot 'sign-release.ps1') -CheckKey -KeyFile $KeyFile -Password $password } catch { Stop-Release "$($_.Exception.Message) Nothing was changed." }
}
if ($Check) { Write-Host "`nReady to publish $Version." -ForegroundColor Green; return }

if (-not $signed) {
    Write-Step 'Testing, this takes a few minutes'
    & dotnet test (Join-Path $PSScriptRoot 'tests/Quibbon.Tests')
    if ($LASTEXITCODE -ne 0) { Stop-Release 'The tests failed. Nothing was published.' }
}
if (-not $stored) {
    foreach ($system in 'linux-x64', 'linux-arm64', 'win-x64') {
        Write-Step "Building $system"
        & dotnet publish (Join-Path $PSScriptRoot 'src/Quibbon') -r $system -c Release
        if ($LASTEXITCODE -ne 0) { Stop-Release "The package for $system could not be built. Nothing was published." }
    }
    if ((Invoke-Git rev-parse HEAD) -ne $commit -or (Invoke-Git status --porcelain)) { Stop-Release 'The source code changed during the build. Nothing was published. Run this again.' }
    Write-Step 'Storing'
    try { & (Join-Path $PSScriptRoot 'store-packages.ps1') $Version -To $Packages } catch { Stop-Release $_.Exception.Message }
}
if (-not $signed) {
    Write-Step 'Signing'
    try { & (Join-Path $PSScriptRoot 'sign-release.ps1') $Version -KeyFile $KeyFile -Folder $folder -Password $password } catch { Stop-Release $_.Exception.Message }
    $password = $null
}

Write-Step 'Checking the files'
if (-not (Test-Stored $files)) { Stop-Release "Missing in ${folder}: $(($files | Where-Object { -not (Test-Path (Join-Path $folder $_)) }) -join ', ')" }
if ((Get-Item $program).VersionInfo.ProductVersion -ne "$Version+$commit") { Stop-Release "The program in $folder was not built from $commit." }
if ([IO.File]::ReadAllText((Join-Path $folder 'latest.txt')).Trim() -ne $Version) { Stop-Release "latest.txt in $folder does not say $Version." }
foreach ($archive in $archives) {
    # The same check that a server makes before an update.
    & $program "--verify-release=$(Join-Path $folder $archive)"
    if ($LASTEXITCODE -ne 0) { Stop-Release "Servers would refuse $archive." }
}
$sums = @{}
foreach ($file in $files) { $sums[$file] = "sha256:$((Get-FileHash (Join-Path $folder $file) -Algorithm SHA256).Hash.ToLowerInvariant())" }
Write-Host "All $($files.Count) files are there, and the signatures are right."

$ahead = Invoke-Git rev-list --count refs/remotes/origin/main..HEAD
Write-Step "Quibbon $Version is ready"
Write-Host "  Commit:   $(Invoke-Git log -1 --format='%h %s')"
Write-Host "  Pushes:   $ahead new commits on main"
Write-Host "  Release:  https://github.com/$repository/releases/tag/$tag, for everybody"
Write-Host "  Notes:    $Notes"
if ((Read-Host "`nPush main and publish $Version now? [y/N]") -notin 'y', 'yes') { Write-Host 'Nothing left this PC. Run the same command again to publish.'; return }

try {
    Write-Step 'Pushing main'
    $null = Invoke-Git push origin "${commit}:refs/heads/main"

    Write-Step 'Uploading to a draft'
    $release = Get-Release
    $about = '--title', "Quibbon $Version", '--notes-file', $Notes, '--target', $commit, '--repo', $repository
    if ($release) { $null = Invoke-GitHub release edit $tag @about } else { $null = Invoke-GitHub release create $tag --draft @about }
    # A new draft can take a moment to show up in the list.
    for ($try = 0; -not ($release = Get-Release) -and $try -lt 10; $try++) { Start-Sleep 1 }
    if (-not $release) { throw "GitHub does not show the draft of $tag." }
    if (-not $release.draft) { throw "$tag is published already." }
    $right = @($release.assets | Where-Object { $_.state -eq 'uploaded' -and $sums[$_.name] -eq $_.digest } | ForEach-Object name)
    foreach ($file in $files | Where-Object { $_ -notin $right }) {
        Write-Host "  $file"
        $null = Invoke-GitHub release upload $tag (Join-Path $folder $file) --clobber --repo $repository
    }

    $release = Get-Release
    $wrong = @($files | Where-Object { $name = $_; -not ($release.assets | Where-Object { $_.name -eq $name -and $_.state -eq 'uploaded' -and $_.digest -eq $sums[$name] }) })
    if ($wrong) { throw "These files are missing or different on GitHub: $($wrong -join ', ')." }
    if (@($release.assets).Count -ne $files.Count) { throw "The draft has $(@($release.assets).Count) files instead of $($files.Count)." }

    Write-Step 'Publishing'
    $null = Invoke-GitHub release edit $tag --draft=false --latest --repo $repository
}
catch { Stop-Release "$($_.Exception.Message)`n$Version is not published. Run the same command again: it goes on from here." }

try {
    $latest = Invoke-GitHub api "repos/$repository/releases/latest" --jq .tag_name
    if ($latest -ne $tag) { throw "GitHub calls $latest the newest release." }
    $null = Invoke-Git fetch --quiet origin "refs/tags/${tag}:refs/tags/$tag"
    if ((Invoke-Git rev-parse "$tag^{commit}") -ne $commit) { throw "The tag $tag is not at $commit." }
}
catch { Stop-Release "$Version is published, but look at https://github.com/$repository/releases: $($_.Exception.Message)" }

Write-Host "`nQuibbon $Version is published: https://github.com/$repository/releases/tag/$tag" -ForegroundColor Green
Write-Host "Put the signing key back into its safe place. Then update your servers: .\update.ps1 $Version"
