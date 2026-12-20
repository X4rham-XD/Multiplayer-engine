using System;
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

        public string ProcessName => Path.GetFileNameWithoutExtension(ExeName);
    }

    public static class Catalog
    {
        // Only games that were checked for anti-cheat and actually tested in co-op go here.
        public static readonly SupportedGame[] Games =
        {
            new SupportedGame
            {
                Id = "the-gassal-demo",
                Name = "The Gassal Demo",
                SteamAppId = 3789030,
                ExeName = "The Gassal.exe",
                ModVersion = "0.4.0",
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
                ModVersion = "0.1.0",
                PackageResource = "packages/dreadout-demo.zip",
                Loader = "BepInEx 5 (32-bit Mono)",
                Controls = "F8 host  ·  F9 join (IP)  ·  F10 leave",
                FirstLaunchNote = "Joining is by IP for now: the host forwards UDP port 27560, or both players use a VPN such as Tailscale or Radmin VPN.",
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
