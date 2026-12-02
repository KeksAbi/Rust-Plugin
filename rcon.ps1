# Sends one console command to the local Rust server over WebRCON.
# Usage: powershell -File rcon.ps1 "server.save"
param([Parameter(Mandatory = $true)][string]$Command)

$bat = Join-Path $PSScriptRoot 'StartServer.bat'
$match = Select-String -Path $bat -Pattern '\+rcon\.password "([^"]+)"'
if (-not $match) { throw "rcon.password not found in $bat" }
$password = $match.Matches[0].Groups[1].Value

$ws = New-Object System.Net.WebSockets.ClientWebSocket
$ct = [Threading.CancellationToken]::None
$ws.ConnectAsync([Uri]"ws://127.0.0.1:28016/$password", $ct).Wait(5000) | Out-Null
if ($ws.State -ne 'Open') { throw "RCON connection failed (server not running?)" }

$payload = @{ Identifier = 1001; Message = $Command; Name = 'WebRcon' } | ConvertTo-Json -Compress
$bytes = [Text.Encoding]::UTF8.GetBytes($payload)
$ws.SendAsync([ArraySegment[byte]]$bytes, 'Text', $true, $ct).Wait()

# read until the reply to our identifier arrives (other messages are server log lines)
$buffer = New-Object byte[] 65536
$deadline = (Get-Date).AddSeconds(30)
while ((Get-Date) -lt $deadline) {
    $sb = New-Object Text.StringBuilder
    do {
        $task = $ws.ReceiveAsync([ArraySegment[byte]]$buffer, $ct)
        if (-not $task.Wait(30000)) { break }
        $sb.Append([Text.Encoding]::UTF8.GetString($buffer, 0, $task.Result.Count)) | Out-Null
    } while (-not $task.Result.EndOfMessage)
    $msg = $sb.ToString() | ConvertFrom-Json
    if ($msg.Identifier -eq 1001) { $msg.Message; break }
}
try { if ($ws.State -eq 'Open') { $ws.CloseAsync('NormalClosure', '', $ct).Wait(2000) | Out-Null } } catch { }
