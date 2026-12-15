# Rust-Plugin

Carbon plugins and helper scripts for two private Rust servers: a **staging** build server (creative building practice)
and a **main** server with a PvP and build lobby.

## Contents

| File | Purpose |
|------|---------|
| `plugins/AdminChatCommands.cs` | Main admin plugin (Oxide-compatible, runs on Carbon) |
| `plugins/BaseManager.cs` | Save whole bases in phases, rebuild them animated, cost and raid calculator |
| `plugins/Lorax.cs` | Faster nodes, trees, farming and animals |
| `plugins/MlrsBattery.cs` | `/mlrs`: a row of synced MLRS trucks, fired one by one, all at once or in groups |
| `plugins/Loadout.cs` | `/loadout`: save, load and clear your whole inventory (admins) |
| `plugins/MapForge.cs` | Main only, console: `forge.build <name>` turns the loaded procedural map into the lobby map (flat biome and godrock plots), saved to `maps_public/<name>.map`; `forge.lobby <new name>` then shapes the lobby plot into a four-biome landscape and saves a new map |
| `plugins/LobbyWorld.cs` | Main only, console: `lobbyworld.build` builds the lobby platform, target stands, cover, trees and the custom arenas on that map (needed once per new map); `lobbyworld.check` verifies them |
| `plugins/Lobby.cs` | Main only: 10 rooms (`/lobby` or middle mouse, `/room`, `/join n`, `/leave`, `/top`), full weapon inventory in the lobby, modes FFA, TDM, duel, ranked, facecheck, gungame, build. Admins join with admin off and switch it with the ADMIN button in the menu. Kits per team and per player (several guns = random one per spawn, helmet, ammo kind, syringes, bandages); teams spawn together. In build rooms everyone has noclip and F1 items, no other admin commands. Console `lobby.check` and `lobby.kittest` self-checks |
| `plugins/LobbyTargets.cs` | Main only: aim training in the lobby, 18 immortal armoured targets and 20 camouflaged runners with damage numbers; console `lobbytargets.check`, `lobbytargets.test` |
| `plugins/AimTrainer.cs` | Main only, shown only inside the lobby (needs `Lobby`): once you shoot at a body (target, bot or player), a panel at the bottom right shows where your shots of the last 5 minutes landed on a body (dots, a heatmap from 61 shots), hit zones, the weapon's recoil path and your mouse path against the ideal pull-down; resets when you select another weapon. `/aim on\|off\|reset\|kalib` (`kalib`: spray 3x without moving the mouse to measure the weapon's real recoil); console `aimtrainer.test` (`aimtrainer.test png` also writes the pictures to the data folder) |
| `plugins/ReactionTrainer.cs` | Main only: reaction range in its own floating room, works on every map. `/reaktion` or the REAKTION button in the lobby menu; shoot LEICHT (3 s), MITTEL (1.5 s) or SCHWER (0.8 s), then 20 bots appear one by one in random compartments; panel with latest, average, hits, headshots, record and top 3 (data file `ReactionTrainer_Stats`); console `reaction.test` |
| `tools/MapHost.ps1` | Serves `maps_public/*.map` read-only on `127.0.0.1:8099` so players can download the custom map through a tunnel |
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

### Two servers: staging and main

The same plugins run on two servers. **Staging** (above) is for testing upcoming maps. **Main** (the live game
version, for building and PvP) is installed the same way with `-beta public` instead of `-beta staging`, with Carbon's
`production_build` release instead of `rustbeta_staging_build`. Write `-beta public` out: SteamCMD remembers the last
branch of a folder and silently stays on staging without it (check `BetaKey` in `steamapps/appmanifest_258550.acf`;
the log line `Branch: main` does not mean the public version). After each Rust update, update the server and Carbon
too, or clients get `Wrong Connection Protocol`.

#### Setting up the main lobby on your own PC

The map is not in the repository, every PC builds it once. Run the console commands with `rcon.ps1`; "restart" means
`server.save`, `quit` and the start script again.

1. Folders: `<root>/RustServer/Main` (server), `<root>/RustServer/maps_public` (maps) and `<root>/RustServerTools`
   (this repository). The helper scripts rely on these names.
2. Install the server and Carbon as described above and copy all files from `plugins/`. In the start script set
   `+server.seed 1337 +server.worldsize 4500`, start, then run `forge.build lobby_v1`.
3. Replace seed and size with `+server.levelurl "file:///<root>/RustServer/maps_public/lobby_v1.map"`, restart, run
   `forge.lobby lobby_v2`.
4. Point `server.levelurl` to `lobby_v2.map`, restart, run `lobbyworld.build`.
5. Check with `lobby.check`, `lobbyworld.check` and `lobbytargets.check`. Join with `client.connect 127.0.0.1:28015`.

After that only plugin changes need copying, no restart. Changes in `LobbyWorld.cs` show after another
`lobbyworld.build`; changes to the landscape (`MapForge.LobbyDelta`, `CmdLobbyLandscape`) need step 3 again from
`lobby_v1.map` with a new map name. The lobby plugins (`MapForge`, `LobbyWorld`, `Lobby`, `LobbyTargets`, `AimTrainer`, `ReactionTrainer`) do not
belong on the staging server.

Container skin colours exist only on staging. Plugins must never use `customColour`, `SetCustomColour`,
`GetShippingContainerBlockColourForPlayer`, `ColourLookup` or the 5-argument `ChangeGradeAndSkin` directly: use
the reflection helpers `ColourOf`, `SetColour`, `PlayerColour`, `ChangeGrade` and `MemberOf` at the top of
`AdminChatCommands.cs` and `BaseManager.cs`, otherwise the plugin no longer compiles on main. On main the colours
are simply skipped.

## Features (admins)

Type `/help` in game for the full list, or `/help <topic>` (spieler, bauen, base, natur, server) for one part. Highlights:

- `/creative` toggles all admin buffs (legit mode vs. creative)
- `/noclip`, `/god`, `/heal`, `/unlockall`, `/time hh:mm`, `/save`
- `/speed 0.1-10` multiplies the speed of the vehicle you ride (car, heli, boat, horse); `/speed 1` resets
- `/rambo [real|hv|pyro|he|smoke|40mm]` (no word = on/off with a normal rocket, `/rambo off` = off): every bullet fires a
  rocket or grenade of the chosen type (rockets: real, high velocity, incendiary; grenades: F1, smoke, 40 mm HE), buckshot one per pellet, and ammo never runs out. The gun's own bullet is
  simulated by the game client, so it still flies along; fire rate and recoil stay the gun's own. Thrown explosives (C4, satchels, grenades) never run out and the server throw
  cooldown is cleared, so the next throw is ready as soon as the client's throw animation ends
- `/giveadmin <steam name | profile link | SteamID64>`, `/adminlist`
- Build menu (`/menu` or middle mouse with hammer/building plan): auto-upgrade grade and skin, rotational
  symmetry (2/3/4/6 sided: SET SYMMETRY, hit the symmetric foundations with the hammer, MUSTER FERTIG, then pick the pattern; deployables and doors are copied too, except tool cupboards), symmetric delete
- Instant and free crafting, no workbench needed, free building, infinite ammo with ammo-type switching
- Hammer + R removes the building block you look at (30 m)
- Map marker teleports you onto the highest point at that spot
- `/merge` reconnects your own pieces to one building, `/farbe` unifies container skin colours
- `/clear [radius]` removes every building (blocks plus attached doors, TCs, boxes) within the radius in foundations
  (default 80 = 240 m). `/clear <kind> [radius]` removes only one kind: `walls` (with doorways, windows, half and
  low walls), `floors`, `foundations`, `doors` or `deployables` (everything that is neither a building block nor a door)
- `/clear except`: hit foundations with the hammer to keep them (green box and "BLEIBT", hit again to unselect),
  then `/clear confirm [radius]` clears everything else in the radius. Kept are the chosen foundations and
  everything standing over them (walls on their edges, floors, doors, TCs, boxes). `/clear cancel` drops the choice

## Friends joining over Tailscale

Without port forwarding, friends can join through [Tailscale](https://tailscale.com): `client.connect <host Tailscale IP>:28015`.
Steam rejects such joins with `NetworkIdentityFailure` (the ticket names the Tailscale IP, not the public one);
the plugin accepts that one error, and only for addresses in 100.64.0.0/10. With a `file:///` levelurl, clients
cannot download the map: they need the same `.map` file in `<Rust client>\maps\`, named like the host's cached
copy (`<mapname>_<hash>.map`).

## Public join without port forwarding (main)

- Game: a free [playit.gg](https://playit.gg) agent (Windows service `playitd`) with one UDP tunnel to
  `127.0.0.1:28015`. Players connect to the tunnel's public address. TCP tunnels are premium on playit.
- Map download: the start bat runs `tools/PublicMapUrl.ps1`, which starts `tools/MapHost.ps1` and a free Cloudflare
  quick tunnel (`cloudflared`, no account) and passes the resulting `https://….trycloudflare.com/lobby_v2.map` as
  `server.levelurl`. The address changes on every start; that is fine because the save file is named after the map
  file (`lobby_v2.291.sav`), not the URL. If the tunnel does not come up, the bat falls back to the local `file:///` map.
- Never tunnel the RCON port 28016.

Menu choices are stored in `carbon/data/AdminChatCommands_Build.json` and survive reloads and restarts.

## Base Manager (`plugins/BaseManager.cs`, admins)

Separate plugin: copy it to `carbon/plugins/` too. Records how you build a base, phase by phase, and rebuilds it
anywhere, animated in the original order. Replaces the old Footprint Tester; its saves are taken over once as
bases with one phase.

Saving:
1. `/base start <name>` starts recording: every part you build, upgrade or remove, in order.
2. `/base save [phase name]` stores what happened since the last save as the next phase. `/base save finish` stores
   the last phase. If parts from earlier phases were removed, a prompt asks whether to overwrite the earlier phases
   (`/base yes` / `/base no`, default no after 30 s: the removal then belongs to the new phase).
3. `/base area` saves an existing base that was not recorded: hit two corners with the hammer, set the height in the
   menu, then "Als Phase speichern" (or "Nur Bereich festlegen" to set the area without saving). On a base that
   already has an area, `/base area` only says so; saving a phase is always `/base save` or the save button.
4. Up to 10 bases per admin; `/base list`, `/base delete <name>`.

Loading: `/base load <name> [phase|final] [1|2|3]` gives you the placement tool with the foundation preview (modes,
snap, lock, middle-mouse menu as before). Left click builds the chosen phase animated, `/base speed` sets parts per
second (default 8). A menu on the right offers pause, faster/slower, next or previous phase, "Phase neu laden"
(`/base redo`: rebuild the current phase from its start), build everything, power always on, crops grown, and real or
fake materials, and "Roof X-Ray" (far right, on by default): roofs and the highest floors of the base being
built are left out (and removed if already there), so you can watch the inside being built. They stay in the
plan and are placed again (with anything that fell with them), lowest first with their grade, when you switch it off,
the last phase is done, you close the build menu, restore,
disconnect or the plugin unloads. Trees, ore nodes, wood piles, collectibles and loot barrels in the footprint do not block:
the preview marks them orange ("weg") and they are removed before the base is built (menu "Hindernisse entfernen",
default on). Roads, no-build zones, buildings and map props still block. Foundations above low ground get stacked
foundations underneath (blue, "+N Unterbau"). Where every edge can take a half wall (no neighbour foundation at base
level and no terrain in the way), a sandwich is used instead (orange): the foundation goes one half wall lower, half
walls stand on its edges and a floor on them carries the base. A sandwich counts as underground in the snap limit. The underground limit holds for every foundation on its own:
one over it is red, also one that carries nothing ("versenkt"), one completely under the ground shows "ganz im Boden", and a snap spot with such a foundation never counts as fitting.

`/base snap` (or `/build snap`, or "Snap-Suche" in the tool menu) opens the snap menu. It lists the search conditions,
each with a short German explanation: how much may be in the ground, stability (must hold or don't care), sandwich
allowed, raising (stacked foundations) allowed, and search radius in metres (default 60). "Suche starten" searches
in rings outward from where you stand, tries every rotation (every 30 degrees), shows progress ("120/800 Plätze
geprüft") and stops once 3 spots meet every condition or at the radius. The best 3 spots are listed; < and > switch
the locked preview between them, "Hier bauen" builds the chosen one. Fake materials paint every part in container colours: green = just built, yellow = this
phase, blue = upgraded in this phase, red = an upgrade of this phase that goes down a grade (cannot be done), grey (plain
sheet metal) = earlier phases. Loaded parts never collapse.

The menu (`/base`) shows each base with name, description, its newest photo, build cost, upkeep and TC count, and a raid
calculator (rockets, C4, satchels, explosive ammo or the cheapest mix; default satchels for phase 1, rockets later). The
raid route is found in 3D: through walls, doors or windows on any floor, or down through roofs and floors, whichever is
cheapest. The plan picture shows the foundation footprint with that route drawn on it (steps labelled E1, E2, ... by
floor). "Base laden" at the bottom right swaps the phase in place when you stand at the base (the one being recorded
or any built copy within 150 m); away from it you get the placement tool. "Phase löschen ..." picks a phase with < >
and deletes it after a yes/no question; parts first built in that phase leave the base, later phases move up. While a base is being built the menu also offers tracking, photo (instant camera) and area.

Helper parts that are built and removed again within a phase (build-out for a far external, gap tricks) stay in
the recorded order when something built meanwhile stood within 6 m of them; the animation then builds them, the
parts that needed them, and removes them again. Other build-and-remove pairs are dropped. AdminChatCommands'
`/clear` cancels a running `/base start` recording (a base with no saved phase is discarded).

Saves are in `carbon/data/BaseManager.json` (photos in `BaseManager_photos.json`).
`powershell -File tools/test-footlevels.ps1` checks the terrain level logic and `tools/test-baseraid.ps1` the raid
calculator, both without a server.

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

- `/mlrs spawn [1-50]` puts that many MLRS trucks side by side, 14 m in front of you, on the ground
  (default 10; the plugin remembers your last count). Each truck gets an aiming module.
- `/mlrs load [n]` puts n rockets in every truck (no number: 12, one salvo).
- `/mlrs pos G4`, `/mlrs pos x z` or `/mlrs pos` (your own position) sets the target of every truck.
- `/mlrs start` fires truck after truck: once a truck is empty it deletes itself and the next one fires.
  `/mlrs start sync` fires all trucks at once.
- `/mlrs battery n` sets group firing (`off` = back to truck after truck); `/mlrs start` then fires n trucks at once,
  the next n start when the whole group is empty. `/mlrs battery cd ms`: within a group the first truck fires at once and
  each next one a random 0 to ms milliseconds after the one before (also for `start sync`).
- The battery shows on the map as a shop with a yellow circle until its last truck is gone; the target shows as a red
  circle the size of the rocket spread. The map areas of the trucks and the target stay loaded for you, so after
  `/mlrs tptruck` or `/mlrs tppos` the trucks are there at once.
- `/mlrs stop` stops all trucks. Every truck then holds the highest rocket count left, ready for the next start.
- `/mlrs tppos` teleports you to the target, `/mlrs tptruck` behind the first truck.
- `/mlrs delete` removes all your trucks.
- Whatever you do in one truck counts for all: rockets you put in or take out, the target you set from the seat.
  Firing from the seat starts the row (that truck first). Rockets belong to you, so they show on your map.
- Targets closer than 200 m are out of the MLRS range; `/mlrs pos` warns about it.

## Loadout (`plugins/Loadout.cs`, admins)

- `/loadout save <name>` stores your whole inventory (main, belt, wear) with slots, skins, condition, blueprint
  targets, weapon ammo and attachments. An existing name is overwritten.
- `/loadout load <name>` or just `/loadout <name>` wipes your inventory and restores everything into its
  original container and slot.
- `/loadout clear` wipes the whole inventory. `/loadout delete <name>` deletes a loadout.
- `/loadout` or `/loadout list` shows your loadout names. Names are case-insensitive; save, load, clear,
  delete and list are reserved. Loadouts are kept per player in `oxide/data/Loadout.json`.

## Compile check (no server needed)

`powershell -File tools/compile-plugins.ps1 -Refs <folder>` compiles every plugin against the real game DLLs.
`<folder>` needs:

- `rust/RustDedicated_Data/Managed/*.dll`: from [DepotDownloader](https://github.com/SteamRE/DepotDownloader),
  `DepotDownloader -app 258550 -os windows -branch staging -filelist list.txt -dir rust` with
  `regex:RustDedicated_Data/Managed/.*\.dll` in `list.txt`
- `carbon/`: `Carbon.Windows.Minimal.zip` unpacked
- `roslyn/`: the `Microsoft.Net.Compilers.Toolset` NuGet package unpacked
