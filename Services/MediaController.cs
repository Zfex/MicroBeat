using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Windows.Foundation;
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
    TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs>? _propsHandler;
    TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs>? _playbackHandler;
    TypedEventHandler<GlobalSystemMediaTransportControlsSession, TimelinePropertiesChangedEventArgs>? _timelineHandler;
    CancellationTokenSource? _propsCts;
    System.Threading.Timer? _reconcileTimer;

    volatile string? _pinnedAumid;
    int _sessionGen;
    int _propsSeq;
    int _playbackSeq;
    int _timelineSeq;
    int _attachSeq;
    int _sessionsSeq;
    int _reconciling;
    long _lastPropsCompletedTick;
    volatile bool _disposed;

    // Published metadata mirrors for lock-free reconciliation off the UI thread
    volatile string _pubTitle = "";
    volatile string _pubArtist = "";
    volatile string _pubAlbum = "";
    volatile bool _pubPlaying;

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
            var mgr = await Task.Run(async () => await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().ConfigureAwait(false)).ConfigureAwait(false);
            if (_disposed) return;
            _mgr = mgr;
            _mgr.CurrentSessionChanged += OnSessionsChanged;
            _mgr.SessionsChanged += OnSessionsChanged;
            AttachAsync(preferSystemCurrent: true, delayMs: 0);
            _reconcileTimer = new System.Threading.Timer(_ => ReconcileBackground(), null, 2500, 2500);
        }
        catch { }
    }

    void OnSessionsChanged(object? sender, object? args)
    {
        if (_disposed) return;
        // Coalesce back-to-back SessionsChanged + CurrentSessionChanged bursts from Windows SMTC
        AttachAsync(preferSystemCurrent: _pinnedAumid == null, delayMs: 40);
    }

    public IReadOnlyList<SessionSummary> GetSessions() => _cachedSessions;

    public void RefreshSessionsAsync(int delayMs = 0)
    {
        if (_disposed || _mgr == null) return;
        int seq = Interlocked.Increment(ref _sessionsSeq);
        var mgr = _mgr;
        var current = _session;

        _ = Task.Run(async () =>
        {
            if (delayMs > 0)
                await Task.Delay(delayMs).ConfigureAwait(false);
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
        AttachAsync(preferSystemCurrent: aumid == null, delayMs: 0);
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

    static bool SameSession(
        GlobalSystemMediaTransportControlsSession? a,
        GlobalSystemMediaTransportControlsSession? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        try { return a.Equals(b); } catch { return false; }
    }

    void AttachAsync(bool preferSystemCurrent, int delayMs = 0)
    {
        if (_disposed || _mgr == null) return;
        int seq = Interlocked.Increment(ref _attachSeq);
        var mgr = _mgr;
        string? pinned = _pinnedAumid;

        _ = Task.Run(async () =>
        {
            if (delayMs > 0)
                await Task.Delay(delayMs).ConfigureAwait(false);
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
        if (SameSession(target, _session) && target != null)
        {
            bool stateChanged = ApplyPlaybackSnapshot(playbackSnap);
            bool timelineChanged = ApplyTimelineSnapshot(timelineSnap);
            if (listChanged) SessionsListChanged?.Invoke();
            if (stateChanged) StateChanged?.Invoke();
            else if (timelineChanged) TimelineChanged?.Invoke();
            return;
        }

        DetachCurrent();
        int gen = Interlocked.Increment(ref _sessionGen);
        _session = target;
        _lastThumbHash = 0;
        _lastThumbLen = 0;

        if (_session == null)
        {
            CancelPropsRequest();
            Interlocked.Increment(ref _propsSeq);
            _titleIsUntitled = false;
            Title = Strings.NothingPlaying;
            Artist = "";
            AlbumTitle = "";
            _pubTitle = "";
            _pubArtist = "";
            _pubAlbum = "";
            Playing = false;
            _pubPlaying = false;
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

        _propsHandler = (s, _) => RequestProps(s, gen);
        _playbackHandler = (s, _) => OnPlayback(s, gen);
        _timelineHandler = (s, _) => OnTimeline(s, gen);
        _session.MediaPropertiesChanged += _propsHandler;
        _session.PlaybackInfoChanged += _playbackHandler;
        _session.TimelinePropertiesChanged += _timelineHandler;

        ApplyPlaybackSnapshot(playbackSnap);
        ApplyTimelineSnapshot(timelineSnap);
        SessionSwitched?.Invoke();
        if (listChanged) SessionsListChanged?.Invoke();
        RequestProps(_session, gen);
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
                bool isCurrent = SameSession(s, current) ||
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
        Interlocked.Increment(ref _sessionGen);
        var s = _session;
        _session = null;
        var ph = _propsHandler; _propsHandler = null;
        var pbh = _playbackHandler; _playbackHandler = null;
        var th = _timelineHandler; _timelineHandler = null;
        if (s == null) return;
        try
        {
            if (ph != null) s.MediaPropertiesChanged -= ph;
            if (pbh != null) s.PlaybackInfoChanged -= pbh;
            if (th != null) s.TimelinePropertiesChanged -= th;
        }
        catch { }
    }

    CancellationToken ResetPropsCts()
    {
        var next = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var prev = Interlocked.Exchange(ref _propsCts, next);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
        return next.Token;
    }

    void CancelPropsRequest()
    {
        var prev = Interlocked.Exchange(ref _propsCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
    }

    void RequestProps(GlobalSystemMediaTransportControlsSession s, int sessionGen)
    {
        if (_disposed || sessionGen != Volatile.Read(ref _sessionGen)) return;
        int seq = Interlocked.Increment(ref _propsSeq);
        var ct = ResetPropsCts();

        _ = Task.Run(async () =>
        {
            try
            {
                var p = await s.TryGetMediaPropertiesAsync().AsTask(ct).ConfigureAwait(false);
                if (p == null || _disposed || ct.IsCancellationRequested
                    || seq != Volatile.Read(ref _propsSeq)
                    || sessionGen != Volatile.Read(ref _sessionGen))
                    return;

                bool isUntitled = string.IsNullOrWhiteSpace(p.Title);
                string title = isUntitled ? Strings.Untitled : p.Title.Trim();
                string artist = !string.IsNullOrWhiteSpace(p.Artist) ? p.Artist.Trim() : (p.AlbumArtist?.Trim() ?? "");
                string album = p.AlbumTitle?.Trim() ?? "";
                var timelineSnap = ReadTimelineSnapshot(s);
                Volatile.Write(ref _lastPropsCompletedTick, Environment.TickCount64);

                // Publish text metadata before decoding cover art
                SafeUiInvoke(() =>
                {
                    if (_disposed || sessionGen != Volatile.Read(ref _sessionGen) || seq != Volatile.Read(ref _propsSeq))
                        return;

                    bool textChanged = _titleIsUntitled != isUntitled
                        || !string.Equals(Title, title, StringComparison.Ordinal)
                        || !string.Equals(Artist, artist, StringComparison.Ordinal)
                        || !string.Equals(AlbumTitle, album, StringComparison.Ordinal);

                    _titleIsUntitled = isUntitled;
                    Title = title;
                    Artist = artist;
                    AlbumTitle = album;
                    _pubTitle = isUntitled ? "" : title;
                    _pubArtist = artist;
                    _pubAlbum = album;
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

                byte[]? thumbBytes = null;
                int thumbLen = 0;
                ulong thumbHash = 0;
                try
                {
                    using var rs = await p.Thumbnail.OpenReadAsync().AsTask(ct).ConfigureAwait(false);
                    using var st = rs.AsStreamForRead();
                    using var ms = new MemoryStream(rs.Size > 0 && rs.Size < 8_000_000 ? (int)rs.Size : 32768);
                    await st.CopyToAsync(ms, ct).ConfigureAwait(false);
                    if (_disposed || ct.IsCancellationRequested
                        || seq != Volatile.Read(ref _propsSeq)
                        || sessionGen != Volatile.Read(ref _sessionGen))
                        return;

                    thumbLen = (int)ms.Length;
                    if (thumbLen <= 0) return;
                    thumbBytes = ms.GetBuffer();
                    thumbHash = ComputeFnv1a64(thumbBytes.AsSpan(0, thumbLen));
                }
                catch
                {
                    return;
                }

                if (_disposed || seq != Volatile.Read(ref _propsSeq) || sessionGen != Volatile.Read(ref _sessionGen))
                    return;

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

                if (_disposed || seq != Volatile.Read(ref _propsSeq) || sessionGen != Volatile.Read(ref _sessionGen))
                {
                    bmp?.Dispose();
                    bmpSmall?.Dispose();
                    return;
                }

                SafeUiInvoke(() =>
                {
                    if (_disposed || sessionGen != Volatile.Read(ref _sessionGen) || seq != Volatile.Read(ref _propsSeq))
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

    // Never invoke WinRT RPC synchronously inside an SMTC event callback
    void OnPlayback(GlobalSystemMediaTransportControlsSession s, int sessionGen)
    {
        if (_disposed || sessionGen != Volatile.Read(ref _sessionGen)) return;
        int seq = Interlocked.Increment(ref _playbackSeq);

        _ = Task.Run(() =>
        {
            if (_disposed || seq != Volatile.Read(ref _playbackSeq) || sessionGen != Volatile.Read(ref _sessionGen))
                return;

            var playbackSnap = ReadPlaybackSnapshot(s);
            var timelineSnap = ReadTimelineSnapshot(s);
            if (_disposed || seq != Volatile.Read(ref _playbackSeq) || sessionGen != Volatile.Read(ref _sessionGen))
                return;

            SafeUiInvoke(() =>
            {
                if (_disposed || sessionGen != Volatile.Read(ref _sessionGen) || seq != Volatile.Read(ref _playbackSeq))
                    return;

                bool possibleTrackChange = DetectLikelyTrackChange(timelineSnap);
                ApplyPlaybackSnapshot(playbackSnap);
                ApplyTimelineSnapshot(timelineSnap);
                StateChanged?.Invoke();
                RefreshSessionsAsync(delayMs: 120);

                if (possibleTrackChange && Environment.TickCount64 - Volatile.Read(ref _lastPropsCompletedTick) > 350)
                    RequestProps(s, sessionGen);
            });
        });
    }

    void OnTimeline(GlobalSystemMediaTransportControlsSession s, int sessionGen)
    {
        if (_disposed || sessionGen != Volatile.Read(ref _sessionGen)) return;
        int seq = Interlocked.Increment(ref _timelineSeq);

        _ = Task.Run(() =>
        {
            if (_disposed || seq != Volatile.Read(ref _timelineSeq) || sessionGen != Volatile.Read(ref _sessionGen))
                return;

            var timelineSnap = ReadTimelineSnapshot(s);
            if (_disposed || seq != Volatile.Read(ref _timelineSeq) || sessionGen != Volatile.Read(ref _sessionGen))
                return;

            SafeUiInvoke(() =>
            {
                if (_disposed || sessionGen != Volatile.Read(ref _sessionGen) || seq != Volatile.Read(ref _timelineSeq))
                    return;

                bool possibleTrackChange = DetectLikelyTrackChange(timelineSnap);
                ApplyTimelineSnapshot(timelineSnap);
                TimelineChanged?.Invoke();

                if (possibleTrackChange && Environment.TickCount64 - Volatile.Read(ref _lastPropsCompletedTick) > 350)
                    RequestProps(s, sessionGen);
            });
        });
    }

    bool DetectLikelyTrackChange(TimelineSnapshot next)
    {
        if (!next.Valid || next.Duration <= TimeSpan.Zero) return false;
        if (Duration > TimeSpan.Zero && Math.Abs((next.Duration - Duration).TotalSeconds) > 1.2)
            return true;
        if (Playing && CurrentPosition().TotalSeconds > 5.0 && next.Position.TotalSeconds < 2.5)
            return true;
        return false;
    }

    // Light background safety check in case a player silently changes tracks without firing SMTC events
    void ReconcileBackground()
    {
        if (_disposed || _mgr == null) return;
        if (Interlocked.CompareExchange(ref _reconciling, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var mgr = _mgr;
                if (_disposed || mgr == null) return;

                var current = _session;
                int gen = Volatile.Read(ref _sessionGen);

                // Detect missed CurrentSessionChanged when not pinned
                if (_pinnedAumid == null)
                {
                    GlobalSystemMediaTransportControlsSession? sysCur = null;
                    try { sysCur = mgr.GetCurrentSession(); } catch { }
                    if (sysCur != null && !SameSession(sysCur, current))
                    {
                        AttachAsync(preferSystemCurrent: true, delayMs: 0);
                        return;
                    }
                    if (sysCur == null && current == null)
                    {
                        try
                        {
                            if (mgr.GetSessions().Count > 0)
                                AttachAsync(preferSystemCurrent: true, delayMs: 0);
                        }
                        catch { }
                        return;
                    }
                }

                if (current == null || gen != Volatile.Read(ref _sessionGen))
                    return;

                var pb = ReadPlaybackSnapshot(current);
                if (pb.Valid && pb.Playing != _pubPlaying && gen == Volatile.Read(ref _sessionGen))
                {
                    var tl = ReadTimelineSnapshot(current);
                    SafeUiInvoke(() =>
                    {
                        if (_disposed || gen != Volatile.Read(ref _sessionGen)) return;
                        ApplyPlaybackSnapshot(pb);
                        ApplyTimelineSnapshot(tl);
                        StateChanged?.Invoke();
                    });
                }

                if (Environment.TickCount64 - Volatile.Read(ref _lastPropsCompletedTick) < 1800)
                    return;

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var p = await current.TryGetMediaPropertiesAsync().AsTask(cts.Token).ConfigureAwait(false);
                if (p == null || _disposed || gen != Volatile.Read(ref _sessionGen))
                    return;

                string title = string.IsNullOrWhiteSpace(p.Title) ? "" : p.Title.Trim();
                string artist = !string.IsNullOrWhiteSpace(p.Artist) ? p.Artist.Trim() : (p.AlbumArtist?.Trim() ?? "");
                string album = p.AlbumTitle?.Trim() ?? "";

                if (!string.Equals(title, _pubTitle, StringComparison.Ordinal)
                    || !string.Equals(artist, _pubArtist, StringComparison.Ordinal)
                    || !string.Equals(album, _pubAlbum, StringComparison.Ordinal))
                {
                    RequestProps(current, gen);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _reconciling, 0);
            }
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

    bool ApplyPlaybackSnapshot(PlaybackSnapshot snap)
    {
        if (!snap.Valid) return false;
        bool changed = Playing != snap.Playing
            || CanSkipPrev != snap.CanSkipPrev
            || CanSkipNext != snap.CanSkipNext
            || CanSeek != snap.CanSeek
            || CanShuffle != snap.CanShuffle
            || ShuffleActive != snap.ShuffleActive
            || CanRepeat != snap.CanRepeat
            || RepeatMode != snap.RepeatMode;

        Playing = snap.Playing;
        _pubPlaying = snap.Playing;
        CanSkipPrev = snap.CanSkipPrev;
        CanSkipNext = snap.CanSkipNext;
        CanSeek = snap.CanSeek;
        CanShuffle = snap.CanShuffle;
        ShuffleActive = snap.ShuffleActive;
        CanRepeat = snap.CanRepeat;
        RepeatMode = snap.RepeatMode;
        return changed;
    }

    bool ApplyTimelineSnapshot(TimelineSnapshot snap)
    {
        if (!snap.Valid) return false;
        bool changed = _startTime != snap.StartTime
            || Duration != snap.Duration
            || _pos != snap.Position
            || _stamp != snap.LastUpdated;

        _startTime = snap.StartTime;
        Duration = snap.Duration;
        _pos = snap.Position;
        _stamp = snap.LastUpdated;
        return changed;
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
        int gen = Volatile.Read(ref _sessionGen);
        int seqBefore = Volatile.Read(ref _propsSeq);
        return Task.Run(async () =>
        {
            try
            {
                await s.TrySkipPreviousAsync().AsTask().ConfigureAwait(false);
                await Task.Delay(250).ConfigureAwait(false);
                if (!_disposed && gen == Volatile.Read(ref _sessionGen) && seqBefore == Volatile.Read(ref _propsSeq))
                    RequestProps(s, gen);
            }
            catch { }
        });
    }

    public Task TogglePlayPauseAsync()
    {
        var s = _session;
        if (s == null) return Task.CompletedTask;
        int gen = Volatile.Read(ref _sessionGen);

        // Flip state immediately; rollback below if the SMTC call fails
        _pos = CurrentPosition();
        _stamp = DateTimeOffset.Now;
        Playing = !Playing;
        _pubPlaying = Playing;
        StateChanged?.Invoke();

        return Task.Run(async () =>
        {
            try
            {
                bool ok = await s.TryTogglePlayPauseAsync().AsTask().ConfigureAwait(false);
                if (!ok && !_disposed && gen == Volatile.Read(ref _sessionGen))
                {
                    var actual = ReadPlaybackSnapshot(s);
                    SafeUiInvoke(() =>
                    {
                        if (_disposed || gen != Volatile.Read(ref _sessionGen)) return;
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
        int gen = Volatile.Read(ref _sessionGen);
        int seqBefore = Volatile.Read(ref _propsSeq);
        return Task.Run(async () =>
        {
            try
            {
                await s.TrySkipNextAsync().AsTask().ConfigureAwait(false);
                await Task.Delay(250).ConfigureAwait(false);
                if (!_disposed && gen == Volatile.Read(ref _sessionGen) && seqBefore == Volatile.Read(ref _propsSeq))
                    RequestProps(s, gen);
            }
            catch { }
        });
    }

    public Task ToggleShuffleAsync()
    {
        var s = _session;
        if (s == null || !CanShuffle) return Task.CompletedTask;
        int gen = Volatile.Read(ref _sessionGen);

        bool next = !ShuffleActive;
        ShuffleActive = next;
        StateChanged?.Invoke();

        return Task.Run(async () =>
        {
            try
            {
                if (!await s.TryChangeShuffleActiveAsync(next).AsTask().ConfigureAwait(false)
                    && !_disposed && gen == Volatile.Read(ref _sessionGen))
                {
                    var actual = ReadPlaybackSnapshot(s);
                    SafeUiInvoke(() =>
                    {
                        if (_disposed || gen != Volatile.Read(ref _sessionGen)) return;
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
        int gen = Volatile.Read(ref _sessionGen);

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
                if (!await s.TryChangeAutoRepeatModeAsync(next).AsTask().ConfigureAwait(false)
                    && !_disposed && gen == Volatile.Read(ref _sessionGen))
                {
                    var actual = ReadPlaybackSnapshot(s);
                    SafeUiInvoke(() =>
                    {
                        if (_disposed || gen != Volatile.Read(ref _sessionGen)) return;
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
            try { await s.TryChangePlaybackPositionAsync(seekTicks).AsTask().ConfigureAwait(false); } catch { }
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
        try { _reconcileTimer?.Dispose(); } catch { }
        _reconcileTimer = null;
        CancelPropsRequest();
        DetachCurrent();
        if (_mgr != null)
        {
            try
            {
                _mgr.CurrentSessionChanged -= OnSessionsChanged;
                _mgr.SessionsChanged -= OnSessionsChanged;
            }
            catch { }
            _mgr = null;
        }
        ReplaceCover(null, null, null, null);
    }
}
