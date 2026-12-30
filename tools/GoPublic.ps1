# Opens the running main server for friends, or closes it again. No restart, no open port in the router.
# Game: playit.gg UDP tunnel to 127.0.0.1:28015. Map: Cloudflare quick tunnel to MapHost.ps1; Rust downloads it while joining.
# Usage: powershell -ExecutionPolicy Bypass -File GoPublic.ps1 [-Address <playit address:port, only once>] [-Off] [-Start]
param(
    [string]$Address,
    [switch]$Off,
    [switch]$Start,      # start the server first when it is not running, and wait for it
    [string]$Root = "C:\RustServer",
    [string]$Map = "lobby_v3.map",
    [int]$Port = 8099
)
$playit = "$env:ProgramFiles\playit_gg\bin\playit.exe"
$cloudflared = @("$Root\cloudflared\cloudflared.exe", "${env:ProgramFiles(x86)}\cloudflared\cloudflared.exe", "$env:ProgramFiles\cloudflared\cloudflared.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
$saved = "$Root\Main\public_address.txt"
function Send-Rcon($command) { & powershell -NoProfile -ExecutionPolicy Bypass -File "$Root\Main\rcon.ps1" $command }

if ($Off) {
    Send-Rcon "public.map off"
    # only what this script started
    Get-CimInstance Win32_Process -Filter "Name='cloudflared.exe' OR Name='powershell.exe'" |
        Where-Object { $_.CommandLine -match "MapHost\.ps1.+-Port $Port" -or $_.CommandLine -match "tunnel .*127\.0\.0\.1:$Port" } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    if (Test-Path $playit) { & $playit stop }
    Write-Host "Private again. Whoever is on the server loses the connection." -ForegroundColor Green
    exit 0
}

if ($Start -and -not (Get-Process RustDedicated -ErrorAction SilentlyContinue)) {
    $began = Get-Date
    Start-Process "$Root\Main\StartServer.bat" -WorkingDirectory "$Root\Main" -WindowStyle Minimized
    Write-Host "Starting the server, this takes a few minutes ..."
    $log = "$Root\Main\serverlog.txt"
    do {
        Start-Sleep 3
        $up = (Get-Item $log -ErrorAction SilentlyContinue).LastWriteTime -gt $began -and (Select-String $log -Pattern 'Server startup complete' -Quiet)
        if (-not $up -and ((Get-Date) - $began).TotalSeconds -gt 15 -and -not (Get-Process RustDedicated -ErrorAction SilentlyContinue)) { Write-Host "The server stopped while starting: see $log" -ForegroundColor Red; exit 1 }
    } until ($up -or ((Get-Date) - $began).TotalMinutes -gt 15)
    if (-not $up) { Write-Host "The server is not up after 15 minutes: see $log" -ForegroundColor Red; exit 1 }
}

$missing = @()
if (-not (Get-Process RustDedicated -ErrorAction SilentlyContinue)) { $missing += "The server is not running: start $Root\Main\StartServer.bat" }
# a server that got its map from the internet (StartServer.lobby.example.bat) needs no map tunnel
$online = [bool](Select-String -Path "$Root\Main\StartServer.bat" -Pattern 'server\.levelurl "https://' -Quiet)
# the same map in the repository: players download it from there. Only another map needs the tunnel
$github = "https://raw.githubusercontent.com/KeksAbi/Rust-Plugin/main/maps/$Map"
$same = $false
try { $same = [long](Invoke-WebRequest $github -Method Head -UseBasicParsing -TimeoutSec 15 -Headers @{'Accept-Encoding' = 'identity'}).Headers['Content-Length'] -eq (Get-Item "$Root\maps_public\$Map" -ErrorAction Stop).Length } catch {}
if (-not $online -and -not $same -and -not $cloudflared) { $missing += "cloudflared.exe is missing in $Root\cloudflared (github.com/cloudflare/cloudflared, no account needed)" }
if (-not (Test-Path $playit)) { $missing += "playit is not installed (playit.gg)" }
if ($Address -and $Address -notmatch '^[\w\.\-]+:\d+$') { $missing += "The address must look like name.ply.gg:12345" }
elseif ($Address) { Set-Content $saved $Address }
elseif (Test-Path $saved) { $Address = (Get-Content $saved -TotalCount 1).Trim() }
else { $missing += "No playit address yet. Once: run 'playit setup', open its link, create a UDP tunnel to 127.0.0.1:28015, then GoPublic.ps1 -Address <address:port>" }
if ($missing) { $missing | ForEach-Object { Write-Host "- $_" -ForegroundColor Yellow }; exit 1 }

& $playit start
Start-Sleep 2
if ((Get-Service playitd -ErrorAction SilentlyContinue).Status -ne 'Running') { Write-Host "The playit service did not start. Run this once in a PowerShell as administrator." -ForegroundColor Yellow; exit 1 }

if (-not $online) {
if ($same) { $url = $github } else {
Write-Host "Opening the map download (up to 90 s) ..."
$url = & "$PSScriptRoot\PublicMapUrl.ps1" -Map $Map -Port $Port -Dir "$Root\maps_public" -Cloudflared $cloudflared
}
if ($url -notlike "https://*") { Write-Host "The map download is not reachable from outside, the server stays private." -ForegroundColor Red; exit 1 }
}

# everybody comes through the tunnel, for the server that can be one single address (default limit 5)
Send-Rcon "server.maxconnectionsperip 50" | Out-Null
if (-not $online) {
$answer = Send-Rcon "public.map $url"
if ("$answer" -notlike "*$url*") { Write-Host "The server did not take the link: $answer" -ForegroundColor Red; exit 1 }
}
# Rust cannot do IPv6 ("Oops - no IPV6 support yet"), and the name leads some players there: give them the IPv4 number
$name, $udp = $Address -split ':'
$ip = try { [Net.Dns]::GetHostAddresses($name) | Where-Object AddressFamily -eq 'InterNetwork' | Select-Object -First 1 } catch {}
if ($ip) { $Address = "${ip}:$udp" }
$join = "client.connect $Address"
Set-Clipboard $join
Write-Host "The server is open. Friends press F1 and enter (already in your clipboard):" -ForegroundColor Green
Write-Host "  $join"
Write-Host "Close it again: GoPublic.ps1 -Off"
