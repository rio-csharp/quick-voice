using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace QuickVoice;

/// <summary>
/// Owns the system tray icon, themed context menu, dynamic model items, and file openers.
/// </summary>
internal sealed class TrayController : IDisposable
{
    private readonly Func<AppConfig> _getConfig;
    private readonly Func<UiStrings> _getStrings;
    private readonly Func<ThemePalette> _getTheme;
    private readonly Action _onMenuOpening;
    private readonly Action<ModelProfile> _onSelectModel;
    private readonly Action<string> _onSelectLanguage;
    private readonly Action _onToggleAutoStart;
    private readonly Action _onReconnectMic;
    private readonly Action _onExit;

    private readonly Icon _icon;
    private readonly IntPtr _iconHandle;
    private readonly NotifyIcon _notifyIcon;
    private int _disposed;

    public TrayController(
        Func<AppConfig> getConfig,
        Func<UiStrings> getStrings,
        Func<ThemePalette> getTheme,
        Action onMenuOpening,
        Action<ModelProfile> onSelectModel,
        Action<string> onSelectLanguage,
        Action onToggleAutoStart,
        Action onReconnectMic,
        Action onExit)
    {
        _getConfig = getConfig;
        _getStrings = getStrings;
        _getTheme = getTheme;
        _onMenuOpening = onMenuOpening;
        _onSelectModel = onSelectModel;
        _onSelectLanguage = onSelectLanguage;
        _onToggleAutoStart = onToggleAutoStart;
        _onReconnectMic = onReconnectMic;
        _onExit = onExit;

        (_icon, _iconHandle) = CreateTrayIcon();
        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = _getStrings().TrayTooltip,
            ContextMenuStrip = BuildMenu(),
            Visible = true
        };
    }

    public void Rebuild()
    {
        var oldMenu = _notifyIcon.ContextMenuStrip;
        _notifyIcon.Text = _getStrings().TrayTooltip;
        _notifyIcon.ContextMenuStrip = BuildMenu();
        oldMenu?.Dispose();
    }

    private ContextMenuStrip BuildMenu()
    {
        var config = _getConfig();
        var strings = _getStrings();
        var theme = _getTheme();

        var menu = new ContextMenuStrip
        {
            Renderer = new ThemedMenuRenderer(theme),
            BackColor = theme.Surface,
            ForeColor = theme.Text,
            ShowImageMargin = true,
            ShowItemToolTips = true
        };
        menu.Opening += (_, _) => _onMenuOpening();

        menu.Items.Add(new ToolStripMenuItem(strings.Header(config.Hotkey)) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        foreach (var profile in config.Models)
        {
            var captured = profile;
            menu.Items.Add(new ToolStripMenuItem(captured.DisplayName, null, (_, _) => _onSelectModel(captured))
            {
                Checked = string.Equals(config.Model, captured.Id, StringComparison.OrdinalIgnoreCase),
                ToolTipText = string.IsNullOrWhiteSpace(captured.Description) ? captured.Id : $"{captured.Id}\n{captured.Description}"
            });
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem(strings.AutoStart, null, (_, _) => _onToggleAutoStart())
        {
            Checked = AutoStartManager.IsEnabled()
        });
        menu.Items.Add(strings.RestartMic, null, (_, _) => _onReconnectMic());

        var langMenu = new ToolStripMenuItem(strings.LanguageMenu);
        langMenu.DropDownItems.Add(CreateLanguageItem(strings.LanguageAuto, UiStrings.SettingAuto, config.Language));
        langMenu.DropDownItems.Add(CreateLanguageItem(strings.LanguageZh, UiStrings.SettingZh, config.Language));
        langMenu.DropDownItems.Add(CreateLanguageItem(strings.LanguageEn, UiStrings.SettingEn, config.Language));
        if (langMenu.DropDown is ToolStripDropDownMenu dropDown)
        {
            dropDown.Renderer = menu.Renderer;
            dropDown.BackColor = theme.Surface;
            dropDown.ForeColor = theme.Text;
        }
        menu.Items.Add(langMenu);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(strings.OpenReplace, null, (_, _) => OpenFile(AppConfig.ReplacePath));
        menu.Items.Add(strings.OpenConfig, null, (_, _) => OpenFile(AppConfig.ConfigPath));
        menu.Items.Add(strings.OpenLog, null, (_, _) => OpenFile(AppConfig.LogPath));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(strings.Exit, null, (_, _) => _onExit());
        return menu;
    }

    private ToolStripMenuItem CreateLanguageItem(string label, string setting, string activeSetting)
    {
        return new ToolStripMenuItem(label, null, (_, _) => _onSelectLanguage(setting))
        {
            Checked = string.Equals(activeSetting, setting, StringComparison.OrdinalIgnoreCase)
        };
    }

    private void OpenFile(string path)
    {
        try
        {
            if (!File.Exists(path)) File.WriteAllText(path, "");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"{_getStrings().OpenFailedPrefix}{ex.Message}", "QuickVoice", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static (Icon Icon, IntPtr Handle) CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(37, 99, 235));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var fg = new SolidBrush(Color.White);
            g.FillRectangle(fg, 12, 7, 8, 13);
            g.FillEllipse(fg, 12, 5, 8, 6);
            g.FillEllipse(fg, 12, 16, 8, 6);
            using var pen = new Pen(Color.White, 2.2f);
            g.DrawArc(pen, 9, 13, 14, 11, 0, 180);
            g.DrawLine(pen, 16, 24, 16, 27);
            g.DrawLine(pen, 12, 27, 20, 27);
        }
        var handle = bmp.GetHicon();
        return (Icon.FromHandle(handle), handle);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _icon.Dispose();
        if (_iconHandle != IntPtr.Zero) DestroyIcon(_iconHandle);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
