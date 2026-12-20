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

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        internal static string ScanReport()
        {
            var options = DetectorOptions.Defaults(Settings.LoadFolders());
            var sb = new StringBuilder();
            sb.AppendLine("Multi Engine installer " + Application.ProductVersion);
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
