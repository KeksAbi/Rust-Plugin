# Handoff: Lobby-Server auf diesem PC auf den gemeinsamen Stand bringen

Für Claude (oder einen Menschen) auf dem PC des Kollegen. Stand: 30.12.2026.

## Ziel

Der Rust-Server hier soll dieselbe Lobby haben wie der bisherige Server: gleiche Karte, Arenen, Plugins und gespeicherte Bases.
Danach joint der andere Spieler hierher. Sein eigener Server ist aus.

## Ausgangslage

- Auf diesem PC lief schon einmal ein Rust-Server. Prüfe zuerst, wo er liegt, welche Karte in `StartServer.bat` steht
  und ob Carbon installiert ist. Unten steht `C:\RustServer\Main`; bei einem anderen Ordner überall anpassen (`-Server`).
- Alles Gemeinsame liegt in diesem Repo:

| Ort | Inhalt |
|---|---|
| `plugins/` | alle Carbon-Plugins |
| `maps/lobby_v3.map` | die Karte; Server und Spieler laden sie selbst von GitHub |
| `server-data/` | Lage der Arenen und Plots, Locker und Kisten |
| `bases/` | 9 gespeicherte Bases |
| `tools/setup-lobby.ps1` | kopiert alles an die richtige Stelle |
| `StartServer.lobby.example.bat` | Startskript für diese Lobby |

## Schritte

1. Server stoppen, falls er läuft (`rcon.ps1 server.save`, dann `rcon.ps1 quit`).
2. Sicherung: `carbon\data`, `StartServer.bat` und den Ordner `server\<identity>` kopieren.
3. Server mit SteamCMD (`-beta public`) und Carbon (`production_build`) aktualisieren, siehe README, Setup.
   Mit altem Stand kommt beim Join `Wrong Connection Protocol`.
4. `git pull`, dann im Repo:
   ```powershell
   powershell -ExecutionPolicy Bypass -File tools/setup-lobby.ps1 -Server C:\RustServer\Main -SteamId <SteamID64 des anderen Spielers>
   ```
   Das überschreibt gleichnamige Plugins sowie `MapForge_Plots.json` und `LobbyWorld_Arenas.json`.
   `StartServer.bat`, gespeicherte Bases und eine vorhandene `Loadout.json` bleiben, wie sie sind.
5. **Wichtig, weil es hier schon eine `StartServer.bat` gibt:** Sie wird nicht geändert. Setze darin selbst
   ```
   +server.levelurl "https://raw.githubusercontent.com/KeksAbi/Rust-Plugin/main/maps/lobby_v3.map" ^
   ```
   und entferne `+server.seed` und `+server.worldsize`. Den Rest mit `StartServer.lobby.example.bat` vergleichen.
   Das RCON-Passwort bleibt; es gehört nie ins Repo.
6. `StartServer.bat` starten und auf `Server startup complete` in `serverlog.txt` warten.
7. Einmal die Lobby bauen und prüfen (`rcon.ps1` liegt im Serverordner):
   ```powershell
   powershell -ExecutionPolicy Bypass -File C:\RustServer\Main\rcon.ps1 lobbyworld.build
   ```
   Danach genauso `forge.verify`, `lobbyworld.check` und `lobby.check`.
8. Den Besitzer dieses PCs zum Admin machen, falls er es noch nicht ist: `ownerid <SteamID64> "name"`, dann `server.writecfg`.

## Zugang für den anderen Spieler

- Der Server hört auf UDP 28015. Möglich sind eine Portfreigabe, Tailscale oder ein playit.gg-Tunnel (UDP auf `127.0.0.1:28015`).
  Konto und Tunnel legt der Besitzer dieses PCs selbst an.
- Mit playit: `tools/GoPublic.ps1 -Address <adresse:port>`, zum Schließen `-Off`. Nach jedem Neustart des Servers erneut
  ausführen. Das Skript erwartet den Server in `C:\RustServer\Main`, sonst `-Root` angeben. Ein Kartentunnel ist nicht nötig.
- **Den anderen Spieler nicht zum Admin machen, wenn er über playit kommt.** Das Plugin lehnt Admins aus dem Tunnel ab.
  Ausnahme: seine SteamID64 in `carbon/data/AdminChatCommands_TunnelFriends.json` eintragen (`[7656...]`) und
  `AdminChatCommands` neu laden.
- RCON-Port 28016 niemals nach außen öffnen.
- Mit dem öffentlichen Kartenlink kommt jeder rein, der die Adresse kennt. `public.map off` ändert das nicht.

## Fertig, wenn

- `lobby.check` keine Probleme meldet,
- der Besitzer mit `client.connect 127.0.0.1:28015` in der Lobby steht,
- der andere Spieler über die Adresse joint und `/base get all` die 9 Bases holt.

## Noch nicht ausprobiert

- Dieser ganze Ablauf auf einem zweiten PC. Das Setup-Skript lief nur in einem Testordner.
- `/base get all` im Spiel. Dateien und Server-Export sind geprüft.
- Bauen und Sealen im Raid, Computer Station im Raid und Sprengen nach dem Raid in einem echten Raid (Servertest `raid.test` besteht).

## Später abgleichen

- Hierher: `git pull`, dann Schritt 4. Plugins laden sich im laufenden Betrieb neu. `Lobby` wirft dabei alle in die Lobby,
  `RaidSim` löscht offene Raid-Räume: also nur, wenn niemand spielt.
- Neue Bases zu GitHub: im Spiel `/base share Name` oder per RCON `base.shareall`, dann `tools/sync-bases.ps1`. Das Repo ist öffentlich.
- Steam-IDs, IP-Adressen, Tunneladressen und Passwörter nicht committen.
