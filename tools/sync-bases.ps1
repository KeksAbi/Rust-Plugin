# Brings bases shared with "/base share <name>" to GitHub: copies them to bases/, commits, pulls and pushes.
# Usage: powershell -ExecutionPolicy Bypass -File tools/sync-bases.ps1 [-Servers <server folder>,...] [-NoPush]
param([string[]]$Servers = @('C:\RustServer\Main', 'C:\RustServer\server'), [switch]$NoPush)
$repo = Split-Path $PSScriptRoot
$target = Join-Path $repo 'bases'
New-Item -ItemType Directory -Force $target | Out-Null
# oldest first: when two servers shared the same name, the newest file wins
$files = $Servers | ForEach-Object { Join-Path $_ 'carbon\data\BaseManager_Shared' } | Where-Object { Test-Path $_ } |
    ForEach-Object { Get-ChildItem $_ -Filter *.json } | Sort-Object LastWriteTime
foreach ($f in $files) {
    $to = Join-Path $target $f.Name
    # a file from before the last pull must not undo a newer version from somebody else
    $known = git -C $repo log -1 --format=%ct -- "bases/$($f.Name)"
    if ($known -and [DateTimeOffset]::new($f.LastWriteTimeUtc).ToUnixTimeSeconds() -le [long]$known) { continue }
    Copy-Item $f.FullName $to -Force
    Write-Host "shared: $($f.BaseName)"
}
git -C $repo add -- bases
git -C $repo diff --cached --quiet -- bases
if ($LASTEXITCODE -ne 0) { git -C $repo commit -q -m 'Shared bases' -- bases } else { Write-Host 'No new shared bases.' }
if ($NoPush) { exit 0 }
git -C $repo pull --rebase --autostash
if ($LASTEXITCODE -ne 0) { Write-Host 'Pull failed: solve the conflict, then run this again.'; exit 1 }
git -C $repo push
exit $LASTEXITCODE
