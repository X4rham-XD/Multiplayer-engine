# Multi Engine co-op installer

`MultiEngine.exe` is a one-file Windows app (needs only .NET Framework 4.8, which Windows 10 and 11 already have).

- Finds installed games by itself: every Steam library (from the registry, `libraryfolders.vdf`, and `Steam` / `SteamLibrary` folders on each drive), Epic Games Launcher installs, and any folder added with **Add game folder**. Demo builds count as their own games.
- Shows each game with its Steam header image (from Steam's own cache, else the Steam store CDN; Epic and added games get their icon).
- Games with a finished co-op package get **Install co-op**. One click unpacks the loader (BepInEx) and the Multi Engine mod into the game folder.
- Writes `MultiEngine.install.txt` in the game folder listing every file it put there, so **Update** removes files the new version dropped and **Remove co-op** puts the folder back the way it was (replaced files are kept in `MultiEngine.backup`).
- Refuses to install while the game is running, warns if another mod loader is there, and offers to restart as administrator when a game sits in a protected folder such as `C:\Program Files (x86)\Steam`.
- `MultiEngine.exe --scan report.txt` writes what it detected to a text file, for troubleshooting.

## Adding a game

1. Put the game's tested drop-in zip (loader + plugin, one top folder) in `packages/`.
2. Add an entry to `Core/Catalog.cs` (Steam AppId, exe name, mod version, package name) and an `EmbeddedResource` line in the `.csproj`.
3. Only add games without anti-cheat whose co-op has been tested.

## Build

```
dotnet build -c Release            # -> bin/Release/net48/MultiEngine.exe
dotnet test ../../tests/Installer.Tests
```

Builds on Windows or Linux (.NET 8 SDK). The current package is the v0.4.0 The Gassal Demo drop-in.
