using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;

namespace QuickVoice;

internal sealed record AsrResult(
    string Text,
    long ConnectMs,
    long StartedMs,
    long TailAfterReleaseMs,
    int? DurationSeconds,
    int? InputTokens,
    int? OutputTokens
);

/// <summary>
/// Streaming duplex WebSocket session for DashScope ASR models.
/// Buffers audio chunks in a pooled async queue immediately while connecting so cold connect jitter never drops speech,
/// and coalesces queued chunks into batched frames when catching up after task-started.
/// </summary>
internal sealed class DashScopeAsrSession : IDisposable
{
    private const int ReceiveBufferSize = 16 * 1024;
    private const int BatchBufferCapacity = 32 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    private readonly string _wsUrl;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly Action<string>? _onInterim;
    private readonly ClientWebSocket _ws = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly AsyncQueue<AudioChunk> _audioQueue = new();
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly string _taskId = Guid.NewGuid().ToString("N");
    private readonly TaskCompletionSource<AsrResult> _resultTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long _connectMs;
    private long _startedMs;
    private long _releaseMs;
    private volatile bool _audioCompleted;
    private int _disposed;

    public DashScopeAsrSession(string wsUrl, string apiKey, string model, Action<string>? onInterim = null)
    {
        _wsUrl = wsUrl;
        _apiKey = apiKey;
        _model = model;
        _onInterim = onInterim;
        _ = RunAsync();
    }

    public void EnqueueAudio(AudioChunk chunk)
    {
        if (chunk.Length == 0 || chunk.Buffer == null) return;
        if (_audioCompleted || _cts.IsCancellationRequested || !_audioQueue.TryWrite(chunk))
        {
            chunk.Return();
        }
    }

    public void MarkReleased()
    {
        if (_audioCompleted) return;
        _audioCompleted = true;
        _releaseMs = _sw.ElapsedMilliseconds;
        _audioQueue.Complete();
    }

    public Task<AsrResult> WaitForResultAsync() => _resultTcs.Task;

    public void Cancel()
    {
        _audioCompleted = true;
        _audioQueue.Complete();
        _cts.Cancel();
        DrainAndReturnQueuedChunks();
        _resultTcs.TrySetCanceled();
    }

    private async Task RunAsync()
    {
        var committedSentences = new List<string>();
        var currentPartial = "";
        int? durationSec = null;
        int? inputTokens = null;
        int? outputTokens = null;
        long finalTextMs = -1;

        try
        {
            if (!Uri.TryCreate(_wsUrl, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Only encrypted wss:// ASR endpoints are allowed.");
            }

            _ws.Options.SetRequestHeader("Authorization", $"bearer {_apiKey}");
            await RuntimeCompat.WaitWithTimeoutAsync(_ws.ConnectAsync(uri, _cts.Token), ConnectTimeout, _cts.Token);
            _connectMs = _sw.ElapsedMilliseconds;

            var startedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var recvTask = ReceiveLoopAsync(
                startedTcs,
                finishedTcs,
                committedSentences,
                partial =>
                {
                    currentPartial = partial;
                    if (_audioCompleted && finalTextMs < 0)
                    {
                        finalTextMs = _sw.ElapsedMilliseconds - _releaseMs;
                    }
                    var combined = JoinText(committedSentences, currentPartial);
                    if (combined.Length > 0) _onInterim?.Invoke(combined);
                },
                (dur, inp, outp) =>
                {
                    durationSec = dur ?? durationSec;
                    inputTokens = inp ?? inputTokens;
                    outputTokens = outp ?? outputTokens;
                }
            );

            await SendTextAsync(JsonCompat.BuildRunTaskJson(_taskId, _model, AudioCapture.SampleRate), _cts.Token);
            await RuntimeCompat.WaitWithTimeoutAsync(startedTcs.Task, StartTimeout, _cts.Token);

            await SendBufferedAudioAsync(_cts.Token);

            if (_releaseMs == 0) _releaseMs = _sw.ElapsedMilliseconds;
            await SendTextAsync(JsonCompat.BuildFinishTaskJson(_taskId), _cts.Token);
            await RuntimeCompat.WaitWithTimeoutAsync(finishedTcs.Task, FinishTimeout, _cts.Token);

            var finalText = JoinText(committedSentences, currentPartial).Trim();
            var tailMs = finalTextMs >= 0 ? finalTextMs : (_sw.ElapsedMilliseconds - _releaseMs);
            _resultTcs.TrySetResult(new AsrResult(
                finalText,
                _connectMs,
                _startedMs,
                Math.Max(0, tailMs),
                durationSec,
                inputTokens,
                outputTokens
            ));

            await TryCloseGracefullyAsync();
            try { await recvTask; } catch { }
        }
        catch (OperationCanceledException)
        {
            _resultTcs.TrySetCanceled();
        }
        catch (Exception ex)
        {
            _resultTcs.TrySetException(ex);
        }
        finally
        {
            DrainAndReturnQueuedChunks();
        }
    }

    private async Task SendBufferedAudioAsync(CancellationToken ct)
    {
        var batch = ByteBufferPool.Rent(BatchBufferCapacity);
        try
        {
            while (await _audioQueue.WaitToReadAsync(ct))
            {
                var batchLen = 0;
                while (_audioQueue.TryRead(out var chunk))
                {
                    try
                    {
                        if (chunk.Length <= batch.Length - batchLen)
                        {
                            Buffer.BlockCopy(chunk.Buffer, 0, batch, batchLen, chunk.Length);
                            batchLen += chunk.Length;
                        }
                        else
                        {
                            if (batchLen > 0)
                            {
                                await _ws.SendAsync(new ArraySegment<byte>(batch, 0, batchLen), WebSocketMessageType.Binary, true, ct);
                                batchLen = 0;
                            }
                            if (chunk.Length > batch.Length)
                            {
                                await _ws.SendAsync(new ArraySegment<byte>(chunk.Buffer, 0, chunk.Length), WebSocketMessageType.Binary, true, ct);
                            }
                            else
                            {
                                Buffer.BlockCopy(chunk.Buffer, 0, batch, 0, chunk.Length);
                                batchLen = chunk.Length;
                            }
                        }
                    }
                    finally
                    {
                        chunk.Return();
                    }
                }

                if (batchLen > 0)
                {
                    await _ws.SendAsync(new ArraySegment<byte>(batch, 0, batchLen), WebSocketMessageType.Binary, true, ct);
                }
            }
        }
        finally
        {
            ByteBufferPool.Return(batch);
        }
    }

    private async Task ReceiveLoopAsync(
        TaskCompletionSource<bool> startedTcs,
        TaskCompletionSource<bool> finishedTcs,
        List<string> committedSentences,
        Action<string> onPartial,
        Action<int?, int?, int?> onUsage)
    {
        var buffer = ByteBufferPool.Rent(ReceiveBufferSize);
        var sb = new StringBuilder(1024);
        try
        {
            while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                sb.Clear();
                WebSocketReceiveResult res;
                do
                {
                    res = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer, 0, ReceiveBufferSize), _cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        startedTcs.TrySetException(new InvalidOperationException($"Connection closed: {res.CloseStatus} {res.CloseStatusDescription}"));
                        finishedTcs.TrySetResult(false);
                        return;
                    }
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, res.Count));
                } while (!res.EndOfMessage);

                if (!JsonCompat.TryParseAsrMessage(sb.ToString(), out var msg, out var parseError) || msg == null)
                {
                    if (parseError != null) AppLog.Write($"Ignored malformed ASR message: {parseError}");
                    continue;
                }

                switch (msg.Event)
                {
                    case "task-started":
                        _startedMs = _sw.ElapsedMilliseconds - _connectMs;
                        startedTcs.TrySetResult(true);
                        break;

                    case "result-generated":
                        if (!string.IsNullOrEmpty(msg.Text))
                        {
                            if (msg.SentenceEnd)
                            {
                                committedSentences.Add(msg.Text);
                                onPartial("");
                            }
                            else
                            {
                                onPartial(msg.Text);
                            }
                        }
                        if (msg.Duration != null || msg.InputTokens != null || msg.OutputTokens != null)
                        {
                            onUsage(msg.Duration, msg.InputTokens, msg.OutputTokens);
                        }
                        break;

                    case "task-finished":
                        if (msg.Duration != null || msg.InputTokens != null || msg.OutputTokens != null)
                        {
                            onUsage(msg.Duration, msg.InputTokens, msg.OutputTokens);
                        }
                        finishedTcs.TrySetResult(true);
                        return;

                    case "task-failed":
                    {
                        var ex = new InvalidOperationException($"ASR task failed: {msg.ErrorMessage ?? "Unknown error"}");
                        startedTcs.TrySetException(ex);
                        finishedTcs.TrySetException(ex);
                        return;
                    }
                }
            }
        }
        finally
        {
            ByteBufferPool.Return(buffer);
        }
    }

    private async Task SendTextAsync(string json, CancellationToken ct)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        var rented = ByteBufferPool.Rent(maxBytes);
        try
        {
            var len = Encoding.UTF8.GetBytes(json, 0, json.Length, rented, 0);
            await _ws.SendAsync(new ArraySegment<byte>(rented, 0, len), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            ByteBufferPool.Return(rented);
        }
    }

    private async Task TryCloseGracefullyAsync()
    {
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(CloseTimeout);
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
            }
        }
        catch { }
    }

    private void DrainAndReturnQueuedChunks()
    {
        while (_audioQueue.TryRead(out var chunk))
        {
            chunk.Return();
        }
    }

    private static string JoinText(List<string> committed, string partial)
    {
        if (committed.Count == 0) return partial;
        if (partial.Length == 0) return string.Concat(committed);
        return string.Concat(committed) + partial;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _audioCompleted = true;
        _audioQueue.Complete();
        _cts.Cancel();
        DrainAndReturnQueuedChunks();
        try { _ws.Dispose(); } catch { }
        _cts.Dispose();
    }
}
