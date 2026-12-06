# Updating the helper

From **0.1.0-review.9**, AMP's **Update** button updates the helper.

## The Update button

1. In AMP, stop the game and press **Update**. AMP downloads the latest GitHub
   release of this project
   (`https://github.com/ptempleton/scrap-mechanic-amp/releases/latest`):
   - `ScrapMechanic-AMP-update.zip` is unpacked into the instance's `scrapmechanic`
     folder (the bridge's binaries);
   - `scrapmechanicconfig.json` is saved as the instance's `configmanifest.json`, so
     new settings show up after the next instance restart.
2. Press **Start**. Before starting the game, the bridge asks the agent to update
   itself. The agent compares its own four binaries with the instance folder; if
   they differ (and no game is running or pending) it copies them, renaming its
   loaded files to `*.old`, and restarts. The console shows `SM_HELPER_UPDATING`,
   then `SM_HELPER_UPDATED`, and the game starts as usual.

The restarted agent asks Task Scheduler to run the agent task again so it stays the
task's process. If Task Scheduler refuses, the new agent keeps running on its own
until the next logon; `scripts\Update-Host.ps1` also stops such a process.

Other console lines: `SM_HELPER_UPDATE_SKIPPED reason=...` (for example the game
was already running; it updates at the next stopped start),
`SM_HELPER_UPDATE_UNSUPPORTED` (the agent is older than review.9: run
`Update-Host.ps1` once), `SM_HELPER_UPDATE_AGENT_MISSING` (the new agent did not
answer within about 90 seconds: check the agent log and the scheduled task).

## Security trade-off

The agent runs files that AMP's account put in the instance folder, so whoever
controls AMP can run code as the logged-in game user. Before review.9 the two
accounts were kept apart. AMP downloads only from this repository's releases, over
HTTPS; the files are not signed. If you don't want this, remove the update stages
(set `App.UpdateSources=[]` in the instance's `GenericModule.kvp`) and update with
`Update-Host.ps1` instead.

## First install of review.9, or a manual update

Run `.\scripts\Update-Host.ps1` from the extracted release in an administrator
PowerShell on the host ([INSTALL.md](../INSTALL.md#removal-and-updates)). It also
installs the Update button's stages into the instance.

## Rolling back

Each agent update leaves the previous binaries as `*.old` in
`C:\ScrapMechanicHost\bin`; `Update-Host.ps1` keeps timestamped copies under
`C:\ScrapMechanicHost\update-backups`. With the game, instance and agent task
stopped, copy the old files back into both binary folders.
