using System.Drawing.Drawing2D;

namespace QuickVoice;

/// <summary>
/// Tiny floating status pill that never steals focus from the target application.
/// Adapts dynamically to Windows Light/Dark theme and caches GDI resources.
/// </summary>
internal sealed class StatusOverlay : Form
{
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTopMost = 0x00000008;
    private const int CornerRadius = 18;
    private const int MaxTextWidth = 560;
    private const float LevelRepaintEpsilon = 0.03f;

    private readonly System.Windows.Forms.Timer _hideTimer = new();
    private readonly Pen _borderPen;
    private readonly SolidBrush _barBrush;
    private readonly SolidBrush _accentBrush;

    private ThemePalette _palette;
    private string _text = "";
    private float _level;
    private bool _showBars;
    private Size _lastRegionSize = Size.Empty;

    public StatusOverlay(ThemePalette palette)
    {
        _palette = palette;
        _borderPen = new Pen(palette.Border, 1.2f);
        _barBrush = new SolidBrush(palette.AudioBar);
        _accentBrush = new SolidBrush(palette.Recording);

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = palette.Surface;
        ForeColor = palette.Text;
        Opacity = 0.94;
        Size = new Size(200, 42);
        Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Regular);

        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Hide();
        };
    }

    public void ApplyTheme(ThemePalette palette)
    {
        _palette = palette;
        BackColor = palette.Surface;
        ForeColor = palette.Text;
        _borderPen.Color = palette.Border;
        _barBrush.Color = palette.AudioBar;
        if (Visible) Invalidate();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExNoActivate | WsExToolWindow | WsExTopMost;
            return cp;
        }
    }

    public void ShowRecording(string text, float level = 0f)
    {
        _hideTimer.Stop();
        _accentBrush.Color = _palette.Recording;
        _level = level;
        UpdateContent(text, showBars: true);
    }

    public void UpdateLevel(float level)
    {
        if (Math.Abs(level - _level) < LevelRepaintEpsilon) return;
        _level = level;
        if (Visible) Invalidate();
    }

    public void ShowProcessing(string text = "Recognizing...")
    {
        _hideTimer.Stop();
        _accentBrush.Color = _palette.Processing;
        _level = 0f;
        UpdateContent(text, showBars: false);
    }

    public void ShowDone(string text, int durationMs = 900)
    {
        ShowTimed(text, _palette.Done, durationMs);
    }

    public void ShowError(string text, int durationMs = 2200)
    {
        ShowTimed(text, _palette.Recording, durationMs);
    }

    public void HideImmediate()
    {
        _hideTimer.Stop();
        Hide();
    }

    private void ShowTimed(string text, Color color, int durationMs)
    {
        _accentBrush.Color = color;
        _level = 0f;
        UpdateContent(text, showBars: false);
        _hideTimer.Stop();
        _hideTimer.Interval = durationMs;
        _hideTimer.Start();
    }

    private void UpdateContent(string text, bool showBars)
    {
        _text = FitDisplayTail(text);
        _showBars = showBars;

        var measured = TextRenderer.MeasureText(
            _text,
            Font,
            new Size(MaxTextWidth, 0),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix
        );
        var extra = showBars ? 38 : 14;
        var targetSize = new Size(
            Math.Min(Math.Max(measured.Width + 46 + extra, 140), 640),
            Math.Max(42, measured.Height + 20)
        );

        if (targetSize != Size) Size = targetSize;

        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var targetLocation = new Point(area.Left + (area.Width - Width) / 2, area.Bottom - Height - 36);
        if (Location != targetLocation) Location = targetLocation;

        if (_lastRegionSize != Size)
        {
            _lastRegionSize = Size;
            using var path = RoundedRect(new Rectangle(0, 0, Width, Height), CornerRadius);
            var oldRegion = Region;
            Region = new Region(path);
            oldRegion?.Dispose();
        }

        if (!Visible) Show();
        Invalidate();
    }

    private string FitDisplayTail(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var full = TextRenderer.MeasureText(text, Font, new Size(int.MaxValue, 0), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        if (full.Width <= MaxTextWidth) return text;

        // Keep the newest spoken words visible during long streaming dictation.
        var lo = 1;
        var hi = text.Length;
        var best = text;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var candidate = "..." + text.Substring(text.Length - mid);
            var sz = TextRenderer.MeasureText(candidate, Font, new Size(int.MaxValue, 0), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            if (sz.Width <= MaxTextWidth)
            {
                best = candidate;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var path = RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), CornerRadius))
        {
            g.DrawPath(_borderPen, path);
        }

        g.FillEllipse(_accentBrush, 16, (Height - 10) / 2, 10, 10);

        if (_showBars)
        {
            const int bars = 3;
            for (var i = 0; i < bars; i++)
            {
                var scale = Math.Min(Math.Max(_level * (1.2f - i * 0.25f) + 0.15f, 0.15f), 1.0f);
                var bh = (int)(scale * 16);
                g.FillRectangle(_barBrush, Width - 18 - (bars - 1 - i) * 6, (Height - bh) / 2, 3, bh);
            }
        }

        const int textLeft = 34;
        var textRect = new Rectangle(textLeft, 0, Width - textLeft - 34, Height);
        TextRenderer.DrawText(
            g,
            _text,
            Font,
            textRect,
            _palette.Text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix
        );
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hideTimer.Dispose();
            _borderPen.Dispose();
            _barBrush.Dispose();
            _accentBrush.Dispose();
            Font.Dispose();
        }
        base.Dispose(disposing);
    }
}
