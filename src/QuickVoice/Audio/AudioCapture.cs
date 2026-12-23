using System.Runtime.InteropServices;

namespace QuickVoice;

/// <summary>
/// Rented PCM16 buffer wrapper. Call <see cref="Return"/> once consumed to avoid per-chunk GC allocations.
/// </summary>
internal readonly struct AudioChunk(byte[] buffer, int length)
{
    public byte[] Buffer { get; } = buffer;
    public int Length { get; } = length;

    public void Return()
    {
        if (Buffer != null) ByteBufferPool.Return(Buffer);
    }
}

/// <summary>
/// Zero-dependency 16kHz mono PCM16 microphone capture via winmm.dll.
/// Runs continuously with a fixed pre-roll ring buffer so pressing the hotkey never clips the first syllable.
/// </summary>
internal sealed class AudioCapture : IDisposable
{
    public const int SampleRate = 16000;
    public const int BytesPerSample = 2;
    public const int BytesPerSecond = SampleRate * BytesPerSample;

    private const int ChunkMs = 40;
    private const int ChunkBytes = SampleRate * ChunkMs / 1000 * BytesPerSample; // 1280 bytes
    private const int BufferCount = 8;
    private const int WaveFormatPcm = 1;
    private const int WaveMapper = -1;
    private const uint CallbackFunction = 0x00030000;
    private const uint WhdrDone = 0x00000001;
    private const int MmWimData = 0x3C0;

    private readonly object _sync = new();
    private readonly byte[] _ringBuffer;
    private int _ringWritePos;
    private int _ringCount;

    private readonly AutoResetEvent _dataReady = new(false);
    private readonly Queue<IntPtr> _doneHeaders = new();
    private readonly WaveInProc _callback;
    private readonly IntPtr[] _headerPtrs = new IntPtr[BufferCount];
    private readonly IntPtr[] _dataPtrs = new IntPtr[BufferCount];
    private readonly int _headerSize = Marshal.SizeOf<WaveHdr>();

    private IntPtr _hWaveIn;
    private Thread? _pumpThread;
    private volatile bool _running;
    private int _disposed;
    private Action<AudioChunk>? _onChunk;
    private Action<float>? _onLevel;

    public AudioCapture(int preRollMs)
    {
        var ringSize = Math.Max(ChunkBytes, (int)(Math.Min(Math.Max(preRollMs, 0), 1000) / 1000.0 * BytesPerSecond));
        ringSize -= ringSize % BytesPerSample;
        _ringBuffer = new byte[ringSize];
        _callback = OnWaveInCallback;
    }

    public void Start()
    {
        if (_running) return;

        var format = new WaveFormatEx
        {
            wFormatTag = WaveFormatPcm,
            nChannels = 1,
            nSamplesPerSec = SampleRate,
            nAvgBytesPerSec = BytesPerSecond,
            nBlockAlign = BytesPerSample,
            wBitsPerSample = 16,
            cbSize = 0
        };

        var rc = waveInOpen(out _hWaveIn, WaveMapper, ref format, _callback, IntPtr.Zero, CallbackFunction);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Failed to open microphone (winmm waveInOpen error: {rc}). Check microphone permissions and default input device.");
        }

        try
        {
            for (var i = 0; i < BufferCount; i++)
            {
                _dataPtrs[i] = Marshal.AllocHGlobal(ChunkBytes);
                var header = new WaveHdr
                {
                    lpData = _dataPtrs[i],
                    dwBufferLength = (uint)ChunkBytes,
                    dwFlags = 0
                };
                _headerPtrs[i] = Marshal.AllocHGlobal(_headerSize);
                Marshal.StructureToPtr(header, _headerPtrs[i], false);

                rc = waveInPrepareHeader(_hWaveIn, _headerPtrs[i], (uint)_headerSize);
                if (rc != 0) throw new InvalidOperationException($"waveInPrepareHeader failed: {rc}");
                rc = waveInAddBuffer(_hWaveIn, _headerPtrs[i], (uint)_headerSize);
                if (rc != 0) throw new InvalidOperationException($"waveInAddBuffer failed: {rc}");
            }

            _running = true;
            _pumpThread = new Thread(PumpLoop)
            {
                IsBackground = true,
                Name = "QuickVoice.AudioPump"
            };
            _pumpThread.Start();

            rc = waveInStart(_hWaveIn);
            if (rc != 0) throw new InvalidOperationException($"waveInStart failed: {rc}");
            AppLog.Write($"Microphone capture started (16kHz PCM16, pre-roll={_ringBuffer.Length * 1000 / BytesPerSecond}ms)");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Begins forwarding rented audio chunks, returning a rented pre-roll snapshot.
    /// </summary>
    public AudioChunk BeginSession(Action<AudioChunk> onChunk, Action<float>? onLevel = null)
    {
        lock (_sync)
        {
            var preRoll = ReadRingSnapshotUnsafe();
            _onChunk = onChunk;
            _onLevel = onLevel;
            return preRoll;
        }
    }

    public void EndSession()
    {
        lock (_sync)
        {
            _onChunk = null;
            _onLevel = null;
        }
    }

    private void OnWaveInCallback(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
    {
        if (uMsg != MmWimData || !_running) return;
        lock (_doneHeaders)
        {
            _doneHeaders.Enqueue(dwParam1);
        }
        _dataReady.Set();
    }

    private void PumpLoop()
    {
        while (_running)
        {
            _dataReady.WaitOne(100);
            while (_running)
            {
                IntPtr hdrPtr;
                lock (_doneHeaders)
                {
                    if (_doneHeaders.Count == 0) break;
                    hdrPtr = _doneHeaders.Dequeue();
                }

                var header = Marshal.PtrToStructure<WaveHdr>(hdrPtr);
                var recorded = (int)header.dwBytesRecorded;
                if (recorded > 0)
                {
                    var len = Math.Min(recorded, ChunkBytes);
                    try
                    {
                        ProcessPcm(header.lpData, len);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Write($"Audio pump error: {ex.Message}");
                    }
                }

                if (_running && _hWaveIn != IntPtr.Zero)
                {
                    header.dwBytesRecorded = 0;
                    header.dwFlags &= ~WhdrDone;
                    Marshal.StructureToPtr(header, hdrPtr, false);
                    waveInAddBuffer(_hWaveIn, hdrPtr, (uint)_headerSize);
                }
            }
        }
    }

    private void ProcessPcm(IntPtr dataPtr, int length)
    {
        // Rent directly for single-copy handoff when capturing; otherwise reuse a scratch slice.
        Action<AudioChunk>? chunkHandler;
        Action<float>? levelHandler;
        var rented = ByteBufferPool.Rent(length);
        var handedOff = false;

        try
        {
            Marshal.Copy(dataPtr, rented, 0, length);

            lock (_sync)
            {
                WriteRingUnsafe(rented, length);
                chunkHandler = _onChunk;
                levelHandler = _onLevel;
            }

            if (chunkHandler != null)
            {
                if (levelHandler != null)
                {
                    levelHandler(ComputeRmsLevel(rented, length));
                }
                handedOff = true;
                chunkHandler(new AudioChunk(rented, length));
            }
        }
        finally
        {
            if (!handedOff) ByteBufferPool.Return(rented);
        }
    }

    private void WriteRingUnsafe(byte[] src, int length)
    {
        var cap = _ringBuffer.Length;
        if (length >= cap)
        {
            Buffer.BlockCopy(src, length - cap, _ringBuffer, 0, cap);
            _ringWritePos = 0;
            _ringCount = cap;
            return;
        }

        var firstPart = Math.Min(length, cap - _ringWritePos);
        Buffer.BlockCopy(src, 0, _ringBuffer, _ringWritePos, firstPart);
        var remain = length - firstPart;
        if (remain > 0)
        {
            Buffer.BlockCopy(src, firstPart, _ringBuffer, 0, remain);
        }
        _ringWritePos = (_ringWritePos + length) % cap;
        _ringCount = Math.Min(cap, _ringCount + length);
    }

    private AudioChunk ReadRingSnapshotUnsafe()
    {
        if (_ringCount == 0) return default;
        var rented = ByteBufferPool.Rent(_ringCount);
        var cap = _ringBuffer.Length;
        var readPos = (_ringWritePos - _ringCount + cap) % cap;
        var firstPart = Math.Min(_ringCount, cap - readPos);
        Buffer.BlockCopy(_ringBuffer, readPos, rented, 0, firstPart);
        var remain = _ringCount - firstPart;
        if (remain > 0)
        {
            Buffer.BlockCopy(_ringBuffer, 0, rented, firstPart, remain);
        }
        return new AudioChunk(rented, _ringCount);
    }

    private static float ComputeRmsLevel(byte[] pcm16, int length)
    {
        var sampleCount = length / 2;
        if (sampleCount == 0) return 0f;
        double sumSq = 0;
        for (var i = 0; i < length - 1; i += 2)
        {
            var s = (short)(pcm16[i] | (pcm16[i + 1] << 8));
            var n = s / 32768.0;
            sumSq += n * n;
        }
        var rms = Math.Sqrt(sumSq / sampleCount);
        return (float)Math.Min(Math.Max(rms * 5.0, 0.0), 1.0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _running = false;
        EndSession();
        _dataReady.Set();

        if (_hWaveIn != IntPtr.Zero)
        {
            waveInStop(_hWaveIn);
            waveInReset(_hWaveIn);
        }

        // Wait for pump thread before unpreparing/freeing unmanaged headers.
        _pumpThread?.Join(500);

        if (_hWaveIn != IntPtr.Zero)
        {
            for (var i = 0; i < BufferCount; i++)
            {
                if (_headerPtrs[i] != IntPtr.Zero)
                {
                    waveInUnprepareHeader(_hWaveIn, _headerPtrs[i], (uint)_headerSize);
                }
            }
            waveInClose(_hWaveIn);
            _hWaveIn = IntPtr.Zero;
        }

        for (var i = 0; i < BufferCount; i++)
        {
            if (_headerPtrs[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_headerPtrs[i]); _headerPtrs[i] = IntPtr.Zero; }
            if (_dataPtrs[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_dataPtrs[i]); _dataPtrs[i] = IntPtr.Zero; }
        }
        _dataReady.Dispose();
    }

    private delegate void WaveInProc(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(out IntPtr phwi, int uDeviceID, ref WaveFormatEx pwfx, WaveInProc dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInStop(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(IntPtr hwi);
}
