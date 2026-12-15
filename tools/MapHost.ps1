# Serves the custom .map files read-only over HTTP, so players can download the map.
# Listens on 127.0.0.1 only; the playit.gg TCP tunnel makes it public.
# Usage: powershell -ExecutionPolicy Bypass -File MapHost.ps1 [-Dir <maps folder>] [-Port 8099]
param(
    [string]$Dir = (Join-Path $PSScriptRoot "..\..\RustServer\maps_public"),
    [int]$Port = 8099,
    [int]$Workers = 4
)
$root = (Resolve-Path $Dir).Path
$listener = New-Object System.Net.HttpListener
$listener.Prefixes.Add("http://127.0.0.1:$Port/")
$listener.TimeoutManager.DrainEntityBody = [TimeSpan]::FromSeconds(30)
$listener.TimeoutManager.IdleConnection = [TimeSpan]::FromSeconds(60)
$listener.Start()
Write-Host "MapHost: serving $root on http://127.0.0.1:$Port/ with $Workers workers (Ctrl+C to stop)"

# each worker blocks in GetContext on the shared listener, so a slow download does not hold up the others
$worker = {
    param($listener, $root)
    while ($listener.IsListening) {
        try { $ctx = $listener.GetContext() } catch { break }
        $res = $ctx.Response
        try {
            $name = [System.Uri]::UnescapeDataString($ctx.Request.Url.AbsolutePath.TrimStart('/'))
            # only plain *.map names from the folder itself: no subfolders, no ".."
            $ok = $ctx.Request.HttpMethod -in 'GET', 'HEAD' -and $name -match '^[\w\-\.]+\.map$' -and $name -notmatch '\.\.'
            $file = if ($ok) { Join-Path $root $name } else { $null }
            if ($file -and (Test-Path -LiteralPath $file -PathType Leaf)) {
                $res.ContentType = "application/octet-stream"
                $res.ContentLength64 = (Get-Item -LiteralPath $file).Length
                if ($ctx.Request.HttpMethod -eq 'GET') {
                    $fs = [System.IO.File]::OpenRead($file)
                    try { $fs.CopyTo($res.OutputStream) } finally { $fs.Dispose() }
                }
            } else { $res.StatusCode = 404 }
        } catch {}
        finally { try { $res.Close() } catch {} }
    }
}
$pool = [RunspaceFactory]::CreateRunspacePool(1, $Workers)
$pool.Open()
$jobs = 1..$Workers | ForEach-Object {
    $ps = [PowerShell]::Create(); $ps.RunspacePool = $pool
    [void]$ps.AddScript($worker).AddArgument($listener).AddArgument($root)
    $ps.BeginInvoke()
}
try { while ($listener.IsListening) { Start-Sleep 1 } }
finally { $listener.Stop(); $pool.Close() }
