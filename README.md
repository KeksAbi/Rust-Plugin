# Rust-Plugin

Carbon plugin and helper scripts for a private Rust **staging** build server (creative building practice).

## Contents

| File | Purpose |
|------|---------|
| `plugins/AdminChatCommands.cs` | Main admin plugin (Oxide-compatible, runs on Carbon) |
| `plugins/FootprintTester.cs` | Save and test-place base footprints |
| `plugins/Lorax.cs` | Faster nodes, trees, farming and animals |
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
   placement mode chosen here (default 2):
   - **1**: ignores the terrain completely, places exactly where you aim.
   - **2**: each foundation steps up or down in half-wall levels until it is less than 50% buried and not floating.
     Preview colour: green = all one height, yellow = one level difference, blue = two or more (a whole wall).
   - **3**: only places when every foundation fits on one common level, otherwise red.
   Hold the tool: every foundation is drawn as a box (top edge, inner edge, posts) that follows your aim and view,
   with a label showing name, mode and status. In mode 2 each foundation shows its own step (green = lowest,
   yellow = one up, blue = two or more). A foundation that cannot go there is red on its own (no-build zone, or in
   modes 2 and 3: already built there, floating or buried). No-build volumes within 60 m are drawn as red boxes;
   mode 1 shows them but still builds. Left click builds.
4. Arrow keys fine-tune the preview. The server cannot see arrow keys, so bind them once in the F1 console
   (`/foot keys` prints the lines): `bind leftarrow foot.nudge left`, `rightarrow ... right`, `uparrow ... up`,
   `downarrow ... down`, `backspace ... reset`. Left/right turns 5°, up/down moves 0.5 m forward/back; while
   holding R, left/right moves sideways and up/down changes the height by 0.25 m.
5. `/footdelete <name>` removes a save.
6. `/foot snap` turns snap on or off, `/foot snap 1-100` turns it on with that radius in foundations (default 20),
   `/foot snap off` turns it off. While on, the preview always sits on the best spot in the circle (drawn on the
   ground, with a line and ball to the chosen spot): first a spot where everything fits on one level (nearest
   wins), otherwise the spot and level with the least foundation in the ground (orange). Snap never picks a spot
   in a no-build zone, where a foundation would hang in the air or sit fully under ground, and the final spot is
   re-checked with raycasts (rocks, cliffs).

Saves are in `carbon/data/FootprintTester.json`. The terrain thresholds are constants at the top of the plugin
and in `FootLevels`; `powershell -File tools/test-footlevels.ps1` checks the level logic without a server.

## Lorax (`plugins/Lorax.cs`, admins)

`/lorax nodes|trees|farm|animals|all [1-500]` speeds the chosen category up (default 50x, `1` = normal).
`/lorax off` resets everything, `/lorax status` shows the values, `/lorax list` shows how the game's spawn
populations were sorted into categories. Settings survive restarts (`carbon/data/Lorax.json`).

- **nodes, trees, animals**: populations are sorted by what they spawn (ore node, tree, animal). Each tick refills
  the whole gap at once and extra ticks run up to once per second, so the top speed-up is about 60x the game's
  `spawn.tick_populations` (60 s by default); higher amounts change nothing more.
- **farm**: crops grow faster (`server.planttickscale`), get perfect light, water, ground and temperature
  (the game's own god-plant flag) and stay ripe instead of dying. A crop still moves at most one stage per plant
  update (`server.planttick`), so very high amounts end at that limit. Chickens keep every need at 100% and lay eggs
  that much faster.

## Compile check (no server needed)

`powershell -File tools/compile-plugins.ps1 -Refs <folder>` compiles every plugin against the real game DLLs.
`<folder>` needs:

- `rust/RustDedicated_Data/Managed/*.dll`: from [DepotDownloader](https://github.com/SteamRE/DepotDownloader),
  `DepotDownloader -app 258550 -os windows -branch staging -filelist list.txt -dir rust` with
  `regex:RustDedicated_Data/Managed/.*\.dll` in `list.txt`
- `carbon/`: `Carbon.Windows.Minimal.zip` unpacked
- `roslyn/`: the `Microsoft.Net.Compilers.Toolset` NuGet package unpacked
