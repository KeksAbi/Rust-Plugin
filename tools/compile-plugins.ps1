# Compile-checks every plugin in plugins/ against the real Rust server and Carbon assemblies, without a server.
#
# -Refs folder layout (see README, "Compile check"):
#   rust/RustDedicated_Data/Managed/*.dll   Rust staging server DLLs (DepotDownloader, app 258550, -branch staging)
#   carbon/carbon/managed/**/*.dll          Carbon.Windows.Minimal.zip, unpacked
#   roslyn/tasks/net472/csc.exe             Microsoft.Net.Compilers.Toolset nupkg, unpacked
param([Parameter(Mandatory = $true)][string]$Refs, [string]$Plugin = '*')

$root = Split-Path $PSScriptRoot -Parent
$csc = Join-Path $Refs 'roslyn\tasks\net472\csc.exe'
$managed = Join-Path $Refs 'rust\RustDedicated_Data\Managed'
$carbon = Join-Path $Refs 'carbon\carbon\managed'
foreach ($p in @($csc, $managed, $carbon)) { if (-not (Test-Path $p)) { Write-Error "missing: $p"; exit 2 } }

# Rust's own DLLs win; Carbon only adds what Rust does not ship (by file name)
$byName = @{}
foreach ($dll in Get-ChildItem $managed -Filter *.dll) { $byName[$dll.Name] = $dll.FullName }
foreach ($dll in Get-ChildItem $carbon -Filter *.dll -Recurse) { if (-not $byName.ContainsKey($dll.Name)) { $byName[$dll.Name] = $dll.FullName } }

$out = Join-Path ([IO.Path]::GetTempPath()) 'rust-plugin-compile'
New-Item -ItemType Directory -Force $out | Out-Null

# Carbon publicizes Assembly-CSharp at runtime, so plugins may use private members; do the same here (once)
$public = Join-Path $out 'Assembly-CSharp.dll'
if (-not (Test-Path $public) -or (Get-Item $public).LastWriteTime -lt (Get-Item $byName['Assembly-CSharp.dll']).LastWriteTime) {
    Add-Type -Path $byName['Mono.Cecil.dll']
    $resolver = New-Object Mono.Cecil.DefaultAssemblyResolver
    $resolver.AddSearchDirectory($managed)
    $params = New-Object Mono.Cecil.ReaderParameters
    $params.AssemblyResolver = $resolver
    $asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($byName['Assembly-CSharp.dll'], $params)
    foreach ($type in $asm.MainModule.GetTypes()) {
        if ($type.IsNested) { $type.IsNestedPublic = $true } else { $type.IsPublic = $true }
        foreach ($m in $type.Methods) { $m.IsPublic = $true }
        # events keep their private backing fields, or field and event names clash
        $eventNames = @{}; foreach ($e in $type.Events) { $eventNames[$e.Name] = $true }
        foreach ($f in $type.Fields) { if (-not $eventNames.ContainsKey($f.Name)) { $f.IsPublic = $true } }
    }
    $asm.Write($public)
    $asm.Dispose()
}
$byName['Assembly-CSharp.dll'] = $public
$rsp = Join-Path $out 'refs.rsp'
($byName.Values | Where-Object { $_ -notmatch 'Carbon\.Test|CompilerPolyfills|\\x64\\|\\x86\\|Interop' } | ForEach-Object { "/r:`"$_`"" }) | Set-Content $rsp

# a plugin with "// Requires: X" uses the types of plugins/X.cs, so that file is compiled along with it
function Get-Sources([string]$path) {
    $path
    foreach ($m in Select-String -Path $path -Pattern '^// Requires: (\w+)') { Get-Sources (Join-Path (Split-Path $path) ($m.Matches[0].Groups[1].Value + '.cs')) }
}

$failed = 0
foreach ($file in Get-ChildItem (Join-Path $root 'plugins') -Filter "$Plugin.cs") {
    Write-Host "== $($file.Name)"
    & $csc /nologo /noconfig /nostdlib /target:library /langversion:latest /nowarn:CS1701,CS1702,CS0618 `
        "/out:$out\$($file.BaseName).dll" "@$rsp" (Get-Sources $file.FullName | Select-Object -Unique)
    if ($LASTEXITCODE -ne 0) { $failed++ } else { Write-Host "   ok" }
}
exit $failed
