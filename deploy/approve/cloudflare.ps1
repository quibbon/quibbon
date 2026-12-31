<#
Prepares the approval page for Cloudflare Pages, or checks one that is online.

  .\deploy\approve\cloudflare.ps1                                     makes the folder to upload
  .\deploy\approve\cloudflare.ps1 -Check https://approve.example.com  compares what is online with this folder of the repository

The headers come from nginx.conf, so both kinds of hosting send the same ones.
#>
param([string]$Check, [string]$To)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path "$PSScriptRoot/../..").Path
$files = 'index.html', 'approve.css', 'approve.js', 'settings.js'

# Always with the line ends of Linux, so that the comparison does not depend on the computer.
function Get-PageFile([string]$name) { [IO.File]::ReadAllText("$root/approve/$name").Replace("`r`n", "`n") }

$headers = [ordered]@{}
foreach ($line in Get-Content "$PSScriptRoot/nginx.conf") {
    if ($line -match '^\s*add_header\s+(\S+)\s+(?:"([^"]*)"|(\S+))\s+always;') { $headers[$Matches[1]] = "$($Matches[2])$($Matches[3])" }
}
if (-not $headers.Contains('Content-Security-Policy') -or $headers.Count -lt 8) { throw 'nginx.conf does not have the expected headers.' }

if ($Check) {
    $address = $Check.TrimEnd('/')
    $wrong = @()
    foreach ($name in $files) {
        $path = if ($name -eq 'index.html') { '' } else { $name }
        $answer = Invoke-WebRequest "$address/$path" -SkipHttpErrorCheck -MaximumRedirection 0 -TimeoutSec 20
        if ($answer.StatusCode -ne 200) { $wrong += "${name}: answer $($answer.StatusCode)"; continue }
        $text = [Text.Encoding]::UTF8.GetString($answer.RawContentStream.ToArray())
        if ($text.Replace("`r`n", "`n") -cne (Get-PageFile $name)) { $wrong += "${name}: not the same as in the repository" }
        foreach ($header in $headers.Keys) {
            $got = $answer.Headers[$header] -join ', '
            if ($got -cne $headers[$header]) { $wrong += "${name}: $header is '$got'" }
        }
        if ($answer.Headers['Access-Control-Allow-Origin']) { $wrong += "${name}: other websites may read it" }
    }
    $missing = Invoke-WebRequest "$address/does-not-exist" -SkipHttpErrorCheck -MaximumRedirection 0 -TimeoutSec 20
    if ($missing.StatusCode -ne 404) { $wrong += "An unknown address answers $($missing.StatusCode) instead of 404" }
    if ($wrong) { $wrong | ForEach-Object { Write-Host "WRONG  $_" -ForegroundColor Red }; exit 1 }
    Write-Host "$address has the right files and headers." -ForegroundColor Green
    exit 0
}

if (-not $To) { $To = "$root/publish/approval-page-cloudflare" }
if (Test-Path $To) {
    $others = Get-ChildItem $To -Force | Where-Object Name -NotIn ($files + '_headers' + '404.html')
    if ($others) { throw "$To has other files too: $($others.Name -join ', ')" }
}
New-Item -ItemType Directory -Force $To | Out-Null
foreach ($name in $files) { [IO.File]::WriteAllText("$To/$name", (Get-PageFile $name)) }

# Without a 404.html, Cloudflare answers every unknown address with the page itself. Its own header lets every website read the files, so it goes.
[IO.File]::WriteAllText("$To/404.html", "<!doctype html>`n<title>Not found</title>`n<p>Not found.</p>`n")
$lines = @('/*', '  ! Access-Control-Allow-Origin')
foreach ($header in $headers.Keys) { $lines += "  ${header}: $($headers[$header])" }
[IO.File]::WriteAllText("$To/_headers", ($lines -join "`n") + "`n")
Write-Host "Ready to upload: $((Resolve-Path $To).Path)"
