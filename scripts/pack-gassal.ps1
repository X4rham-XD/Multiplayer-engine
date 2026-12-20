# Builds dist/TheGassal-CoOp-v<ver>-full.zip and copies it to the installer's packages/the-gassal-demo.zip.
# Starts from the previous full zip (-Base: BepInEx 6 IL2CPP loader, dotnet runtime, Steam libraries) and swaps in
# freshly built Multi Engine DLLs. Building needs lib/il2cpp/TheGassal (BepInEx/interop + BepInEx/core from the game).
param([Parameter(Mandatory = $true)][string]$Base, [string]$Note = "")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$ver = ([xml](Get-Content "$root\src\MultiEngine.IL2CPP\MultiEngine.IL2CPP.csproj")).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
dotnet build "$root\src\MultiEngine.IL2CPP" -c Release | Out-Host
if ($LASTEXITCODE -ne 0) { throw "build failed" }

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("me-gassal-" + [Guid]::NewGuid().ToString("N"))
Expand-Archive $Base $tmp
$top = Get-ChildItem $tmp -Directory | Select-Object -First 1
$stage = Join-Path $tmp "TheGassal-CoOp-v$ver"
if ($top.FullName -ne $stage) { Rename-Item $top.FullName $stage }
$bin = "$root\src\MultiEngine.IL2CPP\bin\Release\net6.0"
Copy-Item "$bin\MultiEngine.IL2CPP.dll", "$bin\MultiEngine.Core.dll", "$bin\MultiEngine.Steam.dll" "$stage\BepInEx\plugins\MultiEngine\" -Force
$readme = Join-Path $stage "README-INSTALL.txt"
(Get-Content $readme) -replace '^Multi Engine [0-9.]+ co-op', "Multi Engine $ver co-op" | Set-Content $readme -Encoding UTF8
if ($Note) { Add-Content $readme "$ver`: $Note" -Encoding UTF8 }

New-Item -ItemType Directory -Force "$root\dist" | Out-Null
$zip = "$root\dist\TheGassal-CoOp-v$ver-full.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive $stage $zip
Copy-Item $zip "$root\src\MultiEngine.Installer\packages\the-gassal-demo.zip" -Force
Remove-Item $tmp -Recurse -Force
Write-Host "Packed $zip"
