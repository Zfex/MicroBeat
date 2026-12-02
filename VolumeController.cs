using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace TaskbarPlayer;

/// <summary>
/// Controls per-application volume & mute via Windows Core Audio (WASAPI),
/// falling back to system master volume when no matching audio session is found.
/// </summary>
sealed class VolumeController : IDisposable
{
    MMDevice? _dev;
    readonly List<AudioSessionControl> _ownedSessions = new();
    readonly List<SimpleAudioVolume> _vols = new();
    bool _master;
    float _preMute = 0.5f;

    public bool IsMaster => _master;
    public string TargetLabel { get; }

    public VolumeController(string? aumid)
    {
        string targetLabel = "Система";
        try
        {
            using var en = new MMDeviceEnumerator();
            _dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var mgr = _dev.AudioSessionManager;
            mgr.RefreshSessions();
            var sessions = mgr.Sessions;
            string key = MediaController.NormalizeAumidKey(aumid);

            var matched = new List<AudioSessionControl>();
            AudioSessionControl? lastActive = null;
            string? lastActiveName = null;
            int activeCount = 0;

            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if (s.IsSystemSoundsSession) continue;

                string name = "";
                try
                {
                    using var proc = Process.GetProcessById((int)s.GetProcessID);
                    name = proc.ProcessName.ToLowerInvariant();
                }
                catch { }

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

        TargetLabel = string.IsNullOrWhiteSpace(targetLabel) ? "Система" : targetLabel;
    }

    public bool IsMuted()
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
        try
        {
            if (IsMuted()) return 0f;
            if (_master || _vols.Count == 0)
                return _dev?.AudioEndpointVolume.MasterVolumeLevelScalar ?? 0f;
            float max = 0;
            foreach (var v in _vols) max = Math.Max(max, v.Volume);
            return max;
        }
        catch { return 0f; }
    }

    public float GetRawLevel()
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
        try
        {
            float current = Get();
            if (current > 0.001f)
            {
                _preMute = current;
                Set(0f);
                return 0f;
            }
            else
            {
                float raw = GetRawLevel();
                float restore = raw > 0.02f ? raw : Math.Max(0.10f, _preMute);
                Set(restore);
                return restore;
            }
        }
        catch { return 0f; }
    }

    public float Adjust(float delta)
    {
        float cur = Get();
        float next = (float)Math.Round(Math.Clamp(cur + delta, 0f, 1f) * 100f) / 100f;
        Set(next);
        return next;
    }

    public void Dispose()
    {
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
