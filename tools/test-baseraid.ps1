# Compiles tools/BaseRaid.cs (the block pasted into the plugin) with the .NET Framework compiler and runs the checks.
# Optional arg: path to write a sample plan PNG.
param([string]$Png = "")
$out = Join-Path ([IO.Path]::GetTempPath()) "baseraid-test"
New-Item -ItemType Directory -Force $out | Out-Null
$block = Get-Content "$PSScriptRoot/BaseRaid.cs" -Raw
"using System;`nusing System.Collections.Generic;`npublic static class Host {`n$block`n}" | Set-Content "$out/Raid.cs" -Encoding UTF8
$cscArgs = @('/nologo', "/out:$out\test.exe", "$out\Raid.cs", "$PSScriptRoot\BaseRaidTest.cs")
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" $cscArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if ($Png) { & "$out/test.exe" $Png } else { & "$out/test.exe" }
exit $LASTEXITCODE
