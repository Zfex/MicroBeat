using System.Diagnostics;
using System.Drawing.Drawing2D;
using Windows.Media;
using Windows.Media.Control;

namespace TaskbarPlayer;

readonly record struct SessionSummary(string Aumid, string DisplayName, bool IsPlaying, bool IsCurrent);

sealed class MediaController : IDisposable
{
    readonly Control _sync;
    GlobalSystemMediaTransportControlsSessionManager? _mgr;
    GlobalSystemMediaTransportControlsSession? _session;
    volatile string? _pinnedAumid;
    int _propsSeq;
    int _attachSeq;
    int _sessionsSeq;
    volatile bool _disposed;

    volatile IReadOnlyList<SessionSummary> _cachedSessions = Array.Empty<SessionSummary>();
    bool _titleIsUntitled;

    public bool HasSession => _session != null;
    public string Title { get; private set; } = Strings.NothingPlaying;
    public string Artist { get; private set; } = "";
    public string AlbumTitle { get; private set; } = "";
    public bool Playing { get; private set; }
    public Bitmap? Cover { get; private set; }
    public Bitmap? CoverSmall { get; private set; }
    public Color? CoverAccent { get; private set; }
    public TimeSpan Duration { get; private set; }
    public string? Aumid => _session?.SourceAppUserModelId;
    public string FriendlyAppName => FormatAppName(Aumid);

    public bool CanSkipPrev { get; private set; } = true;
    public bool CanSkipNext { get; private set; } = true;
    public bool CanSeek { get; private set; } = true;
    public bool CanShuffle { get; private set; }
    public bool ShuffleActive { get; private set; }
    public bool CanRepeat { get; private set; }
    public MediaPlaybackAutoRepeatMode RepeatMode { get; private set; } = MediaPlaybackAutoRepeatMode.None;

    TimeSpan _pos;
    DateTimeOffset _stamp;

    public event Action? StateChanged;
    public event Action? TimelineChanged;
    public event Action? SessionSwitched;
    public event Action? SessionsListChanged;

    public MediaController(Control uiSyncControl)
    {
        _sync = uiSyncControl;
    }

    public async Task InitializeAsync()
    {
        try
        {
            var mgr = await Task.Run(async () => await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()).ConfigureAwait(false);
            if (_disposed) return;
            _mgr = mgr;
            _mgr.CurrentSessionChanged += OnSessionsChanged;
            _mgr.SessionsChanged += OnSessionsChanged;
            AttachAsync(preferSystemCurrent: true);
        }
        catch { }
    }

    void OnSessionsChanged(object? sender, object? args)
    {
        if (_disposed) return;
        AttachAsync(preferSystemCurrent: _pinnedAumid == null);
    }

    /// <summary>
    /// Returns the cached session list instantly with zero WinRT IPC on the UI thread.
    /// </summary>
    public IReadOnlyList<SessionSummary> GetSessions() => _cachedSessions;

    public void RefreshSessionsAsync()
    {
        if (_disposed || _mgr == null) return;
        int seq = Interlocked.Increment(ref _sessionsSeq);
        var mgr = _mgr;
        var current = _session;

        _ = Task.Run(() =>
        {
            if (_disposed || seq != Volatile.Read(ref _sessionsSeq)) return;
            var list = BuildSessionSummaries(mgr, current);
            if (_disposed || seq != Volatile.Read(ref _sessionsSeq)) return;
            SafeUiInvoke(() =>
            {
                if (_disposed || seq != Volatile.Read(ref _sessionsSeq)) return;
                if (!SessionsEqual(_cachedSessions, list))
                {
                    _cachedSessions = list;
                    SessionsListChanged?.Invoke();
                }
            });
        });
    }

    public void SelectSessionByAumid(string? aumid)
    {
        _pinnedAumid = aumid;
        AttachAsync(preferSystemCurrent: aumid == null);
    }

    public void RefreshLanguage()
    {
        if (_session == null)
        {
            Title = Strings.NothingPlaying;
            StateChanged?.Invoke();
        }
        else if (_titleIsUntitled)
        {
            Title = Strings.Untitled;
            StateChanged?.Invoke();
        }
        RefreshSessionsAsync();
    }

    void AttachAsync(bool preferSystemCurrent)
    {
        if (_disposed || _mgr == null) return;
        int seq = Interlocked.Increment(ref _attachSeq);
        var mgr = _mgr;
        string? pinned = _pinnedAumid;

        _ = Task.Run(() =>
        {
            if (_disposed || seq != Volatile.Read(ref _attachSeq)) return;

            GlobalSystemMediaTransportControlsSession? target = null;
            bool clearPinned = false;
            try
            {
                var all = mgr.GetSessions();
                if (!preferSystemCurrent && !string.IsNullOrEmpty(pinned))
                {
                    foreach (var s in all)
                    {
                        if (string.Equals(s.SourceAppUserModelId, pinned, StringComparison.OrdinalIgnoreCase))
                        {
                            target = s;
                            break;
                        }
                    }
                    if (target == null) clearPinned = true;
                }
                target ??= mgr.GetCurrentSession();
                if (target == null && all.Count > 0) target = all[0];
            }
            catch { }

            var summaries = BuildSessionSummaries(mgr, target);

            if (_disposed || seq != Volatile.Read(ref _attachSeq)) return;

            SafeUiInvoke(() =>
            {
                if (_disposed || seq != Volatile.Read(ref _attachSeq)) return;
                if (clearPinned && string.Equals(_pinnedAumid, pinned, StringComparison.OrdinalIgnoreCase))
                    _pinnedAumid = null;

                bool listChanged = !SessionsEqual(_cachedSessions, summaries);
                _cachedSessions = summaries;
                ApplyAttachedSession(target, listChanged);
            });
        });
    }

    void ApplyAttachedSession(GlobalSystemMediaTransportControlsSession? target, bool listChanged)
    {
        if (ReferenceEquals(target, _session) && target != null)
        {
            if (listChanged) SessionsListChanged?.Invoke();
            return;
        }

        DetachCurrent();
        _session = target;

        if (_session == null)
        {
            Interlocked.Increment(ref _propsSeq);
            _titleIsUntitled = false;
            Title = Strings.NothingPlaying;
            Artist = "";
            AlbumTitle = "";
            Playing = false;
            Duration = TimeSpan.Zero;
            _pos = TimeSpan.Zero;
            CanShuffle = false;
            CanRepeat = false;
            ShuffleActive = false;
            RepeatMode = MediaPlaybackAutoRepeatMode.None;
            ReplaceCover(null, null, null);
            SessionSwitched?.Invoke();
            if (listChanged) SessionsListChanged?.Invoke();
            StateChanged?.Invoke();
            return;
        }

        _session.MediaPropertiesChanged += OnProps;
        _session.PlaybackInfoChanged += OnPlayback;
        _session.TimelinePropertiesChanged += OnTimeline;

        ReadPlaybackInfo(_session);
        ReadTimeline(_session);
        SessionSwitched?.Invoke();
        if (listChanged) SessionsListChanged?.Invoke();
        OnProps(_session, null);
    }

    static List<SessionSummary> BuildSessionSummaries(
        GlobalSystemMediaTransportControlsSessionManager mgr,
        GlobalSystemMediaTransportControlsSession? current)
    {
        var list = new List<SessionSummary>();
        try
        {
            string? curAumid = current?.SourceAppUserModelId;
            var sessions = mgr.GetSessions();
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                string aumid = s.SourceAppUserModelId ?? "";
                bool playing = false;
                try
                {
                    playing = s.GetPlaybackInfo()?.PlaybackStatus ==
                              GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                }
                catch { }
                bool isCurrent = ReferenceEquals(s, current) ||
                                 (curAumid != null && string.Equals(aumid, curAumid, StringComparison.OrdinalIgnoreCase));
                list.Add(new SessionSummary(aumid, FormatAppName(aumid), playing, isCurrent));
            }
        }
        catch { }
        return list;
    }

    static bool SessionsEqual(IReadOnlyList<SessionSummary> a, IReadOnlyList<SessionSummary> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    void DetachCurrent()
    {
        if (_session == null) return;
        try
        {
            _session.MediaPropertiesChanged -= OnProps;
            _session.PlaybackInfoChanged -= OnPlayback;
            _session.TimelinePropertiesChanged -= OnTimeline;
        }
        catch { }
        _session = null;
    }

    void OnProps(GlobalSystemMediaTransportControlsSession s, object? _)
    {
        int seq = Interlocked.Increment(ref _propsSeq);
        _ = Task.Run(async () =>
        {
            try
            {
                var p = await s.TryGetMediaPropertiesAsync();
                if (_disposed || seq != Volatile.Read(ref _propsSeq)) return;

                Bitmap? bmp = null;
                Bitmap? bmpSmall = null;
                Color? col = null;
                try
                {
                    if (p.Thumbnail != null)
                    {
                        using var rs = await p.Thumbnail.OpenReadAsync();
                        using var st = rs.AsStreamForRead();
                        using var ms = new MemoryStream();
                        await st.CopyToAsync(ms);
                        ms.Position = 0;
                        using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
                        int side = Math.Min(img.Width, img.Height);
                        int srcX = (img.Width - side) / 2;
                        int srcY = (img.Height - side) / 2;

                        const int BigSize = 512;
                        bmp = new Bitmap(BigSize, BigSize);
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(img, new Rectangle(0, 0, BigSize, BigSize),
                                srcX, srcY, side, side, GraphicsUnit.Pixel);
                        }

                        const int SmallSize = 64;
                        bmpSmall = new Bitmap(SmallSize, SmallSize);
                        using (var g = Graphics.FromImage(bmpSmall))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(bmp, new Rectangle(0, 0, SmallSize, SmallSize));
                        }

                        col = ThemeAndGraphics.ExtractVibrantColor(bmpSmall);
                    }
                }
                catch
                {
                    bmp?.Dispose();
                    bmpSmall?.Dispose();
                    bmp = null;
                    bmpSmall = null;
                    col = null;
                }

                if (_disposed || seq != Volatile.Read(ref _propsSeq))
                {
                    bmp?.Dispose();
                    bmpSmall?.Dispose();
                    return;
                }

                bool isUntitled = string.IsNullOrWhiteSpace(p.Title);
                string title = isUntitled ? Strings.Untitled : p.Title.Trim();
                string artist = !string.IsNullOrWhiteSpace(p.Artist) ? p.Artist.Trim() : (p.AlbumArtist?.Trim() ?? "");
                string album = p.AlbumTitle?.Trim() ?? "";

                SafeUiInvoke(() =>
                {
                    if (_disposed || !ReferenceEquals(s, _session) || seq != Volatile.Read(ref _propsSeq))
                    {
                        bmp?.Dispose();
                        bmpSmall?.Dispose();
                        return;
                    }
                    _titleIsUntitled = isUntitled;
                    Title = title;
                    Artist = artist;
                    AlbumTitle = album;
                    ReplaceCover(bmp, bmpSmall, col);
                    ReadTimeline(s);
                    StateChanged?.Invoke();
                });
            }
            catch { }
        });
    }

    void OnPlayback(GlobalSystemMediaTransportControlsSession s, object? _)
    {
        SafeUiInvoke(() =>
        {
            if (_disposed || !ReferenceEquals(s, _session)) return;
            ReadPlaybackInfo(s);
            ReadTimeline(s);
            StateChanged?.Invoke();
            RefreshSessionsAsync();
        });
    }

    void OnTimeline(GlobalSystemMediaTransportControlsSession s, object? _)
    {
        SafeUiInvoke(() =>
        {
            if (_disposed || !ReferenceEquals(s, _session)) return;
            ReadTimeline(s);
            TimelineChanged?.Invoke();
        });
    }

    void ReadPlaybackInfo(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            var info = s.GetPlaybackInfo();
            Playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var ctrl = info.Controls;
            CanSkipPrev = ctrl?.IsPreviousEnabled ?? true;
            CanSkipNext = ctrl?.IsNextEnabled ?? true;
            CanSeek = ctrl?.IsPlaybackPositionEnabled ?? true;
            CanShuffle = ctrl?.IsShuffleEnabled ?? false;
            ShuffleActive = info.IsShuffleActive ?? false;
            CanRepeat = ctrl?.IsRepeatEnabled ?? false;
            RepeatMode = info.AutoRepeatMode ?? MediaPlaybackAutoRepeatMode.None;
        }
        catch { }
    }

    void ReadTimeline(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            var t = s.GetTimelineProperties();
            var d = t.EndTime - t.StartTime;
            Duration = d > TimeSpan.Zero ? d : TimeSpan.Zero;
            _pos = t.Position - t.StartTime;
            _stamp = t.LastUpdatedTime;
        }
        catch
        {
            Duration = TimeSpan.Zero;
        }
    }

    public TimeSpan CurrentPosition()
    {
        var p = _pos;
        if (Playing && _stamp.Year > 2000) p += DateTimeOffset.Now - _stamp;
        if (p < TimeSpan.Zero) p = TimeSpan.Zero;
        if (Duration > TimeSpan.Zero && p > Duration) p = Duration;
        return p;
    }

    void ReplaceCover(Bitmap? next, Bitmap? nextSmall, Color? accent)
    {
        var old = Cover;
        var oldSmall = CoverSmall;
        Cover = next;
        CoverSmall = nextSmall;
        CoverAccent = accent;
        old?.Dispose();
        oldSmall?.Dispose();
    }

    public async Task PrevAsync()
    {
        try { if (_session != null) await _session.TrySkipPreviousAsync(); } catch { }
    }

    public async Task TogglePlayPauseAsync()
    {
        try { if (_session != null) await _session.TryTogglePlayPauseAsync(); } catch { }
    }

    public async Task NextAsync()
    {
        try { if (_session != null) await _session.TrySkipNextAsync(); } catch { }
    }

    public async Task ToggleShuffleAsync()
    {
        try
        {
            if (_session != null && CanShuffle)
            {
                bool next = !ShuffleActive;
                if (await _session.TryChangeShuffleActiveAsync(next))
                {
                    ShuffleActive = next;
                    StateChanged?.Invoke();
                }
            }
        }
        catch { }
    }

    public async Task CycleRepeatAsync()
    {
        try
        {
            if (_session != null && CanRepeat)
            {
                var next = RepeatMode switch
                {
                    MediaPlaybackAutoRepeatMode.None => MediaPlaybackAutoRepeatMode.List,
                    MediaPlaybackAutoRepeatMode.List => MediaPlaybackAutoRepeatMode.Track,
                    _ => MediaPlaybackAutoRepeatMode.None
                };
                if (await _session.TryChangeAutoRepeatModeAsync(next))
                {
                    RepeatMode = next;
                    StateChanged?.Invoke();
                }
            }
        }
        catch { }
    }

    public async Task SeekAsync(double fraction)
    {
        var s = _session;
        if (s == null || Duration <= TimeSpan.Zero) return;
        try
        {
            fraction = Math.Clamp(fraction, 0, 1);
            var t = s.GetTimelineProperties();
            var target = TimeSpan.FromTicks((long)(Duration.Ticks * fraction));
            _pos = target;
            _stamp = DateTimeOffset.Now;
            TimelineChanged?.Invoke();
            await s.TryChangePlaybackPositionAsync((t.StartTime + target).Ticks);
        }
        catch { }
    }

    public async Task SeekRelativeAsync(TimeSpan delta)
    {
        if (Duration <= TimeSpan.Zero) return;
        var next = CurrentPosition() + delta;
        double f = Math.Clamp(next.TotalSeconds / Duration.TotalSeconds, 0, 1);
        await SeekAsync(f);
    }

    public void FocusSourceApp()
    {
        string key = NormalizeAumidKey(Aumid);
        if (key.Length < 2) return;
        _ = Task.Run(() =>
        {
            Process[]? procs = null;
            try
            {
                procs = Process.GetProcesses();
                foreach (var proc in procs)
                {
                    try
                    {
                        if (proc.MainWindowHandle == IntPtr.Zero) continue;
                        string name = proc.ProcessName.ToLowerInvariant();
                        if (name.Contains(key) || key.Contains(name))
                        {
                            IntPtr h = proc.MainWindowHandle;
                            if (NativeMethods.IsIconic(h)) NativeMethods.ShowWindow(h, NativeMethods.SW_RESTORE);
                            NativeMethods.SetForegroundWindow(h);
                            return;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                if (procs != null)
                {
                    foreach (var p in procs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        });
    }

    public static string NormalizeAumidKey(string? aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return "";
        string k = aumid.ToLowerInvariant();
        int bang = k.IndexOf('!');
        if (bang > 0) k = k[..bang];
        int under = k.IndexOf('_');
        if (under > 0) k = k[..under];
        if (k.EndsWith(".exe")) k = k[..^4];
        int dot = k.LastIndexOf('.');
        if (dot >= 0 && dot < k.Length - 2)
        {
            string tail = k[(dot + 1)..];
            if (tail.Length >= 3) k = tail;
        }
        return k;
    }

    public static string FormatAppName(string? aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return "";
        string low = aumid.ToLowerInvariant();
        if (low.Contains("spotify")) return "Spotify";
        if (low.Contains("yandex") && low.Contains("music")) return Strings.YandexMusic;
        if (low.Contains("yandex")) return Strings.YandexBrowser;
        if (low.Contains("chrome")) return "Chrome";
        if (low.Contains("msedge") || low.Contains("edge")) return "Edge";
        if (low.Contains("firefox")) return "Firefox";
        if (low.Contains("opera")) return "Opera";
        if (low.Contains("brave")) return "Brave";
        if (low.Contains("telegram")) return "Telegram";
        if (low.Contains("discord")) return "Discord";
        if (low.Contains("vlc")) return "VLC";
        if (low.Contains("aimp")) return "AIMP";
        if (low.Contains("foobar")) return "foobar2000";
        if (low.Contains("musicbee")) return "MusicBee";
        if (low.Contains("applemusic") || low.Contains("itunes")) return "Apple Music";
        if (low.Contains("zunemusic") || low.Contains("mediaplayer")) return "Media Player";
        if (low.Contains("vk")) return "VK";

        string key = NormalizeAumidKey(aumid);
        if (string.IsNullOrEmpty(key)) return Strings.DefaultPlayerName;
        return char.ToUpperInvariant(key[0]) + key[1..];
    }

    void SafeUiInvoke(Action action)
    {
        if (_disposed || _sync.IsDisposed) return;
        try
        {
            if (_sync.IsHandleCreated)
                _sync.BeginInvoke(action);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DetachCurrent();
        if (_mgr != null)
        {
            try
            {
                _mgr.CurrentSessionChanged -= OnSessionsChanged;
                _mgr.SessionsChanged -= OnSessionsChanged;
            }
            catch { }
        }
        Cover?.Dispose();
        Cover = null;
        CoverSmall?.Dispose();
        CoverSmall = null;
    }
}
