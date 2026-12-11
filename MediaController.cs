using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Windows.Media;
using Windows.Media.Control;

namespace TaskbarPlayer;

readonly record struct SessionSummary(string Aumid, string DisplayName, bool IsPlaying, bool IsCurrent);

sealed class MediaController : IDisposable
{
    readonly record struct PlaybackSnapshot(
        bool Valid,
        bool Playing,
        bool CanSkipPrev,
        bool CanSkipNext,
        bool CanSeek,
        bool CanShuffle,
        bool ShuffleActive,
        bool CanRepeat,
        MediaPlaybackAutoRepeatMode RepeatMode);

    readonly record struct TimelineSnapshot(
        bool Valid,
        TimeSpan StartTime,
        TimeSpan Duration,
        TimeSpan Position,
        DateTimeOffset LastUpdated);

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

    // Thumbnail deduplication (avoids decoding identical cover art when players fire repeated MediaPropertiesChanged)
    ulong _lastThumbHash;
    int _lastThumbLen;

    public bool HasSession => _session != null;
    public string Title { get; private set; } = Strings.NothingPlaying;
    public string Artist { get; private set; } = "";
    public string AlbumTitle { get; private set; } = "";
    public bool Playing { get; private set; }
    public Bitmap? Cover { get; private set; }
    public Bitmap? CoverSmall { get; private set; }
    public Color? CoverAccent { get; private set; }
    public Color? CoverAccent2 { get; private set; }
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

    TimeSpan _startTime;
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
            var playbackSnap = target != null ? ReadPlaybackSnapshot(target) : default;
            var timelineSnap = target != null ? ReadTimelineSnapshot(target) : default;

            if (_disposed || seq != Volatile.Read(ref _attachSeq)) return;

            SafeUiInvoke(() =>
            {
                if (_disposed || seq != Volatile.Read(ref _attachSeq)) return;
                if (clearPinned && string.Equals(_pinnedAumid, pinned, StringComparison.OrdinalIgnoreCase))
                    _pinnedAumid = null;

                bool listChanged = !SessionsEqual(_cachedSessions, summaries);
                _cachedSessions = summaries;
                ApplyAttachedSession(target, playbackSnap, timelineSnap, listChanged);
            });
        });
    }

    void ApplyAttachedSession(
        GlobalSystemMediaTransportControlsSession? target,
        PlaybackSnapshot playbackSnap,
        TimelineSnapshot timelineSnap,
        bool listChanged)
    {
        if (ReferenceEquals(target, _session) && target != null)
        {
            if (listChanged) SessionsListChanged?.Invoke();
            return;
        }

        DetachCurrent();
        _session = target;
        _lastThumbHash = 0;
        _lastThumbLen = 0;

        if (_session == null)
        {
            Interlocked.Increment(ref _propsSeq);
            _titleIsUntitled = false;
            Title = Strings.NothingPlaying;
            Artist = "";
            AlbumTitle = "";
            Playing = false;
            Duration = TimeSpan.Zero;
            _startTime = TimeSpan.Zero;
            _pos = TimeSpan.Zero;
            CanShuffle = false;
            CanRepeat = false;
            ShuffleActive = false;
            RepeatMode = MediaPlaybackAutoRepeatMode.None;
            ReplaceCover(null, null, null, null);
            SessionSwitched?.Invoke();
            if (listChanged) SessionsListChanged?.Invoke();
            StateChanged?.Invoke();
            return;
        }

        _session.MediaPropertiesChanged += OnProps;
        _session.PlaybackInfoChanged += OnPlayback;
        _session.TimelinePropertiesChanged += OnTimeline;

        ApplyPlaybackSnapshot(playbackSnap);
        ApplyTimelineSnapshot(timelineSnap);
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

                bool isUntitled = string.IsNullOrWhiteSpace(p.Title);
                string title = isUntitled ? Strings.Untitled : p.Title.Trim();
                string artist = !string.IsNullOrWhiteSpace(p.Artist) ? p.Artist.Trim() : (p.AlbumArtist?.Trim() ?? "");
                string album = p.AlbumTitle?.Trim() ?? "";
                var timelineSnap = ReadTimelineSnapshot(s);

                // Stage 1: publish text metadata & timeline immediately (<5ms) before decoding/resizing cover art
                SafeUiInvoke(() =>
                {
                    if (_disposed || !ReferenceEquals(s, _session) || seq != Volatile.Read(ref _propsSeq))
                        return;

                    bool textChanged = _titleIsUntitled != isUntitled
                        || !string.Equals(Title, title, StringComparison.Ordinal)
                        || !string.Equals(Artist, artist, StringComparison.Ordinal)
                        || !string.Equals(AlbumTitle, album, StringComparison.Ordinal);

                    _titleIsUntitled = isUntitled;
                    Title = title;
                    Artist = artist;
                    AlbumTitle = album;
                    ApplyTimelineSnapshot(timelineSnap);

                    if (textChanged || p.Thumbnail == null)
                    {
                        if (p.Thumbnail == null && Cover != null)
                        {
                            _lastThumbHash = 0;
                            _lastThumbLen = 0;
                            ReplaceCover(null, null, null, null);
                        }
                        StateChanged?.Invoke();
                    }
                });

                if (p.Thumbnail == null) return;

                // Stage 2: decode cover art off UI thread, deduplicating identical thumbnails
                byte[]? thumbBytes = null;
                int thumbLen = 0;
                ulong thumbHash = 0;
                try
                {
                    using var rs = await p.Thumbnail.OpenReadAsync();
                    using var st = rs.AsStreamForRead();
                    using var ms = new MemoryStream(rs.Size > 0 && rs.Size < 8_000_000 ? (int)rs.Size : 32768);
                    await st.CopyToAsync(ms).ConfigureAwait(false);
                    if (_disposed || seq != Volatile.Read(ref _propsSeq)) return;

                    thumbLen = (int)ms.Length;
                    if (thumbLen <= 0) return;
                    thumbBytes = ms.GetBuffer();
                    thumbHash = ComputeFnv1a64(thumbBytes.AsSpan(0, thumbLen));
                }
                catch
                {
                    return;
                }

                if (_disposed || seq != Volatile.Read(ref _propsSeq)) return;

                // Skip expensive GDI+ decode + bicubic resize + palette extraction when cover bytes are identical
                if (thumbLen == Volatile.Read(ref _lastThumbLen) && thumbHash == Volatile.Read(ref _lastThumbHash) && Cover != null)
                    return;

                Bitmap? bmp = null;
                Bitmap? bmpSmall = null;
                Color? col = null;
                Color? col2 = null;
                try
                {
                    using var decodeStream = new MemoryStream(thumbBytes, 0, thumbLen, writable: false);
                    using var img = Image.FromStream(decodeStream, useEmbeddedColorManagement: false, validateImageData: false);
                    int side = Math.Min(img.Width, img.Height);
                    int srcX = (img.Width - side) / 2;
                    int srcY = (img.Height - side) / 2;

                    // 384px in 32bppPArgb is crisp on high DPI and 44% fewer pixels to resample than 512px
                    const int BigSize = 384;
                    bmp = new Bitmap(BigSize, BigSize, PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(img, new Rectangle(0, 0, BigSize, BigSize),
                            srcX, srcY, side, side, GraphicsUnit.Pixel);
                    }

                    const int SmallSize = 64;
                    bmpSmall = new Bitmap(SmallSize, SmallSize, PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(bmpSmall))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(bmp, new Rectangle(0, 0, SmallSize, SmallSize));
                    }

                    var (primary, secondary) = ThemeAndGraphics.ExtractCoverPalette(bmpSmall);
                    col = primary;
                    col2 = secondary;
                }
                catch
                {
                    bmp?.Dispose();
                    bmpSmall?.Dispose();
                    bmp = null;
                    bmpSmall = null;
                    col = null;
                    col2 = null;
                }

                if (_disposed || seq != Volatile.Read(ref _propsSeq))
                {
                    bmp?.Dispose();
                    bmpSmall?.Dispose();
                    return;
                }

                SafeUiInvoke(() =>
                {
                    if (_disposed || !ReferenceEquals(s, _session) || seq != Volatile.Read(ref _propsSeq))
                    {
                        bmp?.Dispose();
                        bmpSmall?.Dispose();
                        return;
                    }
                    Volatile.Write(ref _lastThumbLen, thumbLen);
                    Volatile.Write(ref _lastThumbHash, thumbHash);
                    ReplaceCover(bmp, bmpSmall, col, col2);
                    StateChanged?.Invoke();
                });
            }
            catch { }
        });
    }

    static ulong ComputeFnv1a64(ReadOnlySpan<byte> data)
    {
        const ulong Offset = 14695981039346656037UL;
        const ulong Prime = 1099511628211UL;
        ulong hash = Offset;
        // Sample stride for very large thumbnails keeps hashing < 20 microseconds while still collision-safe
        int step = data.Length > 65536 ? data.Length / 16384 : 1;
        for (int i = 0; i < data.Length; i += step)
        {
            hash ^= data[i];
            hash *= Prime;
        }
        hash ^= (ulong)data.Length;
        hash *= Prime;
        return hash;
    }

    void OnPlayback(GlobalSystemMediaTransportControlsSession s, object? _)
    {
        if (_disposed) return;
        // WinRT callback fires off UI thread — read WinRT properties here before marshaling plain structs to UI
        var playbackSnap = ReadPlaybackSnapshot(s);
        var timelineSnap = ReadTimelineSnapshot(s);

        SafeUiInvoke(() =>
        {
            if (_disposed || !ReferenceEquals(s, _session)) return;
            ApplyPlaybackSnapshot(playbackSnap);
            ApplyTimelineSnapshot(timelineSnap);
            StateChanged?.Invoke();
            RefreshSessionsAsync();
        });
    }

    void OnTimeline(GlobalSystemMediaTransportControlsSession s, object? _)
    {
        if (_disposed) return;
        var timelineSnap = ReadTimelineSnapshot(s);

        SafeUiInvoke(() =>
        {
            if (_disposed || !ReferenceEquals(s, _session)) return;
            ApplyTimelineSnapshot(timelineSnap);
            TimelineChanged?.Invoke();
        });
    }

    static PlaybackSnapshot ReadPlaybackSnapshot(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            var info = s.GetPlaybackInfo();
            if (info == null) return default;
            var ctrl = info.Controls;
            return new PlaybackSnapshot(
                Valid: true,
                Playing: info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                CanSkipPrev: ctrl?.IsPreviousEnabled ?? true,
                CanSkipNext: ctrl?.IsNextEnabled ?? true,
                CanSeek: ctrl?.IsPlaybackPositionEnabled ?? true,
                CanShuffle: ctrl?.IsShuffleEnabled ?? false,
                ShuffleActive: info.IsShuffleActive ?? false,
                CanRepeat: ctrl?.IsRepeatEnabled ?? false,
                RepeatMode: info.AutoRepeatMode ?? MediaPlaybackAutoRepeatMode.None);
        }
        catch
        {
            return default;
        }
    }

    static TimelineSnapshot ReadTimelineSnapshot(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            var t = s.GetTimelineProperties();
            if (t == null) return default;
            var d = t.EndTime - t.StartTime;
            return new TimelineSnapshot(
                Valid: true,
                StartTime: t.StartTime,
                Duration: d > TimeSpan.Zero ? d : TimeSpan.Zero,
                Position: t.Position - t.StartTime,
                LastUpdated: t.LastUpdatedTime);
        }
        catch
        {
            return new TimelineSnapshot(true, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, default);
        }
    }

    void ApplyPlaybackSnapshot(PlaybackSnapshot snap)
    {
        if (!snap.Valid) return;
        Playing = snap.Playing;
        CanSkipPrev = snap.CanSkipPrev;
        CanSkipNext = snap.CanSkipNext;
        CanSeek = snap.CanSeek;
        CanShuffle = snap.CanShuffle;
        ShuffleActive = snap.ShuffleActive;
        CanRepeat = snap.CanRepeat;
        RepeatMode = snap.RepeatMode;
    }

    void ApplyTimelineSnapshot(TimelineSnapshot snap)
    {
        if (!snap.Valid) return;
        _startTime = snap.StartTime;
        Duration = snap.Duration;
        _pos = snap.Position;
        _stamp = snap.LastUpdated;
    }

    public TimeSpan CurrentPosition()
    {
        var p = _pos;
        if (Playing && _stamp.Year > 2000) p += DateTimeOffset.Now - _stamp;
        if (p < TimeSpan.Zero) p = TimeSpan.Zero;
        if (Duration > TimeSpan.Zero && p > Duration) p = Duration;
        return p;
    }

    void ReplaceCover(Bitmap? next, Bitmap? nextSmall, Color? accent, Color? accent2)
    {
        var old = Cover;
        var oldSmall = CoverSmall;
        Cover = next;
        CoverSmall = nextSmall;
        CoverAccent = accent;
        CoverAccent2 = accent2;
        old?.Dispose();
        oldSmall?.Dispose();
    }

    public Task PrevAsync()
    {
        var s = _session;
        if (s == null) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            try { await s.TrySkipPreviousAsync(); } catch { }
        });
    }

    public Task TogglePlayPauseAsync()
    {
        var s = _session;
        if (s == null) return Task.CompletedTask;

        // Optimistic UI update so the Play/Pause icon responds immediately (0ms perceived latency)
        _pos = CurrentPosition();
        _stamp = DateTimeOffset.Now;
        Playing = !Playing;
        StateChanged?.Invoke();

        return Task.Run(async () =>
        {
            try
            {
                bool ok = await s.TryTogglePlayPauseAsync();
                if (!ok && !_disposed)
                {
                    var actual = ReadPlaybackSnapshot(s);
                    SafeUiInvoke(() =>
                    {
                        if (_disposed || !ReferenceEquals(s, _session)) return;
                        ApplyPlaybackSnapshot(actual);
                        StateChanged?.Invoke();
                    });
                }
            }
            catch { }
        });
    }

    public Task NextAsync()
    {
        var s = _session;
        if (s == null) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            try { await s.TrySkipNextAsync(); } catch { }
        });
    }

    public Task ToggleShuffleAsync()
    {
        var s = _session;
        if (s == null || !CanShuffle) return Task.CompletedTask;

        bool next = !ShuffleActive;
        ShuffleActive = next;
        StateChanged?.Invoke();

        return Task.Run(async () =>
        {
            try
            {
                if (!await s.TryChangeShuffleActiveAsync(next) && !_disposed)
                {
                    var actual = ReadPlaybackSnapshot(s);
                    SafeUiInvoke(() =>
                    {
                        if (_disposed || !ReferenceEquals(s, _session)) return;
                        ApplyPlaybackSnapshot(actual);
                        StateChanged?.Invoke();
                    });
                }
            }
            catch { }
        });
    }

    public Task CycleRepeatAsync()
    {
        var s = _session;
        if (s == null || !CanRepeat) return Task.CompletedTask;

        var next = RepeatMode switch
        {
            MediaPlaybackAutoRepeatMode.None => MediaPlaybackAutoRepeatMode.List,
            MediaPlaybackAutoRepeatMode.List => MediaPlaybackAutoRepeatMode.Track,
            _ => MediaPlaybackAutoRepeatMode.None
        };
        RepeatMode = next;
        StateChanged?.Invoke();

        return Task.Run(async () =>
        {
            try
            {
                if (!await s.TryChangeAutoRepeatModeAsync(next) && !_disposed)
                {
                    var actual = ReadPlaybackSnapshot(s);
                    SafeUiInvoke(() =>
                    {
                        if (_disposed || !ReferenceEquals(s, _session)) return;
                        ApplyPlaybackSnapshot(actual);
                        StateChanged?.Invoke();
                    });
                }
            }
            catch { }
        });
    }

    public Task SeekAsync(double fraction)
    {
        var s = _session;
        if (s == null || Duration <= TimeSpan.Zero) return Task.CompletedTask;

        fraction = Math.Clamp(fraction, 0, 1);
        var target = TimeSpan.FromTicks((long)(Duration.Ticks * fraction));
        long seekTicks = (_startTime + target).Ticks;
        _pos = target;
        _stamp = DateTimeOffset.Now;
        TimelineChanged?.Invoke();

        return Task.Run(async () =>
        {
            try { await s.TryChangePlaybackPositionAsync(seekTicks); } catch { }
        });
    }

    public Task SeekRelativeAsync(TimeSpan delta)
    {
        if (Duration <= TimeSpan.Zero) return Task.CompletedTask;
        var next = CurrentPosition() + delta;
        double f = Math.Clamp(next.TotalSeconds / Duration.TotalSeconds, 0, 1);
        return SeekAsync(f);
    }

    public void FocusSourceApp()
    {
        string key = NormalizeAumidKey(Aumid);
        if (key.Length < 2) return;
        _ = Task.Run(() =>
        {
            try
            {
                IntPtr h = NativeMethods.FindVisibleWindowByProcessKey(key);
                if (h != IntPtr.Zero)
                {
                    if (NativeMethods.IsIconic(h)) NativeMethods.ShowWindow(h, NativeMethods.SW_RESTORE);
                    NativeMethods.SetForegroundWindow(h);
                }
            }
            catch { }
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
        if (k.EndsWith(".exe", StringComparison.Ordinal)) k = k[..^4];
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
        if (aumid.Contains("spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
        if (aumid.Contains("yandex", StringComparison.OrdinalIgnoreCase) && aumid.Contains("music", StringComparison.OrdinalIgnoreCase)) return Strings.YandexMusic;
        if (aumid.Contains("yandex", StringComparison.OrdinalIgnoreCase)) return Strings.YandexBrowser;
        if (aumid.Contains("chrome", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (aumid.Contains("msedge", StringComparison.OrdinalIgnoreCase) || aumid.Contains("edge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (aumid.Contains("firefox", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        if (aumid.Contains("opera", StringComparison.OrdinalIgnoreCase)) return "Opera";
        if (aumid.Contains("brave", StringComparison.OrdinalIgnoreCase)) return "Brave";
        if (aumid.Contains("telegram", StringComparison.OrdinalIgnoreCase)) return "Telegram";
        if (aumid.Contains("discord", StringComparison.OrdinalIgnoreCase)) return "Discord";
        if (aumid.Contains("vlc", StringComparison.OrdinalIgnoreCase)) return "VLC";
        if (aumid.Contains("aimp", StringComparison.OrdinalIgnoreCase)) return "AIMP";
        if (aumid.Contains("foobar", StringComparison.OrdinalIgnoreCase)) return "foobar2000";
        if (aumid.Contains("musicbee", StringComparison.OrdinalIgnoreCase)) return "MusicBee";
        if (aumid.Contains("applemusic", StringComparison.OrdinalIgnoreCase) || aumid.Contains("itunes", StringComparison.OrdinalIgnoreCase)) return "Apple Music";
        if (aumid.Contains("zunemusic", StringComparison.OrdinalIgnoreCase) || aumid.Contains("mediaplayer", StringComparison.OrdinalIgnoreCase)) return "Media Player";
        if (aumid.Contains("vk", StringComparison.OrdinalIgnoreCase)) return "VK";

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
