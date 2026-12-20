using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MultiEngine.Installer.Core
{
    /// <summary>Game folders the person added by hand, kept in %APPDATA%\MultiEngine\folders.txt.</summary>
    public static class Settings
    {
        private static string FilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiEngine", "folders.txt");

        public static List<string> LoadFolders()
        {
            try
            {
                return File.Exists(FilePath)
                    ? File.ReadAllLines(FilePath).Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                    : new List<string>();
            }
            catch (Exception) { return new List<string>(); }
        }

        public static void SaveFolders(IEnumerable<string> folders)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllLines(FilePath, folders.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        public static void AddFolder(string folder)
        {
            var all = LoadFolders();
            if (!all.Contains(folder, StringComparer.OrdinalIgnoreCase)) all.Add(folder);
            SaveFolders(all);
        }

        public static void RemoveFolder(string folder)
        {
            SaveFolders(LoadFolders().Where(f => !string.Equals(Detector.Normalize(f), Detector.Normalize(folder), StringComparison.OrdinalIgnoreCase)));
        }
    }
}
