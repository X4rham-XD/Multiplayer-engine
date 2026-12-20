using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MultiEngine.Installer.Core
{
    /// <summary>A game Multi Engine has a finished co-op package for.</summary>
    public sealed class SupportedGame
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public uint SteamAppId { get; set; }
        /// <summary>The game's launcher exe, used to recognise the install folder whatever store it came from.</summary>
        public string ExeName { get; set; }
        public string ModVersion { get; set; }
        /// <summary>Logical name of the embedded zip (BepInEx loader + plugin) to unpack into the game folder.</summary>
        public string PackageResource { get; set; }
        public string Loader { get; set; }
        public string Controls { get; set; }
        public string FirstLaunchNote { get; set; }
        /// <summary>Set when the package comes from a GitHub release instead of the copy built into this app.</summary>
        public string PackageUrl { get; set; }
        /// <summary>SHA-256 of the downloaded package (hex), checked before installing.</summary>
        public string PackageSha256 { get; set; }

        public string ProcessName => Path.GetFileNameWithoutExtension(ExeName);
    }

    public static class Catalog
    {
        /// <summary>The games this app knows: the built-in list, plus newer or extra entries from the latest release's catalog.json.</summary>
        public static SupportedGame[] Games => _games ?? BuiltIn; // BuiltIn is declared below, so no initializer here
        static SupportedGame[] _games;

        /// <summary>Takes a release catalog: an entry with a newer mod version replaces ours, an unknown game is added.</summary>
        public static int ApplyRemote(IEnumerable<SupportedGame> remote)
        {
            var list = BuiltIn.ToList();
            int changed = 0;
            foreach (var r in remote)
            {
                if (string.IsNullOrEmpty(r?.Id) || string.IsNullOrEmpty(r.ExeName) || string.IsNullOrEmpty(r.PackageUrl)) continue;
                int i = list.FindIndex(g => g.Id == r.Id);
                if (i < 0) { list.Add(r); changed++; }
                else if (PackageInstaller.CompareVersions(r.ModVersion, list[i].ModVersion) > 0) { list[i] = r; changed++; }
            }
            _games = list.ToArray();
            return changed;
        }

        // Only games that were checked for anti-cheat and actually tested in co-op go here.
        public static readonly SupportedGame[] BuiltIn =
        {
            new SupportedGame
            {
                Id = "the-gassal-demo",
                Name = "The Gassal Demo",
                SteamAppId = 3789030,
                ExeName = "The Gassal.exe",
                ModVersion = "0.4.1",
                PackageResource = "packages/the-gassal-demo.zip",
                Loader = "BepInEx 6 (IL2CPP)",
                Controls = "F8 host  ·  F7 invite  ·  F9 join  ·  F10 leave",
                FirstLaunchNote = "The first launch after installing takes a few minutes while BepInEx prepares the game. That only happens once.",
            },
            new SupportedGame
            {
                Id = "dreadout-demo",
                Name = "DreadOut Demo",
                SteamAppId = 299130,
                ExeName = "DreadOutDemo.exe",
                ModVersion = "0.2.0",
                PackageResource = "packages/dreadout-demo.zip",
                Loader = "BepInEx 5 (32-bit Mono)",
                Controls = "F8 host  ·  F7 invite  ·  F9 join  ·  F10 leave",
                FirstLaunchNote = "Start the game from Steam so the invite overlay works. The host presses F8, then F7 to invite friends; accepting the invite joins.",
            },
        };

        public static SupportedGame Match(string installDir, uint steamAppId, string displayName)
        {
            if (steamAppId != 0)
            {
                var byId = Games.FirstOrDefault(g => g.SteamAppId == steamAppId);
                if (byId != null) return byId;
            }
            if (string.IsNullOrEmpty(installDir)) return null;
            // Same files whatever store the copy came from (Steam, Epic, demo build, a copied folder).
            foreach (var g in Games)
            {
                try { if (File.Exists(Path.Combine(installDir, g.ExeName))) return g; }
                catch (Exception) { }
            }
            return null;
        }
    }
}
