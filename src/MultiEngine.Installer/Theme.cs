using System.Drawing;
using System.Windows.Forms;

namespace MultiEngine.Installer
{
    internal static class Theme
    {
        public static readonly Color Background = Color.FromArgb(18, 20, 24);
        public static readonly Color Header = Color.FromArgb(24, 26, 32);
        public static readonly Color Card = Color.FromArgb(30, 33, 41);
        public static readonly Color CardHover = Color.FromArgb(38, 42, 53);
        public static readonly Color Text = Color.FromArgb(234, 235, 240);
        public static readonly Color Muted = Color.FromArgb(139, 144, 160);
        public static readonly Color Accent = Color.FromArgb(214, 69, 61);
        public static readonly Color AccentHover = Color.FromArgb(232, 92, 84);
        public static readonly Color Good = Color.FromArgb(62, 207, 142);
        public static readonly Color Warn = Color.FromArgb(240, 180, 41);
        public static readonly Color Button = Color.FromArgb(48, 52, 64);
        public static readonly Color ButtonHover = Color.FromArgb(62, 67, 82);

        public static Font Font(float size, FontStyle style = FontStyle.Regular) => new Font("Segoe UI", size, style);
        public static Font Semibold(float size) => new Font("Segoe UI Semibold", size, FontStyle.Regular);

        public static Button MakeButton(string text, bool primary)
        {
            var b = new Button
            {
                Text = text,
                FlatStyle = FlatStyle.Flat,
                BackColor = primary ? Accent : Button,
                ForeColor = Text,
                Font = Semibold(9.5f),
                Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false,
                TabStop = true,
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = primary ? AccentHover : ButtonHover;
            b.FlatAppearance.MouseDownBackColor = primary ? Accent : Button;
            return b;
        }
    }
}
