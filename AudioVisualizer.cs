using NAudio.Wave;

namespace TaskbarPlayer;

/// <summary>
/// Lightweight real-time WASAPI loopback FFT spectrum analyzer.
/// Runs only when started, uses zero per-frame allocations, and fails gracefully on any audio error.
/// </summary>
sealed class AudioVisualizer : IDisposable
{
    public const int BandCount = 20;
    const int FftSize = 512;

    WasapiLoopbackCapture? _capture;
    readonly float[] _ring = new float[FftSize];
    int _ringPos;
    readonly object _lock = new();

    readonly double[] _re = new double[FftSize];
    readonly double[] _im = new double[FftSize];
    readonly double[] _window = new double[FftSize];
    readonly float[] _bands = new float[BandCount];
    readonly float[] _peaks = new float[BandCount];
    bool _running;
    bool _disposed;

    public bool IsRunning => _running;

    public AudioVisualizer()
    {
        for (int i = 0; i < FftSize; i++)
            _window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));
    }

    public void Start()
    {
        if (_disposed || _running) return;
        try
        {
            var cap = new WasapiLoopbackCapture();
            cap.DataAvailable += OnDataAvailable;
            cap.RecordingStopped += (_, _) => _running = false;
            cap.StartRecording();
            _capture = cap;
            _running = true;
        }
        catch
        {
            _running = false;
        }
    }

    public void Stop()
    {
        _running = false;
        var cap = _capture;
        _capture = null;
        if (cap != null)
        {
            try
            {
                cap.DataAvailable -= OnDataAvailable;
                cap.StopRecording();
                cap.Dispose();
            }
            catch { }
        }
    }

    void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _capture == null) return;
        var fmt = _capture.WaveFormat;
        int channels = Math.Max(1, fmt.Channels);
        int bytesPerSample = fmt.BitsPerSample / 8;
        if (bytesPerSample != 4) return; // WASAPI loopback is IEEE float 32-bit

        int frameBytes = channels * 4;
        int frames = e.BytesRecorded / frameBytes;

        lock (_lock)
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
    /// Updates and copies smoothed normalized spectrum levels (0..1) into target array.
    /// </summary>
    public void Sample(float[] target, bool active)
    {
        int n = Math.Min(target.Length, BandCount);
        if (!active || !_running)
        {
            for (int i = 0; i < n; i++)
            {
                _bands[i] *= 0.80f;
                if (_bands[i] < 0.005f) _bands[i] = 0f;
                target[i] = _bands[i];
            }
            return;
        }

        lock (_lock)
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

        // Map bins 1..FftSize/2 logarithmically across BandCount bands
        int half = FftSize / 2;
        for (int b = 0; b < n; b++)
        {
            double f0 = Math.Pow(half, (double)b / n);
            double f1 = Math.Pow(half, (double)(b + 1) / n);
            int lo = Math.Clamp((int)Math.Floor(f0), 1, half - 1);
            int hi = Math.Clamp((int)Math.Ceiling(f1), lo + 1, half);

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
