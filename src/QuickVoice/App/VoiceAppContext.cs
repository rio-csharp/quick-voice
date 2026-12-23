using Microsoft.Win32;

namespace QuickVoice;

/// <summary>
/// Application shell coordinating configuration hot-reload, theming, power resume, tray UI, and dictation.
/// </summary>
internal sealed class VoiceAppContext : ApplicationContext
{
    private readonly SynchronizationContext _uiSync;
    private readonly StatusOverlay _overlay;
    private readonly TrayController _tray;
    private readonly DictationController _dictation;

    private AppConfig _config;
    private DateTime _configLastWriteUtc;
    private ThemePalette _theme;
    private UiStrings _strings;

    public VoiceAppContext()
    {
        _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _config = AppConfig.Load();
        _configLastWriteUtc = GetConfigTimestampUtc();
        _strings = new UiStrings(_config.Language);
        _theme = ThemeManager.GetCurrent();
        _overlay = new StatusOverlay(_theme);

        _dictation = new DictationController(
            _uiSync,
            _overlay,
            () => _config,
            () => _strings,
            () => { if (ReloadConfigIfChanged()) RefreshTray(); }
        );

        _tray = new TrayController(
            () => _config,
            () => _strings,
            () => _theme,
            onMenuOpening: () => { if (ReloadConfigIfChanged()) _uiSync.Post(_ => RefreshTray(), null); },
            onSelectModel: SwitchModel,
            onSelectLanguage: SwitchLanguage,
            onToggleAutoStart: ToggleAutoStart,
            onReconnectMic: () => _dictation.RestartAudioCapture(showToast: true),
            onExit: ExitThread
        );

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        try
        {
            _dictation.Start();
            AppLog.Write($"QuickVoice started | model={_config.Model} | hotkey={_config.Hotkey} | lang={_strings.Language}");
        }
        catch (Exception ex)
        {
            AppLog.Write($"Startup failed: {ex}");
            MessageBox.Show(ex.Message, _strings.StartupFailedTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
            ExitThread();
        }
    }

    private void RefreshTray() => _tray.Rebuild();

    private void SwitchLanguage(string setting)
    {
        _config.Language = setting;
        _config.Save();
        _configLastWriteUtc = GetConfigTimestampUtc();
        _strings = new UiStrings(_config.Language);
        RefreshTray();
        AppLog.Write($"Language switched: setting={setting}, resolved={_strings.Language}");
        _overlay.ShowDone(_strings.LanguageSwitched, 1100);
    }

    private void SwitchModel(ModelProfile profile)
    {
        _config.Model = profile.Id;
        _config.Save();
        _configLastWriteUtc = GetConfigTimestampUtc();
        RefreshTray();
        AppLog.Write($"Model switched: {profile.Id}");
        _overlay.ShowDone(_strings.SwitchedToModel(profile.DisplayName), 1100);
    }

    private void ToggleAutoStart()
    {
        if (AutoStartManager.Toggle(out var enabled, out _))
        {
            RefreshTray();
            _overlay.ShowDone(enabled ? _strings.AutoStartEnabled : _strings.AutoStartDisabled, 1100);
        }
        else
        {
            _overlay.ShowError(_strings.AutoStartFailed);
        }
    }

    private bool ReloadConfigIfChanged()
    {
        var currentUtc = GetConfigTimestampUtc();
        if (currentUtc == _configLastWriteUtc || currentUtc == DateTime.MinValue) return false;
        _configLastWriteUtc = currentUtc;

        var reloaded = AppConfig.Load();
        var oldHotkey = _config.Hotkey;
        var oldLang = _config.Language;
        _config = reloaded;

        _dictation.ApplyConfig(_config, oldHotkey);
        if (!string.Equals(oldLang, _config.Language, StringComparison.OrdinalIgnoreCase))
        {
            _strings = new UiStrings(_config.Language);
        }
        AppLog.Write($"config.json reloaded | model={_config.Model} | hotkey={_config.Hotkey} | silence={_config.MaxSilenceSeconds}s");
        return true;
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color) return;
        _uiSync.Post(_ =>
        {
            var next = ThemeManager.GetCurrent();
            if (next.IsLight == _theme.IsLight) return;
            _theme = next;
            _overlay.ApplyTheme(_theme);
            RefreshTray();
            AppLog.Write($"Theme updated: {(_theme.IsLight ? "Light" : "Dark")}");
        }, null);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        // Wait briefly after wake so Windows finishes re-enumerating audio devices.
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            _uiSync.Post(_ => _dictation.RestartAudioCapture(showToast: false), null);
        });
    }

    private static DateTime GetConfigTimestampUtc()
    {
        try
        {
            return File.Exists(AppConfig.ConfigPath) ? File.GetLastWriteTimeUtc(AppConfig.ConfigPath) : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _dictation.Dispose();
        _tray.Dispose();
        _overlay.Dispose();
        base.ExitThreadCore();
    }
}
