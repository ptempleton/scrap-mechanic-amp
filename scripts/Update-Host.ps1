<#
.SYNOPSIS
Updates an installed Scrap Mechanic AMP helper to the release this script came with, in one command.

.DESCRIPTION
Run from the extracted release folder in an administrator PowerShell on the host:

    .\scripts\Update-Host.ps1

It asks for your AMP login, then:
  1. checks the release files against PACKAGE-MANIFEST.json;
  2. stops the game through AMP (the helper's normal graceful stop and stopped backup);
  3. stops the AMP instance and the agent task;
  4. copies both binary directories (and the AMP manifest/template) to a timestamped rollback folder;
  5. installs the new binaries in both directories, then the new AMP manifest and template copy
     (binaries first: older binaries reject newer settings);
  6. starts the agent and the instance again, and starts the game if it was running before.
If anything fails after files were replaced, the old files are put back.
Configuration, Data, saves and backups are never touched.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$InstallDirectory = 'C:\ScrapMechanicHost',
    [string]$AmpUrl = 'http://localhost:8080',
    [pscredential]$Credential,
    # Leave the game stopped afterwards even if it was running.
    [switch]$NoStart,
    [int]$StopTimeoutSeconds = 960,
    # Reinstall even when installed-version.txt already names this release.
    [switch]$Force
)
$ErrorActionPreference = 'Stop'
$releaseRoot = Split-Path $PSScriptRoot -Parent
$binaryNames = 'ScrapMechanic.Host.dll', 'ScrapMechanic.Host.Core.dll', 'ScrapMechanic.Host.deps.json', 'ScrapMechanic.Host.runtimeconfig.json'

function Step([string]$text) { Write-Host "==> $text" -ForegroundColor Cyan }

# ---------------------------------------------------------------- checks before anything is stopped
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this from an administrator PowerShell.' }
$installation = Join-Path $InstallDirectory 'installation.json'
if (!(Test-Path -LiteralPath $installation)) { throw "No helper installation found ($installation missing)." }
$inst = Get-Content -LiteralPath $installation -Raw | ConvertFrom-Json
$instancePath = $inst.InstancePath
$taskName = if ($inst.TaskName) { $inst.TaskName } else { 'ScrapMechanicHost-Agent' }
$instanceName = Split-Path $instancePath -Leaf
$agentBin = Join-Path $InstallDirectory 'bin'
$appRoot = Join-Path $instancePath 'scrapmechanic'
foreach ($d in $agentBin, $appRoot) { if (!(Test-Path -LiteralPath $d -PathType Container)) { throw "Binary directory missing: $d" } }
if (!(Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) { throw "Scheduled task $taskName not found." }

Step 'Checking the release files'
$manifest = Get-Content -LiteralPath (Join-Path $releaseRoot 'PACKAGE-MANIFEST.json') -Raw | ConvertFrom-Json
$newFiles = @()
foreach ($rel in @($binaryNames | ForEach-Object { "artifacts/publish/$_" }) + 'amp/scrapmechanicconfig.json') {
    $path = Join-Path $releaseRoot $rel
    $entry = $manifest.files.$rel
    if (!$entry) { throw "$rel is not listed in PACKAGE-MANIFEST.json." }
    if (!(Test-Path -LiteralPath $path)) { throw "Release file missing: $rel" }
    $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $entry.sha256) { throw "Release file $rel does not match PACKAGE-MANIFEST.json; extract the ZIP again." }
    $newFiles += $path
}
# The binaries carry no version; this updater records what it installed.
$versionFile = Join-Path $InstallDirectory 'installed-version.txt'
$current = if (Test-Path -LiteralPath $versionFile) { (Get-Content -LiteralPath $versionFile -Raw).Trim() } else { 'unknown' }
if ($current -eq $manifest.version -and !$Force) { Write-Host "Already on $current. Nothing to do."; return }
Write-Host "    installed: $current  ->  release: $($manifest.version)"

# The ADS template copy, if this machine has one (Install-Template.ps1 puts it beside the instances).
$templateDir = Get-ChildItem -LiteralPath (Split-Path $instancePath -Parent) -Directory -ErrorAction SilentlyContinue |
    ForEach-Object { Join-Path $_.FullName 'Plugins\ADSModule\DeploymentTemplates\LOCAL-ScrapMechanic-main' } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1

if (!$PSCmdlet.ShouldProcess("$instanceName ($appRoot, $agentBin)", "Stop the game and update the helper to $($manifest.version)")) { return }

# ---------------------------------------------------------------- AMP API
if (!$Credential) { $Credential = Get-Credential -Message "AMP login for $AmpUrl" }
function Invoke-AmpRaw([string]$path, [hashtable]$body) {
    Invoke-RestMethod -Method Post -Uri "$AmpUrl/API/$path" -Body ($body | ConvertTo-Json -Depth 10 -Compress) `
        -ContentType 'application/json' -Headers @{ Accept = 'application/json' } -TimeoutSec 60
}
function Connect-Ads {
    $r = Invoke-AmpRaw 'Core/Login' @{ username = $Credential.UserName; password = $Credential.GetNetworkCredential().Password; token = ''; rememberMe = $false }
    if (!$r.success) { throw 'AMP login failed; check the user name and password.' }
    $r.sessionID
}
$ads = Connect-Ads
function Invoke-Ads([string]$method, [hashtable]$body = @{}) { $b = @{} + $body; $b.SESSIONID = $ads; Invoke-AmpRaw $method $b }
$instanceId = $null
foreach ($target in @(Invoke-Ads 'ADSModule/GetInstances')) {
    foreach ($i in @($target.AvailableInstances)) { if ($i.InstanceName -eq $instanceName) { $instanceId = $i.InstanceID } }
}
if (!$instanceId) { throw "AMP has no instance named $instanceName." }
function Connect-Instance {
    $tok = (Invoke-Ads 'ADSModule/ManageInstance' @{ InstanceId = $instanceId }).Result
    $r = Invoke-AmpRaw "ADSModule/Servers/$instanceId/API/Core/Login" @{ username = $Credential.UserName; password = ''; token = $tok; rememberMe = $false }
    if (!$r.success) { throw 'AMP instance login failed.' }
    $r.sessionID
}
function Invoke-Instance($session, [string]$method, [hashtable]$body = @{}) {
    $b = @{} + $body; $b.SESSIONID = $session; Invoke-AmpRaw "ADSModule/Servers/$instanceId/API/$method" $b
}
function Wait-Until([scriptblock]$test, [int]$seconds, [string]$what) {
    $end = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $end) { try { if (& $test) { return } } catch {}; Start-Sleep -Seconds 3 }
    throw "Timed out waiting for $what."
}
function Test-InstanceRunning { $i = $null; foreach ($t in @(Invoke-Ads 'ADSModule/GetInstances')) { foreach ($x in @($t.AvailableInstances)) { if ($x.InstanceID -eq $instanceId) { $i = $x } } }; $i -and $i.Running }

# ---------------------------------------------------------------- stop everything
$gameWasRunning = $false
if (Test-InstanceRunning) {
    $session = Connect-Instance
    $state = (Invoke-Instance $session 'Core/GetStatus').State
    if ($state -ne 0) {
        $gameWasRunning = $true
        Step 'Stopping the game through AMP (graceful stop and stopped backup; this can take a few minutes)'
        $null = Invoke-Instance $session 'Core/Stop'
        Wait-Until { (Invoke-Instance $session 'Core/GetStatus').State -eq 0 } $StopTimeoutSeconds 'the game to stop'
    }
    Step "Stopping AMP instance $instanceName"
    $null = Invoke-Ads 'ADSModule/StopInstance' @{ InstanceName = $instanceName }
    Wait-Until { !(Test-InstanceRunning) } 180 'the AMP instance to stop'
}
if (Get-Process -Name ScrapMechanic -ErrorAction SilentlyContinue) { throw 'Scrap Mechanic is still running; nothing was changed. Stop it in AMP and run this again.' }
Step "Stopping agent task $taskName"
Stop-ScheduledTask -TaskName $taskName
Wait-Until { (Get-ScheduledTask -TaskName $taskName).State -ne 'Running' } 120 'the agent task to stop'
# An agent that updated itself (review.9+) may be running outside the task if Task Scheduler refused to restart it.
$agentProcesses = Get-CimInstance Win32_Process | Where-Object {
    $_.CommandLine -and $_.CommandLine -like "*$agentBin*" -and $_.CommandLine -match '\sagent\s' }
foreach ($p in $agentProcesses) { Write-Host "    stopping agent process $($p.ProcessId) (outside the task)"; Stop-Process -Id $p.ProcessId -Force }
# Files still open (a bridge or agent that has not exited) would make the copy fail half way.
Wait-Until {
    foreach ($d in $agentBin, $appRoot) { $f = [IO.File]::Open((Join-Path $d 'ScrapMechanic.Host.dll'), 'Open', 'ReadWrite', 'None'); $f.Close() }
    $true
} 120 'the helper files to be released'

# ---------------------------------------------------------------- back up, replace, roll back on failure
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$rollback = Join-Path $InstallDirectory "update-backups\$stamp-from-$($current -replace '[^\w.-]', '_')"
Step "Saving the current files to $rollback"
$saved = @()   # @{ From = backup copy; To = live path }
function Save-File([string]$live, [string]$sub) {
    if (!(Test-Path -LiteralPath $live)) { return }
    $dir = Join-Path $rollback $sub; New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $copy = Join-Path $dir (Split-Path $live -Leaf); Copy-Item -LiteralPath $live -Destination $copy
    $script:saved += @{ From = $copy; To = $live }
}
foreach ($n in $binaryNames) { Save-File (Join-Path $agentBin $n) 'bin'; Save-File (Join-Path $appRoot $n) 'instance-scrapmechanic' }
Save-File (Join-Path $instancePath 'configmanifest.json') 'instance'
# AMP's Update button stages (review.9+) live in the instance's GenericModule.kvp App.UpdateSources, either inline
# or as @IncludeJson[file] next to it.
$kvpPath = Join-Path $instancePath 'GenericModule.kvp'
$updatesJson = Get-Content -LiteralPath (Join-Path $releaseRoot 'amp\scrapmechanicupdates.json') -Raw
$updatesFile = $null
if (Test-Path -LiteralPath $kvpPath) {
    Save-File $kvpPath 'instance'
    $line = (Get-Content -LiteralPath $kvpPath) | Where-Object { $_ -like 'App.UpdateSources=*' } | Select-Object -First 1
    if ($line -match '^App\.UpdateSources=@IncludeJson\[(.+)\]$') { $updatesFile = Join-Path $instancePath $Matches[1]; Save-File $updatesFile 'instance' }
}
if ($templateDir) { Get-ChildItem -LiteralPath $templateDir -File | ForEach-Object { Save-File $_.FullName 'template' } }

$replaced = $false
try {
    Step 'Installing the new binaries in both directories'
    $replaced = $true
    foreach ($n in $binaryNames) {
        $src = Join-Path $releaseRoot "artifacts\publish\$n"
        Copy-Item -LiteralPath $src -Destination (Join-Path $agentBin $n) -Force
        Copy-Item -LiteralPath $src -Destination (Join-Path $appRoot $n) -Force
    }
    Step 'Installing the new AMP settings manifest'
    Copy-Item -LiteralPath (Join-Path $releaseRoot 'amp\scrapmechanicconfig.json') -Destination (Join-Path $instancePath 'configmanifest.json') -Force
    if ($templateDir) { Get-ChildItem -LiteralPath (Join-Path $releaseRoot 'amp') -File | Copy-Item -Destination $templateDir -Force }
    if ($updatesFile) {
        Step 'Installing the AMP Update button stages'
        [IO.File]::WriteAllText($updatesFile, $updatesJson, (New-Object Text.UTF8Encoding($false)))
    } elseif (Test-Path -LiteralPath $kvpPath) {
        Step 'Installing the AMP Update button stages'
        # Windows PowerShell 5.1 passes a parsed JSON array down the pipeline as one object, and ConvertTo-Json then
        # writes {"value":[...],"Count":2}; AMP cannot read that, logs "Unable to parse value for UpdateSources" and
        # resets it to [] (live SFF2 2026-12-06: "current module doesn't support updating"). No round trip: the file's own
        # text on one line (it has no line breaks inside strings), checked to parse.
        $compact = (($updatesJson -split "`r?`n") | ForEach-Object { $_.Trim() }) -join ''
        $null = $compact | ConvertFrom-Json
        if (-not $compact.StartsWith('[')) { throw "Update stages are not a JSON list: $($compact.Substring(0, [Math]::Min(80, $compact.Length)))" }
        $kvp = Get-Content -LiteralPath $kvpPath
        $kvp = if ($kvp -match '^App\.UpdateSources=') { $kvp -replace '^App\.UpdateSources=.*$', ('App.UpdateSources=' + $compact.Replace('$', '$$')) } else { $kvp + ('App.UpdateSources=' + $compact) }
        [IO.File]::WriteAllLines($kvpPath, [string[]]$kvp, (New-Object Text.UTF8Encoding($false)))
    }

    Set-Content -LiteralPath $versionFile -Value $manifest.version -Encoding ascii
    Step 'Starting the agent task'
    Start-ScheduledTask -TaskName $taskName
    Wait-Until { (Get-ScheduledTask -TaskName $taskName).State -eq 'Running' } 60 'the agent task to start'
    Start-Sleep -Seconds 3
    if ((Get-ScheduledTask -TaskName $taskName).State -ne 'Running') { throw 'The agent task stopped right after starting with the new binaries.' }
}
catch {
    if ($replaced) {
        Write-Warning "Update failed: $($_.Exception.Message). Putting the old files back."
        try { Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue } catch {}
        Start-Sleep -Seconds 3
        foreach ($s in $saved) { Copy-Item -LiteralPath $s.From -Destination $s.To -Force }
        if ($current -eq 'unknown') { Remove-Item -LiteralPath $versionFile -ErrorAction SilentlyContinue } else { Set-Content -LiteralPath $versionFile -Value $current -Encoding ascii }
        Start-ScheduledTask -TaskName $taskName
        Write-Warning "Old files restored from $rollback. Start the instance in AMP when ready."
    }
    throw
}

Step "Starting AMP instance $instanceName"
$null = Invoke-Ads 'ADSModule/StartInstance' @{ InstanceName = $instanceName }
Wait-Until { Test-InstanceRunning } 180 'the AMP instance to start'
$session = $null
Wait-Until { $script:session = Connect-Instance; $true } 120 'the AMP instance to accept a login'
if ($gameWasRunning -and !$NoStart) {
    Step 'Starting the game'
    $null = Invoke-Instance $session 'Core/Start'
    Wait-Until { (Invoke-Instance $session 'Core/GetStatus').State -eq 20 } 300 'the game to start'
}
Write-Host ''
Write-Host "Updated the helper: $current -> $($manifest.version)." -ForegroundColor Green
Write-Host "Rollback copies: $rollback"
if (!$gameWasRunning -or $NoStart) { Write-Host 'The game was left stopped; start it in AMP.' }
