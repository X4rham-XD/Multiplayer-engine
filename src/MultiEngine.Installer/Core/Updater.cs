using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MultiEngine.Installer.Core
{
    /// <summary>What the newest GitHub release offers.</summary>
    public sealed class ReleaseInfo
    {
        public string Tag;
        public string Url;
        /// <summary>Installer version in the release's exe name (MultiEngine-Installer-v1.2.0.exe), or null if it has none.</summary>
        public string AppVersion;
        public string AppUrl;
        public List<SupportedGame> Games = new List<SupportedGame>();
    }

    /// <summary>
    /// Updates from GitHub releases of the Multi Engine repo:
    /// the app replaces itself with a newer installer exe, and catalog.json brings newer co-op packages (and new games)
    /// without a new app. Release layout and how to publish one: scripts/release.ps1.
    /// </summary>
    public static class Updater
    {
        public const string Repo = "X4rham-XD/Multiplayer-engine";
        public const string CatalogAsset = "catalog.json";
        static readonly Regex AppAsset = new Regex(@"^MultiEngine-Installer-v(\d+(?:\.\d+){1,3})\.exe$", RegexOptions.IgnoreCase);

        public static string CacheDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiEngine", "packages");

        static WebClient Web()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var w = new WebClient { Encoding = Encoding.UTF8 }; // catalog.json is UTF-8; the default is the ANSI code page
            w.Headers[HttpRequestHeader.UserAgent] = "MultiEngine-Installer";
            return w;
        }

        // ---------- GitHub release ----------

        [DataContract] sealed class GhAsset { [DataMember(Name = "name")] public string Name; [DataMember(Name = "browser_download_url")] public string Url; }
        [DataContract] sealed class GhRelease
        {
            [DataMember(Name = "tag_name")] public string Tag;
            [DataMember(Name = "html_url")] public string Url;
            [DataMember(Name = "assets")] public GhAsset[] Assets;
        }

        [DataContract]
        public sealed class CatalogFile
        {
            [DataMember(Name = "games")] public List<CatalogEntry> Games = new List<CatalogEntry>();
        }

        [DataContract]
        public sealed class CatalogEntry
        {
            [DataMember(Name = "id")] public string Id;
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "steamAppId")] public uint SteamAppId;
            [DataMember(Name = "exeName")] public string ExeName;
            [DataMember(Name = "modVersion")] public string ModVersion;
            [DataMember(Name = "loader")] public string Loader;
            [DataMember(Name = "controls")] public string Controls;
            [DataMember(Name = "firstLaunchNote")] public string FirstLaunchNote;
            [DataMember(Name = "package")] public string Package;      // asset file name in the same release
            [DataMember(Name = "sha256")] public string Sha256;

            public static CatalogEntry From(SupportedGame g, string package, string sha256) => new CatalogEntry
            {
                Id = g.Id, Name = g.Name, SteamAppId = g.SteamAppId, ExeName = g.ExeName, ModVersion = g.ModVersion,
                Loader = g.Loader, Controls = g.Controls, FirstLaunchNote = g.FirstLaunchNote, Package = package, Sha256 = sha256,
            };

            public SupportedGame ToGame(string packageUrl) => new SupportedGame
            {
                Id = Id, Name = Name, SteamAppId = SteamAppId, ExeName = ExeName, ModVersion = ModVersion,
                Loader = Loader ?? "BepInEx", Controls = Controls ?? "", FirstLaunchNote = FirstLaunchNote ?? "",
                PackageUrl = packageUrl, PackageSha256 = Sha256,
            };
        }

        public static T ParseJson<T>(string json)
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms);
        }

        public static string ToJson<T>(T value)
        {
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(ms, value);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        /// <summary>Reads the latest release. Throws on network errors; callers treat that as "no update".</summary>
        public static ReleaseInfo CheckLatest()
        {
            string json;
            using (var w = Web())
            {
                w.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                json = w.DownloadString("https://api.github.com/repos/" + Repo + "/releases/latest");
            }
            return ReadRelease(ParseJson<GhRelease>(json), DownloadCatalog);
        }

        static string DownloadCatalog(string url)
        {
            using (var w = Web()) return w.DownloadString(url);
        }

        static ReleaseInfo ReadRelease(GhRelease gh, Func<string, string> fetch)
        {
            var info = new ReleaseInfo { Tag = gh.Tag, Url = gh.Url };
            var assets = gh.Assets ?? new GhAsset[0];
            foreach (var a in assets)
            {
                var m = AppAsset.Match(a.Name ?? "");
                if (m.Success && (info.AppVersion == null || PackageInstaller.CompareVersions(m.Groups[1].Value, info.AppVersion) > 0))
                {
                    info.AppVersion = m.Groups[1].Value;
                    info.AppUrl = a.Url;
                }
            }
            var cat = assets.FirstOrDefault(a => string.Equals(a.Name, CatalogAsset, StringComparison.OrdinalIgnoreCase));
            if (cat != null)
            {
                var file = ParseJson<CatalogFile>(fetch(cat.Url));
                foreach (var e in file.Games ?? new List<CatalogEntry>())
                {
                    // Packages live on the repo's "packages" branch (a full https link), so Releases only shows the app.
                    // A bare file name still means an asset of this release.
                    if (IsGitHubLink(e.Package)) { info.Games.Add(e.ToGame(e.Package)); continue; }
                    var pkg = assets.FirstOrDefault(a => string.Equals(a.Name, e.Package, StringComparison.OrdinalIgnoreCase));
                    if (pkg != null) info.Games.Add(e.ToGame(pkg.Url));
                }
            }
            return info;
        }

        /// <summary>Only GitHub-hosted downloads are followed, so a bad catalog can't send the app elsewhere.</summary>
        static bool IsGitHubLink(string s)
        {
            if (s == null || !Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return false;
            return u.Host == "raw.githubusercontent.com" || u.Host == "github.com" || u.Host == "media.githubusercontent.com";
        }

        public const string PackagesBranch = "packages";
        public static string PackageLink(string file) => $"https://raw.githubusercontent.com/{Repo}/{PackagesBranch}/{file}";

        /// <summary>For tests: the same parsing on a release JSON and a catalog fetcher.</summary>
        public static ReleaseInfo ParseRelease(string releaseJson, Func<string, string> fetch) => ReadRelease(ParseJson<GhRelease>(releaseJson), fetch);

        public static bool IsNewer(string candidate, string current) =>
            candidate != null && PackageInstaller.CompareVersions(candidate, current) > 0;

        // ---------- packages ----------

        /// <summary>The package zip for a game from a release: downloaded once into %LOCALAPPDATA%\MultiEngine\packages and checked.</summary>
        public static string FetchPackage(SupportedGame g, IProgress<int> progress)
        {
            Directory.CreateDirectory(CacheDir);
            string file = Path.Combine(CacheDir, g.Id + "-" + g.ModVersion + ".zip");
            if (File.Exists(file) && HashMatches(file, g.PackageSha256)) return file;
            string part = file + ".part";
            using (var w = Web())
            {
                if (progress != null) w.DownloadProgressChanged += (s, e) => progress.Report(e.ProgressPercentage / 2);
                w.DownloadFileTaskAsync(new Uri(g.PackageUrl), part).GetAwaiter().GetResult();
            }
            if (!HashMatches(part, g.PackageSha256))
            {
                TryDelete(part);
                throw new InvalidDataException("The downloaded co-op package didn't match its checksum. Try again later.");
            }
            TryDelete(file);
            File.Move(part, file);
            return file;
        }

        public static string Sha256Of(string file)
        {
            using (var sha = SHA256.Create())
            using (var s = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }

        static bool HashMatches(string file, string expected) =>
            string.IsNullOrEmpty(expected) || string.Equals(Sha256Of(file), expected, StringComparison.OrdinalIgnoreCase);

        // ---------- the app itself ----------

        /// <summary>
        /// Downloads the new installer next to the running one, swaps them (a running exe can be renamed, not overwritten)
        /// and starts the new one. Returns false when the folder can't be written; the caller then opens the release page.
        /// </summary>
        public static bool SelfUpdate(string url, string exePath, IProgress<int> progress)
        {
            string dir = Path.GetDirectoryName(exePath);
            string fresh = exePath + ".new", old = exePath + ".old";
            try
            {
                TryDelete(fresh);
                using (var w = Web())
                {
                    if (progress != null) w.DownloadProgressChanged += (s, e) => progress.Report(e.ProgressPercentage);
                    w.DownloadFileTaskAsync(new Uri(url), fresh).GetAwaiter().GetResult();
                }
                if (new FileInfo(fresh).Length < 100 * 1024) throw new InvalidDataException("download too small");
                TryDelete(old);
                File.Move(exePath, old);
                File.Move(fresh, exePath);
            }
            catch (UnauthorizedAccessException) { TryDelete(fresh); return false; }
            Process.Start(new ProcessStartInfo(exePath, "--updated") { UseShellExecute = true, WorkingDirectory = dir });
            return true;
        }

        /// <summary>Removes the previous exe left behind by an update.</summary>
        public static void CleanupOld(string exePath) => TryDelete(exePath + ".old");

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }
    }
}
