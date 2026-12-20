using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;

namespace MultiEngine.Installer.Core
{
    public sealed class InstallState
    {
        public string GameId { get; set; }
        public string Version { get; set; }
        public bool CreatedBepInEx { get; set; }
        public List<string> Files { get; } = new List<string>();
        /// <summary>Files that were already in the game folder and were replaced; kept in MultiEngine.backup.</summary>
        public List<string> BackedUp { get; } = new List<string>();
    }

    public sealed class NeedsAdminException : Exception
    {
        public NeedsAdminException(string folder, Exception inner)
            : base("Windows did not allow writing to " + folder, inner) { }
    }

    public enum InstallStatus { NotInstalled, Installed, UpdateAvailable, NewerInstalled }

    public static class PackageInstaller
    {
        public const string StateFileName = "MultiEngine.install.txt";
        public const string BackupDirName = "MultiEngine.backup";

        // Release notes that ship in the zip but don't belong in the game folder.
        private static readonly string[] SkipFiles = { "README-INSTALL.txt", "changelog.txt" };

        public static InstallState ReadState(string gameDir)
        {
            string path = Path.Combine(gameDir, StateFileName);
            if (!File.Exists(path)) return null;
            var state = new InstallState();
            foreach (var line in File.ReadAllLines(path))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();
                switch (key)
                {
                    case "game": state.GameId = value; break;
                    case "version": state.Version = value; break;
                    case "createdBepInEx": state.CreatedBepInEx = value == "true"; break;
                    case "file": state.Files.Add(value); break;
                    case "backup": state.BackedUp.Add(value); break;
                }
            }
            return state;
        }

        private static void WriteState(string gameDir, InstallState state)
        {
            var lines = new List<string>
            {
                "# Written by the Multi Engine installer. Lists what it put in this folder so it can update or remove it.",
                "game=" + state.GameId,
                "version=" + state.Version,
                "createdBepInEx=" + (state.CreatedBepInEx ? "true" : "false"),
                "installedAt=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            };
            lines.AddRange(state.Files.Select(f => "file=" + f));
            lines.AddRange(state.BackedUp.Select(f => "backup=" + f));
            File.WriteAllLines(Path.Combine(gameDir, StateFileName), lines);
        }

        public static InstallStatus GetStatus(string gameDir, SupportedGame game, out string installedVersion)
        {
            var state = ReadState(gameDir);
            installedVersion = state?.Version;
            if (state == null)
            {
                // Installed by hand from one of the earlier zips: our plugin is there but no state file.
                if (File.Exists(Path.Combine(gameDir, @"BepInEx\plugins\MultiEngine\MultiEngine.Core.dll".Replace('\\', Path.DirectorySeparatorChar))))
                {
                    installedVersion = "manual install";
                    return InstallStatus.UpdateAvailable;
                }
                return InstallStatus.NotInstalled;
            }
            int cmp = CompareVersions(state.Version, game.ModVersion);
            return cmp < 0 ? InstallStatus.UpdateAvailable : cmp > 0 ? InstallStatus.NewerInstalled : InstallStatus.Installed;
        }

        public static int CompareVersions(string a, string b)
        {
            Version.TryParse(a ?? "0", out var va);
            Version.TryParse(b ?? "0", out var vb);
            return (va ?? new Version(0, 0)).CompareTo(vb ?? new Version(0, 0));
        }

        /// <summary>Another mod loader that our files would clash with, or null.</summary>
        public static string ForeignLoader(string gameDir)
        {
            string P(string rel) => Path.Combine(gameDir, rel.Replace('\\', Path.DirectorySeparatorChar));
            if (Directory.Exists(P("MelonLoader")) || File.Exists(P("version.dll"))) return "MelonLoader";
            if (File.Exists(P(@"BepInEx\core\BepInEx.dll")) && !File.Exists(P(@"BepInEx\core\BepInEx.Core.dll"))) return "BepInEx 5";
            if (File.Exists(P(@"BepInEx\core\BepInEx.Unity.Mono.dll"))) return "BepInEx 6 for Mono games";
            return null;
        }

        public static bool IsGameRunning(SupportedGame game)
        {
            try
            {
                var procs = Process.GetProcessesByName(game.ProcessName);
                bool running = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                return running;
            }
            catch (Exception) { return false; }
        }

        public static void EnsureWritable(string gameDir)
        {
            string probe = Path.Combine(gameDir, ".multiengine-write-test");
            try
            {
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
            }
            catch (UnauthorizedAccessException e) { throw new NeedsAdminException(gameDir, e); }
        }

        public static void Install(string gameDir, SupportedGame game, Stream package, IProgress<int> progress)
        {
            EnsureWritable(gameDir);
            string root = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var previous = ReadState(gameDir);
            var previousFiles = new HashSet<string>(previous?.Files ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

            var state = new InstallState
            {
                GameId = game.Id,
                Version = game.ModVersion,
                CreatedBepInEx = previous?.CreatedBepInEx ?? !Directory.Exists(Path.Combine(gameDir, "BepInEx")),
            };
            if (previous != null) state.BackedUp.AddRange(previous.BackedUp);

            using (var zip = new ZipArchive(package, ZipArchiveMode.Read))
            {
                var entries = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
                string prefix = CommonTopFolder(entries.Select(e => e.FullName));
                int done = 0;

                foreach (var entry in entries)
                {
                    string rel = entry.FullName.Substring(prefix.Length).Replace('/', Path.DirectorySeparatorChar);
                    done++;
                    if (SkipFiles.Contains(rel, StringComparer.OrdinalIgnoreCase)) continue;

                    string target = Path.GetFullPath(Path.Combine(root, rel));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;   // never write outside the game folder
                    string relKey = rel.Replace(Path.DirectorySeparatorChar, '\\');

                    if (File.Exists(target) && !previousFiles.Contains(relKey) && !state.BackedUp.Contains(relKey, StringComparer.OrdinalIgnoreCase)
                        && !IsOurLoaderFile(relKey) && !SameContent(target, entry))
                    {
                        string backup = Path.Combine(root, BackupDirName, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(backup));
                        File.Copy(target, backup, true);
                        state.BackedUp.Add(relKey);
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    try
                    {
                        if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
                        entry.ExtractToFile(target, true);
                    }
                    catch (UnauthorizedAccessException e) { throw new NeedsAdminException(gameDir, e); }
                    state.Files.Add(relKey);
                    progress?.Report(done * 100 / entries.Count);
                }
            }

            // Files the old version had that the new one doesn't (renamed or dropped plugin DLLs).
            foreach (var stale in previousFiles.Except(state.Files, StringComparer.OrdinalIgnoreCase))
                TryDelete(Path.Combine(root, stale.Replace('\\', Path.DirectorySeparatorChar)));

            WriteState(gameDir, state);
            progress?.Report(100);
        }

        public static void Uninstall(string gameDir)
        {
            EnsureWritable(gameDir);
            string root = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var state = ReadState(gameDir);
            if (state == null) return;

            foreach (var rel in state.Files)
                TryDelete(Path.Combine(root, rel.Replace('\\', Path.DirectorySeparatorChar)));

            foreach (var rel in state.BackedUp)
            {
                string local = rel.Replace('\\', Path.DirectorySeparatorChar);
                string backup = Path.Combine(root, BackupDirName, local);
                if (!File.Exists(backup)) continue;
                string target = Path.Combine(root, local);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(backup, target, true);
            }
            TryDeleteDir(Path.Combine(root, BackupDirName), recursive: true);

            if (state.CreatedBepInEx)
            {
                // Everything left in BepInEx (interop, cache, config, logs) was generated by the loader we added.
                TryDeleteDir(Path.Combine(root, "BepInEx"), recursive: true);
            }
            foreach (var dir in state.Files.Select(f => Path.GetDirectoryName(Path.Combine(root, f.Replace('\\', Path.DirectorySeparatorChar))))
                                          .Distinct().OrderByDescending(d => d.Length))
                RemoveEmptyUpTo(dir, root);

            TryDelete(Path.Combine(root, StateFileName));
        }

        private static bool IsOurLoaderFile(string relKey) =>
            relKey.StartsWith(@"BepInEx\core\", StringComparison.OrdinalIgnoreCase) ||
            relKey.StartsWith(@"BepInEx\plugins\MultiEngine\", StringComparison.OrdinalIgnoreCase) ||
            relKey.StartsWith(@"dotnet\", StringComparison.OrdinalIgnoreCase);

        private static bool SameContent(string path, ZipArchiveEntry entry)
        {
            try
            {
                if (new FileInfo(path).Length != entry.Length) return false;
                using (var shaA = SHA256.Create())
                using (var shaB = SHA256.Create())
                using (var a = File.OpenRead(path))
                using (var b = entry.Open())
                    return shaA.ComputeHash(a).SequenceEqual(shaB.ComputeHash(b));
            }
            catch (Exception) { return false; }
        }

        private static string CommonTopFolder(IEnumerable<string> names)
        {
            string first = null;
            // Windows PowerShell's Compress-Archive writes "\" between folders, so accept both separators.
            foreach (var raw in names)
            {
                var n = raw.Replace('\\', '/');
                int slash = n.IndexOf('/');
                if (slash < 0) return string.Empty;
                string top = n.Substring(0, slash + 1);
                if (first == null) first = top;
                else if (!string.Equals(first, top, StringComparison.Ordinal)) return string.Empty;
            }
            return first ?? string.Empty;
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            catch (IOException e) { throw new IOException("Could not remove " + path + ". Close the game and try again.", e); }
        }

        private static void TryDeleteDir(string path, bool recursive)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void RemoveEmptyUpTo(string dir, string root)
        {
            string stop = root.TrimEnd(Path.DirectorySeparatorChar);
            while (!string.IsNullOrEmpty(dir) && dir.Length > stop.Length && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                try { Directory.Delete(dir); } catch (Exception) { return; }
                dir = Path.GetDirectoryName(dir);
            }
        }
    }
}
