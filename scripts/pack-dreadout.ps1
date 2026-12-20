# Builds dist/DreadOut-CoOp-v<ver>-full.zip and copies it to the installer's packages/dreadout-demo.zip.
# Contents: BepInEx 5 x86 (downloaded from the official GitHub release), a BepInEx.cfg that starts the chainloader
# late enough for Unity 4.0, and the Multi Engine plugin. No game files.
param([string]$BepInExVersion = "5.4.23.3")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$ver = ([xml](Get-Content "$root\src\MultiEngine.DreadOut\MultiEngine.DreadOut.csproj")).Project.PropertyGroup.Version
dotnet build "$root\src\MultiEngine.DreadOut" -c Release | Out-Host
if ($LASTEXITCODE -ne 0) { throw "build failed" }

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("me-dreadout-" + [Guid]::NewGuid().ToString("N"))
$stage = "$tmp\DreadOut-CoOp-v$ver"
New-Item -ItemType Directory -Force "$tmp\bep", $stage | Out-Null
Invoke-WebRequest "https://github.com/BepInEx/BepInEx/releases/download/v$BepInExVersion/BepInEx_win_x86_$BepInExVersion.zip" -OutFile "$tmp\bep.zip"
Expand-Archive "$tmp\bep.zip" "$tmp\bep"
Copy-Item "$tmp\bep\winhttp.dll", "$tmp\bep\doorstop_config.ini", "$tmp\bep\.doorstop_version" $stage
New-Item -ItemType Directory -Force "$stage\BepInEx\core", "$stage\BepInEx\config", "$stage\BepInEx\plugins\MultiEngine" | Out-Null
Copy-Item "$tmp\bep\BepInEx\core\*" "$stage\BepInEx\core\"
Copy-Item "$root\src\MultiEngine.DreadOut\BepInEx.cfg" "$stage\BepInEx\config\BepInEx.cfg"
$bin = "$root\src\MultiEngine.DreadOut\bin\Release\net35"
Copy-Item "$bin\MultiEngine.Core.dll", "$bin\MultiEngine.DreadOut.dll" "$stage\BepInEx\plugins\MultiEngine\"
Copy-Item "$root\src\MultiEngine.DreadOut\README-INSTALL.txt" $stage

New-Item -ItemType Directory -Force "$root\dist" | Out-Null
$zip = "$root\dist\DreadOut-CoOp-v$ver-full.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive "$stage" $zip
Copy-Item $zip "$root\src\MultiEngine.Installer\packages\dreadout-demo.zip" -Force
Remove-Item $tmp -Recurse -Force
Write-Host "Packed $zip"
