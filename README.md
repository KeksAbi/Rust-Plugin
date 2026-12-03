# Rust-Plugin

Carbon plugin and helper scripts for a private Rust **staging** build server (creative building practice).

## Contents

| File | Purpose |
|------|---------|
| `plugins/AdminChatCommands.cs` | Main admin plugin (Oxide-compatible, runs on Carbon) |
| `plugins/FootprintTester.cs` | Save and test-place base footprints |
| `plugins/Lorax.cs` | Faster nodes, trees, farming and animals |
| `plugins/MlrsBattery.cs` | `/mlrs`: a row of synced MLRS trucks |
| `tools/` | Compile check and level-logic test, no server needed |
| `StartServer.example.bat` | Start script; copy to `StartServer.bat` next to `RustDedicated.exe` and set a real `rcon.password` |
| `rcon.ps1` | Sends one console command over WebRCON, e.g. `powershell -File rcon.ps1 "server.save"` |

## Setup

1. Install the dedicated server on the staging branch with SteamCMD:
   ```
   steamcmd +force_install_dir <server dir> +login anonymous +app_update 258550 -beta staging +quit
   ```
2. Download Carbon's staging build (`Carbon.Windows.Minimal.zip` from the `rustbeta_staging_build` release on
   https://github.com/CarbonCommunity/Carbon/releases) and extract it into the server folder.
3. Copy the files from `plugins/` to `<server dir>/carbon/plugins/`. Carbon hot-reloads them on every change.
4. Copy `StartServer.example.bat` and `rcon.ps1` into the server folder, rename the bat to `StartServer.bat`,
   set `rcon.password` and the map (`server.levelurl` or `server.seed` + `server.worldsize`).
5. Give yourself admin in the server console: `ownerid <SteamID64> "name"`, then `server.writecfg`.

No map file is included. Server data, configs, logs and passwords stay out of this repository.

## Features (admins)

Type `/help` in game for the full list. Highlights:

- `/creative` toggles all admin buffs (legit mode vs. creative)
- `/noclip`, `/god`, `/heal`, `/unlockall`, `/time hh:mm`, `/save`
- `/speed 0.1-10` multiplies the speed of the vehicle you ride (car, heli, boat, horse); `/speed 1` resets
- `/rambo [real|hv|pyro]` (no word = on/off with a normal rocket, `/rambo off` = off): every bullet fires a
  rocket of the chosen type (real, high velocity or incendiary), buckshot one per pellet, and ammo never runs out. The gun's own bullet is
  simulated by the game client, so it still flies along; fire rate and recoil stay the gun's own. Thrown explosives (C4, satchels, grenades) never run out and the server throw
  cooldown is cleared, so the next throw is ready as soon as the client's throw animation ends
- `/giveadmin <steam name | profile link | SteamID64>`, `/adminlist`
- Build menu (`/menu` or middle mouse with hammer/building plan): auto-upgrade grade and skin, rotational
  symmetry (2/3/4/6 sided, detected from the foundations), symmetric delete
- Instant and free crafting, no workbench needed, free building, infinite ammo with ammo-type switching
- Hammer + R removes the building block you look at (10 m)
- Map marker teleports you onto the highest point at that spot
- `/merge` reconnects your own pieces to one building, `/farbe` unifies container skin colours
- `/clear [radius]` removes every building (blocks plus attached doors, TCs, boxes) within the radius in foundations
  (default 80 = 240 m)
- `/clear except`: hit foundations with the hammer to keep them (green box and "BLEIBT", hit again to unselect),
  then `/clear confirm [radius]` clears everything else in the radius. Kept are the chosen foundations and
  everything standing over them (walls on their edges, floors, doors, TCs, boxes). `/clear cancel` drops the choice

## Friends joining over Tailscale

Without port forwarding, friends can join through [Tailscale](https://tailscale.com): `client.connect <host Tailscale IP>:28015`.
Steam rejects such joins with `NetworkIdentityFailure` (the ticket names the Tailscale IP, not the public one);
the plugin accepts that one error, and only for addresses in 100.64.0.0/10. With a `file:///` levelurl, clients
cannot download the map: they need the same `.map` file in `<Rust client>\maps\`, named like the host's cached
copy (`<mapname>_<hash>.map`).

Menu choices are stored in `carbon/data/AdminChatCommands_Build.json` and survive reloads and restarts.

## Footprint Tester (`plugins/FootprintTester.cs`, admins)

Separate plugin: copy it to `carbon/plugins/` too. Saves the foundation layout (plus TCs) of a base and test-places it elsewhere.

1. `/foot save <name>`, then hit two corner foundations with the hammer (hit again to unselect), or look at one and
   use `/foot setpos1` / `/foot setpos2`. Every foundation in the rectangle between them gets an outline.
2. `/foot confirm` saves it.
3. `/footload` lists your saves (max 5). `/footload <name> [1|2|3]` gives you a named rock as the tool, with the
   placement mode chosen here (default 2). Modes 2 and 3 first look for one common height for everything, as low
   as it goes: the lowest height where the fewest foundations misfit (floating, or more of the top surface under
   the ground than the tolerance), 1 cm above the tolerated ground. The menu height moves it from there.
   - **1**: ignores the terrain, places exactly where you aim (misfits still show red).
   - **2**: one common height; only foundations that do not fit there step up or down to their nearest fitting level.
   - **3**: one common height for everything; misfits stay on it, show red and are still built.
   Hold the tool: each foundation is drawn as an outline with fill lines. Colours: green = main level, yellow = one
   step off it (small glow), blue = two or more, red = does not fit the ground or is in a no-build zone (big glow).
   Every foundation also gets a coloured text marker (`OK`, `+1`, `-1` ...), since the client draws distant lines
   black; red ones show their reason (`schwebt`, `zu tief 60%`, `No-Build-Zone`, `schon bebaut`). A box at the top
   of the screen shows name, mode, tolerance and a count of the reasons. No-build volumes within 60 m are drawn as red boxes.
   Terrain never stops a build; modes 2 and 3 only refuse no-build zones and spots that are already built on, and
   name how many foundations are affected. Left click builds. The preview is only recalculated when you move or
   turn (at most every 0.5 s); standing still it is redrawn every 2 s.
4. Middle mouse with the tool opens a menu: mode 1/2/3, turn (±5°, ±45°), move (0.5 m forward/back/left/right),
   height (±0.25 m), tolerance (±10%), snap, build here, lock, reset, close.
   Lock (or `/foot lock`) keeps the hologram where it is, also when you put the tool away, until you build it
   (left click with the tool or the menu) or unlock it.
   `/foot tol 0-100` sets the tolerance directly: how much of a foundation's top surface may be under the ground
   (default 20%). The surface is sampled at the centre plus halfway and near every corner.
5. `/footdelete <name>` removes a save.
6. `/foot snap [1-100]` (or the menu button), with the tool in hand: searches the circle around your aim (radius in
   foundations, default 20, remembered) once and locks the hologram at the best spot; build it with left click or
   the menu. Best = fewest foundations that do not fit on one common height (floating counts most), then the
   flattest (least wall above the ground), then the nearest. Spots with a foundation in water and no-build zones
   are skipped. The snap limit (menu, ±10%, default 50%) is a hard cap: no foundation may have more of its top
   under the ground, the height is lifted until that holds. The search uses one raycast per foundation, so it
   sees rocks (a rock under a foundation's centre counts as under all of it); the best 20 spots are then scored
   again with full raycasts.

Saves are in `carbon/data/FootprintTester.json`. The terrain thresholds are constants at the top of the plugin
and in `FootLevels`; `powershell -File tools/test-footlevels.ps1` checks the level logic without a server.

## Lorax (`plugins/Lorax.cs`, admins)

`/lorax nodes|trees|farm|animals|all [1-500]` speeds the chosen category up (default 50x, `1` = normal).
`/lorax off` resets everything, `/lorax status` shows the values, `/lorax list` shows how the game's spawn
populations were sorted into categories. Settings survive restarts (`carbon/data/Lorax.json`).

- **nodes, trees, animals**: populations are sorted by what they spawn (ore node, tree, animal). Every
  `spawn.tick_populations / amount` seconds (at most once per second) Lorax refills everything that is missing.
  The game itself spawns only `missing x rate` rounded, which with few players often rounds to 0. Lorax only
  refills what was harvested or killed: at full density nothing more appears.
- **farm**: crops get extra plant updates (amount times as many in total, at most 10 extra per second), so they
  really go through their stages faster. They get perfect light, water, ground and temperature (the game's own
  god-plant flag) and stay ripe instead of dying. Chickens keep every need at 100% and lay eggs that much faster.

## MLRS Battery (`plugins/MlrsBattery.cs`, admins)

- `/mlrs spawn [1-20]` puts that many MLRS trucks side by side, 14 m in front of you, on the ground
  (default 10; the plugin remembers your last count). Each truck gets an aiming module.
- `/mlrs load [n]` puts n rockets in every truck (no number: 24). The rocket box is enlarged to 24,
  so a truck fires two salvos of 12.
- `/mlrs pos G4`, `/mlrs pos x z` or `/mlrs pos` (your own position) sets the target of every truck.
- `/mlrs start` fires truck after truck: once a truck is empty it deletes itself and the next one fires.
  `/mlrs start sync` fires all trucks at once.
- `/mlrs delete` removes all your trucks.
- Whatever you do in one truck counts for all: rockets you put in or take out, the target you set from the seat.
  Firing from the seat starts the row (that truck first). Rockets belong to you, so they show on your map.
- Targets closer than 200 m are out of the MLRS range; `/mlrs pos` warns about it.

## Compile check (no server needed)

`powershell -File tools/compile-plugins.ps1 -Refs <folder>` compiles every plugin against the real game DLLs.
`<folder>` needs:

- `rust/RustDedicated_Data/Managed/*.dll`: from [DepotDownloader](https://github.com/SteamRE/DepotDownloader),
  `DepotDownloader -app 258550 -os windows -branch staging -filelist list.txt -dir rust` with
  `regex:RustDedicated_Data/Managed/.*\.dll` in `list.txt`
- `carbon/`: `Carbon.Windows.Minimal.zip` unpacked
- `roslyn/`: the `Microsoft.Net.Compilers.Toolset` NuGet package unpacked
