using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using MultiEngine.Installer.Core;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)] // Catalog is shared state

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "me-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string Sub(params string[] parts)
    {
        string p = System.IO.Path.Combine(new[] { Path }.Concat(parts).ToArray());
        Directory.CreateDirectory(p);
        return p;
    }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public class VdfTests
{
    [Fact]
    public void ReadsCurrentAndOldLibraryFolderFormats()
    {
        using var t = new TempDir();
        string current = System.IO.Path.Combine(t.Path, "new.vdf");
        File.WriteAllText(current, "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\Program Files (x86)\\\\Steam\"\n\t\t\"apps\" { \"228980\" \"0\" }\n\t}\n\t\"1\"\n\t{\n\t\t\"path\"\t\t\"D:\\\\SteamLibrary\"\n\t}\n}\n");
        Assert.Equal(new[] { @"C:\Program Files (x86)\Steam", @"D:\SteamLibrary" }, Detector.LibraryFolders(current).ToArray());

        string old = System.IO.Path.Combine(t.Path, "old.vdf");
        File.WriteAllText(old, "\"LibraryFolders\"\n{\n\t\"TimeNextStatsReport\"\t\t\"123\"\n\t\"1\"\t\t\"E:\\\\Games\\\\Steam\"\n}\n");
        Assert.Equal(new[] { @"E:\Games\Steam" }, Detector.LibraryFolders(old).ToArray());
    }
}

public class DetectionTests
{
    private static void Manifest(string steamapps, uint id, string name, string dir) =>
        File.WriteAllText(Path.Combine(steamapps, $"appmanifest_{id}.acf"),
            $"\"AppState\"\n{{\n\t\"appid\"\t\t\"{id}\"\n\t\"name\"\t\t\"{name}\"\n\t\"installdir\"\t\t\"{dir}\"\n}}\n");

    [Fact]
    public void FindsSteamGamesAcrossLibrariesAndMarksSupportedOnes()
    {
        using var t = new TempDir();
        string client = t.Sub("Steam");
        File.WriteAllText(Path.Combine(client, "steam.exe"), "");
        string clientApps = t.Sub("Steam", "steamapps");
        string lib2 = t.Sub("SteamLibrary");
        string lib2Apps = t.Sub("SteamLibrary", "steamapps");
        File.WriteAllText(Path.Combine(clientApps, "libraryfolders.vdf"),
            "\"libraryfolders\" { \"0\" { \"path\" \"" + client.Replace("\\", "\\\\") + "\" } \"1\" { \"path\" \"" + lib2.Replace("\\", "\\\\") + "\" } }");

        string gassal = t.Sub("SteamLibrary", "steamapps", "common", "The Gassal Demo");
        File.WriteAllText(Path.Combine(gassal, "The Gassal.exe"), "");
        Manifest(lib2Apps, 3789030, "The Gassal Demo", "The Gassal Demo");

        t.Sub("Steam", "steamapps", "common", "Other Game");
        Manifest(clientApps, 4242, "Other Game", "Other Game");
        t.Sub("Steam", "steamapps", "common", "Steamworks Shared");
        Manifest(clientApps, 228980, "Steamworks Common Redistributables", "Steamworks Shared");
        Manifest(clientApps, 999, "Uninstalled Game", "Not There");          // manifest left behind, folder gone

        var o = new DetectorOptions();
        o.SteamRoots.Add(client);
        o.SteamRoots.Add(lib2);                       // also found by drive scan: must not duplicate
        var games = Detector.Detect(o);

        Assert.Equal(2, games.Count);
        Assert.Equal("The Gassal Demo", games[0].Name);                       // supported games first
        Assert.Equal("the-gassal-demo", games[0].Supported.Id);
        Assert.Equal(client, games[0].SteamRoot);
        Assert.True(games[0].IsDemo);
        Assert.Equal("Other Game", games[1].Name);
        Assert.Null(games[1].Supported);
    }

    [Fact]
    public void FindsSupportedGameCopiedIntoLibraryWithoutManifest()
    {
        using var t = new TempDir();
        string lib = t.Sub("SteamLibrary");
        string dir = t.Sub("SteamLibrary", "steamapps", "common", "Gassal");
        File.WriteAllText(Path.Combine(dir, "The Gassal.exe"), "");
        var o = new DetectorOptions();
        o.SteamRoots.Add(lib);
        var g = Assert.Single(Detector.Detect(o));
        Assert.Equal(3789030u, g.SteamAppId);
        Assert.NotNull(g.Supported);
    }

    [Fact]
    public void ReadsEpicManifests()
    {
        using var t = new TempDir();
        string manifests = t.Sub("Manifests");
        string game = t.Sub("Epic", "The Gassal");
        File.WriteAllText(Path.Combine(game, "The Gassal.exe"), "");
        File.WriteAllText(Path.Combine(manifests, "ABC.item"),
            "{ \"DisplayName\": \"The Gassal\", \"AppName\": \"gassal01\", \"InstallLocation\": \"" + game.Replace("\\", "\\\\") + "\" }");
        var o = new DetectorOptions();
        o.EpicManifestDirs.Add(manifests);
        var g = Assert.Single(Detector.Detect(o));
        Assert.Equal(GameSource.Epic, g.Source);
        Assert.Equal("gassal01", g.EpicAppName);
        Assert.NotNull(g.Supported);
    }

    [Fact]
    public void ManualFolderCanBeTheGameOrItsParent()
    {
        using var t = new TempDir();
        string games = t.Sub("Games");
        string gassal = t.Sub("Games", "Gassal v1");
        File.WriteAllText(Path.Combine(gassal, "The Gassal.exe"), "");
        string other = t.Sub("Other");

        var o = new DetectorOptions();
        o.ManualFolders.Add(games);
        o.ManualFolders.Add(other);
        var found = Detector.Detect(o);
        Assert.Equal(2, found.Count);
        Assert.Equal(gassal, found[0].InstallDir);
        Assert.Equal(games, found[0].AddedFolder);
        Assert.NotNull(found[0].Supported);
        Assert.Null(found[1].Supported);
        Assert.Equal("Other", found[1].Name);
    }
}

public class BannerTests
{
    [Fact]
    public void FindsHeaderInNewSteamLibraryCacheLayout()
    {
        using var t = new TempDir();
        string cache = t.Sub("Steam", "appcache", "librarycache", "3789030", "a1b2c3");
        File.WriteAllText(Path.Combine(cache, "header.jpg"), "x");
        var game = new InstalledGame { SteamAppId = 3789030, SteamRoot = Path.Combine(t.Path, "Steam"), InstallDir = t.Sub("lib", "steamapps", "common", "G") };
        Assert.Equal(Path.Combine(cache, "header.jpg"), Banners.FindLocal(game));
    }
}

public class InstallTests
{
    private static readonly SupportedGame Gassal = Catalog.Games.Single(g => g.Id == "the-gassal-demo");
    private static Stream Package() => File.OpenRead(Path.Combine(AppContext.BaseDirectory, "the-gassal-demo.zip"));
    private static string P(string root, string rel) => Path.Combine(root, rel.Replace('\\', Path.DirectorySeparatorChar));

    [Fact]
    public void InstallUpdateAndUninstallRoundTrip()
    {
        using var t = new TempDir();
        string game = t.Sub("The Gassal Demo");
        File.WriteAllText(Path.Combine(game, "The Gassal.exe"), "game");
        File.WriteAllText(Path.Combine(game, "winhttp.dll"), "someone else's proxy dll");

        Assert.Equal(InstallStatus.NotInstalled, PackageInstaller.GetStatus(game, Gassal, out _));

        using (var zip = Package()) PackageInstaller.Install(game, Gassal, zip, null);

        Assert.True(File.Exists(P(game, @"BepInEx\core\BepInEx.Unity.IL2CPP.dll")));
        Assert.True(File.Exists(P(game, @"BepInEx\plugins\MultiEngine\MultiEngine.IL2CPP.dll")));
        Assert.True(File.Exists(P(game, @"dotnet\System.Private.CoreLib.dll")));
        Assert.True(File.Exists(P(game, "doorstop_config.ini")));
        Assert.False(File.Exists(P(game, "README-INSTALL.txt")));
        Assert.False(Directory.Exists(P(game, "TheGassal-CoOp-v" + Gassal.ModVersion)));
        Assert.NotEqual("someone else's proxy dll", File.ReadAllText(P(game, "winhttp.dll")));
        Assert.Equal("someone else's proxy dll", File.ReadAllText(P(game, @"MultiEngine.backup\winhttp.dll")));
        Assert.Equal(InstallStatus.Installed, PackageInstaller.GetStatus(game, Gassal, out var v));
        Assert.Equal(Gassal.ModVersion, v);

        // Pretend an older version with an extra plugin file is installed, then update.
        string stale = P(game, @"BepInEx\plugins\MultiEngine\Old.dll");
        File.WriteAllText(stale, "old");
        string stateFile = Path.Combine(game, PackageInstaller.StateFileName);
        File.WriteAllText(stateFile, File.ReadAllText(stateFile).Replace("version=" + Gassal.ModVersion, "version=0.3.1") + "file=BepInEx\\plugins\\MultiEngine\\Old.dll\n");
        Assert.Equal(InstallStatus.UpdateAvailable, PackageInstaller.GetStatus(game, Gassal, out _));
        using (var zip = Package()) PackageInstaller.Install(game, Gassal, zip, null);
        Assert.False(File.Exists(stale));
        Assert.Equal(InstallStatus.Installed, PackageInstaller.GetStatus(game, Gassal, out _));
        Assert.Equal("someone else's proxy dll", File.ReadAllText(P(game, @"MultiEngine.backup\winhttp.dll")));   // backup not overwritten by our own copy

        // Files BepInEx makes on first launch.
        Directory.CreateDirectory(P(game, @"BepInEx\interop"));
        File.WriteAllText(P(game, @"BepInEx\interop\Assembly-CSharp.dll"), "x");

        PackageInstaller.Uninstall(game);
        var left = Directory.GetFileSystemEntries(game, "*", SearchOption.AllDirectories).Select(Path.GetFileName).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "The Gassal.exe", "winhttp.dll" }, left);
        Assert.Equal("someone else's proxy dll", File.ReadAllText(P(game, "winhttp.dll")));
        Assert.Equal(InstallStatus.NotInstalled, PackageInstaller.GetStatus(game, Gassal, out _));
    }

    [Fact]
    public void ManualInstallFromOldZipShowsAsUpdateAndKeepsExistingBepInEx()
    {
        using var t = new TempDir();
        string game = t.Sub("G");
        Directory.CreateDirectory(P(game, @"BepInEx\plugins\MultiEngine"));
        File.WriteAllText(P(game, @"BepInEx\plugins\MultiEngine\MultiEngine.Core.dll"), "old");
        Directory.CreateDirectory(P(game, @"BepInEx\config"));
        File.WriteAllText(P(game, @"BepInEx\config\dev.multiengine.core.cfg"), "Transport = steam");

        Assert.Equal(InstallStatus.UpdateAvailable, PackageInstaller.GetStatus(game, Gassal, out var v));
        Assert.Equal("manual install", v);

        using (var zip = Package()) PackageInstaller.Install(game, Gassal, zip, null);
        Assert.False(PackageInstaller.ReadState(game).CreatedBepInEx);
        PackageInstaller.Uninstall(game);
        Assert.Equal("Transport = steam", File.ReadAllText(P(game, @"BepInEx\config\dev.multiengine.core.cfg")));   // their settings stay
        Assert.False(Directory.Exists(P(game, @"BepInEx\core")));
    }

    [Fact]
    public void StripsTheTopFolderWhenTheZipUsesBackslashes()
    {
        // Windows PowerShell's Compress-Archive names entries "Top\BepInEx\..."; 0.1.0 of DreadOut landed in a subfolder.
        using var t = new TempDir();
        string game = t.Sub("G");
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(zip.CreateEntry(@"Pkg-v1\winhttp.dll").Open())) w.Write("x");
            using (var w = new StreamWriter(zip.CreateEntry(@"Pkg-v1\BepInEx\plugins\MultiEngine\a.dll").Open())) w.Write("x");
        }
        ms.Position = 0;
        PackageInstaller.Install(game, Gassal, ms, null);
        Assert.True(File.Exists(Path.Combine(game, "winhttp.dll")));
        Assert.True(File.Exists(Path.Combine(game, "BepInEx", "plugins", "MultiEngine", "a.dll")));
        Assert.False(Directory.Exists(Path.Combine(game, "Pkg-v1")));
    }

    [Fact]
    public void NeverWritesOutsideTheGameFolder()
    {
        using var t = new TempDir();
        string game = t.Sub("G");
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("pkg/../../evil.txt").Open())) w.Write("x");
            using (var w = new StreamWriter(zip.CreateEntry("pkg/ok.txt").Open())) w.Write("x");
        }
        ms.Position = 0;
        PackageInstaller.Install(game, Gassal, ms, null);
        Assert.False(File.Exists(Path.Combine(t.Path, "evil.txt")));
        Assert.True(File.Exists(Path.Combine(game, "ok.txt")));
    }

    [Fact]
    public void SpotsOtherModLoaders()
    {
        using var t = new TempDir();
        string game = t.Sub("G");
        Assert.Null(PackageInstaller.ForeignLoader(game));
        Directory.CreateDirectory(P(game, @"BepInEx\core"));
        File.WriteAllText(P(game, @"BepInEx\core\BepInEx.dll"), "");
        Assert.Equal("BepInEx 5", PackageInstaller.ForeignLoader(game));
    }
}

public class UpdaterTests
{
    const string Release = @"{""tag_name"":""v1.3.0"",""html_url"":""https://github.com/x/y/releases/tag/v1.3.0"",""assets"":[
        {""name"":""MultiEngine-Installer-v1.3.0.exe"",""browser_download_url"":""https://example.test/app.exe""},
        {""name"":""catalog.json"",""browser_download_url"":""https://example.test/catalog.json""},
        {""name"":""the-gassal-demo-9.0.0.zip"",""browser_download_url"":""https://example.test/g.zip""},
        {""name"":""new-game-0.1.0.zip"",""browser_download_url"":""https://example.test/n.zip""}]}";

    static string CatalogJson()
    {
        var file = new Updater.CatalogFile();
        var gassal = Catalog.BuiltIn.Single(g => g.Id == "the-gassal-demo");
        var newer = Updater.CatalogEntry.From(gassal, "the-gassal-demo-9.0.0.zip", "abc");
        newer.ModVersion = "9.0.0";
        file.Games.Add(newer);
        file.Games.Add(new Updater.CatalogEntry { Id = "new-game", Name = "New Game", ExeName = "New.exe", ModVersion = "0.1.0", Package = "new-game-0.1.0.zip" });
        file.Games.Add(new Updater.CatalogEntry { Id = "on-branch", Name = "Linked", ExeName = "L.exe", ModVersion = "1.0.0", Package = Updater.PackageLink("on-branch-1.0.0.zip") });
        file.Games.Add(new Updater.CatalogEntry { Id = "elsewhere", Name = "Other host", ExeName = "O.exe", ModVersion = "1.0.0", Package = "https://example.test/o.zip" });
        file.Games.Add(new Updater.CatalogEntry { Id = "no-zip", Name = "Missing", ExeName = "M.exe", ModVersion = "1.0.0", Package = "missing.zip" });
        return Updater.ToJson(file);
    }

    [Fact]
    public void ReadsAppVersionAndCatalogFromRelease()
    {
        var rel = Updater.ParseRelease(Release, url => url.EndsWith("catalog.json") ? CatalogJson() : throw new Exception(url));
        Assert.Equal("1.3.0", rel.AppVersion);
        Assert.Equal("https://example.test/app.exe", rel.AppUrl);
        Assert.Equal(3, rel.Games.Count); // dropped: a zip missing from the release, and a link outside GitHub
        Assert.Equal("https://raw.githubusercontent.com/X4rham-XD/Multiplayer-engine/packages/on-branch-1.0.0.zip", rel.Games.Single(x => x.Id == "on-branch").PackageUrl);
        Assert.DoesNotContain(rel.Games, x => x.Id == "elsewhere");
        var g = rel.Games.Single(x => x.Id == "the-gassal-demo");
        Assert.Equal("https://example.test/g.zip", g.PackageUrl);
        Assert.Equal("abc", g.PackageSha256);
        Assert.True(Updater.IsNewer(rel.AppVersion, "1.2.0"));
        Assert.False(Updater.IsNewer("1.2.0", "1.2.0"));
        Assert.False(Updater.IsNewer(null, "1.2.0"));
    }

    [Fact]
    public void RemoteCatalogUpgradesAndAddsGames()
    {
        var rel = Updater.ParseRelease(Release, _ => CatalogJson());
        try
        {
            Assert.Equal(3, Catalog.ApplyRemote(rel.Games));
            Assert.Equal("9.0.0", Catalog.Games.Single(g => g.Id == "the-gassal-demo").ModVersion);
            Assert.Contains(Catalog.Games, g => g.Id == "new-game");
            Assert.Contains(Catalog.Games, g => g.Id == "dreadout-demo");
            // an older remote entry never replaces the built-in one
            var old = Catalog.BuiltIn.Single(g => g.Id == "dreadout-demo");
            Catalog.ApplyRemote(new[] { new SupportedGame { Id = old.Id, ExeName = old.ExeName, ModVersion = "0.0.1", PackageUrl = "https://example.test/o.zip" } });
            Assert.Null(Catalog.Games.Single(g => g.Id == "dreadout-demo").PackageUrl);
        }
        finally { Catalog.ApplyRemote(new SupportedGame[0]); }
    }

    [Fact]
    public void DownloadedPackageMustMatchChecksum()
    {
        using var t = new TempDir();
        string f = Path.Combine(t.Path, "a.zip");
        File.WriteAllText(f, "hello");
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", Updater.Sha256Of(f));
    }
}
