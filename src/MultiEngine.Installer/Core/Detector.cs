using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace MultiEngine.Installer.Core
{
    public enum GameSource { Steam, Epic, Folder }

    public sealed class InstalledGame
    {
        public string Name { get; set; }
        public string InstallDir { get; set; }
        public GameSource Source { get; set; }
        public uint SteamAppId { get; set; }
        public string SteamRoot { get; set; }
        public string EpicAppName { get; set; }
        /// <summary>For <see cref="GameSource.Folder"/>: the folder entry the person added (may be the parent of InstallDir).</summary>
        public string AddedFolder { get; set; }
        public SupportedGame Supported { get; set; }
        public bool IsDemo => Name != null && Name.IndexOf("demo", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public sealed class DetectorOptions
    {
        /// <summary>Steam install folders to look in (registry + common paths are added by <see cref="Defaults"/>).</summary>
        public List<string> SteamRoots { get; } = new List<string>();
        public List<string> EpicManifestDirs { get; } = new List<string>();
        /// <summary>Folders the person added by hand.</summary>
        public List<string> ManualFolders { get; } = new List<string>();

        public static DetectorOptions Defaults(IEnumerable<string> manualFolders)
        {
            var o = new DetectorOptions();
            foreach (var p in SteamRegistryPaths()) o.SteamRoots.Add(p);

            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(pf86)) o.SteamRoots.Add(Path.Combine(pf86, "Steam"));
            if (!string.IsNullOrEmpty(pf)) o.SteamRoots.Add(Path.Combine(pf, "Steam"));

            // Libraries people make by hand on other drives (D:\Steam, D:\SteamLibrary, ...).
            foreach (var drive in FixedDrives())
            {
                foreach (var name in new[] { "Steam", "SteamLibrary", @"Games\Steam", @"Games\SteamLibrary", @"Program Files (x86)\Steam", @"Program Files\Steam" })
                    o.SteamRoots.Add(Path.Combine(drive, name));
            }

            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrEmpty(programData))
                o.EpicManifestDirs.Add(Path.Combine(programData, @"Epic\EpicGamesLauncher\Data\Manifests"));

            if (manualFolders != null) o.ManualFolders.AddRange(manualFolders);
            return o;
        }

        private static IEnumerable<string> FixedDrives()
        {
            DriveInfo[] drives;
            try { drives = DriveInfo.GetDrives(); } catch (Exception) { yield break; }
            foreach (var d in drives)
            {
                bool ok;
                try { ok = d.DriveType == DriveType.Fixed && d.IsReady; } catch (Exception) { ok = false; }
                if (ok) yield return d.RootDirectory.FullName;
            }
        }

        private static IEnumerable<string> SteamRegistryPaths()
        {
            var found = new List<string>();
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return found;
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                    if (k?.GetValue("SteamPath") is string s) found.Add(s.Replace('/', '\\'));
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
                    if (k?.GetValue("InstallPath") is string s) found.Add(s);
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                    if (k?.GetValue("InstallPath") is string s) found.Add(s);
            }
            catch (Exception) { }
            return found;
        }
    }

    public static class Detector
    {
        // Steamworks redistributables, Proton/runtime tools and similar entries that are not games.
        private static readonly uint[] SteamToolIds = { 228980, 1070560, 1391110, 1628350, 250820, 1493710, 961940, 1887720, 2180100 };

        public static List<InstalledGame> Detect(DetectorOptions options)
        {
            var results = new List<InstalledGame>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(InstalledGame g)
            {
                string key = Normalize(g.InstallDir);
                if (key == null || !seen.Add(key)) return;
                results.Add(g);
            }

            foreach (var g in DetectSteam(options.SteamRoots)) Add(g);
            foreach (var g in DetectEpic(options.EpicManifestDirs)) Add(g);
            foreach (var g in DetectManual(options.ManualFolders)) Add(g);

            return results
                .OrderBy(g => g.Supported == null ? 1 : 0)
                .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static IEnumerable<InstalledGame> DetectSteam(IEnumerable<string> steamRoots)
        {
            var libraries = new List<(string lib, string root)>();
            var seenLibs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string firstRealRoot = null;

            foreach (var root in steamRoots.Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                string steamapps = Path.Combine(root, "steamapps");
                if (!Directory.Exists(steamapps)) continue;
                bool isClient = File.Exists(Path.Combine(root, "steam.exe")) || Directory.Exists(Path.Combine(root, "appcache"));
                if (isClient && firstRealRoot == null) firstRealRoot = root;

                if (seenLibs.Add(Normalize(root))) libraries.Add((root, isClient ? root : null));
                foreach (var lib in LibraryFolders(Path.Combine(steamapps, "libraryfolders.vdf")))
                    if (seenLibs.Add(Normalize(lib))) libraries.Add((lib, isClient ? root : null));
            }

            foreach (var (lib, root) in libraries)
            {
                string steamapps = Path.Combine(lib, "steamapps");
                string common = Path.Combine(steamapps, "common");
                var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                string[] manifests;
                try { manifests = Directory.GetFiles(steamapps, "appmanifest_*.acf"); } catch (Exception) { manifests = new string[0]; }

                foreach (var acf in manifests)
                {
                    VdfNode state;
                    try { state = Vdf.Parse(File.ReadAllText(acf)).Child("AppState"); } catch (Exception) { continue; }
                    if (state == null) continue;

                    uint.TryParse(state.Get("appid"), out uint appId);
                    string installDir = state.Get("installdir");
                    string name = state.Get("name") ?? installDir;
                    if (string.IsNullOrEmpty(installDir) || SteamToolIds.Contains(appId) || IsTool(name)) continue;

                    string dir = Path.Combine(common, installDir);
                    if (!Directory.Exists(dir)) continue;
                    claimed.Add(installDir);

                    yield return new InstalledGame
                    {
                        Name = name,
                        InstallDir = dir,
                        Source = GameSource.Steam,
                        SteamAppId = appId,
                        SteamRoot = root ?? firstRealRoot,
                        Supported = Catalog.Match(dir, appId, name),
                    };
                }

                // A supported game copied into a library without its manifest still counts.
                string[] dirs;
                try { dirs = Directory.GetDirectories(common); } catch (Exception) { dirs = new string[0]; }
                foreach (var dir in dirs)
                {
                    if (claimed.Contains(Path.GetFileName(dir))) continue;
                    var supported = Catalog.Match(dir, 0, null);
                    if (supported == null) continue;
                    yield return new InstalledGame
                    {
                        Name = supported.Name,
                        InstallDir = dir,
                        Source = GameSource.Steam,
                        SteamAppId = supported.SteamAppId,
                        SteamRoot = root ?? firstRealRoot,
                        Supported = supported,
                    };
                }
            }
        }

        public static IEnumerable<string> LibraryFolders(string vdfPath)
        {
            if (!File.Exists(vdfPath)) yield break;
            VdfNode root;
            try { root = Vdf.Parse(File.ReadAllText(vdfPath)); } catch (Exception) { yield break; }
            var folders = root.Child("libraryfolders") ?? root.Child("LibraryFolders");
            if (folders == null) yield break;

            foreach (var child in folders.Children.Values)          // current format: "0" { "path" "D:\\SteamLibrary" ... }
            {
                string p = child.Get("path");
                if (!string.IsNullOrEmpty(p)) yield return p;
            }
            foreach (var kv in folders.Values)                      // old format: "1" "D:\\SteamLibrary"
                if (uint.TryParse(kv.Key, out _) && !string.IsNullOrEmpty(kv.Value)) yield return kv.Value;
        }

        public static IEnumerable<InstalledGame> DetectEpic(IEnumerable<string> manifestDirs)
        {
            foreach (var dir in manifestDirs)
            {
                string[] items;
                try { items = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.item") : new string[0]; } catch (Exception) { continue; }
                foreach (var item in items)
                {
                    string json;
                    try { json = File.ReadAllText(item); } catch (Exception) { continue; }
                    string name = JsonString(json, "DisplayName");
                    string location = JsonString(json, "InstallLocation");
                    string appName = JsonString(json, "AppName");
                    if (string.IsNullOrEmpty(location) || !Directory.Exists(location)) continue;

                    yield return new InstalledGame
                    {
                        Name = string.IsNullOrEmpty(name) ? Path.GetFileName(location) : name,
                        InstallDir = location,
                        Source = GameSource.Epic,
                        EpicAppName = appName,
                        Supported = Catalog.Match(location, 0, name),
                    };
                }
            }
        }

        public static IEnumerable<InstalledGame> DetectManual(IEnumerable<string> folders)
        {
            foreach (var folder in folders)
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;

                var supported = Catalog.Match(folder, 0, null);
                string dir = folder;
                if (supported == null)
                {
                    // The person may have picked the folder above the game (for example "D:\Games").
                    string[] subdirs;
                    try { subdirs = Directory.GetDirectories(folder); } catch (Exception) { subdirs = new string[0]; }
                    foreach (var sub in subdirs)
                    {
                        var s = Catalog.Match(sub, 0, null);
                        if (s == null) continue;
                        yield return new InstalledGame { Name = s.Name, InstallDir = sub, Source = GameSource.Folder, SteamAppId = s.SteamAppId, Supported = s, AddedFolder = folder };
                        supported = s;
                    }
                    if (supported != null) continue;
                }

                yield return new InstalledGame
                {
                    Name = supported?.Name ?? Path.GetFileName(folder.TrimEnd('\\', '/')),
                    InstallDir = dir,
                    Source = GameSource.Folder,
                    AddedFolder = folder,
                    SteamAppId = supported?.SteamAppId ?? 0,
                    Supported = supported,
                };
            }
        }

        private static bool IsTool(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToLowerInvariant();
            return n.Contains("redistributable") || n.StartsWith("proton") || n.StartsWith("steam linux runtime") ||
                   n == "steamvr" || n.Contains("dedicated server") || n.EndsWith(" sdk");
        }

        private static string JsonString(string json, string key)
        {
            var m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return null;
            string raw = m.Groups[1].Value;
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] == '\\' && i + 1 < raw.Length)
                {
                    char n = raw[++i];
                    if (n == 'u' && i + 4 < raw.Length)
                    {
                        sb.Append((char)Convert.ToInt32(raw.Substring(i + 1, 4), 16));
                        i += 4;
                    }
                    else sb.Append(n == 'n' ? '\n' : n == 't' ? '\t' : n);
                }
                else sb.Append(raw[i]);
            }
            return sb.ToString();
        }

        public static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
            catch (Exception) { return path.TrimEnd('\\', '/'); }
        }
    }
}
