# Rust-Plugin

Carbon plugins (C#) for two Rust servers. `README.md` describes every plugin, the server setup and the menus: read the section you need, not the whole file. `AI_PLEASE_READ_THIS.md` holds the rules for feature branches and merge handoffs (`tools/handoff.ps1`): read it before merging a `feature/` branch.

## Checks
* After every plugin change: `powershell -File tools/compile-plugins.ps1 -Refs <folder>`. README, "Compile check", says what the folder needs.
* Most plugins have a console self-test (`lobby.check`, `raid.test`, `keys.test` and so on, see README). Run it with `rcon.ps1` when a server is running.

## Servers
* **Staging** (`-beta staging`, Carbon `rustbeta_staging_build`) is for upcoming maps, **Main** (`-beta public`, Carbon `production_build`) is for playing. Both use the same ports, so only one runs at a time.
* Copying a file into `carbon/plugins` reloads it at once. Reloading `Lobby` sends everybody to the lobby, `RaidSim` deletes open raid rooms, and `UiKit` reloads every plugin that uses it. Check that nobody is playing first.
* No broad RCON queries such as `entity.find_entity a` while somebody plays: they freeze the server and players get kicked.

## Conventions
* Menus go through `UiKit`. Colours and fonts change only in the tokens at the top of `UiKit.cs`.
* Lines players should read about an update go into the `News` list in `UpdateNews.cs`.
* A new or changed command also changes its README section.
* This repository is public. Steam IDs, IP and tunnel addresses, passwords and `StartServer.bat` stay out of it.
* RCON port 28016 is never opened to the outside.
