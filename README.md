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
