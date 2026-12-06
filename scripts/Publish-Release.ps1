<#
.SYNOPSIS
Maintainer only: builds the release with Package.ps1 and publishes it as the latest GitHub Release, with the assets
AMP's Update button downloads (amp/scrapmechanicupdates.json):
  ScrapMechanic-AMP-update.zip   the four helper binaries, extracted into the instance's app folder
  scrapmechanicconfig.json       saved by AMP as the instance's configmanifest.json
plus the full review ZIP and its SHA-256 file. Needs a clean, pushed checkout and an authenticated gh.
#>
[CmdletBinding(SupportsShouldProcess)]
param([Parameter(Mandatory)][string]$Version, [string]$Notes = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$releases = Join-Path $root 'artifacts/releases'
if ((& git -C $root status --porcelain) -or $LASTEXITCODE -ne 0) { throw 'Commit first.' }
& git -C $root fetch -q
if ((& git -C $root rev-parse HEAD) -ne (& git -C $root rev-parse '@{u}')) { throw 'Push first: the release must match GitHub.' }
$zip = Join-Path $releases "ScrapMechanic-AMP-$Version.zip"
if (!(Test-Path -LiteralPath $zip)) { & (Join-Path $PSScriptRoot 'Package.ps1') -Version $Version }
$stage = Join-Path $root ('artifacts/publish-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    Expand-Archive -LiteralPath $zip -DestinationPath $stage
    $top = Join-Path $stage "ScrapMechanic-AMP-$Version"
    $files = 'ScrapMechanic.Host.dll', 'ScrapMechanic.Host.Core.dll', 'ScrapMechanic.Host.deps.json', 'ScrapMechanic.Host.runtimeconfig.json'
    $update = Join-Path $stage 'ScrapMechanic-AMP-update.zip'
    Compress-Archive -Path ($files | ForEach-Object { Join-Path $top "artifacts/publish/$_" }) -DestinationPath $update
    $manifest = Join-Path $stage 'scrapmechanicconfig.json'
    Copy-Item -LiteralPath (Join-Path $top 'amp/scrapmechanicconfig.json') -Destination $manifest
    $tag = "v$Version"
    $body = "$Notes`n`nAMP's **Update** button installs this release (helper binaries + settings manifest); the agent updates itself at the next start. First install, or from review.8 or older: run ``scripts\Update-Host.ps1`` from the extracted ZIP.`n`nSHA-256 of the review ZIP: $((Get-Content -LiteralPath "$zip.sha256" -Raw).Split(' ')[0])"
    if ($PSCmdlet.ShouldProcess("GitHub release $tag", 'Publish as latest')) {
        & gh release create $tag $zip "$zip.sha256" $update $manifest --repo ptempleton/scrap-mechanic-amp --title "Scrap Mechanic AMP helper $Version" --notes $body --latest
        if ($LASTEXITCODE -ne 0) { throw 'gh release create failed.' }
    }
}
finally { Remove-Item -LiteralPath $stage -Recurse -Force }
