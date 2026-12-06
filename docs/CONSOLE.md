# Game log in the AMP console and player tracking

Available from **0.1.0-review.6**. On by default. Steam name lookup was added in
**0.1.0-review.7**, and starting the game minimized in **0.1.0-review.8**.

Scrap Mechanic writes nothing to standard output, so before this AMP's console only
showed helper status lines and AMP's user list was always empty. The bridge now
follows the game's own log and feeds AMP from it.

## What it does

- The bridge follows the newest `game-*.log` in the game's `Logs` folder (the folder
  beside `Release`, found from **Scrap Mechanic executable**). It switches to the new
  file whenever the game starts again, including after crash recovery.
- New log lines are printed with the prefix `SMLOG `. Lines matching **Hide console
  log lines matching** are left out. The default hides network budget warnings and
  routine traces from the Monorail, Persistent Chunk Loader and Pipe Fed Producers
  mods; on the live server that leaves about 25 lines a minute.
- When the bridge attaches to a game that is already running, it reads the whole
  current log to learn who is online but prints only its last 20 shown lines.
- Player connections become `SM_PLAYER_JOINED userid=<SteamID> username=<name>` and
  `SM_PLAYER_LEFT ...`, which `Console.UserJoinRegex` / `Console.UserLeaveRegex`
  match. The game logs each connection change as two lines (`Connection handle: H,
  user: STEAMID`, then `State: A -> B`); the bridge pairs them. A player is online
  from `-> Connected` until a change away from `Connected`.
- When the game exits, is stopped, or crash recovery is waiting, everyone still
  listed leaves.
- The game log records only Steam IDs. With **Look up Steam names** on (the default),
  the bridge fetches a joining player's profile name from
  `https://steamcommunity.com/profiles/<SteamID>?xml=1` (no API key), waiting at most
  4 seconds before printing the join, and remembers it until the next start. A leave
  always uses the name its join used, so AMP matches the two. **Player names**
  (`76561198000000000=Name, 76561198000000001=Other`) overrides the Steam name; if
  Steam can't be reached the Steam ID is shown and the lookup is retried at the
  next join.
- Turning **Show the game log in the console** off hides the log lines but keeps
  player tracking.
- A log that cannot be read is reported once (`SM_GAMELOG_UNAVAILABLE reason=...`)
  and never affects starting, stopping or crash recovery.

The bridge reads `host-settings.json` from the folder holding `client.json` only for
these four settings. If that file is missing or invalid, the bridge runs as before
and prints `SM_GAMELOG_UNAVAILABLE`.

## Start the game minimized (review.8)

- With **Start the game minimized** on (the default), the agent minimizes the game
  window as soon as it appears after every launch it makes: Start, Restart and crash
  recovery. It uses "minimize without activating", so it never takes focus from what
  you are doing on that desktop.
- The game keeps hosting while minimized. Restore it from the taskbar to watch it.
- The agent keeps the window minimized for 30 seconds after first minimizing it, in
  case the game shows it again while loading, then leaves it alone. If no window
  appears within 5 minutes it gives up (`minimize_skipped` in the agent log).
- A minimize failure is logged (`minimize_failed`) and never affects starting,
  stopping or crash recovery. A game started by hand, outside the agent, is not
  touched.

## Upgrading from review.7

Easiest: run `.\scripts\Update-Host.ps1` from the extracted release in an
administrator PowerShell on the host ([INSTALL.md](../INSTALL.md#removal-and-updates)).
It does all of this in the right order. By hand, same order as below: stop the instance, update the binaries in both binary
directories, then replace `configmanifest.json` (and the ADS template copy) with the
release's `amp\scrapmechanicconfig.json`. **Start the game minimized** then appears
in AMP's settings, on by default. Review.7 binaries reject the new `StartMinimized`
field; to roll back, remove it from `host-settings.json` before starting review.7.

## Upgrading from review.6

1. Stop the instance and do the four-file binary update in
   [INSTALL.md](../INSTALL.md#removal-and-updates) (both binary directories) first.
2. Then replace `<instance>\configmanifest.json` (and the ADS template copy) with the
   release's `amp\scrapmechanicconfig.json`. **Look up Steam names** then appears in
   AMP's settings, on by default. The `.kvp` regex lines are unchanged.
3. Order matters: review.6 binaries reject the new `SteamNameLookup` field, so don't put
   the new manifest in front of the old binaries. To roll back, remove that field from
   `host-settings.json` before starting review.6.

## Upgrading from review.5

Follow the four-file binary update in [INSTALL.md](../INSTALL.md#removal-and-updates)
(both binary directories), plus:

1. Replace `<instance>\configmanifest.json` with the release's
   `amp\scrapmechanicconfig.json`, and put the same file into ADS's
   `Plugins\ADSModule\DeploymentTemplates\LOCAL-ScrapMechanic-main` for new instances.
2. In the instance's `GenericModule.kvp` (and the template's `scrapmechanic.kvp`), set:
   ```
   Console.UserJoinRegex=^SM_PLAYER_JOINED userid=(?<userid>\d+) username=(?<username>.+)$
   Console.UserLeaveRegex=^SM_PLAYER_LEFT userid=(?<userid>\d+) username=(?<username>.+)$
   ```
   Edit only these two lines; keep the rest of the instance file.
3. `host-settings.json` needs no edit: the four new settings have defaults. They
   appear in AMP's Scrap Mechanic settings once the new config manifest is in place.
4. Rollback: the previous review.5 binaries accept the new `host-settings.json` only
   if the four new fields are removed from it (its reader rejects unknown fields).
