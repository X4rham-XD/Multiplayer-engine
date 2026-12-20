using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MultiEngine.Installer.Core;

namespace MultiEngine.Installer
{
    internal sealed class MainForm : Form
    {
        private readonly float _scale;
        private readonly FlowLayoutPanel _grid;
        private readonly Label _summary;
        private readonly Label _empty;
        private readonly CheckBox _showAll;
        private readonly Button _refresh;
        private readonly SemaphoreSlim _bannerGate = new SemaphoreSlim(4);
        private List<InstalledGame> _games = new List<InstalledGame>();
        private bool _busy;

        private int S(int px) => (int)Math.Round(px * _scale);

        private static Image LoadLogo()
        {
            try
            {
                using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("logo.png"))
                {
                    if (s == null) return null;
                    var ms = new MemoryStream();
                    s.CopyTo(ms);
                    ms.Position = 0;
                    return Image.FromStream(ms);
                }
            }
            catch (Exception) { return null; }
        }

        public MainForm()
        {
            using (var g = CreateGraphics()) _scale = g.DpiX / 96f;

            Text = "Multi Engine – Co-op Installer";
            BackColor = Theme.Background;
            ForeColor = Theme.Text;
            Font = Theme.Font(9f);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(1120), S(760));
            MinimumSize = new Size(S(420), S(480));
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }

            // Header
            var header = new Panel { Dock = DockStyle.Top, Height = S(84), BackColor = Theme.Header };
            var logo = new PictureBox
            {
                Size = new Size(S(56), S(56)),
                Location = new Point(S(22), S(14)),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.Transparent,
                Image = LoadLogo(),
            };
            var title = new Label
            {
                Text = "MULTI ENGINE",
                Font = new Font("Segoe UI Black", 18f),
                ForeColor = Theme.Text,
                AutoSize = true,
                Location = new Point(S(90), S(12)),
            };
            var subtitle = new Label
            {
                Text = "Co-op for the single-player games you own. Pick a game and press Install.",
                Font = Theme.Font(9.5f),
                ForeColor = Theme.Muted,
                AutoSize = true,
                Location = new Point(S(93), S(50)),
            };

            _refresh = Theme.MakeButton("⟳  Rescan", primary: false);
            _refresh.Size = new Size(S(110), S(36));
            _refresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _refresh.Click += async (s, e) => { await ScanAsync(); await CheckUpdatesAsync(); };

            var add = Theme.MakeButton("+  Add game folder", primary: false);
            add.Size = new Size(S(170), S(36));
            add.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            add.Click += async (s, e) => await AddFolderAsync();

            header.Controls.AddRange(new Control[] { logo, title, subtitle, _refresh, add });
            header.Resize += (s, e) =>
            {
                _refresh.Location = new Point(header.Width - S(24) - _refresh.Width, S(24));
                add.Location = new Point(_refresh.Left - S(10) - add.Width, S(24));
            };

            // Summary bar
            var bar = new Panel { Dock = DockStyle.Top, Height = S(44), BackColor = Theme.Background, Padding = new Padding(S(24), 0, S(24), 0) };
            _summary = new Label
            {
                Text = "Scanning your game libraries…",
                ForeColor = Theme.Muted,
                Font = Theme.Font(9.5f),
                AutoSize = true,
                Location = new Point(S(26), S(14)),
            };
            _showAll = new CheckBox
            {
                Text = "Show games without co-op yet",
                Checked = true,
                ForeColor = Theme.Muted,
                Font = Theme.Font(9f),
                AutoSize = true,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
            };
            _showAll.CheckedChanged += (s, e) => RenderCards();
            bar.Controls.AddRange(new Control[] { _summary, _showAll });
            bar.Resize += (s, e) => _showAll.Location = new Point(bar.Width - S(24) - _showAll.Width, S(13));

            // Footer
            var footer = new Label
            {
                Dock = DockStyle.Bottom,
                Height = S(34),
                Text = "Every player needs their own copy of the game and the same co-op version.  Steam and Epic games are found automatically; use “Add game folder” for anything else.",
                ForeColor = Theme.Muted,
                BackColor = Theme.Header,
                Font = Theme.Font(8.5f),
                TextAlign = ContentAlignment.MiddleCenter,
            };

            _grid = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = Theme.Background,
                Padding = new Padding(S(14), S(4), S(14), S(14)),
            };
            _empty = new Label
            {
                Dock = DockStyle.Fill,
                Visible = false,
                ForeColor = Theme.Muted,
                Font = Theme.Font(11f),
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "No games found.\n\nIf your game is installed somewhere unusual, press “Add game folder” and pick the folder that has the game's .exe.",
            };

            Controls.Add(_grid);
            Controls.Add(_empty);
            Controls.Add(footer);
            Controls.Add(bar);
            Controls.Add(BuildUpdateBar());
            Controls.Add(header);

            Shown += async (s, e) =>
            {
                await ScanAsync();
                await CheckUpdatesAsync();
            };
        }

        // ---------- updates from GitHub releases ----------

        private Panel _updateBar;
        private Label _updateText;
        private Button _updateButton;
        private ReleaseInfo _release;
        private bool _checking;

        private static string AppVersion
        {
            get
            {
                var v = typeof(MainForm).Assembly.GetName().Version;
                return $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";
            }
        }

        private Panel BuildUpdateBar()
        {
            _updateBar = new Panel { Dock = DockStyle.Top, Height = S(46), BackColor = Theme.Card, Visible = false };
            _updateText = new Label { AutoSize = true, ForeColor = Theme.Text, Font = Theme.Semibold(9.5f), Location = new Point(S(26), S(14)) };
            _updateButton = Theme.MakeButton("Update now", primary: true);
            _updateButton.Size = new Size(S(130), S(32));
            _updateButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _updateButton.Click += async (s, e) => await SelfUpdateAsync();
            _updateBar.Controls.AddRange(new Control[] { _updateText, _updateButton });
            _updateBar.Resize += (s, e) => _updateButton.Location = new Point(_updateBar.Width - S(24) - _updateButton.Width, S(7));
            return _updateBar;
        }

        /// <summary>
        /// Reads the latest GitHub release: a newer co-op package for any game turns its card into "Update available",
        /// and a newer installer shows the update bar. Offline or rate-limited: quietly keeps what is built in.
        /// </summary>
        private async Task CheckUpdatesAsync()
        {
            if (_checking) return;
            _checking = true;
            try
            {
                ReleaseInfo rel;
                try { rel = await Task.Run(() => Updater.CheckLatest()); }
                catch (Exception) { return; }
                _release = rel;
                if (Catalog.ApplyRemote(rel.Games) > 0) await ScanAsync();
                if (Updater.IsNewer(rel.AppVersion, AppVersion))
                {
                    _updateText.Text = $"Multi Engine {rel.AppVersion} is available (you have {AppVersion}).";
                    _updateButton.Enabled = true;
                    _updateButton.Text = "Update now";
                    _updateBar.Visible = true;
                }
            }
            finally { _checking = false; }
        }

        private async Task SelfUpdateAsync()
        {
            if (_release?.AppUrl == null || _busy) return;
            _busy = true;
            _updateButton.Enabled = false;
            var progress = new Progress<int>(p => _updateButton.Text = $"Downloading {p}%");
            try
            {
                string exe = Application.ExecutablePath;
                bool ok = await Task.Run(() => Updater.SelfUpdate(_release.AppUrl, exe, progress));
                if (ok) { Close(); return; }
                Warn("Multi Engine can't replace itself in this folder. The download page will open: save the new version over the old one.");
                Process.Start(new ProcessStartInfo(_release.Url) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                Warn("Update failed: " + e.Message);
            }
            finally
            {
                _busy = false;
                _updateButton.Enabled = true;
                _updateButton.Text = "Update now";
            }
        }

        private async Task ScanAsync()
        {
            if (_busy) return;
            _refresh.Enabled = false;
            _summary.Text = "Scanning your game libraries…";
            try
            {
                var folders = Settings.LoadFolders();
                _games = await Task.Run(() => Detector.Detect(DetectorOptions.Defaults(folders)));
            }
            catch (Exception e)
            {
                _games = new List<InstalledGame>();
                _summary.Text = "Scan failed: " + e.Message;
            }
            _refresh.Enabled = true;
            RenderCards();
        }

        private void RenderCards()
        {
            int supported = _games.Count(g => g.Supported != null);
            _summary.Text = _games.Count == 0
                ? "No games found yet."
                : $"{_games.Count} game{(_games.Count == 1 ? "" : "s")} found  ·  {supported} with co-op available";

            var shown = _showAll.Checked ? _games : _games.Where(g => g.Supported != null).ToList();

            _grid.SuspendLayout();
            foreach (Control c in _grid.Controls.Cast<Control>().ToList()) c.Dispose();
            _grid.Controls.Clear();
            foreach (var game in shown)
            {
                var card = new GameCard(game, _scale);
                card.InstallClicked += async (s, e) => await InstallAsync((GameCard)s);
                card.UninstallClicked += async (s, e) => await UninstallAsync((GameCard)s);
                card.RemoveClicked += async (s, e) =>
                {
                    Settings.RemoveFolder(((GameCard)s).Game.AddedFolder ?? ((GameCard)s).Game.InstallDir);
                    await ScanAsync();
                };
                _grid.Controls.Add(card);
                _ = LoadBannerAsync(card);
            }
            _grid.ResumeLayout();

            _empty.Visible = shown.Count == 0;
            _grid.Visible = shown.Count > 0;
        }

        private async Task LoadBannerAsync(GameCard card)
        {
            if (card.Game.SteamAppId == 0) return;
            await _bannerGate.WaitAsync();
            try
            {
                var image = await Task.Run(() =>
                {
                    string file = Banners.FindLocal(card.Game) ?? Banners.Download(card.Game.SteamAppId);
                    if (file == null) return null;
                    try
                    {
                        // Load from memory so the file isn't kept locked.
                        using (var ms = new MemoryStream(File.ReadAllBytes(file)))
                        using (var img = Image.FromStream(ms))
                            return (Image)new Bitmap(img);
                    }
                    catch (Exception) { return null; }
                });
                if (image != null && !card.IsDisposed) card.SetBanner(image);
            }
            finally { _bannerGate.Release(); }
        }

        private async Task AddFolderAsync()
        {
            using (var dlg = new FolderBrowserDialog
            {
                Description = "Pick the game's folder (the one with the game's .exe), or a folder that contains several games.",
                ShowNewFolderButton = false,
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                Settings.AddFolder(dlg.SelectedPath);
            }
            await ScanAsync();
        }

        private async Task InstallAsync(GameCard card)
        {
            var game = card.Game;
            var pkg = game.Supported;
            if (pkg == null || _busy) return;

            if (PackageInstaller.IsGameRunning(pkg))
            {
                Warn($"{pkg.Name} is running. Close the game first, then press Install again.");
                return;
            }

            string foreign = PackageInstaller.ForeignLoader(game.InstallDir);
            // A package that itself ships BepInEx 5 (old Mono games) shares that loader: no clash to warn about.
            if (foreign != null && pkg.Loader.StartsWith(foreign, StringComparison.OrdinalIgnoreCase)) foreign = null;
            if (foreign != null && MessageBox.Show(this,
                    $"This game already has {foreign} installed. Multi Engine needs {pkg.Loader}, and the two can't run together.\n\nInstall anyway? Mods made for {foreign} will stop loading.",
                    "Multi Engine", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            _busy = true;
            card.SetBusy(true, "Installing…");
            try
            {
                var progress = new Progress<int>(card.SetProgress);
                await Task.Run(() =>
                {
                    if (pkg.PackageUrl != null)
                    {
                        // a newer package from the latest GitHub release
                        string file = Updater.FetchPackage(pkg, progress);
                        using (var zip = File.OpenRead(file))
                            PackageInstaller.Install(game.InstallDir, pkg, zip, progress);
                        return;
                    }
                    using (var zip = typeof(MainForm).Assembly.GetManifestResourceStream(pkg.PackageResource))
                    {
                        if (zip == null) throw new FileNotFoundException("The co-op package is missing from this app. Download the installer again.");
                        PackageInstaller.Install(game.InstallDir, pkg, zip, progress);
                    }
                });
                card.SetBusy(false);
                card.RefreshStatus();
                MessageBox.Show(this,
                    $"Co-op {pkg.ModVersion} is installed in {pkg.Name}.\n\n{pkg.FirstLaunchNote}\n\nIn game: {pkg.Controls}\n\nYour friend needs to install the same version.",
                    "Installed", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (NeedsAdminException)
            {
                card.SetBusy(false);
                card.RefreshStatus();
                OfferAdminRestart(game.InstallDir);
            }
            catch (IOException e)
            {
                card.SetBusy(false);
                card.RefreshStatus();
                Warn("A file in the game folder is in use, so the install stopped. Close the game (and Steam's \"verifying\" if it's running) and try again.\n\n" + e.Message);
            }
            catch (Exception e)
            {
                card.SetBusy(false);
                card.RefreshStatus();
                Warn("Install failed: " + e.Message);
            }
            finally { _busy = false; }
        }

        private async Task UninstallAsync(GameCard card)
        {
            var game = card.Game;
            if (game.Supported == null || _busy) return;
            if (PackageInstaller.IsGameRunning(game.Supported))
            {
                Warn($"{game.Supported.Name} is running. Close the game first.");
                return;
            }
            if (MessageBox.Show(this, $"Remove co-op from {game.Name}? The game goes back to single-player.", "Multi Engine",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            _busy = true;
            card.SetBusy(true, "Removing…");
            try
            {
                await Task.Run(() => PackageInstaller.Uninstall(game.InstallDir));
                card.SetBusy(false);
                card.RefreshStatus();
            }
            catch (NeedsAdminException)
            {
                card.SetBusy(false);
                OfferAdminRestart(game.InstallDir);
            }
            catch (Exception e)
            {
                card.SetBusy(false);
                card.RefreshStatus();
                Warn("Couldn't remove co-op: " + e.Message);
            }
            finally { _busy = false; }
        }

        private void OfferAdminRestart(string folder)
        {
            if (MessageBox.Show(this,
                    $"Windows needs administrator permission to change files in:\n{folder}\n\nRestart Multi Engine as administrator?",
                    "Multi Engine", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
                return;
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath) { Verb = "runas", UseShellExecute = true });
                Close();
            }
            catch (Win32Exception) { /* the person said no to the UAC prompt */ }
        }

        private void Warn(string text) =>
            MessageBox.Show(this, text, "Multi Engine", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
