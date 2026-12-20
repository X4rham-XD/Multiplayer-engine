using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using MultiEngine.Installer.Core;

namespace MultiEngine.Installer
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // MultiEngine.exe --scan <file> : writes what it detects to a text file (for troubleshooting).
            if (args.Length >= 2 && args[0] == "--scan")
            {
                File.WriteAllText(args[1], ScanReport(), Encoding.UTF8);
                return 0;
            }

            // MultiEngine.exe --write-catalog <outDir> <packagesDir> : the built-in games' packages
            // (<id>-<version>.zip, pushed to the packages branch) and catalog.json linking them. Used by scripts/release.ps1.
            if (args.Length >= 3 && args[0] == "--write-catalog")
            {
                WriteCatalog(args[1], args[2]);
                return 0;
            }

            Updater.CleanupOld(Application.ExecutablePath);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        private static void WriteCatalog(string outDir, string packagesDir)
        {
            Directory.CreateDirectory(outDir);
            var file = new Updater.CatalogFile();
            foreach (var g in Catalog.BuiltIn)
            {
                string src = Path.Combine(packagesDir, Path.GetFileName(g.PackageResource));
                string asset = g.Id + "-" + g.ModVersion + ".zip";
                string dst = Path.Combine(outDir, asset);
                File.Copy(src, dst, true);
                file.Games.Add(Updater.CatalogEntry.From(g, Updater.PackageLink(asset), Updater.Sha256Of(dst)));
            }
            File.WriteAllText(Path.Combine(outDir, Updater.CatalogAsset), Updater.ToJson(file), new UTF8Encoding(false));
        }

        internal static string ScanReport()
        {
            var options = DetectorOptions.Defaults(Settings.LoadFolders());
            var sb = new StringBuilder();
            sb.AppendLine("Multi Engine installer " + Application.ProductVersion);
            try
            {
                var rel = Updater.CheckLatest();
                sb.AppendLine($"Latest release {rel.Tag}: installer {rel.AppVersion ?? "-"}, packages: " +
                              (rel.Games.Count == 0 ? "-" : string.Join(", ", rel.Games.Select(g => g.Id + " " + g.ModVersion))));
                Catalog.ApplyRemote(rel.Games);
            }
            catch (Exception e) { sb.AppendLine("Latest release: check failed (" + e.Message + ")"); }
            sb.AppendLine("Steam roots checked: " + string.Join("; ", options.SteamRoots.Where(Directory.Exists)));
            foreach (var g in Detector.Detect(options))
            {
                string status = "";
                if (g.Supported != null)
                {
                    var s = PackageInstaller.GetStatus(g.InstallDir, g.Supported, out var v);
                    status = $" | co-op {g.Supported.ModVersion} | {s} {v}";
                }
                sb.AppendLine($"{g.Source,-6} {g.SteamAppId,8} {g.Name} | {g.InstallDir}{status} | banner: {Banners.FindLocal(g) ?? "-"}");
            }
            return sb.ToString();
        }
    }
}
