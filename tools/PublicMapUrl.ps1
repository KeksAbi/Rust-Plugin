# Starts MapHost.ps1 and a free Cloudflare quick tunnel to it, then prints the public levelurl for the start bat.
# Falls back to the local file:/// URL if the tunnel does not come up, so the server always boots.
# Usage in a bat: for /f "usebackq delims=" %%u in (`powershell -ExecutionPolicy Bypass -File PublicMapUrl.ps1`) do set LEVELURL=%%u
param(
    [string]$Map = "lobby_v3.map",
    [int]$Port = 8099,
    [string]$Dir = (Join-Path $PSScriptRoot "..\..\RustServer\maps_public"),
    [string]$Cloudflared = "${env:ProgramFiles(x86)}\cloudflared\cloudflared.exe"
)
$ErrorActionPreference = "SilentlyContinue"
$mapsDir = (Resolve-Path $Dir).Path
$fallback = "file:///" + (Join-Path $mapsDir $Map).Replace('\', '/')
$log = Join-Path $env:TEMP "rust_maptunnel.log"

# detached starts (Win32_Process.Create): children must not inherit the bat's for /f pipe, or the bat waits forever
function Start-Detached($cmd) { [void](Invoke-CimMethod Win32_Process -MethodName Create -Arguments @{ CommandLine = $cmd }) }

if (-not (Get-NetTCPConnection -LocalPort $Port -State Listen)) {
    Start-Detached "powershell -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$PSScriptRoot\MapHost.ps1`" -Dir `"$mapsDir`" -Port $Port"
}
if (-not (Get-Process cloudflared)) {
    Remove-Item $log
    Start-Detached "`"$Cloudflared`" tunnel --no-autoupdate --url http://127.0.0.1:$Port --logfile `"$log`""
}

# wait for the tunnel address, then until the map is really reachable through it
$url = $null
for ($i = 0; $i -lt 90; $i++) {
    if (-not $url) {
        $url = Select-String -Path $log -Pattern 'https://[a-z0-9-]+\.trycloudflare\.com' -AllMatches |
            ForEach-Object { $_.Matches.Value } | Select-Object -Last 1
    }
    if ($url) {
        try {
            $r = Invoke-WebRequest "$url/$Map" -Method Head -UseBasicParsing -TimeoutSec 5
            if ($r.StatusCode -eq 200) { Write-Output "$url/$Map"; exit 0 }
        } catch {}
    }
    Start-Sleep 1
}
Write-Output $fallback
