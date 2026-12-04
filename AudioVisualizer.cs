using NAudio.Wave;

namespace TaskbarPlayer;

/// <summary>
/// Lightweight real-time WASAPI loopback FFT spectrum analyzer.
/// Starts, stops, and disposes WASAPI capture strictly on background threads so the UI thread never blocks.
/// </summary>
sealed class AudioVisualizer : IDisposable
{
    public const int BandCount = 20;
    const int FftSize = 512;

    readonly object _stateLock = new();
    WasapiLoopbackCapture? _capture;
    int _generation;
    volatile bool _wantRunning;
    volatile bool _running;
    volatile bool _disposed;

    readonly float[] _ring = new float[FftSize];
    int _ringPos;
    readonly object _ringLock = new();

    readonly double[] _re = new double[FftSize];
    readonly double[] _im = new double[FftSize];
    readonly double[] _window = new double[FftSize];
    readonly int[] _binLo = new int[BandCount];
    readonly int[] _binHi = new int[BandCount];
    readonly float[] _bands = new float[BandCount];
    readonly float[] _peaks = new float[BandCount];

    public bool IsRunning => _running;

    public AudioVisualizer()
    {
        for (int i = 0; i < FftSize; i++)
            _window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));

        int half = FftSize / 2;
        for (int b = 0; b < BandCount; b++)
        {
            double f0 = Math.Pow(half, (double)b / BandCount);
            double f1 = Math.Pow(half, (double)(b + 1) / BandCount);
            int lo = Math.Clamp((int)Math.Floor(f0), 1, half - 1);
            int hi = Math.Clamp((int)Math.Ceiling(f1), lo + 1, half);
            _binLo[b] = lo;
            _binHi[b] = hi;
        }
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

    /// <summary>
    /// Restarts loopback capture on the new default playback device if currently running.
    /// </summary>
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
        int bytesPerSample = fmt.BitsPerSample / 8;
        if (bytesPerSample != 4) return; // WASAPI loopback is IEEE float 32-bit

        int frameBytes = channels * 4;
        int frames = e.BytesRecorded / frameBytes;

        lock (_ringLock)
        {
            for (int f = 0; f < frames; f++)
            {
                int offset = f * frameBytes;
                float mono = 0;
                for (int c = 0; c < channels; c++)
                    mono += BitConverter.ToSingle(e.Buffer, offset + c * 4);
                mono /= channels;
                _ring[_ringPos] = mono;
                _ringPos = (_ringPos + 1) & (FftSize - 1);
            }
        }
    }

    /// <summary>
    /// Updates and copies smoothed normalized spectrum levels (0..1) and optional peak-hold levels.
    /// </summary>
    public void Sample(float[] target, float[]? targetPeaks, bool active)
    {
        int n = Math.Min(target.Length, BandCount);
        int pn = targetPeaks != null ? Math.Min(targetPeaks.Length, n) : 0;

        if (!active || !_running)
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

        lock (_ringLock)
        {
            int idx = _ringPos;
            for (int i = 0; i < FftSize; i++)
            {
                _re[i] = _ring[idx] * _window[i];
                _im[i] = 0;
                idx = (idx + 1) & (FftSize - 1);
            }
        }

        Fft(_re, _im);

        for (int b = 0; b < n; b++)
        {
            int lo = _binLo[b];
            int hi = _binHi[b];

            double mag = 0;
            for (int k = lo; k < hi; k++)
            {
                double m = Math.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]) / (FftSize * 0.25);
                if (m > mag) mag = m;
            }

            // Perceptual log scaling + gentle treble boost
            double boost = 1.0 + b * 0.08;
            float level = (float)Math.Clamp(Math.Log10(1.0 + mag * 18.0 * boost) * 1.15, 0.0, 1.0);

            // Smooth fast attack, graceful decay
            if (level > _bands[b])
                _bands[b] = _bands[b] * 0.35f + level * 0.65f;
            else
                _bands[b] = _bands[b] * 0.78f + level * 0.22f;

            _peaks[b] = Math.Max(_peaks[b] * 0.94f, _bands[b]);
            target[b] = _bands[b];
            if (b < pn) targetPeaks![b] = _peaks[b];
        }
    }

    static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang), wlenIm = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double wRe = 1, wIm = 0;
                int half = len >> 1;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j, v = u + half;
                    double vRe = re[v] * wRe - im[v] * wIm;
                    double vIm = re[v] * wIm + im[v] * wRe;
                    re[v] = re[u] - vRe;
                    im[v] = im[u] - vIm;
                    re[u] += vRe;
                    im[u] += vIm;
                    double nextRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextRe;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
