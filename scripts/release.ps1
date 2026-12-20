# Prepares (and with -Publish, publishes) a GitHub release that every installed Multi Engine app picks up on its next start.
#
# A release holds:
#   MultiEngine-Installer-v<ver>.exe  the app; older apps offer "Update now" and replace themselves with it
#   catalog.json                      every game's co-op version, package file name and SHA-256
#   <game-id>-<modVersion>.zip        the co-op packages; apps show "Update available" on cards whose version went up
#
# Steps: bump <Version> in src/MultiEngine.Installer/MultiEngine.Installer.csproj (always, so the exe name changes)
# and/or ModVersion in Core/Catalog.cs, put the package zips in src/MultiEngine.Installer/packages
# (scripts/pack-dreadout.ps1 makes dreadout-demo.zip), then:
#   powershell -File scripts/release.ps1            # builds everything into dist/release, publishes nothing
#   powershell -File scripts/release.ps1 -Publish   # also creates the GitHub release v<ver> with gh
param([switch]$Publish, [string]$Notes = "")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$repo = "X4rham-XD/Multiplayer-engine"
$proj = "$root\src\MultiEngine.Installer\MultiEngine.Installer.csproj"
$ver = ([xml](Get-Content $proj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$out = "$root\dist\release"

dotnet build $proj -c Release | Out-Host
if ($LASTEXITCODE -ne 0) { throw "installer build failed" }
$exe = Get-ChildItem "$root\src\MultiEngine.Installer\bin\Release" -Recurse -Filter MultiEngine.exe | Select-Object -First 1

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item $exe.FullName "$out\MultiEngine-Installer-v$ver.exe"
$p = Start-Process $exe.FullName -ArgumentList "--write-catalog", "`"$out`"", "`"$root\src\MultiEngine.Installer\packages`"" -Wait -PassThru
if ($p.ExitCode -ne 0 -or -not (Test-Path "$out\catalog.json")) { throw "writing catalog.json failed" }
Get-ChildItem $out | Format-Table Name, Length | Out-Host

if (-not $Publish) { Write-Host "Ready in $out. Run again with -Publish to create release v$ver on $repo."; return }
if (-not $Notes) { $Notes = "Multi Engine $ver. Open Multi Engine and it updates itself and your co-op packages." }
$commit = (git -C $root rev-parse HEAD).Trim()
gh release create "v$ver" (Get-ChildItem $out).FullName --repo $repo --target $commit --title "Multi Engine $ver" --notes $Notes --latest
if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }
Write-Host "Published v$ver"
