# Rust-Plugin

Carbon plugin and helper scripts for a private Rust **staging** build server (creative building practice).

## Contents

| File | Purpose |
|------|---------|
| `plugins/AdminChatCommands.cs` | The plugin (Oxide-compatible, runs on Carbon) |
| `StartServer.example.bat` | Start script; copy to `StartServer.bat` next to `RustDedicated.exe` and set a real `rcon.password` |
| `rcon.ps1` | Sends one console command over WebRCON, e.g. `powershell -File rcon.ps1 "server.save"` |

## Setup

1. Install the dedicated server on the staging branch with SteamCMD:
   ```
   steamcmd +force_install_dir <server dir> +login anonymous +app_update 258550 -beta staging +quit
   ```
2. Download Carbon's staging build (`Carbon.Windows.Minimal.zip` from the `rustbeta_staging_build` release on
   https://github.com/CarbonCommunity/Carbon/releases) and extract it into the server folder.
3. Copy `plugins/AdminChatCommands.cs` to `<server dir>/carbon/plugins/`. Carbon hot-reloads it on every change.
4. Copy `StartServer.example.bat` and `rcon.ps1` into the server folder, rename the bat to `StartServer.bat`,
   set `rcon.password` and the map (`server.levelurl` or `server.seed` + `server.worldsize`).
5. Give yourself admin in the server console: `ownerid <SteamID64> "name"`, then `server.writecfg`.

No map file is included. Server data, configs, logs and passwords stay out of this repository.

## Features (admins)

Type `/help` in game for the full list. Highlights:

- `/creative` toggles all admin buffs (legit mode vs. creative)
- `/noclip`, `/god`, `/heal`, `/unlockall`, `/time hh:mm`, `/save`
- `/speed 0.1-10` multiplies the speed of the vehicle you ride (car, heli, boat, horse); `/speed 1` resets
- `/giveadmin <steam name | profile link | SteamID64>`, `/adminlist`
- Build menu (`/menu` or middle mouse with hammer/building plan): auto-upgrade grade and skin, rotational
  symmetry (2/3/4/6 sided, detected from the foundations), symmetric delete
- Instant and free crafting, no workbench needed, free building, infinite ammo with ammo-type switching
- Hammer + R removes the building block you look at (10 m)
- Map marker teleports you onto the highest point at that spot
- `/merge` reconnects your own pieces to one building, `/farbe` unifies container skin colours

Menu choices are stored in `carbon/data/AdminChatCommands_Build.json` and survive reloads and restarts.

## Footprint Tester (`plugins/FootprintTester.cs`, admins)

Separate plugin: copy it to `carbon/plugins/` too. Saves the foundation layout (plus TCs) of a base and test-places it elsewhere.

1. `/foot save <name>`, then hit two corner foundations with the hammer (hit again to unselect), or look at one and
   use `/foot setpos1` / `/foot setpos2`. Every foundation in the rectangle between them gets an outline.
2. `/foot confirm 1|2|3` saves it with a placement mode:
   - **1**: ignores the terrain completely, places exactly where you aim.
   - **2**: each foundation steps up or down in half-wall levels until it is less than 50% buried and not floating.
     Preview colour: green = all one height, yellow = one level difference, blue = two or more (a whole wall).
   - **3**: only places when every foundation fits on one common level, otherwise red.
   Modes 2 and 3 also turn red when something is already built there.
3. `/footload` lists your saves (max 5), `/footload <name>` gives you a named rock as the tool. Hold it: the outline
   follows your aim and view direction, R raises it (wraps back after 6 m), left click builds it.
4. `/footdelete <name>` removes a save.

Saves are in `carbon/data/FootprintTester.json`. The terrain thresholds are constants at the top of the plugin
and in `FootLevels`; `powershell -File tools/test-footlevels.ps1` checks the level logic without a server.
