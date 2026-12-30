# Makes a Rust server (with Carbon installed) the same lobby as in this repository: plugins, map and arena data. Run it again after every git pull.
# Usage: powershell -ExecutionPolicy Bypass -File tools/setup-lobby.ps1 [-Server C:\RustServer\Main] [-Map lobby_v3|lobby_v4] [-SteamId <SteamID64 of the one who gets the saved lockers and boxes>]
# Without -Map: the map that StartServer.bat starts, for a new server lobby_v3.
# Never overwrites: StartServer.bat, saved bases, lockers and boxes that are there already.
param([string]$Server = 'C:\RustServer\Main', [ValidateSet('', 'lobby_v3', 'lobby_v4')][string]$Map = '', [string]$SteamId)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
if (-not (Test-Path "$Server\RustDedicated.exe")) { Write-Host "No RustDedicated.exe in $Server. Install the server first (README, Setup)." -ForegroundColor Red; exit 1 }
if (-not (Test-Path "$Server\carbon\managed")) { Write-Host "Carbon is missing in $Server (README, Setup)." -ForegroundColor Red; exit 1 }
if ($SteamId -and $SteamId -notmatch '^7656\d{13}$') { Write-Host 'The SteamID64 has 17 digits and starts with 7656.' -ForegroundColor Red; exit 1 }
New-Item -ItemType Directory -Force "$Server\carbon\plugins", "$Server\carbon\data" | Out-Null

$bat = "$Server\StartServer.bat"
$new = -not (Test-Path $bat)
$starts = if ($new) { '' } else { [regex]::Match([IO.File]::ReadAllText($bat), 'lobby_v[34](?=\.map)').Value }
if (-not $Map) { $Map = if ($starts) { $starts } else { 'lobby_v3' } }

# where the arenas and plots are on this map; the walls and signs themselves are built by lobbyworld.build
$data = if ($Map -eq 'lobby_v4') { "$repo\server-data\lobby_v4" } else { "$repo\server-data" }
Copy-Item "$data\MapForge_Plots.json", "$data\LobbyWorld_Arenas.json" "$Server\carbon\data" -Force
$loadout = "$Server\carbon\data\Loadout.json"
if ($SteamId -and -not (Test-Path $loadout)) {
    [IO.File]::WriteAllText($loadout, [IO.File]::ReadAllText("$repo\server-data\Loadout.json").Replace('"PLAYER"', "`"$SteamId`""))
}
Copy-Item "$repo\plugins\*.cs" "$Server\carbon\plugins" -Force
Copy-Item "$repo\rcon.ps1" $Server -Force
if ($new) {
    $password = [guid]::NewGuid().ToString('N')      # only for this PC, rcon.ps1 reads it from the file
    [IO.File]::WriteAllText($bat, [IO.File]::ReadAllText("$repo\StartServer.lobby.example.bat").Replace('CHANGE_ME', $password).Replace('lobby_v3.map', "$Map.map").Replace("`r`n", "`n").Replace("`n", "`r`n"))
}
elseif ($starts -ne $Map) { Write-Host "StartServer.bat was kept, but it does not start $Map.map, and the arena data is for that map: compare it with StartServer.lobby.example.bat." -ForegroundColor Yellow }
Write-Host "Done: $Server, arena data for $Map" -ForegroundColor Green
if ($new) { Write-Host 'First start: run StartServer.bat, wait for "Server startup complete", then once: powershell -ExecutionPolicy Bypass -File rcon.ps1 lobbyworld.build' }
Write-Host 'Saved bases: join and type /base get all'
