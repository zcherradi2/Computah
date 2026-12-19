using System.Drawing;
using System.Drawing.Drawing2D;
using WF = System.Windows.Forms;

namespace Assist;

/// The tray menu (Windows Forms) in Computah's dark look, matching Theme.xaml: set once for every menu strip.
static class TrayTheme
{
    static readonly Color Bg = Color.FromArgb(0x20, 0x21, 0x29);
    static readonly Color Fg = Color.FromArgb(0xEC, 0xEC, 0xEE);
    static readonly Color Muted = Color.FromArgb(0x8C, 0x8C, 0x96);
    static readonly Color Hover = Color.FromArgb(0x24, 0x3B, 0x46);   // the cyan highlight over the dark card
    static readonly Color Accent = Color.FromArgb(0x5C, 0xE1, 0xFF);
    static readonly Color Line = Color.FromArgb(0x3A, 0x3B, 0x44);

    public static void Apply() => WF.ToolStripManager.Renderer = new Renderer();

    sealed class Colors : WF.ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Bg;
        public override Color MenuBorder => Line;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Bg;
        public override Color CheckBackground => Hover;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Hover;
        public override Color ButtonSelectedBorder => Hover;
    }

    sealed class Renderer : WF.ToolStripProfessionalRenderer
    {
        public Renderer() : base(new Colors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(WF.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Fg : Muted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(WF.ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item?.Enabled == false ? Muted : Fg;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(WF.ToolStripItemImageRenderEventArgs e)
        {
            // a cyan check mark instead of the boxed default
            var r = e.ImageRectangle;
            using var pen = new Pen(Accent, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float x = r.X + r.Width * 0.18f, y = r.Y + r.Height * 0.52f;
            e.Graphics.DrawLines(pen, new[]
            {
                new PointF(x, y),
                new PointF(r.X + r.Width * 0.42f, r.Y + r.Height * 0.74f),
                new PointF(r.X + r.Width * 0.84f, r.Y + r.Height * 0.28f),
            });
        }
    }
}
