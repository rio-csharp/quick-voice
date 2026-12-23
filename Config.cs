#if !NETFRAMEWORK
using System.Text.Json.Serialization;
#endif

namespace QuickVoice;

internal sealed class ModelProfile
{
#if !NETFRAMEWORK
    [JsonPropertyName("id")]
#endif
    public string Id { get; set; } = "";

#if !NETFRAMEWORK
    [JsonPropertyName("name")]
#endif
    public string Name { get; set; } = "";

#if !NETFRAMEWORK
    [JsonPropertyName("description")]
#endif
    public string Description { get; set; } = "";

#if !NETFRAMEWORK
    [JsonPropertyName("ws_url")]
#endif
    public string WsUrl { get; set; } = "";

#if !NETFRAMEWORK
    [JsonPropertyName("api_key")]
#endif
    public string ApiKey { get; set; } = "";

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}

internal sealed class AppConfig
{
    public const string DefaultQwenId = "qwen-audio-3.1-asr-flash-message";
    public const string DefaultFunId = "fun-asr-realtime-2026-02-28";
    public const string DefaultWsUrl = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";

#if !NETFRAMEWORK
    [JsonPropertyName("api_key")]
#endif
    public string ApiKey { get; set; } = "";

#if !NETFRAMEWORK
    [JsonPropertyName("ws_url")]
#endif
    public string WsUrl { get; set; } = DefaultWsUrl;

#if !NETFRAMEWORK
    [JsonPropertyName("model")]
#endif
    public string Model { get; set; } = DefaultQwenId;

#if !NETFRAMEWORK
    [JsonPropertyName("models")]
#endif
    public List<ModelProfile> Models { get; set; } = CreateDefaultModels();

#if !NETFRAMEWORK
    [JsonPropertyName("hotkey")]
#endif
    public string Hotkey { get; set; } = "RControlKey";

#if !NETFRAMEWORK
    [JsonPropertyName("language")]
#endif
    public string Language { get; set; } = UiStrings.SettingAuto;

#if !NETFRAMEWORK
    [JsonPropertyName("hold_threshold_ms")]
#endif
    public int HoldThresholdMs { get; set; } = 120;

#if !NETFRAMEWORK
    [JsonPropertyName("pre_roll_ms")]
#endif
    public int PreRollMs { get; set; } = 250;

#if !NETFRAMEWORK
    [JsonPropertyName("restore_clipboard")]
#endif
    public bool RestoreClipboard { get; set; } = true;

#if !NETFRAMEWORK
    [JsonPropertyName("clipboard_restore_delay_ms")]
#endif
    public int ClipboardRestoreDelayMs { get; set; } = 180;

#if !NETFRAMEWORK
    [JsonPropertyName("max_silence_seconds")]
#endif
    public int MaxSilenceSeconds { get; set; } = 20;

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");
    public static string ReplacePath => Path.Combine(AppContext.BaseDirectory, "replace.txt");
    public static string LogPath => Path.Combine(AppContext.BaseDirectory, "quick-voice.log");

    public static List<ModelProfile> CreateDefaultModels() =>
    [
        new ModelProfile
        {
            Id = DefaultQwenId,
            Name = "Qwen3.1 Message",
            Description = "~0.29 CNY/hr, built-in filler cleanup, final text only (~380ms after release)"
        },
        new ModelProfile
        {
            Id = DefaultFunId,
            Name = "Fun-ASR Realtime",
            Description = "~1.19 CNY/hr, live streaming interim text, fastest (~260ms after release)"
        }
    ];

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonCompat.DeserializeConfig(json);
                if (cfg != null)
                {
                    var needsMigration = cfg.Models == null || cfg.Models.Count == 0
                        || !RuntimeCompat.ContainsIgnoreCase(json, "\"models\"")
                        || !RuntimeCompat.ContainsIgnoreCase(json, "\"max_silence_seconds\"");
                    cfg.Normalize();
                    // Upgrade older configs automatically so users can see and edit all options.
                    if (needsMigration) cfg.Save();
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"Failed to load config.json, using defaults: {ex.Message}");
        }

        var fallback = new AppConfig();
        fallback.Save();
        return fallback;
    }

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(WsUrl) ||
            !Uri.TryCreate(WsUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            AppLog.Write("Invalid or non-TLS ws_url (wss:// required); falling back to default endpoint.");
            WsUrl = DefaultWsUrl;
        }

        Models = (Models ?? [])
            .Where(m => m != null && !string.IsNullOrWhiteSpace(m.Id))
            .Select(m => new ModelProfile
            {
                Id = m.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(m.Name) ? m.Id.Trim() : m.Name.Trim(),
                Description = (m.Description ?? "").Trim(),
                WsUrl = (m.WsUrl ?? "").Trim(),
                ApiKey = (m.ApiKey ?? "").Trim()
            })
            .ToList();

        if (Models.Count == 0)
        {
            Models = CreateDefaultModels();
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            Model = Models[0].Id;
        }
        else
        {
            Model = Model.Trim();
            // Ensure an active custom model ID stays visible in the tray menu.
            if (!Models.Any(m => string.Equals(m.Id, Model, StringComparison.OrdinalIgnoreCase)))
            {
                Models.Add(new ModelProfile { Id = Model, Name = Model });
            }
        }

        if (!string.Equals(Language, UiStrings.SettingAuto, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Language, UiStrings.SettingZh, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Language, UiStrings.SettingEn, StringComparison.OrdinalIgnoreCase))
        {
            Language = UiStrings.SettingAuto;
        }
        else
        {
            Language = Language.ToLowerInvariant();
        }

        if (string.IsNullOrWhiteSpace(Hotkey)) Hotkey = "RControlKey";
        HoldThresholdMs = Math.Min(Math.Max(HoldThresholdMs, 30), 600);
        PreRollMs = Math.Min(Math.Max(PreRollMs, 0), 1000);
        ClipboardRestoreDelayMs = Math.Min(Math.Max(ClipboardRestoreDelayMs, 80), 1000);
        // 0 disables silence auto-stop; otherwise clamp to a sensible range (5s - 300s).
        MaxSilenceSeconds = MaxSilenceSeconds <= 0 ? 0 : Math.Min(Math.Max(MaxSilenceSeconds, 5), 300);
    }

    public ModelProfile GetActiveModelProfile()
    {
        return Models.FirstOrDefault(m => string.Equals(m.Id, Model, StringComparison.OrdinalIgnoreCase))
            ?? Models[0];
    }

    public string ResolveWsUrl(ModelProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.WsUrl)) return profile.WsUrl;
        return WsUrl;
    }

    public string ResolveApiKey(ModelProfile? profile = null)
    {
        if (profile != null && !string.IsNullOrWhiteSpace(profile.ApiKey))
        {
            return profile.ApiKey.Trim();
        }
        var envKey = Environment.GetEnvironmentVariable("DASHSCOPE_API_KEY");
        if (!string.IsNullOrWhiteSpace(envKey)) return envKey.Trim();
        return ApiKey.Trim();
    }

    /// <summary>
    /// Atomic write (temp file + rename) so a crash mid-save cannot corrupt config.json.
    /// </summary>
    public void Save()
    {
        try
        {
            Normalize();
            var json = JsonCompat.SerializeConfig(this);
            var tmpPath = ConfigPath + ".tmp";
            File.WriteAllText(tmpPath, json);
            RuntimeCompat.MoveOverwrite(tmpPath, ConfigPath);
        }
        catch (Exception ex)
        {
            AppLog.Write($"Failed to save config.json: {ex.Message}");
        }
    }
}

internal sealed class ReplaceDictionary
{
    private DateTime _lastWriteUtc = DateTime.MinValue;
    private (string From, string To)[] _rules = [];

    public string Apply(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        ReloadIfChanged();

        var rules = _rules;
        if (rules.Length == 0) return input;

        var result = input;
        foreach (var (from, to) in rules)
        {
            if (RuntimeCompat.ContainsIgnoreCase(result, from))
            {
                result = RuntimeCompat.ReplaceIgnoreCase(result, from, to);
            }
        }
        return result;
    }

    private void ReloadIfChanged()
    {
        try
        {
            var path = AppConfig.ReplacePath;
            if (!File.Exists(path))
            {
                if (_rules.Length != 0) _rules = [];
                return;
            }

            var writeUtc = File.GetLastWriteTimeUtc(path);
            if (writeUtc == _lastWriteUtc) return;
            _lastWriteUtc = writeUtc;

            var list = new List<(string From, string To)>();
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var from = line.Substring(0, eq).Trim();
                var to = line.Substring(eq + 1).Trim();
                if (from.Length > 0) list.Add((from, to));
            }
            // Longer patterns first so partial phrases do not clobber longer matches.
            list.Sort((a, b) => b.From.Length.CompareTo(a.From.Length));
            _rules = list.ToArray();
        }
        catch (Exception ex)
        {
            AppLog.Write($"Failed to read replace.txt: {ex.Message}");
        }
    }
}

internal static class AppLog
{
    private const long MaxLogBytes = 2 * 1024 * 1024; // 2 MB cap
    private static readonly object Sync = new();

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                var path = AppConfig.LogPath;
                if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
                {
                    RuntimeCompat.MoveOverwrite(path, path + ".old");
                }
                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
                File.AppendAllText(path, line);
            }
        }
        catch
        {
            // Never crash the input tool because of logging.
        }
    }
}
