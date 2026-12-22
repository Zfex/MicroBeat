using System.Runtime.InteropServices;
using NAudio.Wave;

namespace TaskbarPlayer;

sealed class AudioVisualizer : IDisposable
{
    public const int BandCount = 20;
    const int FftSize = 512;
    const int FftBits = 9; // log2(512)

    readonly object _stateLock = new();
    WasapiLoopbackCapture? _capture;
    int _generation;
    int _consumerMask;
    volatile bool _wantRunning;
    volatile bool _running;
    volatile bool _disposed;

    // Audio-thread-owned ring buffer & FFT scratch (only touched inside OnDataAvailable)
    readonly float[] _ring = new float[FftSize];
    int _ringPos;
    long _lastFftTick;
    long _lastAudioTick;

    readonly float[] _re = new float[FftSize];
    readonly float[] _im = new float[FftSize];
    readonly float[] _window = new float[FftSize];
    readonly int[] _bitRev = new int[FftSize];
    readonly float[] _stageCos = new float[FftBits];
    readonly float[] _stageSin = new float[FftBits];
    readonly int[] _binLo = new int[BandCount];
    readonly int[] _binHi = new int[BandCount];
    readonly float[] _bandBoost = new float[BandCount];

    // Lock-free double buffer of raw band levels written on audio thread, read on UI thread
    readonly float[] _pubA = new float[BandCount];
    readonly float[] _pubB = new float[BandCount];
    float[] _latestLevels;
    bool _writeToA = true;

    // UI-thread-owned smoothed bands & peak hold
    readonly float[] _bands = new float[BandCount];
    readonly float[] _peaks = new float[BandCount];

    public bool IsRunning => _running;

    public AudioVisualizer()
    {
        _latestLevels = _pubA;

        for (int i = 0; i < FftSize; i++)
        {
            _window[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (FftSize - 1)));

            int rev = 0;
            int x = i;
            for (int b = 0; b < FftBits; b++)
            {
                rev = (rev << 1) | (x & 1);
                x >>= 1;
            }
            _bitRev[i] = rev;
        }

        for (int s = 0; s < FftBits; s++)
        {
            int len = 1 << (s + 1);
            float ang = -2f * MathF.PI / len;
            _stageCos[s] = MathF.Cos(ang);
            _stageSin[s] = MathF.Sin(ang);
        }

        int half = FftSize / 2;
        for (int b = 0; b < BandCount; b++)
        {
            double f0 = Math.Pow(half, (double)b / BandCount);
            double f1 = Math.Pow(half, (double)(b + 1) / BandCount);
            int lo = Math.Clamp((int)Math.Floor(f0), 1, half - 1);
            int hi = Math.Clamp((int)Math.Ceiling(f1), lo + 1, half);
            _binLo[b] = lo;
            _binHi[b] = hi;
            _bandBoost[b] = 18f * (1f + b * 0.08f);
        }
    }

    public const int ConsumerBar = 1 << 0;
    public const int ConsumerFlyout = 1 << 1;

    public void SetConsumer(int consumerBit, bool active)
    {
        if (_disposed) return;

        bool needStart = false;
        bool needStop = false;
        int gen = 0;
        WasapiLoopbackCapture? capToStop = null;

        lock (_stateLock)
        {
            if (_disposed) return;
            int prev = _consumerMask;
            int next = active ? (prev | consumerBit) : (prev & ~consumerBit);
            if (next == prev && (next != 0) == _wantRunning) return;
            _consumerMask = next;

            if (next != 0 && !_wantRunning)
            {
                _wantRunning = true;
                gen = ++_generation;
                needStart = true;
            }
            else if (next == 0 && _wantRunning)
            {
                _wantRunning = false;
                _running = false;
                _generation++;
                capToStop = _capture;
                _capture = null;
                needStop = true;
            }
        }

        if (needStart)
            _ = Task.Run(() => StartWorker(gen));
        else if (needStop && capToStop != null)
            _ = Task.Run(() => StopAndDisposeCapture(capToStop));
    }

    public bool TryReadRawLevels(Span<float> dest)
    {
        bool fresh = _running && (Environment.TickCount64 - Volatile.Read(ref _lastAudioTick) < 260);
        if (!fresh)
        {
            dest.Clear();
            return false;
        }
        float[] raw = Volatile.Read(ref _latestLevels);
        int n = Math.Min(dest.Length, raw.Length);
        raw.AsSpan(0, n).CopyTo(dest);
        return true;
    }

    public void Start()
    {
        if (_disposed) return;

        int gen;
        lock (_stateLock)
        {
            if (_disposed || _wantRunning) return;
            _wantRunning = true;
            gen = ++_generation;
        }

        _ = Task.Run(() => StartWorker(gen));
    }

    public void RestartIfRunning()
    {
        if (_disposed) return;

        WasapiLoopbackCapture? oldCap;
        int gen;
        lock (_stateLock)
        {
            if (_disposed || !_wantRunning) return;
            _running = false;
            oldCap = _capture;
            _capture = null;
            gen = ++_generation;
        }

        _ = Task.Run(() =>
        {
            if (oldCap != null) StopAndDisposeCapture(oldCap);
            StartWorker(gen);
        });
    }

    void StartWorker(int gen)
    {
        WasapiLoopbackCapture? cap = null;
        try
        {
            cap = new WasapiLoopbackCapture();
            cap.DataAvailable += OnDataAvailable;
            cap.RecordingStopped += (_, _) =>
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_capture, cap))
                        _running = false;
                }
            };

            lock (_stateLock)
            {
                if (_disposed || !_wantRunning || gen != _generation)
                {
                    StopAndDisposeCapture(cap);
                    return;
                }
            }

            cap.StartRecording();

            lock (_stateLock)
            {
                if (_disposed || !_wantRunning || gen != _generation)
                {
                    StopAndDisposeCapture(cap);
                    return;
                }
                _capture = cap;
                _running = true;
            }
        }
        catch
        {
            if (cap != null) StopAndDisposeCapture(cap);
            lock (_stateLock)
            {
                if (gen == _generation)
                {
                    _wantRunning = false;
                    _running = false;
                    _consumerMask = 0;
                }
            }
        }
    }

    public void Stop()
    {
        WasapiLoopbackCapture? cap;
        lock (_stateLock)
        {
            _wantRunning = false;
            _running = false;
            _consumerMask = 0;
            _generation++;
            cap = _capture;
            _capture = null;
        }

        if (cap != null)
        {
            _ = Task.Run(() => StopAndDisposeCapture(cap));
        }
    }

    void StopAndDisposeCapture(WasapiLoopbackCapture cap)
    {
        try { cap.DataAvailable -= OnDataAvailable; } catch { }
        try { cap.StopRecording(); } catch { }
        try { cap.Dispose(); } catch { }
    }

    void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_running || e.BytesRecorded <= 0 || sender is not WasapiLoopbackCapture cap) return;
        var fmt = cap.WaveFormat;
        int channels = Math.Max(1, fmt.Channels);
        if (fmt.BitsPerSample != 32) return; // WASAPI loopback is IEEE float 32-bit

        var samples = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
        int frames = samples.Length / channels;
        if (frames <= 0) return;

        int pos = _ringPos;
        const int Mask = FftSize - 1;
        if (channels == 2)
        {
            for (int f = 0; f < frames; f++)
            {
                int off = f << 1;
                _ring[pos] = (samples[off] + samples[off + 1]) * 0.5f;
                pos = (pos + 1) & Mask;
            }
        }
        else if (channels == 1)
        {
            for (int f = 0; f < frames; f++)
            {
                _ring[pos] = samples[f];
                pos = (pos + 1) & Mask;
            }
        }
        else
        {
            float invCh = 1f / channels;
            for (int f = 0; f < frames; f++)
            {
                int off = f * channels;
                float sum = 0f;
                for (int c = 0; c < channels; c++)
                    sum += samples[off + c];
                _ring[pos] = sum * invCh;
                pos = (pos + 1) & Mask;
            }
        }
        _ringPos = pos;

        long now = Environment.TickCount64;
        Volatile.Write(ref _lastAudioTick, now);

        // Run FFT at ~45 Hz on the capture thread
        if (now - _lastFftTick >= 22)
        {
            _lastFftTick = now;
            ComputeAndPublishBands(pos);
        }
    }

    void ComputeAndPublishBands(int ringStart)
    {
        const int Mask = FftSize - 1;
        for (int i = 0; i < FftSize; i++)
        {
            int dst = _bitRev[i];
            _re[dst] = _ring[(ringStart + i) & Mask] * _window[i];
            _im[dst] = 0f;
        }

        FftPreReversed(_re, _im);

        float[] outBuf = _writeToA ? _pubA : _pubB;
        _writeToA = !_writeToA;

        const float InvNorm = 1f / (FftSize * 0.25f);
        for (int b = 0; b < BandCount; b++)
        {
            int lo = _binLo[b];
            int hi = _binHi[b];

            float magSq = 0f;
            for (int k = lo; k < hi; k++)
            {
                float m2 = _re[k] * _re[k] + _im[k] * _im[k];
                if (m2 > magSq) magSq = m2;
            }

            float mag = MathF.Sqrt(magSq) * InvNorm;
            float level = Math.Clamp(MathF.Log10(1f + mag * _bandBoost[b]) * 1.15f, 0f, 1f);
            outBuf[b] = level;
        }

        Volatile.Write(ref _latestLevels, outBuf);
    }

    void FftPreReversed(float[] re, float[] im)
    {
        for (int s = 0; s < FftBits; s++)
        {
            int len = 1 << (s + 1);
            int half = len >> 1;
            float wlenRe = _stageCos[s];
            float wlenIm = _stageSin[s];

            for (int i = 0; i < FftSize; i += len)
            {
                float wRe = 1f, wIm = 0f;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j;
                    int v = u + half;
                    float rv = re[v];
                    float iv = im[v];
                    float vRe = rv * wRe - iv * wIm;
                    float vIm = rv * wIm + iv * wRe;
                    re[v] = re[u] - vRe;
                    im[v] = im[u] - vIm;
                    re[u] += vRe;
                    im[u] += vIm;
                    float nextRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextRe;
                }
            }
        }
    }

    public void Sample(float[] target, float[]? targetPeaks, bool active)
    {
        int n = Math.Min(target.Length, BandCount);
        int pn = targetPeaks != null ? Math.Min(targetPeaks.Length, n) : 0;

        bool fresh = active && _running && (Environment.TickCount64 - Volatile.Read(ref _lastAudioTick) < 250);
        if (!fresh)
        {
            for (int i = 0; i < n; i++)
            {
                _bands[i] *= 0.80f;
                if (_bands[i] < 0.005f) _bands[i] = 0f;
                _peaks[i] *= 0.88f;
                if (_peaks[i] < 0.005f) _peaks[i] = 0f;
                target[i] = _bands[i];
                if (i < pn) targetPeaks![i] = _peaks[i];
            }
            return;
        }

        float[] raw = Volatile.Read(ref _latestLevels);
        for (int b = 0; b < n; b++)
        {
            float level = raw[b];
            if (level > _bands[b])
                _bands[b] = _bands[b] * 0.35f + level * 0.65f;
            else
                _bands[b] = _bands[b] * 0.78f + level * 0.22f;

            _peaks[b] = Math.Max(_peaks[b] * 0.94f, _bands[b]);
            target[b] = _bands[b];
            if (b < pn) targetPeaks![b] = _peaks[b];
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
