using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace TaskbarPlayer;

readonly record struct AudioOutputDevice(string Id, string FriendlyName, bool IsDefault);

/// <summary>
/// Thread-safe per-application volume & mute controller via Windows Core Audio (WASAPI),
/// falling back to system master volume when no matching audio session is found.
/// Intended to be constructed, queried, updated, and disposed on background threads.
/// </summary>
sealed class VolumeController : IDisposable
{
    readonly object _lock = new();
    MMDevice? _dev;
    AudioEndpointVolume? _endpointVol;
    readonly List<AudioSessionControl> _ownedSessions = new();
    readonly List<SimpleAudioVolume> _vols = new();
    SessionEventRelay? _sessionRelay;
    bool _master;
    bool _disposed;
    float _preMute = 0.5f;

    public bool IsMaster => _master;
    public string TargetLabel { get; }
    public string DeviceName { get; }
    public event Action<float>? VolumeChanged;
    public event Action? SessionDisconnected;

    public VolumeController(string? aumid)
    {
        string targetLabel = Strings.SystemVolume;
        string deviceName = "";
        var allEnumerated = new List<AudioSessionControl>();
        try
        {
            using var en = new MMDeviceEnumerator();
            _dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            try { deviceName = ShortenDeviceName(_dev.FriendlyName); } catch { }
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
        DeviceName = deviceName;
        SubscribeVolumeEvents();
    }

    internal static string ShortenDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string s = name.Trim();
        int paren = s.IndexOf(" (", StringComparison.Ordinal);
        if (paren >= 3)
            s = s[..paren].Trim();
        return s.Length > 28 ? s[..27] + "…" : s;
    }

    void SubscribeVolumeEvents()
    {
        try
        {
            if (_master || _ownedSessions.Count == 0)
            {
                if (_dev != null)
                {
                    _endpointVol = _dev.AudioEndpointVolume;
                    _endpointVol.OnVolumeNotification += OnEndpointVolumeNotification;
                }
            }
            else
            {
                _sessionRelay = new SessionEventRelay(this);
                foreach (var s in _ownedSessions)
                {
                    try { s.RegisterEventClient(_sessionRelay); } catch { }
                }
            }
        }
        catch { }
    }

    void OnEndpointVolumeNotification(AudioVolumeNotificationData data)
    {
        if (_disposed) return;
        float val = data.Muted ? 0f : Math.Clamp(data.MasterVolume, 0f, 1f);
        _ = Task.Run(() =>
        {
            if (!_disposed) VolumeChanged?.Invoke(val);
        });
    }

    void NotifySessionVolumeChanged(float volume, bool isMuted)
    {
        if (_disposed) return;
        if (_vols.Count <= 1)
        {
            float val = isMuted ? 0f : Math.Clamp(volume, 0f, 1f);
            _ = Task.Run(() =>
            {
                if (!_disposed) VolumeChanged?.Invoke(val);
            });
        }
        else
        {
            _ = Task.Run(() =>
            {
                if (_disposed) return;
                float val = Get();
                if (!_disposed) VolumeChanged?.Invoke(val);
            });
        }
    }

    void NotifySessionDisconnected()
    {
        if (_disposed) return;
        _ = Task.Run(() =>
        {
            if (!_disposed) SessionDisconnected?.Invoke();
        });
    }

    sealed class SessionEventRelay(VolumeController owner) : IAudioSessionEventsHandler
    {
        public void OnVolumeChanged(float volume, bool isMuted) => owner.NotifySessionVolumeChanged(volume, isMuted);
        public void OnDisplayNameChanged(string displayName) { }
        public void OnIconPathChanged(string iconPath) { }
        public void OnChannelVolumeChanged(uint channelCount, IntPtr newVolumes, uint channelIndex) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
        public void OnStateChanged(AudioSessionState state) { }
        public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason) => owner.NotifySessionDisconnected();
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
            if (_endpointVol != null)
            {
                try { _endpointVol.OnVolumeNotification -= OnEndpointVolumeNotification; } catch { }
                _endpointVol = null;
            }
            var relay = _sessionRelay;
            _sessionRelay = null;
            _vols.Clear();
            foreach (var s in _ownedSessions)
            {
                if (relay != null)
                {
                    try { s.UnRegisterEventClient(relay); } catch { }
                }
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
                    // Warm up the output device cache immediately on the same enumerator
                    AudioOutputSwitcher.RefreshCacheUsingEnumerator(en);
                }
                catch { }
            }
        });
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (_disposed || flow != DataFlow.Render || role != Role.Multimedia) return;
        AudioOutputSwitcher.MarkDefaultOptimistic(defaultDeviceId);
        AudioOutputSwitcher.RefreshCacheAsync(delayMs: 120);
        // Per Core Audio rules, return immediately from callback and dispatch work asynchronously
        _ = Task.Run(() =>
        {
            if (!_disposed) DefaultRenderDeviceChanged?.Invoke();
        });
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (!_disposed) AudioOutputSwitcher.RefreshCacheAsync(delayMs: 150);
    }

    public void OnDeviceAdded(string deviceId)
    {
        if (!_disposed) AudioOutputSwitcher.RefreshCacheAsync(delayMs: 150);
    }

    public void OnDeviceRemoved(string deviceId)
    {
        if (!_disposed) AudioOutputSwitcher.RefreshCacheAsync(delayMs: 150);
    }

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

/// <summary>
/// Enumerates active Windows playback devices and switches the system default audio endpoint
/// via the standard Core Audio IPolicyConfig COM interface (works on Windows 7–11 without admin rights).
/// </summary>
static class AudioOutputSwitcher
{
    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    class PolicyConfigClient { }

    [Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, bool bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, bool bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, Role role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, bool bVisible);
    }

    static volatile IReadOnlyList<AudioOutputDevice> _cachedDevices = Array.Empty<AudioOutputDevice>();
    static volatile bool _cacheReady;
    static int _cacheVersion;
    static int _refreshSeq;

    public static bool IsCacheReady => _cacheReady;
    public static int CacheVersion => Volatile.Read(ref _cacheVersion);
    public static IReadOnlyList<AudioOutputDevice> GetCachedOutputDevices() => _cachedDevices;

    public static void RefreshCacheAsync(int delayMs = 0)
    {
        int seq = Interlocked.Increment(ref _refreshSeq);
        _ = Task.Run(async () =>
        {
            if (delayMs > 0)
                await Task.Delay(delayMs).ConfigureAwait(false);
            if (seq != Volatile.Read(ref _refreshSeq)) return;
            var list = GetActiveOutputDevices();
            if (seq != Volatile.Read(ref _refreshSeq)) return;
            PublishCache(list);
        });
    }

    internal static void RefreshCacheUsingEnumerator(MMDeviceEnumerator en)
    {
        var list = EnumerateWithEnumerator(en);
        PublishCache(list);
    }

    public static void MarkDefaultOptimistic(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        var cur = _cachedDevices;
        if (cur.Count == 0) return;

        bool changed = false;
        var updated = new AudioOutputDevice[cur.Count];
        for (int i = 0; i < cur.Count; i++)
        {
            bool isDef = string.Equals(cur[i].Id, deviceId, StringComparison.OrdinalIgnoreCase);
            if (cur[i].IsDefault != isDef) changed = true;
            updated[i] = cur[i] with { IsDefault = isDef };
        }
        if (changed)
            PublishCache(updated);
    }

    static void PublishCache(IReadOnlyList<AudioOutputDevice> list)
    {
        _cachedDevices = list;
        _cacheReady = true;
        Interlocked.Increment(ref _cacheVersion);
    }

    public static List<AudioOutputDevice> GetActiveOutputDevices()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            return EnumerateWithEnumerator(en);
        }
        catch
        {
            return new List<AudioOutputDevice>();
        }
    }

    static List<AudioOutputDevice> EnumerateWithEnumerator(MMDeviceEnumerator en)
    {
        var list = new List<AudioOutputDevice>();
        try
        {
            string? defaultId = null;
            try
            {
                using var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = def.ID;
            }
            catch { }

            var col = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var d in col)
            {
                try
                {
                    string id = d.ID;
                    string name = d.FriendlyName;
                    bool isDef = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                    list.Add(new AudioOutputDevice(id, name, isDef));
                }
                catch { }
                finally
                {
                    try { d.Dispose(); } catch { }
                }
            }
        }
        catch { }
        return list;
    }

    public static bool SetDefaultOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        MarkDefaultOptimistic(deviceId);
        object? comObj = null;
        try
        {
            comObj = new PolicyConfigClient();
            var policy = (IPolicyConfig)comObj;
            int hr1 = policy.SetDefaultEndpoint(deviceId, Role.Console);
            int hr2 = policy.SetDefaultEndpoint(deviceId, Role.Multimedia);
            int hr3 = policy.SetDefaultEndpoint(deviceId, Role.Communications);
            return hr1 == 0 || hr2 == 0 || hr3 == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (comObj != null)
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }
    }
}
