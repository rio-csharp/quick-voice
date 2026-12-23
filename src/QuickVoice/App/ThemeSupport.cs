using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace QuickVoice;

internal readonly record struct ThemePalette(
    bool IsLight,
    Color Surface,
    Color Border,
    Color Text,
    Color MutedText,
    Color Hover,
    Color Separator,
    Color AudioBar,
    Color Recording,
    Color Processing,
    Color Done
);

/// <summary>
/// Reads Windows app theme (Light/Dark) and supplies cohesive colors for the overlay and tray menu.
/// </summary>
internal static class ThemeManager
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    private static readonly Color AccentRed = Color.FromArgb(248, 81, 73);
    private static readonly Color AccentAmber = Color.FromArgb(245, 166, 35);
    private static readonly Color AccentGreen = Color.FromArgb(46, 160, 67);

    public static readonly ThemePalette Dark = new(
        IsLight: false,
        Surface: Color.FromArgb(28, 28, 32),
        Border: Color.FromArgb(68, 255, 255, 255),
        Text: Color.FromArgb(245, 245, 247),
        MutedText: Color.FromArgb(156, 156, 166),
        Hover: Color.FromArgb(48, 48, 56),
        Separator: Color.FromArgb(54, 54, 62),
        AudioBar: Color.FromArgb(200, 255, 255, 255),
        Recording: AccentRed,
        Processing: AccentAmber,
        Done: AccentGreen
    );

    public static readonly ThemePalette Light = new(
        IsLight: true,
        Surface: Color.FromArgb(249, 249, 251),
        Border: Color.FromArgb(42, 0, 0, 0),
        Text: Color.FromArgb(28, 28, 32),
        MutedText: Color.FromArgb(110, 110, 120),
        Hover: Color.FromArgb(232, 232, 238),
        Separator: Color.FromArgb(218, 218, 226),
        AudioBar: Color.FromArgb(180, 28, 28, 32),
        Recording: Color.FromArgb(217, 56, 49),
        Processing: Color.FromArgb(210, 132, 12),
        Done: Color.FromArgb(30, 138, 54)
    );

    public static ThemePalette GetCurrent() => IsLightTheme() ? Light : Dark;

    private static bool IsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, writable: false);
            var raw = key?.GetValue(AppsUseLightThemeValue);
            if (raw is int value) return value != 0;
        }
        catch
        {
            // Default to dark theme when registry read fails.
        }
        return false;
    }
}

/// <summary>
/// Lightweight WinForms tray menu renderer synchronized with the active Windows Light/Dark palette.
/// </summary>
internal sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
{
    private readonly ThemePalette _palette;

    public ThemedMenuRenderer(ThemePalette palette) : base(new ThemedColorTable(palette))
    {
        _palette = palette;
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(_palette.Surface);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        var rect = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
        using var brush = new SolidBrush(_palette.Hover);
        using var path = BuildRoundedRect(rect, 4);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? _palette.Text : _palette.MutedText;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var y = e.Item.Height / 2;
        using var pen = new Pen(_palette.Separator, 1f);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = e.ImageRectangle;
        using var pen = new Pen(_palette.Text, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLines(pen,
        [
            new Point(r.Left + 3, r.Top + r.Height / 2),
            new Point(r.Left + r.Width / 2 - 1, r.Bottom - 4),
            new Point(r.Right - 3, r.Top + 4)
        ]);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = _palette.MutedText;
        base.OnRenderArrow(e);
    }

    private static GraphicsPath BuildRoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class ThemedColorTable(ThemePalette p) : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => p.Surface;
        public override Color ImageMarginGradientBegin => p.Surface;
        public override Color ImageMarginGradientMiddle => p.Surface;
        public override Color ImageMarginGradientEnd => p.Surface;
        public override Color MenuBorder => p.Separator;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => p.Hover;
        public override Color SeparatorDark => p.Separator;
        public override Color SeparatorLight => p.Separator;
    }
}
