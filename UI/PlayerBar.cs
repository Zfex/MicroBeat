using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Microsoft.Win32;

namespace TaskbarPlayer;

sealed class PlayerBar : Form
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const int HotkeyToggleFlyout = 1001;
    internal const int HotkeyToggleLyrics = 1002;
    internal const int HotkeyVolUp = 1003;
    internal const int HotkeyVolDown = 1004;

    internal AppSettings Settings { get; }
    internal MediaController Media { get; }
    internal AudioVisualizer Visualizer { get; } = new();
    internal FluentMenuRenderer MenuRenderer => _menuRenderer;

    // Theme & backdrop state
    bool _light;
    bool _backdropActive;
    Color _bg, _fg, _fg2, _border;
    Color _accent, _targetAccent;
    bool _accentInit;

    internal Color Accent => _accent;
    internal Color Bg => _bg;
    internal Color Fg => _fg;
    internal Color Fg2 => _fg2;
    internal Color BorderCol => _border;
    internal bool Light => _light;
    internal bool BackdropActive => _backdropActive;

    internal event Action? ThemeOrSettingChanged;
    internal event Action? AccentChanged;
    internal event Action? LanguageChanged;
    internal event Action? AudioDeviceChanged;

    // Fonts & UI helpers
    readonly Font _fTitle, _fArtist, _fSmall, _fMono, _fIcon;
    readonly NotifyIcon _tray = new();
    readonly ToolTip _tip = new();
    readonly ContextMenuStrip _menu = new();
    readonly FluentMenuRenderer _menuRenderer;
    readonly AudioDeviceMonitor _audioMonitor = new();
    Icon? _trayIcon;
    string _lastTipText = "";
    string _lastTrayText = "";

    // Current target taskbar (supports primary & secondary monitors)
    TaskbarInfo? _currentTaskbar;

    // Layout rects & dirty cache
    Rectangle _cRect, _prev, _play, _next, _text, _bar, _barHit, _buttonsBounds;
    bool _layoutDirty = true;
    int _hover; // 0 none, 1 prev, 2 play, 3 next
    int _pressedBtn;
    bool _hoverBar;
    bool _hoverWidget;

    // Smooth widget hover, button hover, progress expand & adaptive narrow-mode controls
    float _widgetHoverAnim;
    float _barProgHoverAnim;
    float _narrowBtnsAnim = 1f;
    readonly float[] _btnHoverAnim = new float[4];
    bool _hiResTimerHeld;

    // Track change slide/fade micro-animation
    string _trackAnimKey = "";
    string _prevTitleText = "";
    string _prevArtistText = "";
    float _trackSlideAnim = 1f;
    int _trackSlideDir = 1;

    // Live WASAPI mini-visualizer levels for the taskbar bar
    readonly float[] _barRawFft = new float[AudioVisualizer.BandCount];
    readonly float[] _barEq = new float[4];
    bool _barVizHadEnergy;

    bool IsAdaptiveNarrow => Settings.BarWidth <= 280;

    // Cached rounded cover thumbnail for PlayerBar + 200ms crossfade on track change
    Bitmap? _barRoundedCover;
    Bitmap? _prevBarCover;
    Bitmap? _barRoundedCoverSrc;
    int _barRoundedCoverSize, _barRoundedCoverRad;
    float _barCoverFade = 1f;

    // Optional taskbar karaoke lyrics (replaces artist line when synced line is active)
    string _barLyricsKey = "";
    LyricsResult? _barLyrics;
    CancellationTokenSource? _barLyricsCts;
    int _barLyricsActiveIdx = -1;
    bool _hotkeysPaused;
    readonly Dictionary<int, bool> _hotkeyStatus = new();

    // Interaction state
    bool _seeking;
    double _seekFrac;
    bool _draggingPos;
    int _dragStartScreenX, _dragStartOffsetX;

    // Flyout, Toast & Settings coordination
    FlyoutForm? _fly;
    TrackToastForm? _toast;
    SettingsForm? _settingsForm;
    readonly Form _menuHost;
    long _lastFlyClose;
    bool _openOnDown;
    string _lastToastTrackKey = "";
    bool _toastPrimed;

    // Inline volume OSD (mouse wheel over bar and global player-volume hotkeys)
    readonly object _barVolLock = new();
    VolumeController? _barVol;
    string? _barVolAumid;
    int _barVolGen;
    float _pendingWheelDelta;
    bool _pendingWheelFromHotkey;
    string? _pendingWheelAumid;
    bool _barVolWorkerRunning;
    float _osdVol;
    float _displayOsdVol;
    bool _osdVolInit;
    string _osdLabel = "";
    long _osdUntilTick;

    // Smooth timeline interpolation
    double _displayProgFrac;
    bool _progInit;

    // Marquee & dt-based animation
    float _marqueeOffset;
    float _marqueePauseSec;
    string _cachedTitle = "";
    int _cachedTitleWidth;
    float _eqAccumSec;

    // Timers (dynamic interval: 80ms for idle mini-EQ vs 16ms during active hover/marquee/OSD/accent/seek)
    readonly System.Windows.Forms.Timer _tickTimer = new() { Interval = 500 };
    readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 16 };
    readonly Stopwatch _animSw = new();

    public PlayerBar(bool openSettingsOnStart = false)
    {
        Settings = AppSettings.Load();
        Strings.SetLanguage(Settings.Language);
        Media = new MediaController(this);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;

        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" }, 9.25f);
        _fArtist = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 8.25f);
        _fSmall = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Small Semibold", "Segoe UI Semibold", "Segoe UI" }, 8.25f);
        _fMono = ThemeAndGraphics.PickMonoFont(8.0f);
        _fIcon = ThemeAndGraphics.PickFont(new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 10f);
        _menuRenderer = new FluentMenuRenderer(() => _light, () => _accent, () => DeviceDpi / 96f);
        _menuHost = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            Size = new Size(1, 1)
        };

        ApplyTheme(immediateAccent: true);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        _audioMonitor.DefaultRenderDeviceChanged += OnAudioDeviceChanged;

        BuildTrayAndMenu();

        Media.StateChanged += OnMediaStateChanged;
        Media.TimelineChanged += OnMediaTimelineChanged;
        Media.SessionSwitched += OnSessionSwitched;
        LyricsService.OffsetChanged += OnLyricsOffsetChanged;

        _tickTimer.Tick += OnMainTick;
        _tickTimer.Start();

        _animTimer.Tick += OnAnimTick;

        Load += async (_, _) =>
        {
            UpdatePosition();
            if (openSettingsOnStart) OpenSettings();
            await Media.InitializeAsync();
        };
    }

    internal void ActivateFromExternalLaunch(bool openSettings)
    {
        if (IsDisposed) return;
        if (openSettings)
        {
            OpenSettings();
            return;
        }
        UpdatePosition();
        OpenFlyout();
    }

    internal void ExitCleanly()
    {
        if (IsDisposed) return;
        _tray.Visible = false;
        Application.Exit();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.ApplyWindowCorners(Handle, hideBorder: true);
        NativeMethods.ApplyDarkModeAttribute(Handle, !_light);
        ApplyBackdrop();
        SyncGlobalHotkeys();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (id == HotkeyToggleFlyout)
            {
                ToggleFlyoutFromTray();
                return;
            }
            if (id == HotkeyToggleLyrics)
            {
                OpenFlyoutWithLyrics();
                return;
            }
            if (id == HotkeyVolUp)
            {
                QueueBarVolumeDelta(Settings.VolumeStepPercent / 100f, fromGlobalHotkey: true);
                return;
            }
            if (id == HotkeyVolDown)
            {
                QueueBarVolumeDelta(-Settings.VolumeStepPercent / 100f, fromGlobalHotkey: true);
                return;
            }
        }
        base.WndProc(ref m);
    }

    internal bool IsHotkeyConflict(int id) =>
        Settings.GlobalHotkeys && !_hotkeysPaused && _hotkeyStatus.TryGetValue(id, out bool ok) && !ok;

    internal void SetHotkeysPaused(bool paused)
    {
        if (_hotkeysPaused == paused) return;
        _hotkeysPaused = paused;
        SyncGlobalHotkeys();
    }

    void SyncGlobalHotkeys()
    {
        if (!IsHandleCreated) return;
        UnregisterGlobalHotkeys();

        if (!Settings.GlobalHotkeys || _hotkeysPaused)
            return;

        RegisterSingleHotkey(HotkeyToggleFlyout, Settings.HotkeyFlyout, allowRepeat: false);
        RegisterSingleHotkey(HotkeyToggleLyrics, Settings.HotkeyLyrics, allowRepeat: false);
        RegisterSingleHotkey(HotkeyVolUp, Settings.HotkeyVolUp, allowRepeat: true);
        RegisterSingleHotkey(HotkeyVolDown, Settings.HotkeyVolDown, allowRepeat: true);
    }

    void RegisterSingleHotkey(int id, HotkeyBinding? binding, bool allowRepeat)
    {
        if (binding == null || !binding.IsEnabled)
        {
            _hotkeyStatus.Remove(id);
            return;
        }
        uint mods = binding.Modifiers | (allowRepeat ? 0u : NativeMethods.MOD_NOREPEAT);
        bool ok = NativeMethods.RegisterHotKey(Handle, id, mods, binding.VirtualKey);
        _hotkeyStatus[id] = ok;
    }

    void UnregisterGlobalHotkeys()
    {
        if (!IsHandleCreated) return;
        _hotkeyStatus.Clear();
        try { NativeMethods.UnregisterHotKey(Handle, HotkeyToggleFlyout); } catch { }
        try { NativeMethods.UnregisterHotKey(Handle, HotkeyToggleLyrics); } catch { }
        try { NativeMethods.UnregisterHotKey(Handle, HotkeyVolUp); } catch { }
        try { NativeMethods.UnregisterHotKey(Handle, HotkeyVolDown); } catch { }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _layoutDirty = true;
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        _cachedTitle = "";
        _layoutDirty = true;
        UpdatePosition();
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (_backdropActive)
        {
            e.Graphics.Clear(Color.Transparent);
            return;
        }
        base.OnPaintBackground(e);
    }

    void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        NativeMethods.InvalidateShellPrefsCache();
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                ApplyTheme(immediateAccent: false);
                Invalidate();
                ThemeOrSettingChanged?.Invoke();
            });
        }
        catch { }
    }

    void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        NativeMethods.InvalidateShellPrefsCache();
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                _currentTaskbar = null;
                _cachedTitle = "";
                UpdatePosition();
                Invalidate();
            });
        }
        catch { }
    }

    void OnAudioDeviceChanged()
    {
        DisposeBarVolume();
        Visualizer.RestartIfRunning();
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                _fly?.InvalidateAudioOnDeviceChange();
                AudioDeviceChanged?.Invoke();
            });
        }
        catch { }
    }

    internal void ApplyBackdrop()
    {
        if (!IsHandleCreated) return;
        _backdropActive = NativeMethods.ApplySystemBackdrop(Handle, Settings.Backdrop, _light);
        BackColor = _backdropActive ? Color.Black : _bg;
    }

    internal void ApplyTheme(bool immediateAccent = false)
    {
        bool prevLight = _light;
        _light = ThemeAndGraphics.IsLightTheme(Settings.Theme);
        _bg = _light ? Color.FromArgb(248, 248, 250) : Color.FromArgb(32, 32, 36);
        _fg = _light ? Color.FromArgb(18, 18, 22) : Color.White;
        _fg2 = _light ? Color.FromArgb(72, 72, 80) : Color.FromArgb(206, 206, 214);
        _border = _light ? Color.FromArgb(32, 0, 0, 0) : Color.FromArgb(38, 255, 255, 255);
        if (IsHandleCreated)
        {
            if (prevLight != _light || immediateAccent)
                NativeMethods.ApplyDarkModeAttribute(Handle, !_light);
            ApplyBackdrop();
        }
        else
        {
            BackColor = _bg;
        }
        UpdateTargetAccent(immediateAccent);
    }

    void UpdateTargetAccent(bool immediate)
    {
        Color neutral = _light ? Color.FromArgb(24, 24, 27) : Color.FromArgb(236, 236, 240);
        Color raw = (Settings.DynamicAccent && Media.CoverAccent.HasValue)
            ? Media.CoverAccent.Value
            : neutral;
        _targetAccent = (Settings.DynamicAccent && Media.CoverAccent.HasValue)
            ? ThemeAndGraphics.AdjustAccentForTheme(raw, _light)
            : neutral;

        if (immediate || !_accentInit)
        {
            _accent = _targetAccent;
            _accentInit = true;
            RefreshTrayIcon();
        }
        else
        {
            EnsureAnimTimer();
        }
    }

    void RefreshTrayIcon()
    {
        try
        {
            var next = ThemeAndGraphics.CreateTrayIcon(_accent);
            var old = _trayIcon;
            _trayIcon = next;
            _tray.Icon = next;
            old?.Dispose();
        }
        catch
        {
            if (_tray.Icon == null) _tray.Icon = SystemIcons.Application;
        }
    }

    void SyncBarVisualizerConsumer()
    {
        bool want = !IsDisposed && Settings.TaskbarVisualizer && Media.Playing && Visible;
        Visualizer.SetConsumer(AudioVisualizer.ConsumerBar, want);
    }

    void OnMediaStateChanged()
    {
        if (IsDisposed) return;

        string nextKey = Media.HasSession ? $"{Media.Title}|{Media.Artist}" : "";
        if (!string.IsNullOrEmpty(_trackAnimKey) && !string.Equals(_trackAnimKey, nextKey, StringComparison.Ordinal) && Visible)
        {
            int sep = _trackAnimKey.IndexOf('|');
            _prevTitleText = sep >= 0 ? _trackAnimKey[..sep] : _trackAnimKey;
            _prevArtistText = sep >= 0 ? _trackAnimKey[(sep + 1)..] : "";
            _trackSlideDir = Media.LastSkipDirection;
            _trackSlideAnim = 0f;
        }
        _trackAnimKey = nextKey;

        _marqueeOffset = 0;
        _marqueePauseSec = 0.50f;
        UpdateTargetAccent(immediate: false);

        string tipText = string.IsNullOrEmpty(Media.Artist)
            ? Media.Title
            : $"{Media.Title} — {Media.Artist}";
        if (!string.IsNullOrEmpty(Media.FriendlyAppName))
            tipText += $" ({Media.FriendlyAppName})";

        if (!string.Equals(tipText, _lastTipText, StringComparison.Ordinal))
        {
            _lastTipText = tipText;
            _tip.SetToolTip(this, tipText);
        }

        string trayTip = Media.HasSession ? $"MicroBeat — {tipText}" : "MicroBeat";
        if (trayTip.Length > 63) trayTip = trayTip[..60] + "...";
        if (!string.Equals(trayTip, _lastTrayText, StringComparison.Ordinal))
        {
            _lastTrayText = trayTip;
            _tray.Text = trayTip;
        }

        if (!_progInit && Media.Duration > TimeSpan.Zero)
        {
            _displayProgFrac = GetTargetProgFrac();
            _progInit = true;
        }
        MaybeShowTrackToast();
        SyncTaskbarLyrics();
        UpdatePosition();
        SyncBarVisualizerConsumer();
        EnsureAnimTimer();
        Invalidate();
    }

    void MaybeShowTrackToast()
    {
        if (!Media.HasSession || string.IsNullOrWhiteSpace(Media.Title))
        {
            _lastToastTrackKey = "";
            return;
        }

        string key = LyricsService.BuildKey(Media.Title, Media.Artist);
        if (!_toastPrimed)
        {
            _toastPrimed = true;
            _lastToastTrackKey = key;
            return;
        }

        if (string.Equals(key, _lastToastTrackKey, StringComparison.Ordinal))
        {
            // Cover arrived after metadata; update the visible toast in place
            _toast?.UpdateCoverIfShowing(key, Media.CoverSmall ?? Media.Cover);
            return;
        }

        _lastToastTrackKey = key;
        if (!Settings.TrackChangeToast) return;
        if (_fly is { IsDisposed: false, IsShown: true }) return;

        _toast ??= new TrackToastForm(this);
        _toast.ShowTrack(key, Media.Title, Media.Artist, Media.FriendlyAppName, Media.CoverSmall ?? Media.Cover);
    }

    void OnMediaTimelineChanged()
    {
        if (IsDisposed) return;
        if (!_progInit && Media.Duration > TimeSpan.Zero)
        {
            _displayProgFrac = GetTargetProgFrac();
            _progInit = true;
        }
        if (!_seeking && Visible)
        {
            UpdateBarLyricsActiveLine();
            EnsureAnimTimer();
            Invalidate(_barHit);
        }
    }

    void OnSessionSwitched()
    {
        DisposeBarVolume();
        SyncTaskbarLyrics();
    }

    void OnLyricsOffsetChanged(string trackKey)
    {
        if (IsDisposed || !IsHandleCreated || !Settings.TaskbarLyrics) return;
        if (!string.Equals(_barLyricsKey, trackKey, StringComparison.Ordinal)) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                UpdateBarLyricsActiveLine(forceInvalidate: true);
            });
        }
        catch { }
    }

    void CancelBarLyricsRequest()
    {
        var cts = _barLyricsCts;
        _barLyricsCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    void SyncTaskbarLyrics()
    {
        if (!Settings.TaskbarLyrics || !Media.HasSession || string.IsNullOrWhiteSpace(Media.Title))
        {
            CancelBarLyricsRequest();
            _barLyricsKey = "";
            _barLyrics = null;
            _barLyricsActiveIdx = -1;
            return;
        }

        string title = Media.Title;
        string artist = Media.Artist;
        string album = Media.AlbumTitle;
        TimeSpan duration = Media.Duration;
        string key = LyricsService.BuildKey(title, artist);

        if (string.Equals(_barLyricsKey, key, StringComparison.Ordinal))
        {
            UpdateBarLyricsActiveLine();
            return;
        }

        CancelBarLyricsRequest();
        _barLyricsKey = key;
        _barLyrics = null;
        _barLyricsActiveIdx = -1;

        if (LyricsService.TryGetCached(title, artist, out var cached) && cached != null)
        {
            _barLyrics = cached;
            UpdateBarLyricsActiveLine(forceInvalidate: true);
            return;
        }

        var cts = new CancellationTokenSource();
        _barLyricsCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var res = await LyricsService.GetLyricsAsync(title, artist, album, duration, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || IsDisposed || !IsHandleCreated) return;
                BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested || IsDisposed || !string.Equals(_barLyricsKey, key, StringComparison.Ordinal)) return;
                    _barLyrics = res;
                    UpdateBarLyricsActiveLine(forceInvalidate: true);
                });
            }
            catch { }
        });
    }

    void UpdateBarLyricsActiveLine(bool forceInvalidate = false)
    {
        int nextIdx = -1;
        if (Settings.TaskbarLyrics && _barLyrics is { Found: true, IsSynced: true } res && res.Lines.Count > 0)
        {
            int offsetMs = LyricsService.GetOffsetMs(_barLyricsKey);
            nextIdx = LyricsService.FindActiveLineIndex(res.Lines, Media.CurrentPosition(), offsetMs);
        }

        if (nextIdx != _barLyricsActiveIdx || forceInvalidate)
        {
            _barLyricsActiveIdx = nextIdx;
            if (Visible) Invalidate(_text);
        }
    }

    double GetTargetProgFrac()
    {
        if (Media.Duration <= TimeSpan.Zero) return 0;
        return _seeking
            ? _seekFrac
            : Math.Clamp(Media.CurrentPosition().TotalSeconds / Media.Duration.TotalSeconds, 0, 1);
    }

    void OnMainTick(object? sender, EventArgs e)
    {
        UpdatePosition();
        if (Media.Playing && Visible && Media.Duration > TimeSpan.Zero && !_seeking)
        {
            UpdateBarLyricsActiveLine();
            EnsureAnimTimer();
            Invalidate(_barHit);
        }
        if (_osdUntilTick > 0 && Environment.TickCount64 >= _osdUntilTick)
        {
            _osdUntilTick = 0;
            _osdVolInit = false;
            Invalidate();
        }
    }

    void EnsureAnimTimer()
    {
        bool needColor = _accent != _targetAccent;
        bool needOsd = _osdUntilTick > Environment.TickCount64;
        bool needMarquee = ((Settings.EnableMarquee && _hoverWidget) || _marqueeOffset > 0.25f) && Visible;
        bool needEq = Settings.TaskbarVisualizer && (Media.Playing || _barVizHadEnergy) && Visible;
        bool needCoverFade = _barCoverFade < 0.995f && Visible;
        bool needTrackSlide = _trackSlideAnim < 0.995f && Visible;
        float wTarget = _hoverWidget ? 1f : 0f;
        float pTarget = (_hoverBar || _seeking) ? 1f : 0f;
        float nTarget = (!IsAdaptiveNarrow || _hoverWidget) ? 1f : 0f;
        bool needHover = Visible && (
            Math.Abs(_widgetHoverAnim - wTarget) > 0.005f ||
            Math.Abs(_barProgHoverAnim - pTarget) > 0.005f ||
            Math.Abs(_narrowBtnsAnim - nTarget) > 0.005f ||
            Math.Abs(_btnHoverAnim[1] - (_hover == 1 ? 1f : 0f)) > 0.005f ||
            Math.Abs(_btnHoverAnim[2] - (_hover == 2 ? 1f : 0f)) > 0.005f ||
            Math.Abs(_btnHoverAnim[3] - (_hover == 3 ? 1f : 0f)) > 0.005f);

        double progDiff = Visible && Media.Duration > TimeSpan.Zero
            ? Math.Abs(_displayProgFrac - GetTargetProgFrac())
            : 0;
        bool needProgFast = progDiff > 0.004 || _seeking;
        bool needProg = progDiff > 0.0005;

        if (needColor || needOsd || needMarquee || needEq || needProg || needCoverFade || needHover || needTrackSlide)
        {
            bool highSpeed = needColor || needOsd || needMarquee || needProgFast || needCoverFade || needHover || needTrackSlide;
            int fastMs = NativeMethods.GetFrameIntervalMs(Screen.FromControl(this));
            int desiredMs = highSpeed ? fastMs : (Settings.TaskbarVisualizer ? 32 : 80);
            if (_animTimer.Interval != desiredMs)
                _animTimer.Interval = desiredMs;
            if (highSpeed && fastMs < 15 && !_hiResTimerHeld)
            {
                _hiResTimerHeld = true;
                NativeMethods.AcquireHighResTimer();
            }
            else if (!highSpeed && _hiResTimerHeld)
            {
                _hiResTimerHeld = false;
                NativeMethods.ReleaseHighResTimer();
            }
            if (!_animTimer.Enabled)
            {
                _animSw.Restart();
                _animTimer.Start();
            }
        }
        else
        {
            if (_animTimer.Enabled) _animTimer.Stop();
            if (_hiResTimerHeld)
            {
                _hiResTimerHeld = false;
                NativeMethods.ReleaseHighResTimer();
            }
        }
    }

    static float ExpLerp(float rate, float dt) => 1f - MathF.Exp(-rate * dt);

    static Color StepColor(Color cur, Color target, float factor, out bool reached)
    {
        int dr = target.R - cur.R;
        int dg = target.G - cur.G;
        int db = target.B - cur.B;
        if (Math.Abs(dr) <= 2 && Math.Abs(dg) <= 2 && Math.Abs(db) <= 2)
        {
            reached = true;
            return target;
        }
        reached = false;
        int sr = (int)Math.Round(dr * factor);
        int sg = (int)Math.Round(dg * factor);
        int sb = (int)Math.Round(db * factor);
        if (sr == 0 && dr != 0) sr = Math.Sign(dr);
        if (sg == 0 && dg != 0) sg = Math.Sign(dg);
        if (sb == 0 && db != 0) sb = Math.Sign(db);
        return Color.FromArgb(
            Math.Clamp(cur.R + sr, 0, 255),
            Math.Clamp(cur.G + sg, 0, 255),
            Math.Clamp(cur.B + sb, 0, 255));
    }

    void OnAnimTick(object? sender, EventArgs e)
    {
        float dt = Math.Clamp((float)_animSw.Elapsed.TotalSeconds, 0.001f, 0.12f);
        _animSw.Restart();
        bool dirty = false;

        // Smooth accent color transition (dt-based)
        if (_accent != _targetAccent)
        {
            _accent = StepColor(_accent, _targetAccent, ExpLerp(12.5f, dt), out bool reached);
            if (reached) RefreshTrayIcon();
            AccentChanged?.Invoke();
            dirty = true;
        }

        // Smooth 60 FPS widget hover, button hover, progress expansion & adaptive narrow controls
        if (Visible)
        {
            static bool StepF(ref float cur, float target, float rate, float d)
            {
                float diff = target - cur;
                if (Math.Abs(diff) <= 0.005f)
                {
                    if (cur != target) { cur = target; return true; }
                    return false;
                }
                cur += diff * ExpLerp(rate, d);
                return true;
            }

            if (StepF(ref _widgetHoverAnim, _hoverWidget ? 1f : 0f, 16f, dt))
                dirty = true;

            if (StepF(ref _barProgHoverAnim, (_hoverBar || _seeking) ? 1f : 0f, 18f, dt))
                Invalidate(_barHit);

            float narrowTarget = (!IsAdaptiveNarrow || _hoverWidget) ? 1f : 0f;
            if (StepF(ref _narrowBtnsAnim, narrowTarget, 16f, dt))
            {
                _layoutDirty = true;
                dirty = true;
            }

            bool btnHoverDirty = false;
            for (int i = 1; i <= 3; i++)
                if (StepF(ref _btnHoverAnim[i], _hover == i ? 1f : 0f, 18f, dt))
                    btnHoverDirty = true;
            if (btnHoverDirty) Invalidate(_buttonsBounds);

            if (_trackSlideAnim < 1f)
            {
                _trackSlideAnim = Math.Min(1f, _trackSlideAnim + dt / 0.25f);
                Invalidate(_text);
            }
        }

        // Cover art crossfade (200ms)
        if (_barCoverFade < 1f)
        {
            _barCoverFade = Math.Min(1f, _barCoverFade + dt / 0.21f);
            Invalidate(_cRect);
            if (_barCoverFade >= 1f && _prevBarCover != null)
            {
                _prevBarCover.Dispose();
                _prevBarCover = null;
            }
        }

        // Real WASAPI mini-visualizer in taskbar
        if (Settings.TaskbarVisualizer && (Media.Playing || _barVizHadEnergy) && Visible)
        {
            _eqAccumSec += dt;
            if (_eqAccumSec >= 0.028f)
            {
                float stepDt = _eqAccumSec;
                _eqAccumSec = 0f;

                bool hasReal = Media.Playing && Visualizer.TryReadRawLevels(_barRawFft);
                bool anyEnergy = false;
                float attack = ExpLerp(22f, stepDt);
                float decay = ExpLerp(10f, stepDt);

                if (hasReal)
                {
                    // Aggregate 20 FFT bands into 4 crisp taskbar EQ bars + bass energy
                    float b0 = Math.Max(_barRawFft[0], Math.Max(_barRawFft[1], _barRawFft[2]));
                    float b1 = Math.Max(_barRawFft[3], Math.Max(_barRawFft[4], Math.Max(_barRawFft[5], _barRawFft[6])));
                    float b2 = Math.Max(_barRawFft[7], Math.Max(_barRawFft[8], Math.Max(_barRawFft[9], _barRawFft[10])));
                    float b3 = Math.Max(_barRawFft[12], Math.Max(_barRawFft[14], _barRawFft[16]));
                    Span<float> targets = stackalloc float[4];
                    targets[0] = Math.Clamp(b0 * 1.05f, 0.08f, 1f);
                    targets[1] = Math.Clamp(b1 * 1.08f, 0.08f, 1f);
                    targets[2] = Math.Clamp(b2 * 1.12f, 0.08f, 1f);
                    targets[3] = Math.Clamp(b3 * 1.15f, 0.08f, 1f);

                    for (int i = 0; i < 4; i++)
                    {
                        float k = targets[i] > _barEq[i] ? attack : decay;
                        _barEq[i] += (targets[i] - _barEq[i]) * k;
                        if (_barEq[i] > 0.015f) anyEnergy = true;
                    }
                }
                else
                {
                    for (int i = 0; i < 4; i++)
                    {
                        _barEq[i] *= MathF.Exp(-9f * stepDt);
                        if (_barEq[i] < 0.01f) _barEq[i] = 0f;
                        else anyEnergy = true;
                    }
                }

                _barVizHadEnergy = anyEnergy;
                Invalidate(_cRect);
                if (Settings.TaskbarLyrics && _barLyrics is { Found: true, IsSynced: true })
                    UpdateBarLyricsActiveLine();
            }
        }

        // Smooth progress bar glide on seek, track change, and playback progression
        if (Visible)
        {
            if (Media.Duration > TimeSpan.Zero)
            {
                double targetProg = GetTargetProgFrac();
                double pDiff = targetProg - _displayProgFrac;
                if (Math.Abs(pDiff) > 0.0005)
                {
                    _displayProgFrac += pDiff * ExpLerp(_seeking ? 32f : 14f, dt);
                    Invalidate(_barHit);
                }
                else if (_displayProgFrac != targetProg)
                {
                    _displayProgFrac = targetProg;
                    Invalidate(_barHit);
                }
            }
            else if (_displayProgFrac != 0)
            {
                _displayProgFrac = 0;
                Invalidate(_barHit);
            }
        }

        // Smooth inline volume OSD glide
        if (_osdUntilTick > Environment.TickCount64 && _osdVolInit)
        {
            float vDiff = _osdVol - _displayOsdVol;
            if (Math.Abs(vDiff) > 0.002f)
            {
                _displayOsdVol += vDiff * ExpLerp(16f, dt);
                Invalidate(_text);
            }
            else if (_displayOsdVol != _osdVol)
            {
                _displayOsdVol = _osdVol;
                Invalidate(_text);
            }
        }

        // Hover marquee for overflowing title
        if (Settings.EnableMarquee && _hoverWidget && Visible && !_draggingPos)
        {
            EnsureCachedTitleWidth();
            int overflow = _cachedTitleWidth - _text.Width;
            if (overflow > 3)
            {
                if (_marqueePauseSec > 0f) _marqueePauseSec -= dt;
                else
                {
                    float s = DeviceDpi / 96f;
                    float loopSpan = _cachedTitleWidth + 28f * s;
                    _marqueeOffset += 34f * s * dt;
                    if (_marqueeOffset >= loopSpan)
                    {
                        _marqueeOffset = 0;
                        _marqueePauseSec = 0.80f;
                    }
                    Invalidate(_text);
                }
            }
            else if (_marqueeOffset != 0)
            {
                _marqueeOffset = 0;
                Invalidate(_text);
            }
        }
        else if (_marqueeOffset > 0.25f)
        {
            _marqueeOffset *= MathF.Exp(-10f * dt);
            if (_marqueeOffset <= 0.35f) _marqueeOffset = 0;
            Invalidate(_text);
        }

        // Volume OSD expiration
        if (_osdUntilTick > 0 && Environment.TickCount64 >= _osdUntilTick)
        {
            _osdUntilTick = 0;
            _osdVolInit = false;
            dirty = true;
        }

        if (dirty) Invalidate();
        EnsureAnimTimer();
    }

    internal void UpdatePosition()
    {
        // Never fight z-order or hide the bar while the user is interacting with the context menu
        if (_menu.Visible) return;

        var tbOpt = NativeMethods.FindTaskbarForMonitor(Settings.MonitorIndex, _currentTaskbar);
        if (tbOpt == null) { _currentTaskbar = null; HideAll(); return; }

        var tb = tbOpt.Value;
        _currentTaskbar = tb;
        var r = tb.Rect;
        int w = r.Width, h = r.Height;

        bool autoHide = NativeMethods.IsTaskbarAutoHideEnabled(tb.IsPrimary ? tb.Hwnd : IntPtr.Zero);
        int desiredTick = autoHide ? 250 : 500;
        if (_tickTimer.Interval != desiredTick) _tickTimer.Interval = desiredTick;

        bool collapsed = autoHide && NativeMethods.IsTaskbarCollapsed(r, tb.Screen);
        bool fullscreen = NativeMethods.IsFullscreenAppCoveringMonitor(tb);
        bool hiddenByIdle = Settings.HideWhenIdle && !Media.HasSession;

        if (h > w || fullscreen || hiddenByIdle || collapsed || !NativeMethods.IsWindowVisible(tb.Hwnd))
        {
            HideAll();
            return;
        }

        float s = DeviceDpi / 96f;
        int m = (int)(Settings.VerticalMargin * s);
        int barW = (int)(Settings.BarWidth * s);
        int barH = Math.Max((int)(28 * s), h - 2 * m);

        int x = Settings.PositionMode switch
        {
            BarPositionMode.Left => r.Left + (int)(12 * s),
            BarPositionMode.LeftAfterStart => ComputeSmartLeftX(tb, s),
            BarPositionMode.RightBeforeTray => ComputeRightBeforeTrayX(tb, barW, s),
            BarPositionMode.Custom => r.Left + (int)(Settings.CustomOffsetX * s),
            _ => r.Left + (int)(12 * s)
        };

        x = Math.Clamp(x, r.Left + (int)(4 * s), Math.Max(r.Left + (int)(4 * s), r.Right - barW - (int)(4 * s)));
        var bounds = new Rectangle(x, r.Top + (h - barH) / 2, barW, barH);
        bool boundsChanged = Bounds != bounds;
        if (boundsChanged) Bounds = bounds;

        if (NativeMethods.IsIconic(Handle))
            NativeMethods.ShowWindow(Handle, NativeMethods.SW_SHOWNOACTIVATE);

        bool wasVisible = Visible;
        if (!wasVisible)
        {
            Show();
            SyncBarVisualizerConsumer();
            EnsureAnimTimer();
        }

        // Re-assert TOPMOST if dropped (e.g. Win+D / desktop focus) or pushed behind the target taskbar
        if (!wasVisible || boundsChanged || !NativeMethods.IsTopMost(Handle) || NativeMethods.IsWindowBehind(Handle, tb.Hwnd))
        {
            NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    static int ComputeSmartLeftX(TaskbarInfo tb, float s)
    {
        if (NativeMethods.IsTaskbarCentered())
        {
            // On Win11 centered taskbar, primary left corner may host the Widgets pill (~156px wide)
            if (tb.IsPrimary && NativeMethods.IsWidgetsButtonEnabled())
                return tb.Rect.Left + (int)(168 * s);
            return tb.Rect.Left + (int)(64 * s);
        }
        return tb.Rect.Left + (int)((tb.IsPrimary ? 64 : 56) * s);
    }

    static int ComputeRightBeforeTrayX(TaskbarInfo tb, int barW, float s)
    {
        IntPtr tray = NativeMethods.FindCachedTrayChild(tb.Hwnd);

        if (tray != IntPtr.Zero && NativeMethods.GetWindowRect(tray, out var tr) && tr.Left > tb.Rect.Left + barW)
            return tr.Left - barW - (int)(10 * s);

        int fallbackMargin = tb.IsPrimary ? 180 : 96;
        return tb.Rect.Right - barW - (int)(fallbackMargin * s);
    }

    void HideAll()
    {
        if (_fly is { IsDisposed: false }) _fly.CloseSafe();
        if (Visible) Hide();
        SyncBarVisualizerConsumer();
        if (_animTimer.Enabled) _animTimer.Stop();
        if (_hiResTimerHeld)
        {
            _hiResTimerHeld = false;
            NativeMethods.ReleaseHighResTimer();
        }
    }

    void BuildTrayAndMenu()
    {
        _menuRenderer.StyleDropDown(_menu);
        _menu.Opening += (_, e) =>
        {
            PopulateMenu();
            e.Cancel = false;
        };

        _tray.Text = "MicroBeat";
        _lastTrayText = "MicroBeat";
        _tray.ContextMenuStrip = _menu;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ToggleFlyoutFromTray();
        };
        RefreshTrayIcon();
        _tray.Visible = true;
    }

    internal static void DisposeMenuItems(ToolStripItemCollection items)
    {
        if (items.Count == 0) return;
        var snapshot = new ToolStripItem[items.Count];
        items.CopyTo(snapshot, 0);
        items.Clear();
        foreach (var it in snapshot)
        {
            if (it is ToolStripMenuItem mi && mi.HasDropDownItems)
                DisposeMenuItems(mi.DropDownItems);
            it.Dispose();
        }
    }

    void PopulateMenu()
    {
        Media.RefreshSessionsAsync();

        DisposeMenuItems(_menu.Items);

        // Branded MicroBeat header with live playback subtitle
        string sub = Media.HasSession
            ? (string.IsNullOrEmpty(Media.Artist) ? Media.Title : $"{Media.Title} — {Media.Artist}")
            : Strings.WaitingForPlayback;
        _menu.Items.Add(_menuRenderer.CreateHeader("MicroBeat", sub));
        _menu.Items.Add(_menuRenderer.CreateSeparator());

        // Quick controls
        bool flyOpen = _fly is { IsDisposed: false, IsShown: true };
        _menu.Items.Add(_menuRenderer.CreateItem(
            flyOpen ? Strings.CollapseMiniPlayer : Strings.OpenMiniPlayer,
            iconGlyph: flyOpen ? "\uE73F" : "\uE740",
            onClick: ToggleFlyoutFromTray));

        if (Media.HasSession)
        {
            _menu.Items.Add(_menuRenderer.CreateItem(
                Media.Playing ? Strings.Pause : Strings.Play,
                iconGlyph: Media.Playing ? "\uE769" : "\uE768",
                onClick: () => _ = Media.TogglePlayPauseAsync()));

            _menu.Items.Add(_menuRenderer.CreateItem(
                Strings.SwitchToApp(Media.FriendlyAppName),
                iconGlyph: "\uE8A7",
                onClick: () => Media.FocusSourceApp()));
        }

        // Active media sessions switcher (cached snapshot)
        var sessions = Media.GetSessions();
        if (sessions.Count > 0)
        {
            var sessMenu = _menuRenderer.CreateSubMenu(Strings.AudioSource(sessions.Count), "\uE7F6");
            foreach (var s in sessions)
            {
                string label = (s.IsPlaying ? "▶  " : "⏸  ") + s.DisplayName;
                string aumid = s.Aumid;
                sessMenu.DropDownItems.Add(_menuRenderer.CreateItem(
                    label,
                    isChecked: s.IsCurrent,
                    onClick: () => Media.SelectSessionByAumid(aumid)));
            }
            if (sessions.Count > 1)
            {
                sessMenu.DropDownItems.Add(_menuRenderer.CreateSeparator());
                sessMenu.DropDownItems.Add(_menuRenderer.CreateItem(
                    Strings.AutoSelectActive,
                    iconGlyph: "\uE8AB",
                    onClick: () => Media.SelectSessionByAumid(null)));
            }
            _menu.Items.Add(sessMenu);
        }

        _menu.Items.Add(_menuRenderer.CreateSeparator());

        _menu.Items.Add(_menuRenderer.CreateItem(
            Strings.AppearanceAndSettings,
            iconGlyph: "\uE790",
            onClick: OpenSettings));

        _menu.Items.Add(_menuRenderer.CreateSeparator());

        _menu.Items.Add(_menuRenderer.CreateItem(
            Strings.Exit,
            iconGlyph: "\uE711",
            isDanger: true,
            onClick: () =>
            {
                _tray.Visible = false;
                Application.Exit();
            }));

        FluentMenuRenderer.NormalizeWidths(_menu.Items);
    }

    internal void OpenSettings()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            if (_settingsForm.WindowState == FormWindowState.Minimized)
                _settingsForm.WindowState = FormWindowState.Normal;
            _settingsForm.Show();
            _settingsForm.Activate();
            NativeMethods.SetForegroundWindow(_settingsForm.Handle);
            return;
        }

        var sf = new SettingsForm(this);
        _settingsForm = sf;
        sf.FormClosed += (_, _) =>
        {
            if (_settingsForm == sf) _settingsForm = null;
        };
        sf.Show();
        sf.Activate();
        NativeMethods.SetForegroundWindow(sf.Handle);
    }

    internal void ApplySettingsUpdate(
        bool position = false,
        bool theme = false,
        bool backdrop = false,
        bool accent = false,
        bool language = false,
        bool resetMonitor = false,
        bool closeFlyout = false,
        bool notifyFlyout = false,
        bool taskbarLyrics = false,
        bool hotkeys = false)
    {
        Settings.Save();

        if (resetMonitor) _currentTaskbar = null;
        if (closeFlyout && _fly is { IsDisposed: false }) _fly.CloseSafe();
        if (language)
        {
            Strings.SetLanguage(Settings.Language);
            DisposeBarVolume();
            if (_fly is { IsDisposed: false, IsShown: false })
                _fly.InvalidateAudioOnDeviceChange();
            Media.RefreshLanguage();
        }
        if (theme) ApplyTheme(immediateAccent: false);
        else if (backdrop) ApplyBackdrop();
        else if (accent) UpdateTargetAccent(immediate: false);

        if (taskbarLyrics) SyncTaskbarLyrics();
        if (hotkeys) SyncGlobalHotkeys();
        SyncBarVisualizerConsumer();

        if (position)
        {
            _layoutDirty = true;
            UpdatePosition();
            EnsureAnimTimer();
        }
        Invalidate();

        if (language) LanguageChanged?.Invoke();
        if (notifyFlyout) ThemeOrSettingChanged?.Invoke();
    }

    void ShowContextMenuAt(Point screenPos)
    {
        // Use an activatable off-screen host window so submenus track focus cleanly (PlayerBar has WS_EX_NOACTIVATE)
        _ = _menuHost.Handle;
        NativeMethods.SetForegroundWindow(_menuHost.Handle);
        _menu.Show(screenPos);
    }

    void QueueBarVolumeDelta(float delta, bool fromGlobalHotkey = false)
    {
        string? targetAumid = Media.Aumid;
        bool startWorker = false;
        lock (_barVolLock)
        {
            _pendingWheelDelta += delta;
            _pendingWheelFromHotkey |= fromGlobalHotkey;
            _pendingWheelAumid = targetAumid;
            if (!_barVolWorkerRunning)
            {
                _barVolWorkerRunning = true;
                startWorker = true;
            }
        }

        if (startWorker)
            _ = Task.Run(DrainBarVolumeWorker);
    }

    void DrainBarVolumeWorker()
    {
        while (true)
        {
            float delta;
            bool fromHotkey;
            int gen;
            VolumeController? currentVol;
            string? currentAumid;
            string? wantedAumid;

            lock (_barVolLock)
            {
                if (IsDisposed || Math.Abs(_pendingWheelDelta) < 0.0001f)
                {
                    _barVolWorkerRunning = false;
                    return;
                }
                delta = _pendingWheelDelta;
                fromHotkey = _pendingWheelFromHotkey;
                _pendingWheelDelta = 0f;
                _pendingWheelFromHotkey = false;
                wantedAumid = _pendingWheelAumid;
                gen = _barVolGen;
                currentVol = _barVol;
                currentAumid = _barVolAumid;
            }

            try
            {
                if (currentVol == null || !string.Equals(currentAumid, wantedAumid, StringComparison.OrdinalIgnoreCase))
                {
                    var created = new VolumeController(wantedAumid);
                    VolumeController? oldToDispose = null;
                    bool discard = false;

                    lock (_barVolLock)
                    {
                        if (IsDisposed || gen != _barVolGen)
                        {
                            discard = true;
                        }
                        else
                        {
                            oldToDispose = _barVol;
                            _barVol = created;
                            _barVolAumid = wantedAumid;
                            currentVol = created;
                        }
                    }

                    oldToDispose?.Dispose();
                    if (discard)
                    {
                        created.Dispose();
                        continue;
                    }
                }

                float nextVal = currentVol!.Adjust(delta);
                string label = currentVol.TargetLabel;

                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(() =>
                    {
                        if (IsDisposed) return;
                        if (Visible)
                        {
                            bool wasShowing = _osdUntilTick > Environment.TickCount64 && _osdVolInit;
                            _osdVol = nextVal;
                            if (!wasShowing)
                            {
                                _displayOsdVol = Math.Clamp(nextVal - delta, 0f, 1f);
                                _osdVolInit = true;
                            }
                            _osdLabel = label;
                            _osdUntilTick = Environment.TickCount64 + 1400;
                            EnsureAnimTimer();
                            Invalidate();
                        }

                        // Show floating glass volume OSD in corner when triggered via global hotkey (works in fullscreen games/apps!)
                        if (fromHotkey && _fly is not { IsDisposed: false, IsShown: true })
                        {
                            _toast ??= new TrackToastForm(this);
                            _toast.ShowVolume(label, nextVal);
                        }
                    });
                }
            }
            catch { }
        }
    }

    void DisposeBarVolume()
    {
        VolumeController? old;
        lock (_barVolLock)
        {
            _barVolGen++;
            _pendingWheelDelta = 0f;
            old = _barVol;
            _barVol = null;
            _barVolAumid = null;
        }
        VolumeController.DisposeAsync(old);
    }

    int HitButton(Point p)
    {
        if (_play.Contains(p)) return 2;
        if (_narrowBtnsAnim > 0.35f)
        {
            if (_prev.Contains(p)) return 1;
            if (_next.Contains(p)) return 3;
        }
        return 0;
    }

    double BarFrac(int x) => Math.Clamp((x - _bar.X) / (double)Math.Max(1, _bar.Width), 0, 1);

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hoverWidget = true;
        _marqueePauseSec = 0.28f;
        EnsureAnimTimer();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        EnsureLayout();

        if (_draggingPos)
        {
            float s = DeviceDpi / 96f;
            int dx = (int)((Cursor.Position.X - _dragStartScreenX) / s);
            Settings.PositionMode = BarPositionMode.Custom;
            Settings.CustomOffsetX = Math.Max(4, _dragStartOffsetX + dx);
            UpdatePosition();
            return;
        }

        if (_seeking)
        {
            _seekFrac = BarFrac(e.X);
            EnsureAnimTimer();
            Invalidate(_barHit);
            return;
        }

        int h = HitButton(e.Location);
        bool hb = _barHit.Contains(e.Location) && Media.Duration > TimeSpan.Zero;
        Cursor = (ModifierKeys == Keys.Control) ? Cursors.SizeWE
               : (h != 0 || hb) ? Cursors.Hand
               : Cursors.Default;

        if (h != _hover || hb != _hoverBar)
        {
            _hover = h;
            _hoverBar = hb;
            EnsureAnimTimer();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverWidget = false;
        _hover = 0;
        _pressedBtn = 0;
        _hoverBar = false;
        EnsureAnimTimer();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        EnsureLayout();

        if (e.Button == MouseButtons.Right)
            return;

        if (e.Button == MouseButtons.Middle)
        {
            _ = Media.TogglePlayPauseAsync();
            return;
        }

        if (e.Button != MouseButtons.Left) return;

        // Ctrl + Drag to reposition horizontally along the active monitor's taskbar
        if ((ModifierKeys & Keys.Control) == Keys.Control)
        {
            int tbLeft = _currentTaskbar?.Rect.Left ?? 0;
            float s = DeviceDpi / 96f;
            _draggingPos = true;
            _dragStartScreenX = Cursor.Position.X;
            _dragStartOffsetX = (int)((Left - tbLeft) / s);
            Capture = true;
            return;
        }

        if (_barHit.Contains(e.Location) && Media.Duration > TimeSpan.Zero)
        {
            _seeking = true;
            _layoutDirty = true;
            EnsureLayout();
            _seekFrac = BarFrac(e.X);
            Capture = true;
            EnsureAnimTimer();
            Invalidate(_barHit);
            return;
        }

        int btn = HitButton(e.Location);
        if (btn != 0)
        {
            _pressedBtn = btn;
            Invalidate(_buttonsBounds);
        }

        _openOnDown = _fly is { IsDisposed: false, IsShown: true } || Environment.TickCount64 - _lastFlyClose < 700;
    }

    protected override async void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right)
        {
            ShowContextMenuAt(Cursor.Position);
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        Capture = false;

        if (_pressedBtn != 0)
        {
            _pressedBtn = 0;
            Invalidate(_buttonsBounds);
        }

        if (_draggingPos)
        {
            _draggingPos = false;
            Settings.Save();
            return;
        }

        if (_seeking)
        {
            _seeking = false;
            _layoutDirty = true;
            EnsureLayout();
            await Media.SeekAsync(_seekFrac);
            EnsureAnimTimer();
            Invalidate(_barHit);
            return;
        }

        switch (HitButton(e.Location))
        {
            case 1: await Media.PrevAsync(); return;
            case 2: await Media.TogglePlayPauseAsync(); return;
            case 3: await Media.NextAsync(); return;
        }

        ToggleFlyout();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        float step = Settings.VolumeStepPercent / 100f;
        QueueBarVolumeDelta(e.Delta > 0 ? step : -step);
    }

    void ToggleFlyout()
    {
        if (_openOnDown)
        {
            if (_fly is { IsDisposed: false, IsShown: true }) _fly.CloseSafe();
            return;
        }
        OpenFlyout();
    }

    void ToggleFlyoutFromTray()
    {
        if (_fly is { IsDisposed: false, IsShown: true })
        {
            _fly.CloseSafe();
            return;
        }
        OpenFlyout();
    }

    void OpenFlyout()
    {
        if (_fly is null or { IsDisposed: true })
        {
            var f = new FlyoutForm(this);
            f.Hidden += () => _lastFlyClose = Environment.TickCount64;
            _fly = f;
        }
        _fly.ShowAbove();
    }

    void OpenFlyoutWithLyrics()
    {
        if (_fly is null or { IsDisposed: true })
        {
            var f = new FlyoutForm(this);
            f.Hidden += () => _lastFlyClose = Environment.TickCount64;
            _fly = f;
        }
        _fly.OpenWithLyrics();
    }

    void EnsureLayout()
    {
        if (_layoutDirty)
        {
            ComputeLayout();
            _layoutDirty = false;
        }
    }

    void ComputeLayout()
    {
        float s = DeviceDpi / 96f;
        int pad = (int)(8 * s);
        int barZone = (int)(8 * s);
        int contentH = Height - barZone;
        int cs = Math.Max(16, contentH - (int)(6 * s));
        _cRect = new Rectangle(pad, (contentH - cs) / 2, cs, cs);

        int ps = Math.Min((int)(24 * s), Math.Max(16, contentH - (int)(6 * s)));
        int bs = Math.Max(16, ps - (int)(4 * s));
        int cy = contentH / 2;
        if (IsAdaptiveNarrow && _narrowBtnsAnim < 0.05f)
        {
            _play = new Rectangle(Width - pad - ps, cy - ps / 2, ps, ps);
            _prev = Rectangle.Empty;
            _next = Rectangle.Empty;
            _buttonsBounds = Rectangle.Inflate(_play, 2, 2);
        }
        else
        {
            _next = new Rectangle(Width - pad - bs, cy - bs / 2, bs, bs);
            _play = new Rectangle(_next.Left - ps - (int)(4 * s), cy - ps / 2, ps, ps);
            _prev = new Rectangle(_play.Left - bs - (int)(4 * s), cy - bs / 2, bs, bs);
            _buttonsBounds = Rectangle.Inflate(Rectangle.Union(Rectangle.Union(_prev, _play), _next), 2, 2);
        }

        int tx = _cRect.Right + (int)(8 * s);
        int textRightEdge = (IsAdaptiveNarrow && _narrowBtnsAnim < 0.05f) ? _play.Left : _prev.Left;
        _text = new Rectangle(tx, 0, Math.Max(10, textRightEdge - tx - (int)(8 * s)), contentH);

        int bh = Math.Max(2, (int)Math.Round(2.5f * s));
        _bar = new Rectangle(pad, Height - (int)(5.5f * s) - bh / 2, Width - 2 * pad, bh);
        _barHit = Rectangle.Inflate(_bar, 0, (int)(6 * s));
    }

    Bitmap? GetCachedBarCover(Bitmap? src, int size, int rad)
    {
        if (src == null || size <= 0)
        {
            if (_barRoundedCoverSrc != null)
            {
                _barRoundedCoverSrc = null;
                _barRoundedCover?.Dispose();
                _barRoundedCover = null;
            }
            _prevBarCover?.Dispose();
            _prevBarCover = null;
            _barCoverFade = 1f;
            return null;
        }

        if (_barRoundedCover != null && ReferenceEquals(_barRoundedCoverSrc, src)
            && _barRoundedCoverSize == size && _barRoundedCoverRad == rad)
            return _barRoundedCover;

        if (_barRoundedCover != null && _barRoundedCoverSrc != null && !ReferenceEquals(_barRoundedCoverSrc, src)
            && _barRoundedCover.Width == size && _barRoundedCover.Height == size && Visible)
        {
            _prevBarCover?.Dispose();
            _prevBarCover = _barRoundedCover;
            _barRoundedCover = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
            _barCoverFade = 0f;
            EnsureAnimTimer();
        }
        else if (_barRoundedCover == null || _barRoundedCover.Width != size || _barRoundedCover.Height != size)
        {
            _barRoundedCover?.Dispose();
            _barRoundedCover = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
            _prevBarCover?.Dispose();
            _prevBarCover = null;
            _barCoverFade = 1f;
        }

        _barRoundedCoverSrc = src;
        _barRoundedCoverSize = size;
        _barRoundedCoverRad = rad;

        using var cg = Graphics.FromImage(_barRoundedCover);
        cg.Clear(Color.Transparent);
        cg.SmoothingMode = SmoothingMode.AntiAlias;
        cg.PixelOffsetMode = PixelOffsetMode.HighQuality;
        cg.InterpolationMode = InterpolationMode.HighQualityBilinear;
        ThemeAndGraphics.FillBitmapRounded(cg, src, new Rectangle(0, 0, size, size), rad);
        return _barRoundedCover;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        EnsureLayout();
        float s = DeviceDpi / 96f;
        var clip = e.ClipRectangle;

        bool crystalGlass = _backdropActive && Settings.Backdrop == BackdropMode.Glass;

        // Subtle neutral hover lift across widget
        if (_widgetHoverAnim > 0.02f)
        {
            int ha = (int)Math.Round((_light ? 16 : 10) * _widgetHoverAnim);
            using var hbr = new SolidBrush(Color.FromArgb(ha, _light ? Color.Black : Color.White));
            g.FillRectangle(hbr, clip);
        }

        if (crystalGlass)
            ThemeAndGraphics.DrawCrystalGlassOverlay(g, new Rectangle(0, 0, Width, Height), _light);

        // Cover thumbnail and equalizer badge
        if (clip.IntersectsWith(_cRect))
        {
            int cRad = Math.Max(4, (int)(4 * s));
            var coverBmp = GetCachedBarCover(Media.CoverSmall ?? Media.Cover, _cRect.Width, cRad);
            if (coverBmp != null)
            {
                if (_prevBarCover != null && _barCoverFade < 0.995f)
                {
                    ThemeAndGraphics.BlitPixelExact(g, _prevBarCover, _cRect.X, _cRect.Y);
                    using var ia = new ImageAttributes();
                    var cm = new ColorMatrix { Matrix33 = Math.Clamp(_barCoverFade, 0f, 1f) };
                    ia.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    var prevOff = g.PixelOffsetMode;
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    g.DrawImage(coverBmp, _cRect, 0, 0, coverBmp.Width, coverBmp.Height, GraphicsUnit.Pixel, ia);
                    g.PixelOffsetMode = prevOff;
                }
                else
                {
                    ThemeAndGraphics.BlitPixelExact(g, coverBmp, _cRect.X, _cRect.Y);
                }
            }
            else
            {
                using var path = ThemeAndGraphics.RoundRect(_cRect, cRad);
                using var br = new SolidBrush(Color.FromArgb(_light ? 20 : 28, _fg));
                g.FillPath(br, path);
                ThemeAndGraphics.DrawText(g, "\uE8D6", _fIcon, _cRect, _fg2,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, _light);
            }

            if (Settings.TaskbarVisualizer && _barVizHadEnergy)
                DrawMiniEqBadge(g, _cRect, s);
        }

        // Inline Volume OSD or Track Info
        if (clip.IntersectsWith(_text))
        {
            bool showOsd = _osdUntilTick > Environment.TickCount64;
            if (showOsd) DrawInlineVolumeOsd(g, s);
            else DrawTrackText(g, s);
        }

        // Transport controls (quiet chrome: high-contrast neutral Play button, subtle hover steps)
        if (clip.IntersectsWith(_buttonsBounds))
        {
            var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
            if (!_prev.IsEmpty && _narrowBtnsAnim > 0.05f)
            {
                DrawRoundBtn(g, _prev, 1, "\uE892", cf, Media.CanSkipPrev, _narrowBtnsAnim);
                DrawRoundBtn(g, _next, 3, "\uE893", cf, Media.CanSkipNext, _narrowBtnsAnim);
            }

            var playRect = _pressedBtn == 2 ? Rectangle.Inflate(_play, -1, -1) : _play;
            Color basePlay = _light ? Color.FromArgb(24, 24, 28) : Color.FromArgb(242, 242, 246);
            Color playFill = _btnHoverAnim[2] > 0.02f
                ? ThemeAndGraphics.Mix(basePlay, _light ? Color.FromArgb(56, 56, 62) : Color.White, 0.45 * _btnHoverAnim[2])
                : basePlay;
            using (var br = new SolidBrush(playFill)) g.FillEllipse(br, playRect);
            Color glyph = _light ? Color.White : Color.FromArgb(20, 20, 24);
            ThemeAndGraphics.DrawText(g, Media.Playing ? "\uE769" : "\uE768", _fIcon, playRect, glyph, cf, _backdropActive, !_light);
        }

        // Progress bar (clean single accent strip, expands smoothly on hover/seek)
        if (clip.IntersectsWith(_barHit))
        {
            int dynH = Math.Max(2, (int)Math.Round((2.5f + 1.5f * _barProgHoverAnim) * s));
            int cyBar = _bar.Y + _bar.Height / 2;
            var dynBar = new Rectangle(_bar.X, cyBar - dynH / 2, _bar.Width, dynH);

            using (var track = ThemeAndGraphics.RoundRect(dynBar, dynH / 2))
            using (var br = new SolidBrush(Color.FromArgb(_light ? 28 : 36, _fg)))
                g.FillPath(br, track);

            if (Media.Duration > TimeSpan.Zero)
            {
                double f = Math.Clamp(_displayProgFrac, 0, 1);
                int fw = Math.Max(dynH, (int)(dynBar.Width * f));
                var fillRect = new Rectangle(dynBar.X, dynBar.Y, fw, dynH);
                using var fill = ThemeAndGraphics.RoundRect(fillRect, dynH / 2);
                using var br = new SolidBrush(_accent);
                g.FillPath(br, fill);
            }
        }

        ThemeAndGraphics.DrawGlassBorder(g, new Rectangle(0, 0, Width, Height), (int)(8 * s), _light, crystalGlass);
    }

    void DrawMiniEqBadge(Graphics g, Rectangle cover, float s)
    {
        const int bars = 4;
        int barW = Math.Max(2, (int)(2 * s));
        int gap = Math.Max(1, (int)(1.2f * s));
        int bw = bars * barW + (bars - 1) * gap + (int)(5 * s);
        int bh = (int)(11 * s);
        var badge = new Rectangle(cover.Right - bw - (int)(2 * s), cover.Bottom - bh - (int)(2 * s), bw, bh);
        using (var p = ThemeAndGraphics.RoundRect(badge, (int)(3 * s)))
        using (var bg = new SolidBrush(Color.FromArgb(172, 14, 15, 20)))
            g.FillPath(bg, p);

        int startX = badge.X + (badge.Width - (barW * bars + gap * (bars - 1))) / 2;
        int maxH = badge.Height - (int)(3 * s);

        using var barBr = new SolidBrush(ThemeAndGraphics.Mix(_accent, Color.White, 0.45));
        for (int i = 0; i < bars; i++)
        {
            double v = Math.Clamp(0.18 + 0.82 * _barEq[i], 0.16, 1.0);
            int h = Math.Max(2, (int)Math.Round(maxH * v));
            g.FillRectangle(barBr, startX + i * (barW + gap), badge.Bottom - (int)(1.5f * s) - h, barW, h);
        }
    }

    void DrawTrackText(Graphics g, float s)
    {
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.Left
               | TextFormatFlags.VerticalCenter | TextFormatFlags.NoClipping;
        int lh = (int)(15 * s);
        int ty = (_text.Height - lh * 2) / 2;

        // Optional taskbar karaoke lyrics line replaces the artist line when an active synced lyric exists
        string? activeLyric = null;
        if (Settings.TaskbarLyrics && _barLyrics is { Found: true, IsSynced: true } res
            && _barLyricsActiveIdx >= 0 && _barLyricsActiveIdx < res.Lines.Count)
        {
            string lText = res.Lines[_barLyricsActiveIdx].Text;
            if (!string.IsNullOrWhiteSpace(lText) && lText != "♪")
                activeLyric = "♪ " + lText;
        }

        string secondLine = activeLyric ?? Media.Artist;

        if (_trackSlideAnim < 0.995f)
        {
            float t = Math.Clamp(_trackSlideAnim, 0f, 1f);
            float ease = 1f - MathF.Pow(1f - t, 3f);
            int shift = (int)Math.Round(10f * s);
            int dir = _trackSlideDir >= 0 ? 1 : -1;

            var saved = g.Save();
            g.SetClip(_text);

            // Outgoing previous track text
            int outA = Math.Clamp((int)Math.Round(255f * (1f - ease)), 0, 255);
            if (outA > 6 && !string.IsNullOrEmpty(_prevTitleText))
            {
                int ox = (int)Math.Round(-dir * shift * ease);
                Color outFg = Color.FromArgb(outA, _fg);
                Color outFg2 = Color.FromArgb(outA, _fg2);
                if (string.IsNullOrEmpty(_prevArtistText))
                {
                    ThemeAndGraphics.DrawText(g, _prevTitleText, _fTitle, new Rectangle(_text.X + ox, 0, _text.Width, _text.Height), outFg, tf, _backdropActive, _light);
                }
                else
                {
                    ThemeAndGraphics.DrawText(g, _prevTitleText, _fTitle, new Rectangle(_text.X + ox, ty, _text.Width, lh), outFg, tf, _backdropActive, _light);
                    ThemeAndGraphics.DrawText(g, _prevArtistText, _fArtist, new Rectangle(_text.X + ox, ty + lh, _text.Width, lh), outFg2, tf, _backdropActive, _light);
                }
            }

            // Incoming current track text
            int inA = Math.Clamp((int)Math.Round(255f * ease), 0, 255);
            if (inA > 6)
            {
                int ix = (int)Math.Round(dir * shift * (1f - ease));
                Color inFg = Color.FromArgb(inA, _fg);
                Color subBase = activeLyric != null ? ThemeAndGraphics.Mix(_accent, _fg, _light ? 0.35 : 0.55) : _fg2;
                Color inFg2 = Color.FromArgb(inA, subBase);
                if (string.IsNullOrEmpty(secondLine))
                {
                    ThemeAndGraphics.DrawText(g, Media.Title, _fTitle, new Rectangle(_text.X + ix, 0, _text.Width, _text.Height), inFg, tf, _backdropActive, _light);
                }
                else
                {
                    ThemeAndGraphics.DrawText(g, Media.Title, _fTitle, new Rectangle(_text.X + ix, ty, _text.Width, lh), inFg, tf, _backdropActive, _light);
                    ThemeAndGraphics.DrawText(g, secondLine, _fArtist, new Rectangle(_text.X + ix, ty + lh, _text.Width, lh), inFg2, tf, _backdropActive, _light);
                }
            }

            g.Restore(saved);
            return;
        }

        if (string.IsNullOrEmpty(secondLine))
        {
            DrawTitleWithOptionalMarquee(g, new Rectangle(_text.X, 0, _text.Width, _text.Height), tf);
        }
        else
        {
            DrawTitleWithOptionalMarquee(g, new Rectangle(_text.X, ty, _text.Width, lh), tf);
            Color subCol = activeLyric != null
                ? ThemeAndGraphics.Mix(_accent, _fg, _light ? 0.35 : 0.55)
                : _fg2;
            ThemeAndGraphics.DrawText(g, secondLine, _fArtist, new Rectangle(_text.X, ty + lh, _text.Width, lh), subCol, tf, _backdropActive, _light);
        }
    }

    void EnsureCachedTitleWidth()
    {
        if (!string.Equals(_cachedTitle, Media.Title, StringComparison.Ordinal))
        {
            _cachedTitle = Media.Title;
            _cachedTitleWidth = ThemeAndGraphics.MeasureGdiPlusWidth(_cachedTitle, _fTitle, DeviceDpi);
        }
    }

    void DrawTitleWithOptionalMarquee(Graphics g, Rectangle rect, TextFormatFlags defaultFlags)
    {
        EnsureCachedTitleWidth();
        bool overflows = _cachedTitleWidth > rect.Width + 2;
        if (overflows || _marqueeOffset > 0.25f)
        {
            float s = DeviceDpi / 96f;
            bool scrolling = _marqueeOffset > 0.5f;
            ThemeAndGraphics.DrawFadedText(
                g,
                Media.Title,
                _fTitle,
                rect,
                _fg,
                _light,
                dropShadow: false,
                scrollOffset: _marqueeOffset,
                fadeLeft: scrolling,
                fadeRight: true,
                fadeWidthPx: Math.Max(10, (int)(16 * s)),
                loopGapPx: scrolling ? (int)(28 * s) : 0);
        }
        else
        {
            ThemeAndGraphics.DrawText(g, Media.Title, _fTitle, rect, _fg, defaultFlags, _backdropActive, _light);
        }
    }

    void DrawInlineVolumeOsd(Graphics g, float s)
    {
        float shownVol = Math.Clamp(_osdVolInit ? _displayOsdVol : _osdVol, 0f, 1f);
        string icon = shownVol <= 0.001f ? "\uE74F" : shownVol < 0.34f ? "\uE993" : shownVol < 0.67f ? "\uE994" : "\uE995";
        int lh = (int)(15 * s);
        int top = (_text.Height - lh * 2) / 2;

        int pctW = (int)(32 * s);
        var labelRect = new Rectangle(_text.X, top, Math.Max(20, _text.Width - pctW - (int)(4 * s)), lh);
        var pctRect = new Rectangle(_text.Right - pctW, top, pctW, lh);
        ThemeAndGraphics.DrawText(g, _osdLabel, _fSmall, labelRect, _fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis, _backdropActive, _light);
        ThemeAndGraphics.DrawText(g, $"{(int)Math.Round(shownVol * 100)}%", _fMono, pctRect, _fg2,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, _light);

        int iconW = (int)(16 * s);
        var iconRect = new Rectangle(_text.X, top + lh, iconW, lh);
        ThemeAndGraphics.DrawText(g, icon, _fIcon, iconRect, _accent,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, _light);

        int trackH = Math.Max(4, (int)(4 * s));
        var trackRect = new Rectangle(iconRect.Right + (int)(4 * s), iconRect.Y + (lh - trackH) / 2,
            Math.Max(20, _text.Width - iconW - (int)(8 * s)), trackH);
        using (var track = ThemeAndGraphics.RoundRect(trackRect, trackH / 2))
        using (var br = new SolidBrush(Color.FromArgb(_light ? 40 : 55, _fg)))
            g.FillPath(br, track);

        int fw = (int)(trackRect.Width * shownVol);
        if (fw > 0)
        {
            using var fill = ThemeAndGraphics.RoundRect(new Rectangle(trackRect.X, trackRect.Y, Math.Max(trackH, fw), trackH), trackH / 2);
            using var br = new SolidBrush(_accent);
            g.FillPath(br, fill);
        }
    }

    void DrawRoundBtn(Graphics g, Rectangle r, int id, string glyph, TextFormatFlags cf, bool enabled, float opacity = 1f)
    {
        float ha = enabled ? _btnHoverAnim[id] * opacity : 0f;
        var drawRect = (_pressedBtn == id && enabled) ? Rectangle.Inflate(r, -1, -1) : r;
        if (ha > 0.02f)
            using (var br = new SolidBrush(Color.FromArgb((int)Math.Round((_light ? 26 : 36) * ha), _fg))) g.FillEllipse(br, drawRect);
        int txtAlpha = Math.Clamp((int)Math.Round((enabled ? 255 : 100) * opacity), 0, 255);
        Color col = Color.FromArgb(txtAlpha, enabled ? _fg : _fg2);
        ThemeAndGraphics.DrawText(g, glyph, _fIcon, drawRect, col, cf, _backdropActive, _light);
    }

    internal static bool IsAutostart()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue("MicroBeat") != null;
        }
        catch { return false; }
    }

    internal static void SetAutostart(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k == null) return;
            k.DeleteValue("TaskbarPlayer", false);
            if (on) k.SetValue("MicroBeat", $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue("MicroBeat", false);
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _audioMonitor.DefaultRenderDeviceChanged -= OnAudioDeviceChanged;
            _audioMonitor.Dispose();
            Media.StateChanged -= OnMediaStateChanged;
            Media.TimelineChanged -= OnMediaTimelineChanged;
            Media.SessionSwitched -= OnSessionSwitched;
            LyricsService.OffsetChanged -= OnLyricsOffsetChanged;
            CancelBarLyricsRequest();
            UnregisterGlobalHotkeys();

            _tickTimer.Stop(); _tickTimer.Dispose();
            _animTimer.Stop(); _animTimer.Dispose();
            if (_hiResTimerHeld) { _hiResTimerHeld = false; NativeMethods.ReleaseHighResTimer(); }
            if (_fly is { IsDisposed: false }) _fly.DisposeFlyout();
            if (_toast is { IsDisposed: false }) { _toast.Close(); _toast.Dispose(); }
            if (_settingsForm is { IsDisposed: false }) _settingsForm.Close();
            _menuHost.Dispose();
            DisposeBarVolume();
            Visualizer.Dispose();
            Media.Dispose();
            AppSettings.FlushPendingSave();

            _barRoundedCover?.Dispose();
            _barRoundedCover = null;
            _prevBarCover?.Dispose();
            _prevBarCover = null;
            _barRoundedCoverSrc = null;

            DisposeMenuItems(_menu.Items);
            _tray.Visible = false;
            _tray.Dispose();
            _trayIcon?.Dispose();
            _tip.Dispose();
            _menu.Dispose();
            _menuRenderer.Dispose();
            _fTitle.Dispose();
            _fArtist.Dispose();
            _fSmall.Dispose();
            _fMono.Dispose();
            _fIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
