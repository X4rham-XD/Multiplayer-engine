# Prepares (and with -Publish, publishes) an update that every installed Multi Engine app picks up on its next start.
#
# The GitHub release shows only:
#   MultiEngine-Installer-v<ver>.exe  the app; older apps offer "Update now" and replace themselves with it
#   catalog.json                      every game's co-op version, package link and SHA-256
# The co-op packages (<game-id>-<modVersion>.zip) go to the repo's "packages" branch instead, so they are not listed
# on Releases; catalog.json links to them and apps show "Update available" on cards whose version went up.
#
# Steps: bump <Version> in src/MultiEngine.Installer/MultiEngine.Installer.csproj (always, so the exe name changes)
# and/or ModVersion in Core/Catalog.cs, put the package zips in src/MultiEngine.Installer/packages
# (scripts/pack-dreadout.ps1 makes dreadout-demo.zip), then:
#   powershell -File scripts/release.ps1            # builds everything into dist/release, publishes nothing
#   powershell -File scripts/release.ps1 -Publish   # pushes the zips to the packages branch, creates release v<ver> with gh
param([switch]$Publish, [string]$Notes = "")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$repo = "X4rham-XD/Multiplayer-engine"
$proj = "$root\src\MultiEngine.Installer\MultiEngine.Installer.csproj"
$ver = ([xml](Get-Content $proj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$out = "$root\dist\release"
$zips = "$root\dist\packages"

dotnet build $proj -c Release | Out-Host
if ($LASTEXITCODE -ne 0) { throw "installer build failed" }
$exe = Get-ChildItem "$root\src\MultiEngine.Installer\bin\Release" -Recurse -Filter MultiEngine.exe | Select-Object -First 1

foreach ($d in $out, $zips) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
New-Item -ItemType Directory -Force $out | Out-Null
$p = Start-Process $exe.FullName -ArgumentList "--write-catalog", "`"$zips`"", "`"$root\src\MultiEngine.Installer\packages`"" -Wait -PassThru
if ($p.ExitCode -ne 0 -or -not (Test-Path "$zips\catalog.json")) { throw "writing catalog.json failed" }
Move-Item "$zips\catalog.json" "$out\catalog.json"
Copy-Item $exe.FullName "$out\MultiEngine-Installer-v$ver.exe"
Write-Host "Release assets:"; Get-ChildItem $out | Format-Table Name, Length | Out-Host
Write-Host "Packages branch:"; Get-ChildItem $zips | Format-Table Name, Length | Out-Host

if (-not $Publish) { Write-Host "Ready. Run again with -Publish to push the packages and create release v$ver on $repo."; return }

# 1. packages branch: holds only the current zips (older ones stay in its history)
$remote = "https://github.com/$repo.git"
$wt = "$root\dist\packages-branch"
if (Test-Path $wt) { Remove-Item $wt -Recurse -Force }
if (git ls-remote --heads $remote packages) { git clone --quiet --depth 1 --branch packages $remote $wt }
else { git init --quiet $wt; git -C $wt checkout --quiet -b packages; git -C $wt remote add origin $remote }
Get-ChildItem $wt -Filter *.zip | Remove-Item
Copy-Item "$zips\*.zip" $wt
Set-Content "$wt\README.md" "Co-op packages for the Multi Engine app. The app downloads these itself (see catalog.json in the latest release); you don't need to."
git -C $wt add -A
git -C $wt -c user.name="$(git -C $root config user.name)" -c user.email="$(git -C $root config user.email)" commit --quiet -m "Packages for Multi Engine $ver"
git -C $wt push --quiet origin packages
if ($LASTEXITCODE -ne 0) { throw "pushing the packages branch failed" }

# 2. the release: installer + catalog.json only
if (-not $Notes) { $Notes = "Multi Engine $ver. Open Multi Engine and it updates itself and your co-op packages." }
$commit = (git -C $root rev-parse HEAD).Trim()
gh release create "v$ver" (Get-ChildItem $out).FullName --repo $repo --target $commit --title "Multi Engine $ver" --notes $Notes --latest
if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }
Write-Host "Published v$ver"
