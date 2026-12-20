using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using MultiEngine.Installer.Core;

namespace MultiEngine.Installer
{
    internal sealed class GameCard : Panel
    {
        public InstalledGame Game { get; }

        public event EventHandler InstallClicked;
        public event EventHandler UninstallClicked;
        public event EventHandler RemoveClicked;

        private readonly float _scale;
        private readonly PictureBox _banner;
        private readonly Label _status;
        private readonly Label _controls;
        private readonly ProgressBar _progress;
        private readonly Button _primary;
        private readonly Button _play;
        private readonly Button _more;
        private readonly ToolStripMenuItem _uninstallItem;

        private int S(int px) => (int)Math.Round(px * _scale);

        public GameCard(InstalledGame game, float scale)
        {
            Game = game;
            _scale = scale;
            DoubleBuffered = true;
            BackColor = Theme.Card;
            Size = new Size(S(340), S(334));
            Margin = new Padding(S(10));

            _banner = new PictureBox
            {
                Location = new Point(0, 0),
                Size = new Size(S(340), S(159)),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.FromArgb(12, 13, 16),
                Image = Placeholder(game, S(340), S(159)),
            };

            int x = S(14), w = S(340) - 2 * S(14), y = S(159) + S(12);

            var name = new Label
            {
                Text = game.Name,
                Font = Theme.Semibold(12f),
                ForeColor = Theme.Text,
                Location = new Point(x, y),
                Size = new Size(w, S(26)),
                AutoEllipsis = true,
            };
            y += S(27);

            var meta = new Label
            {
                Text = SourceText(game),
                Font = Theme.Font(9f),
                ForeColor = Theme.Muted,
                Location = new Point(x, y),
                Size = new Size(w, S(18)),
                AutoEllipsis = true,
            };
            y += S(19);

            var path = new Label
            {
                Text = game.InstallDir,
                Font = Theme.Font(8f),
                ForeColor = Theme.Muted,
                Location = new Point(x, y),
                Size = new Size(w, S(17)),
                AutoEllipsis = true,
            };
            new ToolTip().SetToolTip(path, game.InstallDir);
            y += S(24);

            _status = new Label
            {
                Font = Theme.Semibold(9.5f),
                Location = new Point(x, y),
                Size = new Size(w, S(20)),
                AutoEllipsis = true,
            };
            _progress = new ProgressBar
            {
                Location = new Point(x, y + S(3)),
                Size = new Size(w, S(14)),
                Visible = false,
                Style = ProgressBarStyle.Continuous,
            };
            y += S(21);

            _controls = new Label
            {
                Font = Theme.Font(8.5f),
                ForeColor = Theme.Muted,
                Location = new Point(x, y),
                Size = new Size(w, S(18)),
                AutoEllipsis = true,
            };

            int by = S(334) - S(14) - S(36);
            _primary = Theme.MakeButton("Install co-op", primary: true);
            _primary.Location = new Point(x, by);
            _primary.Size = new Size(S(170), S(36));
            _primary.Click += (s, e) => InstallClicked?.Invoke(this, EventArgs.Empty);

            _play = Theme.MakeButton("Play", primary: false);
            _play.Location = new Point(x + S(178), by);
            _play.Size = new Size(S(84), S(36));
            _play.Click += (s, e) => Play();

            _more = Theme.MakeButton("•••", primary: false);
            _more.Location = new Point(x + S(270), by);
            _more.Size = new Size(w - S(270), S(36));

            var menu = new ContextMenuStrip { ShowImageMargin = false };
            menu.Items.Add("Open game folder", null, (s, e) => OpenFolder());
            _uninstallItem = new ToolStripMenuItem("Remove co-op from this game", null, (s, e) => UninstallClicked?.Invoke(this, EventArgs.Empty));
            menu.Items.Add(_uninstallItem);
            if (game.Source == GameSource.Folder)
                menu.Items.Add("Remove from this list", null, (s, e) => RemoveClicked?.Invoke(this, EventArgs.Empty));
            _more.Click += (s, e) => menu.Show(_more, new Point(0, _more.Height));

            Controls.AddRange(new Control[] { _banner, name, meta, path, _progress, _status, _controls, _primary, _play, _more });
            RefreshStatus();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _banner.Image?.Dispose();
            base.Dispose(disposing);
        }

        public void SetBanner(Image image)
        {
            if (image == null) return;
            var old = _banner.Image;
            _banner.Image = Game.Supported == null ? Desaturate(image) : image;
            old?.Dispose();
        }

        public void SetBusy(bool busy, string text = null)
        {
            _primary.Enabled = !busy && Game.Supported != null;
            _more.Enabled = !busy;
            _progress.Visible = busy;
            _progress.Value = 0;
            _status.Visible = !busy;
            if (busy && text != null) _controls.Text = text;
        }

        public void SetProgress(int percent) => _progress.Value = Math.Max(0, Math.Min(100, percent));

        public void RefreshStatus()
        {
            var g = Game.Supported;
            _controls.Text = "";
            if (g == null)
            {
                _status.Text = "No co-op package for this game yet";
                _status.ForeColor = Theme.Muted;
                _primary.Text = "Not supported yet";
                _primary.Enabled = false;
                _primary.BackColor = Theme.Button;
                _uninstallItem.Visible = false;
                return;
            }

            var status = PackageInstaller.GetStatus(Game.InstallDir, g, out string installed);
            _uninstallItem.Visible = PackageInstaller.ReadState(Game.InstallDir) != null;
            _primary.Enabled = true;
            switch (status)
            {
                case InstallStatus.NotInstalled:
                    _status.Text = $"Co-op {g.ModVersion} ready to install";
                    _status.ForeColor = Theme.Text;
                    _primary.Text = "Install co-op";
                    _controls.Text = "Adds " + g.Loader + " and the Multi Engine mod";
                    break;
                case InstallStatus.UpdateAvailable:
                    _status.Text = $"Update available: {installed} → {g.ModVersion}";
                    _status.ForeColor = Theme.Warn;
                    _primary.Text = "Update co-op";
                    _controls.Text = "Both players need the same version";
                    break;
                case InstallStatus.Installed:
                    _status.Text = $"✔ Co-op {installed} installed";
                    _status.ForeColor = Theme.Good;
                    _primary.Text = "Reinstall";
                    _controls.Text = g.Controls;
                    break;
                case InstallStatus.NewerInstalled:
                    _status.Text = $"Co-op {installed} installed (newer than this app's {g.ModVersion})";
                    _status.ForeColor = Theme.Good;
                    _primary.Text = $"Install {g.ModVersion}";
                    _controls.Text = g.Controls;
                    break;
            }
            _primary.BackColor = status == InstallStatus.Installed || status == InstallStatus.NewerInstalled ? Theme.Button : Theme.Accent;
        }

        private void Play()
        {
            try
            {
                if (Game.Source == GameSource.Steam && Game.SteamAppId != 0)
                    Shell("steam://rungameid/" + Game.SteamAppId);
                else if (Game.Source == GameSource.Epic && !string.IsNullOrEmpty(Game.EpicAppName))
                    Shell("com.epicgames.launcher://apps/" + Uri.EscapeDataString(Game.EpicAppName) + "?action=launch&silent=true");
                else
                {
                    string exe = FindExe(Game);
                    if (exe == null) { OpenFolder(); return; }
                    Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Game.InstallDir, UseShellExecute = true });
                }
            }
            catch (Exception e)
            {
                MessageBox.Show(FindForm(), "Couldn't start the game: " + e.Message, "Multi Engine", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenFolder()
        {
            try { Shell(Game.InstallDir); } catch (Exception) { }
        }

        private static void Shell(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

        private static string SourceText(InstalledGame g)
        {
            string src = g.Source == GameSource.Steam ? "Steam" : g.Source == GameSource.Epic ? "Epic Games" : "Added folder";
            return g.IsDemo ? src + "  ·  Demo" : src;
        }

        internal static string FindExe(InstalledGame g)
        {
            try
            {
                if (g.Supported != null)
                {
                    string known = Path.Combine(g.InstallDir, g.Supported.ExeName);
                    if (File.Exists(known)) return known;
                }
                return Directory.GetFiles(g.InstallDir, "*.exe")
                    .Where(f =>
                    {
                        string n = Path.GetFileName(f).ToLowerInvariant();
                        return !n.Contains("crash") && !n.Contains("unins") && !n.Contains("setup") && !n.Contains("redist") && !n.Contains("launcherhelper");
                    })
                    .OrderByDescending(f => new FileInfo(f).Length)
                    .FirstOrDefault();
            }
            catch (Exception) { return null; }
        }

        private static Image Placeholder(InstalledGame game, int width, int height)
        {
            var bmp = new Bitmap(width, height);
            using (var gfx = Graphics.FromImage(bmp))
            using (var bg = new LinearGradientBrush(new Rectangle(0, 0, width, height), Color.FromArgb(48, 22, 26), Color.FromArgb(16, 17, 22), 35f))
            {
                gfx.SmoothingMode = SmoothingMode.AntiAlias;
                gfx.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                gfx.FillRectangle(bg, 0, 0, width, height);

                Icon icon = null;
                try
                {
                    string exe = FindExe(game);
                    if (exe != null) icon = Icon.ExtractAssociatedIcon(exe);
                }
                catch (Exception) { }

                int iconSize = height / 3;
                if (icon != null)
                {
                    using (icon)
                    using (var ib = icon.ToBitmap())
                        gfx.DrawImage(ib, new Rectangle((width - iconSize) / 2, height / 6, iconSize, iconSize));
                }

                using (var f = new Font("Segoe UI Semibold", height / 11f))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                {
                    var rect = icon != null
                        ? new RectangleF(8, height / 6f + iconSize + 4, width - 16, height - (height / 6f + iconSize + 4) - 6)
                        : new RectangleF(8, 0, width - 16, height);
                    gfx.DrawString(game.Name, f, new SolidBrush(Color.FromArgb(220, 230, 230, 235)), rect, sf);
                }
            }
            return game.Supported == null ? Desaturate(bmp) : bmp;
        }

        private static Image Desaturate(Image src)
        {
            var dst = new Bitmap(src.Width, src.Height);
            var m = new ColorMatrix(new[]
            {
                new[] { .3f, .3f, .3f, 0, 0 },
                new[] { .59f, .59f, .59f, 0, 0 },
                new[] { .11f, .11f, .11f, 0, 0 },
                new float[] { 0, 0, 0, .75f, 0 },
                new float[] { 0, 0, 0, 0, 1 },
            });
            using (var attrs = new ImageAttributes())
            using (var gfx = Graphics.FromImage(dst))
            {
                attrs.SetColorMatrix(m);
                gfx.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
            }
            if (!ReferenceEquals(dst, src)) src.Dispose();
            return dst;
        }
    }
}
