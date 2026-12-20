# Multi Engine

Co-op multiplayer mods for single-player horror games. It detects how a game is built, provides a ready-made networking layer, and generates the game-specific hooks you finish by hand. See [DESIGN.md](DESIGN.md) for the architecture and the legal guardrails.

Status: v0.4 prototype. Unity Mono games through BepInEx 5, Unity IL2CPP games through BepInEx 6. Steam invites with no port forwarding (IL2CPP plugin), or direct IP/LAN/VPN. Proven in a real 2-PC Steam co-op session (The Gassal Demo): doors, pickups, level, player avatars, animations, objectives and carried objects sync.

> This repository holds source only. The prebuilt drop-in bundles under `dist/` and the one-click installer binary are large and are not committed; build them from source with the steps below.

## Layout

```
src/MultiEngine.Core      engine-agnostic networking (net472 + netstandard2.0, no dependencies)
src/MultiEngine.BepInEx   Unity plugin: F8 menu, avatar + animator sync, scene object sync, adapter API
src/MultiEngine.Steam     Steam transport (SteamNetworkingSockets relay, SteamID addressing) + lobbies/invites
src/MultiEngine.IL2CPP    BepInEx 6 IL2CPP plugin: hotkeys, avatar sync, UHFPS-kit world sync (The Gassal)
tests/                    xunit tests for the core (transport under packet loss, 3-player sessions)
tools/multiengine         Python CLI: detect, scan, scaffold
tools/tests               tests for the CLI + a fake game assembly fixture
adapters/HollowNightExample  sample scaffolder output (from the fake fixture, not a real game)
```

## Prebuilt files

`dist/MultiEngine-v0.1.0/` is ready to drop into a game (built against BepInEx 5.4.23.6, .NET Framework 4.7.2). Follow its `INSTALL.txt`. On Windows, `multiengine.cmd detect "<game folder>"` runs the CLI from the repo root.

## Steam co-op (IL2CPP plugin)

Install `dist/MultiEngine-IL2CPP-v0.2.0/BepInEx` into a game that already has BepInEx 6 IL2CPP. Every player owns the game on Steam and launches it from Steam.

- **F8** host: creates a friends-only Steam lobby.
- **F7** invite: opens the Steam overlay invite list. The friend clicks Join in Steam (or accepts in chat); their game connects by itself, and Steam starts the game for them if it isn't running.
- **F9** join directly: the config `Address` can be an IP (UDP) or a host's SteamID64.
- **F10** leave.

Traffic goes over Steam Datagram Relay: peer-to-peer when possible, Valve relays otherwise, encrypted, no ports to open. If Steam isn't running, the plugin falls back to UDP. Config: `BepInEx/config/dev.multiengine.core.cfg` (`Network.Transport`, `Steam.AppId`, `Sync.FollowHostLevel`).

UHFPS-kit games (The Gassal and others built on that kit) also sync doors/drawers/levers (pose + lock), pickups, and level changes (clients follow the host). A late joiner gets the doors and pickups that already changed.

The Steam layer uses [Facepunch.Steamworks](https://github.com/Facepunch/Facepunch.Steamworks) (MIT), which bundles Valve's redistributable `steam_api64.dll`.

## 1. Detect a game

```
cd tools
python -m multiengine detect "C:\Program Files (x86)\Steam\steamapps\common\<Game>"
python -m multiengine scan                      # every game in every Steam library
python -m multiengine scan --json > games.json
```

`OK` means Unity Mono with no anti-cheat (supported now). `EXP` means Unity IL2CPP, `SOON` means Unreal or Godot, and `NO` means anti-cheat (refused).

## 2. Build the framework

Requires the .NET SDK 8+.

```
sh scripts/fetch-bepinex-refs.sh                # compile-time refs only, nothing shipped
dotnet build MultiEngine.sln -c Release
dotnet test tests/MultiEngine.Core.Tests
```

## 3. Install into a game

1. Install [BepInEx 5](https://github.com/BepInEx/BepInEx/releases) into the game folder (x64 or x86 to match the game) and launch once.
2. Copy `MultiEngine.Core.dll` and `MultiEngine.BepInEx.dll` from `src/MultiEngine.BepInEx/bin/Release/net472/` to `<Game>/BepInEx/plugins/MultiEngine/`.
3. Launch and press **F8**. One player hosts (UDP 27560, forwarded or over Tailscale/ZeroTier). Everyone else enters the host's address and joins.

With no game adapter, you get the generic one: players see each other move and animate. Nothing else syncs.

## 4. Make a game adapter

```
pip install -r tools/requirements.txt
cd tools
python -m multiengine scaffold "<Game folder>" --name "Game Name" --out ../adapters/GameName
cd ../adapters/GameName && dotnet build -c Release
```

Read `SCAFFOLD_REPORT.md`, then go through the generated `.cs` file:
- delete hooks that matched by accident (names are matched by keyword),
- fill in the `TODO`s for methods with arguments,
- confirm the player type and the enemy types.

Copy the built DLL next to the Multi Engine DLLs. Host and clients must run the same adapter version.

## Tests

```
dotnet test tests/MultiEngine.Core.Tests                  # 14 tests
cd tools/tests/fixtures/FakeHorrorGame && dotnet build -c Release -o out && cd -
python -m unittest tools/tests/test_tools.py              # 15 tests, incl. compiling a generated adapter
```
