using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace QuickVoice;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, "QuickVoice.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            var strings = new UiStrings(AppConfig.Load().Language);
            MessageBox.Show(strings.AlreadyRunning, "QuickVoice", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        RuntimeCompat.InitializeApp();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
            AppLog.Write($"[UI exception] {e.Exception.GetType().Name}: {e.Exception.Message}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Write($"[Unobserved task exception] {e.Exception.GetBaseException().Message}");
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Write($"[Fatal unhandled exception] terminating={e.IsTerminating} {e.ExceptionObject}");

        Application.Run(new VoiceAppContext());
    }
}

internal sealed class VoiceAppContext : ApplicationContext
{
    private const int LevelUpdateIntervalMs = 65;
    private const int WatchdogMissThreshold = 2;
    private const float SpeechLevelThreshold = 0.06f; // ~ -38 dBFS normalized RMS

    private readonly ReplaceDictionary _replacer = new();
    private readonly GlobalHotkeyHook _hotkey;
    private readonly StatusOverlay _overlay;
    private readonly NotifyIcon _tray;
    private readonly Icon _trayIcon;
    private readonly IntPtr _trayIconHandle;
    private readonly SynchronizationContext _uiSync;
    private readonly System.Windows.Forms.Timer _holdTimer = new();
    private readonly System.Windows.Forms.Timer _watchdogTimer = new();

    private AppConfig _config;
    private DateTime _configLastWriteUtc = DateTime.MinValue;
    private ThemePalette _theme;
    private UiStrings _strings;
    private AudioCapture _audio;
    private DashScopeAsrSession? _activeSession;
    private List<AudioChunk>? _pendingChunks;
    private Task _finalizeChain = Task.CompletedTask;
    private bool _keyHeld;
    private bool _sessionStarted;
    private volatile bool _speechDetectedInSession;
    private int _watchdogMissCount;
    private long _lastSpeechTicks;
    private DateTime _lastLevelUpdate = DateTime.MinValue;

    public VoiceAppContext()
    {
        _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _config = AppConfig.Load();
        _configLastWriteUtc = GetConfigTimestampUtc();
        _strings = new UiStrings(_config.Language);
        _theme = ThemeManager.GetCurrent();
        _overlay = new StatusOverlay(_theme);
        _audio = new AudioCapture(_config.PreRollMs);
        _hotkey = new GlobalHotkeyHook(_config.Hotkey);

        (_trayIcon, _trayIconHandle) = CreateTrayIcon();
        _tray = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = _strings.TrayTooltip,
            ContextMenuStrip = BuildTrayMenu(),
            Visible = true
        };

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _holdTimer.Interval = _config.HoldThresholdMs;
        _holdTimer.Tick += (_, _) => OnHoldThresholdReached();

        _watchdogTimer.Interval = 1000;
        _watchdogTimer.Tick += (_, _) => OnWatchdogTick();
        _watchdogTimer.Start();

        _hotkey.HoldStarted += () => _uiSync.Post(_ => OnHotkeyDown(), null);
        _hotkey.HoldReleased += () => _uiSync.Post(_ => OnHotkeyUp("key-up"), null);

        try
        {
            _audio.Start();
            _hotkey.Install();
            AppLog.Write($"QuickVoice started | model={_config.Model} | hotkey={_config.Hotkey} | lang={_strings.Language}");
        }
        catch (Exception ex)
        {
            AppLog.Write($"Startup failed: {ex}");
            MessageBox.Show(ex.Message, _strings.StartupFailedTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
            ExitThread();
        }
    }

    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip
        {
            Renderer = new ThemedMenuRenderer(_theme),
            BackColor = _theme.Surface,
            ForeColor = _theme.Text,
            ShowImageMargin = true,
            ShowItemToolTips = true
        };
        menu.Opening += (_, _) =>
        {
            if (ReloadConfigIfChanged())
            {
                _uiSync.Post(_ => RebuildTrayMenu(), null);
            }
        };

        menu.Items.Add(new ToolStripMenuItem(_strings.Header(_config.Hotkey)) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        // Populate models dynamically from config.json so users can add/edit/remove any model.
        foreach (var profile in _config.Models)
        {
            var item = new ToolStripMenuItem(profile.DisplayName, null, (_, _) => SwitchModel(profile))
            {
                Checked = string.Equals(_config.Model, profile.Id, StringComparison.OrdinalIgnoreCase),
                ToolTipText = string.IsNullOrWhiteSpace(profile.Description) ? profile.Id : $"{profile.Id}\n{profile.Description}"
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add(new ToolStripMenuItem(_strings.AutoStart, null, (_, _) => ToggleAutoStart())
        {
            Checked = AutoStartManager.IsEnabled()
        });
        menu.Items.Add(_strings.RestartMic, null, (_, _) => RestartAudioCapture());

        var langMenu = new ToolStripMenuItem(_strings.LanguageMenu);
        langMenu.DropDownItems.Add(CreateLanguageItem(_strings.LanguageAuto, UiStrings.SettingAuto));
        langMenu.DropDownItems.Add(CreateLanguageItem(_strings.LanguageZh, UiStrings.SettingZh));
        langMenu.DropDownItems.Add(CreateLanguageItem(_strings.LanguageEn, UiStrings.SettingEn));
        if (langMenu.DropDown is ToolStripDropDownMenu dropDown)
        {
            dropDown.Renderer = menu.Renderer;
            dropDown.BackColor = _theme.Surface;
            dropDown.ForeColor = _theme.Text;
        }
        menu.Items.Add(langMenu);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_strings.OpenReplace, null, (_, _) => OpenFile(AppConfig.ReplacePath));
        menu.Items.Add(_strings.OpenConfig, null, (_, _) => OpenFile(AppConfig.ConfigPath));
        menu.Items.Add(_strings.OpenLog, null, (_, _) => OpenFile(AppConfig.LogPath));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_strings.Exit, null, (_, _) => ExitThread());
        return menu;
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

    private bool ReloadConfigIfChanged()
    {
        var currentUtc = GetConfigTimestampUtc();
        if (currentUtc == _configLastWriteUtc || currentUtc == DateTime.MinValue) return false;
        _configLastWriteUtc = currentUtc;

        var reloaded = AppConfig.Load();
        var oldHotkey = _config.Hotkey;
        var oldLang = _config.Language;
        _config = reloaded;

        _holdTimer.Interval = _config.HoldThresholdMs;
        if (!string.Equals(oldHotkey, _config.Hotkey, StringComparison.OrdinalIgnoreCase))
        {
            _hotkey.UpdateHotkey(_config.Hotkey);
            AppLog.Write($"Hotkey reloaded: {_config.Hotkey}");
        }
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
            RebuildTrayMenu();
            AppLog.Write($"Theme updated: {(_theme.IsLight ? "Light" : "Dark")}");
        }, null);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        // Delay slightly after wake so audio endpoints finish re-enumerating.
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            _uiSync.Post(_ => RestartAudioCapture(showToast: false), null);
        });
    }

    private ToolStripMenuItem CreateLanguageItem(string label, string setting)
    {
        return new ToolStripMenuItem(label, null, (_, _) => SwitchLanguage(setting))
        {
            Checked = string.Equals(_config.Language, setting, StringComparison.OrdinalIgnoreCase)
        };
    }

    private void RebuildTrayMenu()
    {
        var oldMenu = _tray.ContextMenuStrip;
        _tray.Text = _strings.TrayTooltip;
        _tray.ContextMenuStrip = BuildTrayMenu();
        oldMenu?.Dispose();
    }

    private void SwitchLanguage(string setting)
    {
        _config.Language = setting;
        _config.Save();
        _configLastWriteUtc = GetConfigTimestampUtc();
        _strings = new UiStrings(_config.Language);
        RebuildTrayMenu();
        AppLog.Write($"Language switched: setting={setting}, resolved={_strings.Language}");
        _overlay.ShowDone(_strings.LanguageSwitched, 1100);
    }

    private void SwitchModel(ModelProfile profile)
    {
        _config.Model = profile.Id;
        _config.Save();
        _configLastWriteUtc = GetConfigTimestampUtc();
        RebuildTrayMenu();
        AppLog.Write($"Model switched: {profile.Id}");
        _overlay.ShowDone(_strings.SwitchedToModel(profile.DisplayName), 1100);
    }

    private void ToggleAutoStart()
    {
        if (AutoStartManager.Toggle(out var enabled, out _))
        {
            RebuildTrayMenu();
            _overlay.ShowDone(enabled ? _strings.AutoStartEnabled : _strings.AutoStartDisabled, 1100);
        }
        else
        {
            _overlay.ShowError(_strings.AutoStartFailed);
        }
    }

    private void RestartAudioCapture(bool showToast = true)
    {
        try
        {
            OnHotkeyCancelled("mic-reconnect");
            _audio.Dispose();
            _audio = new AudioCapture(_config.PreRollMs);
            _audio.Start();
            if (showToast) _overlay.ShowDone(_strings.MicReconnected, 1100);
        }
        catch (Exception ex)
        {
            AppLog.Write($"Failed to reconnect microphone: {ex.Message}");
            if (showToast) _overlay.ShowError(_strings.MicReconnectFailed);
        }
    }

    private void OnWatchdogTick()
    {
        if (!_keyHeld)
        {
            _watchdogMissCount = 0;
            return;
        }
        if (!_hotkey.IsPhysicallyDown())
        {
            _watchdogMissCount++;
            // Require two consecutive misses so transient focus/page redraw glitches do not cut off speech.
            if (_watchdogMissCount >= WatchdogMissThreshold)
            {
                _watchdogMissCount = 0;
                OnHotkeyUp("watchdog-missed-keyup");
            }
        }
        else
        {
            _watchdogMissCount = 0;
            // Never cut off active long speech; stop only after continuous silence (e.g. key stuck under an object).
            if (_config.MaxSilenceSeconds > 0)
            {
                var lastSpeech = new DateTime(Interlocked.Read(ref _lastSpeechTicks), DateTimeKind.Utc);
                if ((DateTime.UtcNow - lastSpeech).TotalSeconds >= _config.MaxSilenceSeconds)
                {
                    if (_speechDetectedInSession)
                    {
                        OnHotkeyUp($"silence-timeout-{_config.MaxSilenceSeconds}s");
                    }
                    else
                    {
                        OnHotkeyCancelled($"silence-no-speech-{_config.MaxSilenceSeconds}s");
                        _overlay.ShowDone(_strings.NoSpeech, 700);
                    }
                }
            }
        }
    }

    private void OnHotkeyDown()
    {
        if (_keyHeld) return;
        if (ReloadConfigIfChanged()) RebuildTrayMenu();

        var profile = _config.GetActiveModelProfile();
        var apiKey = _config.ResolveApiKey(profile);
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase))
        {
            _overlay.ShowError(_strings.MissingApiKey);
            return;
        }

        _keyHeld = true;
        _watchdogMissCount = 0;
        _speechDetectedInSession = false;
        Interlocked.Exchange(ref _lastSpeechTicks, DateTime.UtcNow.Ticks);
        _sessionStarted = false;
        _pendingChunks = [];

        var preRoll = _audio.BeginSession(OnAudioChunk, OnAudioLevel);
        if (preRoll.Length > 0) _pendingChunks.Add(preRoll);

        _holdTimer.Start();
    }

    private void OnHoldThresholdReached()
    {
        _holdTimer.Stop();
        if (!_keyHeld || _sessionStarted) return;

        _sessionStarted = true;
        var profile = _config.GetActiveModelProfile();
        var wsUrl = _config.ResolveWsUrl(profile);
        var apiKey = _config.ResolveApiKey(profile);

        DashScopeAsrSession? session = null;
        session = new DashScopeAsrSession(
            wsUrl,
            apiKey,
            profile.Id,
            interim => _uiSync.Post(_ =>
            {
                if (_activeSession == session && _keyHeld)
                {
                    _overlay.ShowRecording(interim, 0.4f);
                }
            }, null)
        );
        _activeSession = session;

        if (_pendingChunks != null)
        {
            foreach (var chunk in _pendingChunks)
            {
                session.EnqueueAudio(chunk);
            }
            _pendingChunks = null;
        }

        _overlay.ShowRecording(_strings.Recording, 0.1f);
        AppLog.Write($"Recording started | model={profile.Id}");
    }

    private void OnAudioChunk(AudioChunk chunk)
    {
        if (_activeSession != null)
        {
            _activeSession.EnqueueAudio(chunk);
        }
        else if (_pendingChunks != null)
        {
            _pendingChunks.Add(chunk);
        }
        else
        {
            chunk.Return();
        }
    }

    private void OnAudioLevel(float level)
    {
        var now = DateTime.UtcNow;
        if (level >= SpeechLevelThreshold)
        {
            _speechDetectedInSession = true;
            Interlocked.Exchange(ref _lastSpeechTicks, now.Ticks);
        }
        if ((now - _lastLevelUpdate).TotalMilliseconds < LevelUpdateIntervalMs) return;
        _lastLevelUpdate = now;
        _uiSync.Post(_ =>
        {
            if (_keyHeld && _sessionStarted) _overlay.UpdateLevel(level);
        }, null);
    }

    private void OnHotkeyUp(string reason)
    {
        if (!_keyHeld) return;
        var session = ResetCaptureState(cancelActive: false);
        if (session == null) return;

        session.MarkReleased();
        _overlay.ShowProcessing(_strings.Processing);
        if (reason != "key-up")
        {
            AppLog.Write($"Recording ended | reason={reason}");
        }

        // Chain finalization in strict order so back-to-back dictations never drop or paste out of order.
        var previous = _finalizeChain;
        _finalizeChain = FinalizeSessionOrderedAsync(previous, session);
    }

    private void OnHotkeyCancelled(string reason)
    {
        if (!_keyHeld) return;
        var hadSession = _sessionStarted;
        ResetCaptureState(cancelActive: true);
        _overlay.HideImmediate();
        if (hadSession)
        {
            AppLog.Write($"Recording cancelled | reason={reason}");
        }
    }

    private DashScopeAsrSession? ResetCaptureState(bool cancelActive)
    {
        _keyHeld = false;
        _watchdogMissCount = 0;
        _holdTimer.Stop();
        _audio.EndSession();
        ReturnPendingChunks();

        var session = _activeSession;
        _activeSession = null;
        _sessionStarted = false;

        if (cancelActive && session != null)
        {
            session.Cancel();
            session.Dispose();
            return null;
        }
        return session;
    }

    private void ReturnPendingChunks()
    {
        if (_pendingChunks == null) return;
        foreach (var chunk in _pendingChunks) chunk.Return();
        _pendingChunks = null;
    }

    private async Task FinalizeSessionOrderedAsync(Task previous, DashScopeAsrSession session)
    {
        try
        {
            // Run ASR wait concurrently with previous paste, then serialize injection in press order.
            var resultTask = session.WaitForResultAsync();
            try { await previous; } catch { }
            var result = await resultTask;
            var finalText = _replacer.Apply(result.Text);

            if (string.IsNullOrWhiteSpace(finalText))
            {
                if (!_keyHeld) _overlay.ShowDone(_strings.NoSpeech, 700);
                AppLog.Write($"Finished (empty) | connect={result.ConnectMs}ms | started={result.StartedMs}ms | tail={result.TailAfterReleaseMs}ms");
                return;
            }

            await TextInjector.PasteTextAsync(finalText, _config.RestoreClipboard, _config.ClipboardRestoreDelayMs);
            if (!_keyHeld) _overlay.ShowDone($"{result.TailAfterReleaseMs}ms", 850);
            AppLog.Write(
                $"Injected | tail={result.TailAfterReleaseMs}ms | connect={result.ConnectMs}ms | started={result.StartedMs}ms" +
                $" | dur={result.DurationSeconds}s | in={result.InputTokens} | out={result.OutputTokens} | len={finalText.Length}"
            );
        }
        catch (OperationCanceledException)
        {
            if (!_keyHeld) _overlay.HideImmediate();
        }
        catch (Exception ex)
        {
            AppLog.Write($"Recognition failed: {ex.Message}");
            if (!_keyHeld) _overlay.ShowError(ex.Message);
        }
        finally
        {
            session.Dispose();
        }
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
            MessageBox.Show($"{_strings.OpenFailedPrefix}{ex.Message}", "QuickVoice", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static (Icon Icon, IntPtr Handle) CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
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

    protected override void ExitThreadCore()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _holdTimer.Stop();
        _holdTimer.Dispose();
        _watchdogTimer.Stop();
        _watchdogTimer.Dispose();
        _hotkey.Dispose();
        ResetCaptureState(cancelActive: true);
        _audio.Dispose();
        _overlay.Dispose();
        _tray.ContextMenuStrip?.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _trayIcon.Dispose();
        if (_trayIconHandle != IntPtr.Zero) DestroyIcon(_trayIconHandle);
        base.ExitThreadCore();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
