# Checks a feature branch against main and all other open feature branches, and signs the merge handoff (rules: AI_PLEASE_READ_THIS.md).
#
#   powershell -ExecutionPolicy Bypass -File tools/handoff.ps1 [-Refs <folder>]          only checks, changes nothing
#   ... -Sign -Author <player> -Ai <which AI> -Tests "<what ran, with the result>" -Notes "<one line>" [-Refs <folder>]
#
# -Sign writes and commits handoffs/<feature>.json. It is the signature of the AI that it READ both sides: buttons, commands, keys, hooks and saved
# data still work together. -Refs = folder of tools/compile-plugins.ps1, compiles every plugin.
# Exit code: 0 = fine and signed, 1 = there is a problem, 2 = could not check (wrong branch, no network, missing words), 3 = fine, but no valid handoff yet.
param([switch]$Sign, [string]$Author, [string]$Ai, [string]$Tests, [string]$Notes, [string]$Refs)

$ErrorActionPreference = 'Continue'      # Windows PowerShell 5.1 would stop at every line git writes to stderr
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
$script:problems = 0
function Say([string]$text, [string]$color = 'Gray') { Write-Host $text -ForegroundColor $color }
function Fail([string]$text) { $script:problems++; Say "PROBLEM  $text" Red }
function Stop-Check([string]$text) { Say "STOP     $text" Red; exit 2 }
function Invoke-Git { & git.exe -c core.quotepath=off @args 2>$null }      # '--' has to be quoted, PowerShell swallows a bare one
function Test-In([string]$old, [string]$new) { Invoke-Git merge-base --is-ancestor $old $new; $LASTEXITCODE -eq 0 }

# plugins a branch changes since main: name -> git hash, $null = removed. From git, not from the disk: line ends differ there
function Get-Changes([string]$base, [string]$head) {
    $files = [ordered]@{}
    foreach ($line in @(Invoke-Git diff --raw --no-abbrev --no-renames $base $head '--' plugins/)) {
        if ($line -match '^:\d+ \d+ \w+ (\w+) (\w)\tplugins/(\w+\.cs)$') { $files[$Matches[3]] = if ($Matches[2] -eq 'D') { $null } else { $Matches[1] } }
    }
    $files
}
function Test-Same($a, $b) {
    if ($a.Count -ne $b.Count) { return $false }
    foreach ($k in $a.Keys) { if (-not $b.Contains($k) -or $b[$k] -ne $a[$k]) { return $false } }
    $true
}
function ConvertTo-Map($object) { $map = [ordered]@{}; if ($object) { foreach ($p in $object.PSObject.Properties) { $map[$p.Name] = $p.Value } }; $map }

# the handoff inside a commit: the object if it is valid for exactly these plugins and this main, else 'outdated', or nothing
function Get-Handoff([string]$commit, [string]$name, [string]$base, $files) {
    $text = (Invoke-Git show "${commit}:handoffs/$name.json") -join "`n"
    if (-not $text) { return $null }
    try { $hand = $text | ConvertFrom-Json } catch { return 'outdated' }
    if ($hand.feature -ceq $name -and $hand.main -eq $base -and (Test-Same (ConvertTo-Map $hand.files) $files)) { $hand } else { 'outdated' }
}

# chat and console commands of the plugins in a commit: "chat command 'ver'" -> the plugins that have it, once per place
function Get-Commands([string]$commit, $only) {
    $found = @{}
    foreach ($line in @(Invoke-Git grep -E '(Command\(|AddChatCommand|AddConsoleCommand|AddCovalenceCommand)' $commit '--' plugins/)) {
        if ($line -notmatch '^[^:]+:plugins/(\w+\.cs):(.*)$') { continue }
        $file = $Matches[1]; $code = $Matches[2]
        if ($code -match '^\s*//' -or ($only -and -not $only.Contains($file))) { continue }
        foreach ($m in [regex]::Matches($code, '[\[,]\s*(Chat|Console|RCon|Protected)?Command\(\s*((?:"[^"]+"\s*,?\s*)+)|Add(Chat|Console|Covalence)Command\(\s*("[^"]+")')) {
            $kind = ($m.Groups[1].Value + $m.Groups[3].Value).ToLower()
            $kinds = if ($kind -eq 'chat') { @('chat') } elseif ($kind -eq '' -or $kind -eq 'covalence') { @('chat', 'console') } else { @('console') }
            foreach ($word in [regex]::Matches($m.Groups[2].Value + $m.Groups[4].Value, '"([^"]+)"')) {
                foreach ($k in $kinds) { $key = "$k command '" + $word.Groups[1].Value.ToLower() + "'"; $found[$key] = @($found[$key] | Where-Object { $_ }) + $file }
            }
        }
    }
    $found
}

# ---- where are we
Set-Location (Split-Path $PSScriptRoot -Parent)
if ("$(Invoke-Git version)" -notmatch '(\d+)\.(\d+)' -or [int]$Matches[1] -lt 2 -or ([int]$Matches[1] -eq 2 -and [int]$Matches[2] -lt 38)) { Stop-Check 'needs git 2.38 or newer (git merge-tree --write-tree)' }
$branch = Invoke-Git rev-parse --abbrev-ref HEAD
if ("$branch" -notmatch '^feature/([\w-][\w.-]*)$') { Stop-Check "this is branch '$branch'. One feature = one branch: git switch -c feature/<short-name> --no-track origin/main" }
$name = $Matches[1]
if ($Sign) {
    if (-not $Author) { $Author = Invoke-Git config user.name }
    foreach ($p in @(@('-Author', $Author), @('-Ai', $Ai), @('-Tests', $Tests), @('-Notes', $Notes))) { if (-not "$($p[1])".Trim()) { Stop-Check "$($p[0]) is missing, nobody signs without it" } }
    if ("$Author $Ai $Tests $Notes" -match '7656\d{13}|\b\d{1,3}(\.\d{1,3}){3}\b|\S+@\S+\.\w+') { Stop-Check 'the repository is public: no Steam IDs, IP or mail addresses in the handoff' }
}
if (Invoke-Git status --porcelain --untracked-files=no) { Stop-Check 'there are changes that are not committed' }
if (Invoke-Git status --porcelain --untracked-files=all '--' plugins) { Stop-Check 'there are new files in plugins/ that are not committed' }
Invoke-Git fetch --quiet --prune origin
if ($LASTEXITCODE -ne 0) { Stop-Check 'git fetch failed, so nobody knows whether there is something newer' }
$main = Invoke-Git rev-parse --verify --quiet origin/main
if (-not $main) { Stop-Check 'there is no origin/main' }
$head = Invoke-Git rev-parse HEAD
Say "feature $name at $($head.Substring(0, 7)), main $($main.Substring(0, 7))"

# ---- newer main, newer state of this branch
$base = @(Invoke-Git merge-base origin/main HEAD)[0]
if (-not $base) { Stop-Check 'this branch has nothing in common with origin/main' }
if ($base -ne $main) {
    $mine = Get-Changes $base HEAD; $theirs = Get-Changes $base origin/main
    $same = @($mine.Keys | Where-Object { $theirs.Contains($_) })
    Invoke-Git merge-tree --write-tree HEAD origin/main | Out-Null
    $conflict = $LASTEXITCODE -ne 0
    Fail ("main is $(@(Invoke-Git rev-list 'HEAD..origin/main').Count) commit(s) newer: git merge origin/main" + $(if ($same) { ". Changed on both sides: $($same -join ', ')" }) + $(if ($conflict) { '. git finds a CONFLICT' } else { '. git merges it by itself, read the result anyway' }))
}
$own = Invoke-Git rev-parse --verify --quiet "origin/$branch"
if ($own -and -not (Test-In $own HEAD)) { Fail "origin/$branch has commits that are missing here: git merge origin/$branch" }
$files = Get-Changes $base HEAD
Say "changes: $(if ($files.Count) { $files.Keys -join ', ' } else { 'no plugin' })"

# ---- the other open features
$with = @()
$around = @()
foreach ($ref in @(Invoke-Git for-each-ref '--format=%(refname:short)' refs/remotes/origin/feature)) {
    $other = $ref -replace '^origin/feature/', ''
    if ($other -ceq $name -or (Test-In $ref origin/main)) { continue }
    $sha = Invoke-Git rev-parse $ref
    $otherBase = @(Invoke-Git merge-base origin/main $ref)[0]
    if (-not $otherBase) { continue }
    $changes = Get-Changes $otherBase $ref
    $entry = [ordered]@{ feature = $other; commit = $sha; contains = (Test-In $sha HEAD); files = $changes }
    if ($entry.contains) { Say "ok       feature $other is merged into this one" Green; $with += $entry; continue }
    $same = @($files.Keys | Where-Object { $changes.Contains($_) -and $changes[$_] -ne $files[$_] })
    if ($same.Count -eq 0) { Say "ok       feature $other changes other plugins ($(if ($changes.Count) { $changes.Keys -join ', ' } else { 'none' }))" Green; $with += $entry; $around += , @($other, $sha, $changes); continue }
    $hand = Get-Handoff $sha $other $otherBase $changes
    Invoke-Git merge-tree --write-tree HEAD $ref | Out-Null
    $how = if ($LASTEXITCODE -ne 0) { 'git finds a CONFLICT' } else { 'git merges it by itself, read the result anyway' }
    if ($hand -and $hand -isnot [string]) { Fail "feature $other is finished and changes the same plugins: $($same -join ', '). Take it in: git merge $ref ($how)" }
    else { Say "WARNING  feature $other changes the same plugins ($($same -join ', ')) but is not signed yet. Who signs last merges; this handoff does not cover it ($how)" Yellow }
}

# ---- the same command twice
$known = Get-Commands $main $null
$all = Get-Commands $head $null
foreach ($o in $around) {
    $more = Get-Commands $o[1] $o[2]
    foreach ($c in $more.Keys) { $all[$c] = @($all[$c] | Where-Object { $_ -and -not $o[2].Contains($_) }) + $more[$c] }
}
foreach ($c in @($all.Keys | Sort-Object)) {
    if (@($all[$c]).Count -lt 2) { continue }
    $text = "$c exists more than once: $($all[$c] -join ', ')"
    if ($known.ContainsKey($c) -and @($known[$c]).Count -ge @($all[$c]).Count) { Say "WARNING  $text (in main already)" Yellow } else { Fail $text }
}

# ---- compile
$compile = 'not run'
if ($Refs) {
    $out = & (Get-Process -Id $PID).Path -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'compile-plugins.ps1') -Refs $Refs 2>&1
    if ($LASTEXITCODE -eq 0) { $compile = 'all plugins ok'; Say 'ok       every plugin compiles' Green }
    else { Fail 'it does not compile:'; $out | Where-Object { "$_" -match 'error|missing' } | Select-Object -First 20 | ForEach-Object { Say "         $_" } }
}
else { Say 'WARNING  not compiled, that needs -Refs <folder> (README, Compile check)' Yellow }

# ---- the result
if ($script:problems) { Say "NOT SIGNED: $($script:problems) problem(s). Solve them, commit, run this again." Red; exit 1 }
if (-not $Sign) {
    $hand = Get-Handoff $head $name $base $files
    if ($hand -is [string]) { Say 'OUTDATED: the plugins or main changed after the handoff was signed. Read both sides again, test, then -Sign.' Yellow; exit 3 }
    if (-not $hand) { Say 'Nothing found by machine. No handoff yet: read both sides (buttons, commands, keys, hooks, saved data), test, then -Sign.' Yellow; exit 3 }
    $gap = @(foreach ($w in $with) { if (-not @($hand.with | Where-Object { $_.feature -ceq $w.feature -and (Test-Same (ConvertTo-Map $_.files) $w.files) }).Count) { $w.feature } })
    if ($gap) { Say "OUTDATED: the handoff does not know the present state of: $($gap -join ', '). Read both sides again, test, then -Sign." Yellow; exit 3 }
    Say "VALID handoff, signed by $($hand.author) ($($hand.ai)) on $($hand.date)" Green; exit 0
}
$json = [ordered]@{ feature = $name; author = $Author; ai = $Ai; date = (Get-Date -Format 'yyyy-MM-dd'); main = $main; files = $files; with = @($with); compile = $compile; tests = $Tests; notes = $Notes } | ConvertTo-Json -Depth 6
New-Item -ItemType Directory -Force handoffs | Out-Null
[IO.File]::WriteAllText((Join-Path (Get-Location) "handoffs/$name.json"), $json.Replace("`r`n", "`n") + "`n", (New-Object Text.UTF8Encoding $false))
Invoke-Git add '--' "handoffs/$name.json"
if (Invoke-Git status --porcelain '--' handoffs) {
    Invoke-Git commit --quiet -m "Merge handoff for $name" '--' "handoffs/$name.json" | Out-Null
    if ($LASTEXITCODE -ne 0) { Stop-Check "handoffs/$name.json is written, but git could not commit it" }
}
Say "SIGNED: handoffs/$name.json is committed. Now: git push -u origin $branch" Green
exit 0
