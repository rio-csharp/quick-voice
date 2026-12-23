namespace QuickVoice;

/// <summary>
/// Manages push-to-talk capture lifecycle, silence-based accidental-press guard,
/// key-up recovery watchdog, and pipelined ordered text injection.
/// </summary>
internal sealed class DictationController : IDisposable
{
    private const int LevelUpdateIntervalMs = 65;
    private const int WatchdogIntervalMs = 1000;
    private const int WatchdogMissThreshold = 2;
    private const float SpeechLevelThreshold = 0.06f; // ~ -38 dBFS normalized RMS

    private readonly SynchronizationContext _uiSync;
    private readonly StatusOverlay _overlay;
    private readonly Func<AppConfig> _getConfig;
    private readonly Func<UiStrings> _getStrings;
    private readonly Action _beforeCapture;
    private readonly ReplaceDictionary _replacer = new();
    private readonly GlobalHotkeyHook _hotkey;
    private readonly System.Windows.Forms.Timer _holdTimer = new();
    private readonly System.Windows.Forms.Timer _watchdogTimer = new();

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
    private int _disposed;

    public DictationController(
        SynchronizationContext uiSync,
        StatusOverlay overlay,
        Func<AppConfig> getConfig,
        Func<UiStrings> getStrings,
        Action beforeCapture)
    {
        _uiSync = uiSync;
        _overlay = overlay;
        _getConfig = getConfig;
        _getStrings = getStrings;
        _beforeCapture = beforeCapture;

        var config = _getConfig();
        _audio = new AudioCapture(config.PreRollMs);
        _hotkey = new GlobalHotkeyHook(config.Hotkey);

        _holdTimer.Interval = config.HoldThresholdMs;
        _holdTimer.Tick += (_, _) => OnHoldThresholdReached();

        _watchdogTimer.Interval = WatchdogIntervalMs;
        _watchdogTimer.Tick += (_, _) => OnWatchdogTick();

        _hotkey.HoldStarted += () => _uiSync.Post(_ => OnHotkeyDown(), null);
        _hotkey.HoldReleased += () => _uiSync.Post(_ => OnHotkeyUp("key-up"), null);
    }

    public void Start()
    {
        _audio.Start();
        _hotkey.Install();
        _watchdogTimer.Start();
    }

    public void ApplyConfig(AppConfig config, string previousHotkey)
    {
        _holdTimer.Interval = config.HoldThresholdMs;
        if (!string.Equals(previousHotkey, config.Hotkey, StringComparison.OrdinalIgnoreCase))
        {
            _hotkey.UpdateHotkey(config.Hotkey);
            AppLog.Write($"Hotkey reloaded: {config.Hotkey}");
        }
    }

    public void RestartAudioCapture(bool showToast)
    {
        var strings = _getStrings();
        try
        {
            CancelActive("mic-reconnect");
            _audio.Dispose();
            _audio = new AudioCapture(_getConfig().PreRollMs);
            _audio.Start();
            if (showToast) _overlay.ShowDone(strings.MicReconnected, 1100);
        }
        catch (Exception ex)
        {
            AppLog.Write($"Failed to reconnect microphone: {ex.Message}");
            if (showToast) _overlay.ShowError(strings.MicReconnectFailed);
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
            // Require two consecutive misses so transient focus/redraw glitches do not cut off speech.
            if (_watchdogMissCount >= WatchdogMissThreshold)
            {
                _watchdogMissCount = 0;
                OnHotkeyUp("watchdog-missed-keyup");
            }
            return;
        }

        _watchdogMissCount = 0;
        var maxSilence = _getConfig().MaxSilenceSeconds;
        if (maxSilence <= 0) return;

        var lastSpeech = new DateTime(Interlocked.Read(ref _lastSpeechTicks), DateTimeKind.Utc);
        if ((DateTime.UtcNow - lastSpeech).TotalSeconds < maxSilence) return;

        if (_speechDetectedInSession)
        {
            OnHotkeyUp($"silence-timeout-{maxSilence}s");
        }
        else
        {
            CancelActive($"silence-no-speech-{maxSilence}s");
            _overlay.ShowDone(_getStrings().NoSpeech, 700);
        }
    }

    private void OnHotkeyDown()
    {
        if (_keyHeld) return;
        _beforeCapture();

        var config = _getConfig();
        var profile = config.GetActiveModelProfile();
        var apiKey = config.ResolveApiKey(profile);
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase))
        {
            _overlay.ShowError(_getStrings().MissingApiKey);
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
        var config = _getConfig();
        var profile = config.GetActiveModelProfile();

        DashScopeAsrSession? session = null;
        session = new DashScopeAsrSession(
            config.ResolveWsUrl(profile),
            config.ResolveApiKey(profile),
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
            foreach (var chunk in _pendingChunks) session.EnqueueAudio(chunk);
            _pendingChunks = null;
        }

        _overlay.ShowRecording(_getStrings().Recording, 0.1f);
        AppLog.Write($"Recording started | model={profile.Id}");
    }

    private void OnAudioChunk(AudioChunk chunk)
    {
        if (_activeSession != null) _activeSession.EnqueueAudio(chunk);
        else if (_pendingChunks != null) _pendingChunks.Add(chunk);
        else chunk.Return();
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
        _overlay.ShowProcessing(_getStrings().Processing);
        if (reason != "key-up") AppLog.Write($"Recording ended | reason={reason}");

        // Chain finalization in strict order so back-to-back dictations never drop or paste out of order.
        var previous = _finalizeChain;
        _finalizeChain = FinalizeSessionOrderedAsync(previous, session);
    }

    private void CancelActive(string reason)
    {
        if (!_keyHeld) return;
        var hadSession = _sessionStarted;
        ResetCaptureState(cancelActive: true);
        _overlay.HideImmediate();
        if (hadSession) AppLog.Write($"Recording cancelled | reason={reason}");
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
        var config = _getConfig();
        var strings = _getStrings();
        try
        {
            var resultTask = session.WaitForResultAsync();
            try { await previous; } catch { }
            var result = await resultTask;
            var finalText = _replacer.Apply(result.Text);

            if (string.IsNullOrWhiteSpace(finalText))
            {
                if (!_keyHeld) _overlay.ShowDone(strings.NoSpeech, 700);
                AppLog.Write($"Finished (empty) | connect={result.ConnectMs}ms | started={result.StartedMs}ms | tail={result.TailAfterReleaseMs}ms");
                return;
            }

            await TextInjector.PasteTextAsync(finalText, config.RestoreClipboard, config.ClipboardRestoreDelayMs);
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _holdTimer.Stop();
        _holdTimer.Dispose();
        _watchdogTimer.Stop();
        _watchdogTimer.Dispose();
        _hotkey.Dispose();
        ResetCaptureState(cancelActive: true);
        _audio.Dispose();
    }
}
