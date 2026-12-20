using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;

namespace MultiEngine.Installer.Core
{
    /// <summary>Finds a header image for a game: Steam's own cache first, then the Steam store CDN.</summary>
    public static class Banners
    {
        public static string CacheDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiEngine", "banners");

        private static readonly string[] CdnUrls =
        {
            "https://shared.steamstatic.com/store_item_assets/steam/apps/{0}/header.jpg",
            "https://cdn.cloudflare.steamstatic.com/steam/apps/{0}/header.jpg",
        };

        /// <summary>A local image file for the game, without touching the network, or null.</summary>
        public static string FindLocal(InstalledGame game)
        {
            if (game.SteamAppId == 0) return null;

            string cached = Path.Combine(CacheDir, game.SteamAppId + ".jpg");
            if (File.Exists(cached)) return cached;

            foreach (var root in CandidateSteamRoots(game))
            {
                string libcache = Path.Combine(root, "appcache", "librarycache");
                string flat = Path.Combine(libcache, game.SteamAppId + "_header.jpg");        // older Steam clients
                if (File.Exists(flat)) return flat;

                string perApp = Path.Combine(libcache, game.SteamAppId.ToString());           // 2024+ clients: librarycache\<appid>\...\header.jpg
                if (!Directory.Exists(perApp)) continue;
                try
                {
                    var found = Directory.EnumerateFiles(perApp, "header.jpg", SearchOption.AllDirectories).FirstOrDefault()
                             ?? Directory.EnumerateFiles(perApp, "library_header*.jpg", SearchOption.AllDirectories).FirstOrDefault();
                    if (found != null) return found;
                }
                catch (Exception) { }
            }
            return null;
        }

        /// <summary>Downloads the store header into the cache. Returns the file path or null.</summary>
        public static string Download(uint appId)
        {
            if (appId == 0) return null;
            try
            {
                Directory.CreateDirectory(CacheDir);
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                string target = Path.Combine(CacheDir, appId + ".jpg");
                foreach (var url in CdnUrls)
                {
                    try
                    {
                        using (var web = new WebClient())
                        {
                            web.Headers[HttpRequestHeader.UserAgent] = "MultiEngine-Installer";
                            byte[] data = web.DownloadData(string.Format(url, appId));
                            if (data.Length < 1024) continue;
                            File.WriteAllBytes(target, data);
                            return target;
                        }
                    }
                    catch (WebException) { }
                }
            }
            catch (Exception) { }
            return null;
        }

        private static IEnumerable<string> CandidateSteamRoots(InstalledGame game)
        {
            if (!string.IsNullOrEmpty(game.SteamRoot)) yield return game.SteamRoot;
            // steamapps\common\<game> -> library root; the client cache lives only in the main Steam folder,
            // but a library that is also the client folder has it too.
            DirectoryInfo lib = null;
            try { lib = Directory.GetParent(game.InstallDir)?.Parent?.Parent; }
            catch (Exception) { }
            if (lib != null) yield return lib.FullName;
        }
    }
}
