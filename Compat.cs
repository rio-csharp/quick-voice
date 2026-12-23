using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
#if NETFRAMEWORK
using System.Net;
using System.Web.Script.Serialization;
#else
using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
#endif

#if NETFRAMEWORK
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}
#endif

namespace QuickVoice
{

internal static class RuntimeCompat
{
    public static void InitializeApp()
    {
#if NETFRAMEWORK
        // Ensure TLS 1.2 is enabled for DashScope wss:// on older Windows configurations.
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
#else
        ApplicationConfiguration.Initialize();
#endif
    }

    public static string? GetProcessPath()
    {
#if NETFRAMEWORK
        try { return Process.GetCurrentProcess().MainModule?.FileName; }
        catch { return null; }
#else
        return Environment.ProcessPath;
#endif
    }

    public static void MoveOverwrite(string source, string destination)
    {
#if NETFRAMEWORK
        if (File.Exists(destination)) File.Delete(destination);
        File.Move(source, destination);
#else
        File.Move(source, destination, overwrite: true);
#endif
    }

    public static bool ContainsIgnoreCase(string source, string value)
    {
#if NETFRAMEWORK
        return source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
#else
        return source.Contains(value, StringComparison.OrdinalIgnoreCase);
#endif
    }

    public static string ReplaceIgnoreCase(string source, string from, string to)
    {
#if NETFRAMEWORK
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(from)) return source;
        var idx = source.IndexOf(from, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return source;

        var sb = new System.Text.StringBuilder(source.Length);
        var pos = 0;
        while (idx >= 0)
        {
            sb.Append(source, pos, idx - pos);
            sb.Append(to);
            pos = idx + from.Length;
            idx = source.IndexOf(from, pos, StringComparison.OrdinalIgnoreCase);
        }
        sb.Append(source, pos, source.Length - pos);
        return sb.ToString();
#else
        return source.Replace(from, to, StringComparison.OrdinalIgnoreCase);
#endif
    }

    public static async Task WaitWithTimeoutAsync(Task task, TimeSpan timeout, CancellationToken ct)
    {
#if NETFRAMEWORK
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delayTask = Task.Delay(timeout, delayCts.Token);
        var finished = await Task.WhenAny(task, delayTask);
        delayCts.Cancel();
        if (finished != task)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"Operation timed out after {timeout.TotalSeconds:0.#}s.");
        }
        await task;
#else
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        await task.WaitAsync(timeoutCts.Token);
#endif
    }

#if NETFRAMEWORK
    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();
#endif
}

/// <summary>
/// Zero-dependency byte buffer pool backed by ArrayPool on modern .NET and bounded ConcurrentBag buckets on net48.
/// </summary>
internal static class ByteBufferPool
{
#if NETFRAMEWORK
    private static readonly ConcurrentBag<byte[]> SmallBucket = new(); // <= 4 KB
    private static readonly ConcurrentBag<byte[]> LargeBucket = new(); // <= 32 KB
    private const int SmallSize = 4096;
    private const int LargeSize = 32768;
    private const int MaxRetainedPerBucket = 64;

    public static byte[] Rent(int minimumLength)
    {
        if (minimumLength <= SmallSize && SmallBucket.TryTake(out var small)) return small;
        if (minimumLength <= LargeSize && LargeBucket.TryTake(out var large)) return large;
        return new byte[minimumLength <= SmallSize ? SmallSize : minimumLength <= LargeSize ? LargeSize : minimumLength];
    }

    public static void Return(byte[] buffer)
    {
        if (buffer.Length == SmallSize && SmallBucket.Count < MaxRetainedPerBucket) SmallBucket.Add(buffer);
        else if (buffer.Length == LargeSize && LargeBucket.Count < MaxRetainedPerBucket) LargeBucket.Add(buffer);
    }
#else
    public static byte[] Rent(int minimumLength) => ArrayPool<byte>.Shared.Rent(minimumLength);
    public static void Return(byte[] buffer) => ArrayPool<byte>.Shared.Return(buffer);
#endif
}

/// <summary>
/// Minimal single-reader unbounded async queue matching Channel semantics on both net10.0 and net48.
/// </summary>
internal sealed class AsyncQueue<T>
{
#if NETFRAMEWORK
    private readonly ConcurrentQueue<T> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private volatile bool _completed;

    public bool TryWrite(T item)
    {
        if (_completed) return false;
        _queue.Enqueue(item);
        _signal.Release();
        return true;
    }

    public void Complete()
    {
        if (_completed) return;
        _completed = true;
        _signal.Release();
    }

    public bool TryRead(out T item) => _queue.TryDequeue(out item!);

    public async Task<bool> WaitToReadAsync(CancellationToken ct)
    {
        while (true)
        {
            if (!_queue.IsEmpty) return true;
            if (_completed) return false;
            await _signal.WaitAsync(ct);
        }
    }
#else
    private readonly Channel<T> _channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    public bool TryWrite(T item) => _channel.Writer.TryWrite(item);
    public void Complete() => _channel.Writer.TryComplete();
    public bool TryRead(out T item) => _channel.Reader.TryRead(out item!);
    public ValueTask<bool> WaitToReadAsync(CancellationToken ct) => _channel.Reader.WaitToReadAsync(ct);
#endif
}

internal sealed class AsrMessage
{
    public string? Event { get; init; }
    public string? ErrorMessage { get; init; }
    public string Text { get; init; } = "";
    public bool SentenceEnd { get; init; }
    public int? Duration { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
}

internal static class JsonCompat
{
#if NETFRAMEWORK
    private static readonly JavaScriptSerializer Serializer = new() { MaxJsonLength = int.MaxValue };

    public static AppConfig? DeserializeConfig(string json)
    {
        var dict = Serializer.Deserialize<Dictionary<string, object?>>(json);
        if (dict == null) return null;
        var cfg = new AppConfig
        {
            ApiKey = GetString(dict, "api_key") ?? "",
            WsUrl = GetString(dict, "ws_url") ?? AppConfig.DefaultWsUrl,
            Model = GetString(dict, "model") ?? AppConfig.DefaultQwenId,
            Hotkey = GetString(dict, "hotkey") ?? "RControlKey",
            Language = GetString(dict, "language") ?? UiStrings.SettingAuto,
            HoldThresholdMs = GetInt(dict, "hold_threshold_ms") ?? 120,
            PreRollMs = GetInt(dict, "pre_roll_ms") ?? 250,
            RestoreClipboard = GetBool(dict, "restore_clipboard") ?? true,
            ClipboardRestoreDelayMs = GetInt(dict, "clipboard_restore_delay_ms") ?? 180,
            MaxSilenceSeconds = GetInt(dict, "max_silence_seconds") ?? 20,
            Models = ParseModels(dict)
        };
        return cfg;
    }

    public static string SerializeConfig(AppConfig cfg)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine($"  \"api_key\": {Serializer.Serialize(cfg.ApiKey)},");
        sb.AppendLine($"  \"ws_url\": {Serializer.Serialize(cfg.WsUrl)},");
        sb.AppendLine($"  \"model\": {Serializer.Serialize(cfg.Model)},");
        sb.AppendLine("  \"models\": [");
        for (var i = 0; i < cfg.Models.Count; i++)
        {
            var m = cfg.Models[i];
            var comma = i < cfg.Models.Count - 1 ? "," : "";
            sb.AppendLine("    {");
            sb.AppendLine($"      \"id\": {Serializer.Serialize(m.Id)},");
            sb.AppendLine($"      \"name\": {Serializer.Serialize(m.Name)},");
            sb.AppendLine($"      \"description\": {Serializer.Serialize(m.Description)},");
            sb.AppendLine($"      \"ws_url\": {Serializer.Serialize(m.WsUrl)},");
            sb.AppendLine($"      \"api_key\": {Serializer.Serialize(m.ApiKey)}");
            sb.AppendLine($"    }}{comma}");
        }
        sb.AppendLine("  ],");
        sb.AppendLine($"  \"hotkey\": {Serializer.Serialize(cfg.Hotkey)},");
        sb.AppendLine($"  \"language\": {Serializer.Serialize(cfg.Language)},");
        sb.AppendLine($"  \"hold_threshold_ms\": {cfg.HoldThresholdMs},");
        sb.AppendLine($"  \"pre_roll_ms\": {cfg.PreRollMs},");
        sb.AppendLine($"  \"restore_clipboard\": {Serializer.Serialize(cfg.RestoreClipboard)},");
        sb.AppendLine($"  \"clipboard_restore_delay_ms\": {cfg.ClipboardRestoreDelayMs},");
        sb.AppendLine($"  \"max_silence_seconds\": {cfg.MaxSilenceSeconds}");
        sb.Append("}");
        return sb.ToString();
    }

    private static List<ModelProfile> ParseModels(Dictionary<string, object?> root)
    {
        var result = new List<ModelProfile>();
        if (!root.TryGetValue("models", out var raw) || raw is not System.Collections.IEnumerable items || raw is string)
        {
            return result;
        }
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> d) continue;
            result.Add(new ModelProfile
            {
                Id = GetString(d, "id") ?? "",
                Name = GetString(d, "name") ?? "",
                Description = GetString(d, "description") ?? "",
                WsUrl = GetString(d, "ws_url") ?? "",
                ApiKey = GetString(d, "api_key") ?? ""
            });
        }
        return result;
    }

    public static string BuildRunTaskJson(string taskId, string model, int sampleRate)
    {
        var payload = new Dictionary<string, object>
        {
            ["header"] = new Dictionary<string, object>
            {
                ["action"] = "run-task",
                ["task_id"] = taskId,
                ["streaming"] = "duplex"
            },
            ["payload"] = new Dictionary<string, object>
            {
                ["task_group"] = "audio",
                ["task"] = "asr",
                ["function"] = "recognition",
                ["model"] = model,
                ["parameters"] = new Dictionary<string, object>
                {
                    ["format"] = "pcm",
                    ["sample_rate"] = sampleRate
                },
                ["input"] = new Dictionary<string, object>()
            }
        };
        return Serializer.Serialize(payload);
    }

    public static string BuildFinishTaskJson(string taskId)
    {
        var payload = new Dictionary<string, object>
        {
            ["header"] = new Dictionary<string, object>
            {
                ["action"] = "finish-task",
                ["task_id"] = taskId,
                ["streaming"] = "duplex"
            },
            ["payload"] = new Dictionary<string, object>
            {
                ["input"] = new Dictionary<string, object>()
            }
        };
        return Serializer.Serialize(payload);
    }

    public static bool TryParseAsrMessage(string json, out AsrMessage? message, out string? error)
    {
        message = null;
        error = null;
        try
        {
            var root = Serializer.Deserialize<Dictionary<string, object?>>(json);
            if (root == null) return false;
            var header = GetDict(root, "header");
            var payload = GetDict(root, "payload");
            var output = GetDict(payload, "output");
            var sentence = GetDict(output, "sentence");
            var usage = GetDict(payload, "usage");

            message = new AsrMessage
            {
                Event = GetString(header, "event"),
                ErrorMessage = GetString(header, "error_message"),
                Text = GetString(sentence, "text") ?? "",
                SentenceEnd = GetBool(sentence, "sentence_end") ?? false,
                Duration = GetInt(usage, "duration"),
                InputTokens = GetInt(usage, "input_tokens"),
                OutputTokens = GetInt(usage, "output_tokens")
            };
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static Dictionary<string, object?>? GetDict(Dictionary<string, object?>? dict, string key) =>
        dict != null && dict.TryGetValue(key, out var val) && val is Dictionary<string, object?> child ? child : null;

    private static string? GetString(Dictionary<string, object?>? dict, string key) =>
        dict != null && dict.TryGetValue(key, out var val) && val != null ? Convert.ToString(val) : null;

    private static int? GetInt(Dictionary<string, object?>? dict, string key)
    {
        if (dict == null || !dict.TryGetValue(key, out var val) || val == null) return null;
        try { return Convert.ToInt32(val); } catch { return null; }
    }

    private static bool? GetBool(Dictionary<string, object?>? dict, string key)
    {
        if (dict == null || !dict.TryGetValue(key, out var val) || val == null) return null;
        try { return Convert.ToBoolean(val); } catch { return null; }
    }
#else
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static AppConfig? DeserializeConfig(string json) => JsonSerializer.Deserialize<AppConfig>(json, Options);

    public static string SerializeConfig(AppConfig cfg) => JsonSerializer.Serialize(cfg, Options);

    public static string BuildRunTaskJson(string taskId, string model, int sampleRate)
    {
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["action"] = "run-task",
                ["task_id"] = taskId,
                ["streaming"] = "duplex"
            },
            ["payload"] = new JsonObject
            {
                ["task_group"] = "audio",
                ["task"] = "asr",
                ["function"] = "recognition",
                ["model"] = model,
                ["parameters"] = new JsonObject
                {
                    ["format"] = "pcm",
                    ["sample_rate"] = sampleRate
                },
                ["input"] = new JsonObject()
            }
        };
        return JsonSerializer.Serialize(payload);
    }

    public static string BuildFinishTaskJson(string taskId)
    {
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["action"] = "finish-task",
                ["task_id"] = taskId,
                ["streaming"] = "duplex"
            },
            ["payload"] = new JsonObject
            {
                ["input"] = new JsonObject()
            }
        };
        return JsonSerializer.Serialize(payload);
    }

    public static bool TryParseAsrMessage(string json, out AsrMessage? message, out string? error)
    {
        message = null;
        error = null;
        try
        {
            var root = JsonNode.Parse(json);
            if (root == null) return false;
            var header = root["header"];
            var payload = root["payload"];
            var sentence = payload?["output"]?["sentence"];
            var usage = payload?["usage"];

            message = new AsrMessage
            {
                Event = header?["event"]?.GetValue<string>(),
                ErrorMessage = header?["error_message"]?.GetValue<string>(),
                Text = sentence?["text"]?.GetValue<string>() ?? "",
                SentenceEnd = sentence?["sentence_end"]?.GetValue<bool>() ?? false,
                Duration = usage?["duration"]?.GetValue<int>(),
                InputTokens = usage?["input_tokens"]?.GetValue<int>(),
                OutputTokens = usage?["output_tokens"]?.GetValue<int>()
            };
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }
#endif
}
}
