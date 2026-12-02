# Compiles the pure FootLevels block from plugins/FootprintTester.cs with the .NET Framework compiler and runs the checks.
$root = Split-Path $PSScriptRoot -Parent
$source = Get-Content "$root/plugins/FootprintTester.cs" -Raw
$match = [regex]::Match($source, '(?s)// <levels>[^\n]*\n(.*?)// </levels>')
if (-not $match.Success) { Write-Error "levels block not found"; exit 1 }
$out = Join-Path ([IO.Path]::GetTempPath()) "footlevels-test"
New-Item -ItemType Directory -Force $out | Out-Null
"using System.Collections.Generic;`npublic static class Host {`n$($match.Groups[1].Value)`n}" | Set-Content "$out/Levels.cs"
$cscArgs = @('/nologo', "/out:$out\test.exe", "$out\Levels.cs", "$PSScriptRoot\FootLevelsTest.cs")
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" $cscArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& "$out/test.exe"
exit $LASTEXITCODE
