using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace TaskbarPlayer;

/// <summary>
/// Thread-safe per-application volume & mute controller via Windows Core Audio (WASAPI),
/// falling back to system master volume when no matching audio session is found.
/// Intended to be constructed, queried, updated, and disposed on background threads.
/// </summary>
sealed class VolumeController : IDisposable
{
    readonly object _lock = new();
    MMDevice? _dev;
    readonly List<AudioSessionControl> _ownedSessions = new();
    readonly List<SimpleAudioVolume> _vols = new();
    bool _master;
    bool _disposed;
    float _preMute = 0.5f;

    public bool IsMaster => _master;
    public string TargetLabel { get; }

    public VolumeController(string? aumid)
    {
        string targetLabel = Strings.SystemVolume;
        var allEnumerated = new List<AudioSessionControl>();
        try
        {
            using var en = new MMDeviceEnumerator();
            _dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var mgr = _dev.AudioSessionManager;
            mgr.RefreshSessions();
            var sessions = mgr.Sessions;
            string key = MediaController.NormalizeAumidKey(aumid);

            var matched = new List<AudioSessionControl>();
            var pidNameCache = new Dictionary<uint, string>();
            AudioSessionControl? lastActive = null;
            string? lastActiveName = null;
            int activeCount = 0;

            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                allEnumerated.Add(s);
                if (s.IsSystemSoundsSession) continue;

                string name = ExtractSessionProcessName(s, pidNameCache);

                if (key.Length >= 3 && name.Length >= 3 && (key.Contains(name) || name.Contains(key)))
                    matched.Add(s);

                if (s.State == AudioSessionState.AudioSessionStateActive)
                {
                    activeCount++;
                    lastActive = s;
                    lastActiveName = name;
                }
            }

            if (matched.Count > 0)
            {
                foreach (var m in matched)
                {
                    _ownedSessions.Add(m);
                    _vols.Add(m.SimpleAudioVolume);
                }
                targetLabel = MediaController.FormatAppName(aumid);
            }
            else if (activeCount == 1 && lastActive != null)
            {
                _ownedSessions.Add(lastActive);
                _vols.Add(lastActive.SimpleAudioVolume);
                targetLabel = MediaController.FormatAppName(lastActiveName);
            }
            else
            {
                _master = true;
            }
        }
        catch
        {
            _master = true;
        }
        finally
        {
            // Dispose all non-owned AudioSessionControl COM wrappers immediately to prevent handle leaks
            foreach (var s in allEnumerated)
            {
                if (!_ownedSessions.Contains(s))
                {
                    try { s.Dispose(); } catch { }
                }
            }
        }

        TargetLabel = string.IsNullOrWhiteSpace(targetLabel) ? Strings.SystemVolume : targetLabel;
    }

    static string ExtractSessionProcessName(AudioSessionControl session, Dictionary<uint, string> pidCache)
    {
        // Fast path: parse executable name from session identifier (avoids Process.GetProcessById kernel call)
        try
        {
            string? id = session.GetSessionIdentifier;
            if (!string.IsNullOrEmpty(id))
            {
                int exeIdx = id.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (exeIdx > 0)
                {
                    int slash = id.LastIndexOf('\\', exeIdx);
                    int start = slash >= 0 ? slash + 1 : 0;
                    if (exeIdx > start)
                        return id[start..exeIdx].ToLowerInvariant();
                }
            }
        }
        catch { }

        try
        {
            uint pid = session.GetProcessID;
            if (pid == 0) return "";
            if (pidCache.TryGetValue(pid, out var cached)) return cached;

            string name = "";
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                name = proc.ProcessName.ToLowerInvariant();
            }
            catch { }
            pidCache[pid] = name;
            return name;
        }
        catch
        {
            return "";
        }
    }

    public bool IsMuted()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            return IsMutedCore();
        }
    }

    bool IsMutedCore()
    {
        try
        {
            if (_master || _vols.Count == 0)
                return _dev?.AudioEndpointVolume.Mute ?? false;
            bool allMuted = true;
            foreach (var v in _vols)
                if (!v.Mute) { allMuted = false; break; }
            return allMuted;
        }
        catch { return false; }
    }

    public float Get()
    {
        lock (_lock)
        {
            if (_disposed) return 0f;
            return GetCore();
        }
    }

    float GetCore()
    {
        try
        {
            if (IsMutedCore()) return 0f;
            return GetRawLevelCore();
        }
        catch { return 0f; }
    }

    public float GetRawLevel()
    {
        lock (_lock)
        {
            if (_disposed) return 0f;
            return GetRawLevelCore();
        }
    }

    float GetRawLevelCore()
    {
        try
        {
            if (_master || _vols.Count == 0)
                return _dev?.AudioEndpointVolume.MasterVolumeLevelScalar ?? 0f;
            float max = 0;
            foreach (var v in _vols) max = Math.Max(max, v.Volume);
            return max;
        }
        catch { return 0f; }
    }

    public void Set(float value)
    {
        lock (_lock)
        {
            if (_disposed) return;
            SetCore(value);
        }
    }

    void SetCore(float value)
    {
        try
        {
            value = Math.Clamp(value, 0f, 1f);
            bool mute = value <= 0.001f;
            if (!mute) _preMute = value;

            if (_master || _vols.Count == 0)
            {
                if (_dev != null)
                {
                    _dev.AudioEndpointVolume.Mute = mute;
                    if (!mute) _dev.AudioEndpointVolume.MasterVolumeLevelScalar = value;
                }
                return;
            }

            foreach (var v in _vols)
            {
                v.Mute = mute;
                if (!mute) v.Volume = value;
            }
        }
        catch { }
    }

    public float ToggleMute()
    {
        lock (_lock)
        {
            if (_disposed) return 0f;
            try
            {
                float current = GetCore();
                if (current > 0.001f)
                {
                    _preMute = current;
                    SetCore(0f);
                    return 0f;
                }
                else
                {
                    float raw = GetRawLevelCore();
                    float restore = raw > 0.02f ? raw : Math.Max(0.10f, _preMute);
                    SetCore(restore);
                    return restore;
                }
            }
            catch { return 0f; }
        }
    }

    public float Adjust(float delta)
    {
        lock (_lock)
        {
            if (_disposed) return 0f;
            float cur = GetCore();
            float next = (float)Math.Round(Math.Clamp(cur + delta, 0f, 1f) * 100f) / 100f;
            SetCore(next);
            return next;
        }
    }

    public static void DisposeAsync(VolumeController? controller)
    {
        if (controller != null)
            _ = Task.Run(controller.Dispose);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _vols.Clear();
            foreach (var s in _ownedSessions)
            {
                try { s.Dispose(); } catch { }
            }
            _ownedSessions.Clear();
            try { _dev?.Dispose(); } catch { }
            _dev = null;
        }
    }
}

/// <summary>
/// Watches for default Windows multimedia playback device changes (e.g. plugging in headphones)
/// so volume controls and the FFT visualizer rebind seamlessly without restarting.
/// </summary>
sealed class AudioDeviceMonitor : IMMNotificationClient, IDisposable
{
    readonly object _lock = new();
    MMDeviceEnumerator? _enumerator;
    volatile bool _disposed;

    public event Action? DefaultRenderDeviceChanged;

    public AudioDeviceMonitor()
    {
        _ = Task.Run(() =>
        {
            lock (_lock)
            {
                if (_disposed) return;
                try
                {
                    var en = new MMDeviceEnumerator();
                    en.RegisterEndpointNotificationCallback(this);
                    _enumerator = en;
                }
                catch { }
            }
        });
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (_disposed || flow != DataFlow.Render || role != Role.Multimedia) return;
        // Per Core Audio rules, return immediately from callback and dispatch work asynchronously
        _ = Task.Run(() =>
        {
            if (!_disposed) DefaultRenderDeviceChanged?.Invoke();
        });
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnDeviceAdded(string deviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }

    public void Dispose()
    {
        MMDeviceEnumerator? en;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            en = _enumerator;
            _enumerator = null;
        }
        if (en != null)
        {
            _ = Task.Run(() =>
            {
                try { en.UnregisterEndpointNotificationCallback(this); } catch { }
                try { en.Dispose(); } catch { }
            });
        }
    }
}
