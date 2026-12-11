using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Windows.Media;

namespace TaskbarPlayer;

sealed class FlyoutForm : Form
{
    readonly record struct LyricLayoutItem(int Index, TimeSpan Time, string Text, float TopY, float Height);

    readonly PlayerBar _bar;
    MediaController Media => _bar.Media;

    bool _closing, _wasActive, _eventsAttached, _forceClose;
    bool _pinned;
    bool _draggingWin;
    Point _dragWinStartScreen, _dragWinStartLoc;
    bool _lastLight;
    BackdropMode _lastBackdrop;
    bool _backdropActive;
    bool _layoutDirty = true;

    public bool IsShown => Visible && !_closing;
    public bool IsPinned => _pinned;
    public event Action? Hidden;

    // Open / close slide (+ fade in Solid mode) animation
    readonly System.Windows.Forms.Timer _anim = new() { Interval = 15 };
    readonly Stopwatch _sw = new();
    bool _animOpening;
    int _targetY, _slide, _fromOffset;
    double _fromOpacity;
    const int OpenMs = 190, CloseMs = 130;

    // Periodic timer (focus guard & passive progress sync — volume is now event-driven via WASAPI)
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };

    // Smooth dt-based 60 FPS micro-animation, visualizer & marquee timer (auto-pauses when idle)
    readonly System.Windows.Forms.Timer _fxTimer = new() { Interval = 16 };
    readonly Stopwatch _fxSw = new();
    readonly AudioVisualizer _viz = new();
    readonly float[] _vizBands = new float[AudioVisualizer.BandCount];
    readonly float[] _vizPeaks = new float[AudioVisualizer.BandCount];
    readonly GraphicsPath _vizPath = new();
    bool _vizHadEnergy;
    float _vizAccumSec;
    float _pulseEnergy;

    // Cached offscreen layers (eliminates per-frame PathGradientBrush, SoftShadow, and TextureBrush cost)
    Bitmap? _bgCacheBmp;
    int _bgCacheW, _bgCacheH, _bgCacheAccent, _bgCacheAccent2;
    bool _bgCacheLight, _bgCacheBackdrop, _bgCacheBlurEnabled, _bgCacheCompact, _bgCacheGlass;
    Bitmap? _bgCacheCoverSrc;
    Rectangle _bgCacheCover;

    Bitmap? _roundedCoverBmp;
    Bitmap? _prevCoverBmp;
    Bitmap? _roundedCoverSrc;
    int _roundedCoverW, _roundedCoverH, _roundedCoverRad;
    float _coverFade = 1f;

    // Copy-to-clipboard toast
    string _toastText = "";
    float _toastAnim;
    long _toastUntilTick;

    // Audio output device & source switcher dropdowns + native hover tooltips
    readonly ContextMenuStrip _deviceMenu = new();
    readonly ContextMenuStrip _sourceMenu = new();
    readonly ToolTip _tip = new() { InitialDelay = 420, ReshowDelay = 120, AutoPopDelay = 4500, ShowAlways = true };
    string _lastTipText = "";
    bool _popupMenuOpen;
    bool _hoverVolTarget;
    bool _hoverSourceChip;
    int _deviceMenuVersion = -1;
    bool _deviceMenuLight;
    AppLanguage _deviceMenuLang;

    // Typography: hover marquee & edge-fade cache (never clips start of title at rest)
    bool _hoverTitleArea;
    float _titleMarquee, _artistMarquee;
    float _titleMarqueePauseSec = 0.3f, _artistMarqueePauseSec = 0.3f;
    string _cachedTitle = "", _cachedSubtitle = "";
    int _cachedTitleWidth, _cachedSubtitleWidth;

    // Micro-animation states (0..1) and smooth value interpolation
    float _progHoverAnim;
    float _volHoverAnim;
    double _displayProgFrac;
    bool _progInit;
    float _displayVolValue;
    bool _volInit;
    readonly float[] _btnAnim = new float[11]; // 1 prev, 2 play, 3 next, 4 volIcon, 5 shuffle, 6 repeat, 7 settings, 8 lyrics, 9 pin, 10 compact
    int _pressedBtn;

    // Synced lyrics state
    bool _showLyrics;
    float _lyricsFadeAnim;
    bool _lyricsLoading;
    float _lyricsPulseSec;
    int _lyricsLastDots = -1;
    string _lyricsTrackKey = "";
    LyricsResult? _lyricsResult;
    CancellationTokenSource? _lyricsCts;
    readonly List<LyricLayoutItem> _lyricsLayout = new();
    float _lyricsTotalHeight;
    float _lyricsScrollY;
    float _lyricsTargetScrollY;
    long _lyricsManualUntilTick;
    int _hoverLyricIdx = -1;
    int _hoverLyricsCtrl; // 0 none, 1 minus, 2 offset, 3 plus, 4 close

    // Volume (all WASAPI COM calls run off the UI thread; updates arrive via native WASAPI events)
    volatile VolumeController? _vol;
    string? _volAumid;
    int _volGen;
    float _volValue;
    bool _dragVol;
    readonly object _volWriteLock = new();
    float? _pendingVolSet;
    volatile bool _volWriteBusy;

    // Seeking & hover
    bool _seeking;
    double _seekFrac;
    bool _hoverProg;
    double _hoverProgFrac;
    int _hoverProgX;
    bool _hoverVol;
    int _hoverBtn; // 1..10

    // Layout rects
    Rectangle _headerRect, _sourceChipRect, _cover, _coverGlowBounds, _coverShadowRect;
    Rectangle _title, _artist, _titleArtistRect, _lyricsBtn, _actionsRect;
    Rectangle _lyricsViewport, _lyricsHeaderRect, _lyricsCloseRect, _lyricsMinusRect, _lyricsOffsetRect, _lyricsPlusRect;
    Rectangle _progBase, _progHit, _times, _progSectionRect;
    Rectangle _shuffle, _prev, _play, _next, _repeat, _transportRect;
    Rectangle _volIcon, _volSliderBase, _volHit, _volText, _volTarget, _volSectionRect;
    Rectangle _settingsBtn, _pinBtn, _compactBtn;
    bool _lastCompact;

    bool IsCompact => _bar.Settings.CompactFlyout;

    // Fonts (properly disposed)
    readonly Font _fTitle, _fArtist, _fSmall, _fTiny, _fLyricActive, _fLyric, _fIconTiny, _fIconSmall, _fIcon, _fIconBig, _fIconHuge;

    bool IsCrystalGlass => _backdropActive && _bar.Settings.Backdrop == BackdropMode.Glass;

    float S => _bar.DeviceDpi / 96f;
    int P(float v) => (int)Math.Round(v * S);

    public FlyoutForm(PlayerBar bar)
    {
        _bar = bar;
        _lastLight = bar.Light;
        _lastBackdrop = bar.Settings.Backdrop;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = bar.Bg;

        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Display Semibold", "Segoe UI Semibold", "Segoe UI" }, 14.5f);
        _fArtist = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 10f);
        _fSmall = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Small", "Segoe UI" }, 8.75f);
        _fTiny = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Small Semibold", "Segoe UI Semibold", "Segoe UI" }, 8.5f);
        _fLyricActive = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" }, 10.75f);
        _fLyric = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 9.75f);
        var icons = new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" };
        _fIconTiny = ThemeAndGraphics.PickFont(icons, 7.5f);
        _fIconSmall = ThemeAndGraphics.PickFont(icons, 10f);
        _fIcon = ThemeAndGraphics.PickFont(icons, 11.5f);
        _fIconBig = ThemeAndGraphics.PickFont(icons, 16f);
        _fIconHuge = ThemeAndGraphics.PickFont(icons, 48f);

        _timer.Tick += OnTick;
        _anim.Tick += AnimTick;
        _fxTimer.Tick += OnFxTick;
        _bar.MenuRenderer.StyleDropDown(_deviceMenu);
        _bar.MenuRenderer.StyleDropDown(_sourceMenu);
        void OnPopupClosed(object? s, ToolStripDropDownClosedEventArgs e)
        {
            _popupMenuOpen = false;
            if (!IsDisposed && Visible)
            {
                Activate();
                NativeMethods.SetForegroundWindow(Handle);
            }
        }
        _deviceMenu.Closed += OnPopupClosed;
        _sourceMenu.Closed += OnPopupClosed;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Hide flat OS border so our custom 1px translucent glassmorphism gradient rim renders cleanly
        NativeMethods.ApplyWindowCorners(Handle, hideBorder: true);
        NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
        ApplyBackdrop();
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
        _cachedSubtitle = "";
        _layoutDirty = true;
        RebuildLyricsLayout();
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

    void ApplyBackdrop()
    {
        if (!IsHandleCreated) return;
        _lastBackdrop = _bar.Settings.Backdrop;
        _backdropActive = NativeMethods.ApplySystemBackdrop(Handle, _lastBackdrop, _bar.Light);
        BackColor = _backdropActive ? Color.Black : _bar.Bg;
        InvalidateBgCache();
    }

    void AttachEvents()
    {
        if (_eventsAttached) return;
        _eventsAttached = true;
        _bar.ThemeOrSettingChanged += OnThemeOrSetting;
        _bar.AccentChanged += OnAccentChanged;
        _bar.LanguageChanged += OnLanguageChanged;
        _bar.AudioDeviceChanged += OnAudioDeviceChanged;
        Media.StateChanged += OnMediaState;
        Media.TimelineChanged += OnMediaTimeline;
        Media.SessionSwitched += OnSessionSwitched;
        Media.SessionsListChanged += OnSessionsListChanged;
    }

    void DetachEvents()
    {
        if (!_eventsAttached) return;
        _eventsAttached = false;
        _bar.ThemeOrSettingChanged -= OnThemeOrSetting;
        _bar.AccentChanged -= OnAccentChanged;
        _bar.LanguageChanged -= OnLanguageChanged;
        _bar.AudioDeviceChanged -= OnAudioDeviceChanged;
        Media.StateChanged -= OnMediaState;
        Media.TimelineChanged -= OnMediaTimeline;
        Media.SessionSwitched -= OnSessionSwitched;
        Media.SessionsListChanged -= OnSessionsListChanged;
    }

    Size ComputeDesiredSize() => IsCompact ? new Size(P(396), P(176)) : new Size(P(336), P(588));

    Rectangle ComputeAnchoredBounds(bool keepPinnedLoc)
    {
        var sz = ComputeDesiredSize();
        int w = sz.Width, h = sz.Height, gap = P(10);
        var screen = Screen.FromRectangle(_bar.Bounds);
        var wa = screen.WorkingArea;

        if (keepPinnedLoc)
        {
            int px = Math.Clamp(Left, wa.Left + gap, Math.Max(wa.Left + gap, wa.Right - w - gap));
            int py = Math.Clamp(Top, wa.Top + gap, Math.Max(wa.Top + gap, wa.Bottom - h - gap));
            return new Rectangle(px, py, w, h);
        }

        int x = Math.Clamp(_bar.Left, wa.Left + gap, Math.Max(wa.Left + gap, wa.Right - w - gap));
        bool taskbarAtTop = _bar.Top < screen.Bounds.Top + screen.Bounds.Height / 2;
        int y = taskbarAtTop
            ? Math.Clamp(_bar.Bottom + gap, wa.Top + gap, Math.Max(wa.Top + gap, wa.Bottom - h - gap))
            : Math.Max(wa.Top + gap, Math.Min(wa.Bottom - h - gap, _bar.Top - h - gap));
        return new Rectangle(x, y, w, h);
    }

    public void OpenWithLyrics()
    {
        if (IsCompact)
        {
            _bar.Settings.CompactFlyout = false;
            _bar.Settings.Save();
        }
        if (IsShown)
        {
            if (_lastCompact != IsCompact) ApplyLayoutModeChange();
            if (!_showLyrics && Media.HasSession) ToggleLyrics();
            else if (_showLyrics) ToggleLyrics();
            Activate();
            NativeMethods.SetForegroundWindow(Handle);
            return;
        }
        ShowAbove();
        if (Media.HasSession && !_showLyrics)
            ToggleLyrics();
    }

    public void ShowAbove()
    {
        if (IsDisposed) return;

        bool wasClosing = _closing;
        bool keepPinnedLoc = _pinned && Visible && !wasClosing;
        _closing = false;
        _wasActive = false;
        _pressedBtn = 0;
        _hoverBtn = 0;
        _hoverProg = false;
        _hoverVol = false;
        _hoverVolTarget = false;
        _hoverSourceChip = false;
        _hoverTitleArea = false;
        _hoverLyricIdx = -1;
        _hoverLyricsCtrl = 0;
        _seeking = false;
        _dragVol = false;
        _draggingWin = false;
        _titleMarquee = 0;
        _artistMarquee = 0;
        _progHoverAnim = 0;
        _volHoverAnim = 0;
        Array.Clear(_btnAnim);
        UpdateHoverTooltip("");

        if (IsCompact && _showLyrics)
        {
            _showLyrics = false;
            _lyricsFadeAnim = 0f;
            CancelLyricsRequest();
        }

        var screen = Screen.FromRectangle(_bar.Bounds);
        bool taskbarAtTop = _bar.Top < screen.Bounds.Top + screen.Bounds.Height / 2;
        var targetBounds = ComputeAnchoredBounds(keepPinnedLoc);

        _targetY = targetBounds.Y;
        _slide = taskbarAtTop ? -P(16) : P(16);
        _lastCompact = IsCompact;

        if (IsHandleCreated && (_lastLight != _bar.Light || _lastBackdrop != _bar.Settings.Backdrop))
        {
            _lastLight = _bar.Light;
            NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
            ApplyBackdrop();
        }
        else if (!IsHandleCreated)
        {
            BackColor = _bar.Bg;
        }

        bool useLayeredFade = !NativeMethods.IsBackdropSupported || _bar.Settings.Backdrop == BackdropMode.Solid;
        if (!wasClosing && !keepPinnedLoc)
        {
            if (useLayeredFade) Opacity = 0;
            else if (Opacity < 1.0) Opacity = 1.0;
            Bounds = new Rectangle(targetBounds.X, targetBounds.Y + _slide, targetBounds.Width, targetBounds.Height);
        }
        else if (!keepPinnedLoc)
        {
            Bounds = new Rectangle(targetBounds.X, Top, targetBounds.Width, targetBounds.Height);
        }
        else if (Size != targetBounds.Size)
        {
            Bounds = targetBounds;
        }

        _layoutDirty = true;
        InvalidateBgCache();
        EnsureLayout();
        _displayProgFrac = GetTargetProgFrac();
        _progInit = Media.Duration > TimeSpan.Zero;

        AttachEvents();

        if (!Media.HasSession && _showLyrics)
        {
            _showLyrics = false;
            _lyricsFadeAnim = 0f;
            CancelLyricsRequest();
        }
        else if (_showLyrics)
        {
            RequestLyricsForCurrentTrack();
        }

        EnsureVolumeAsync(force: false, syncExisting: true);
        Media.RefreshSessionsAsync();

        if (!Visible) Show();
        Activate();
        NativeMethods.SetForegroundWindow(Handle);

        _timer.Start();
        SyncVisualizerState();
        EnsureFxTimer();
        Invalidate();
        if (!keepPinnedLoc) StartAnim(true);
    }

    void ApplyLayoutModeChange()
    {
        _lastCompact = IsCompact;
        if (IsCompact && _showLyrics)
        {
            _showLyrics = false;
            _lyricsFadeAnim = 0f;
            CancelLyricsRequest();
        }
        var nextBounds = ComputeAnchoredBounds(keepPinnedLoc: _pinned);
        _targetY = nextBounds.Y;
        Bounds = nextBounds;
        _layoutDirty = true;
        InvalidateBgCache();
        EnsureLayout();
        EnsureFxTimer();
        Invalidate();
    }

    void ToggleCompactMode()
    {
        _bar.Settings.CompactFlyout = !IsCompact;
        _bar.Settings.Save();
        ApplyLayoutModeChange();
    }

    void StartAnim(bool opening)
    {
        _animOpening = opening;
        _fromOffset = Top - _targetY;
        _fromOpacity = _backdropActive ? 1.0 : Opacity;
        _sw.Restart();
        _anim.Start();
    }

    void AnimTick(object? sender, EventArgs e)
    {
        int dur = _animOpening ? OpenMs : CloseMs;
        double t = Math.Min(1.0, _sw.ElapsedMilliseconds / (double)dur);
        if (_animOpening)
        {
            double k = 1 - Math.Pow(1 - t, 3);
            if (!_backdropActive) Opacity = _fromOpacity + (1 - _fromOpacity) * k;
            Top = _targetY + (int)Math.Round(_fromOffset * (1 - k));
            if (t >= 1)
            {
                _anim.Stop();
                if (!_backdropActive) Opacity = 1;
                Top = _targetY;
            }
        }
        else
        {
            double k = t * t;
            if (!_backdropActive) Opacity = _fromOpacity * (1 - k);
            Top = _targetY + (int)Math.Round(_fromOffset + (_slide * 0.6 - _fromOffset) * k);
            if (t >= 1)
            {
                _anim.Stop();
                CompleteHide();
            }
        }
    }

    public void CloseSafe()
    {
        if (_closing || IsDisposed || !Visible) return;
        _closing = true;
        _viz.Stop();
        CancelLyricsRequest();
        if (!IsHandleCreated) { CompleteHide(); return; }
        StartAnim(false);
    }

    void CompleteHide()
    {
        _anim.Stop();
        _timer.Stop();
        _fxTimer.Stop();
        _viz.Stop();
        CancelLyricsRequest();
        DetachEvents();
        _closing = false;
        _wasActive = false;
        _seeking = false;
        _dragVol = false;
        _pressedBtn = 0;
        if (Visible) Hide();
        Hidden?.Invoke();
    }

    public void DisposeFlyout()
    {
        _forceClose = true;
        if (!IsDisposed) Close();
    }

    internal void InvalidateAudioOnDeviceChange()
    {
        if (IsDisposed) return;
        if (IsShown)
        {
            EnsureVolumeAsync(force: true);
            _viz.RestartIfRunning();
        }
        else
        {
            Interlocked.Increment(ref _volGen);
            var old = _vol;
            _vol = null;
            _volAumid = null;
            DetachVolumeEvents(old);
            VolumeController.DisposeAsync(old);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_forceClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            CompleteHide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        _wasActive = true;
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (_closing || IsDisposed || !Visible || _pinned || _popupMenuOpen) return;
        if (_bar.Bounds.Contains(Cursor.Position)) return;
        CloseSafe();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _timer.Stop();
        _anim.Stop();
        _fxTimer.Stop();
        _viz.Stop();
        CancelLyricsRequest();
        DetachEvents();
    }

    // ---------- Keyboard Shortcuts ----------
    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Escape:
                if (_showLyrics) ToggleLyrics();
                else CloseSafe();
                break;
            case Keys.Space:
            case Keys.K:
                e.Handled = true;
                await Media.TogglePlayPauseAsync();
                break;
            case Keys.Left when e.Control:
            case Keys.J:
                e.Handled = true;
                await Media.PrevAsync();
                break;
            case Keys.Right when e.Control:
            case Keys.L:
                e.Handled = true;
                await Media.NextAsync();
                break;
            case Keys.Left:
                e.Handled = true;
                await Media.SeekRelativeAsync(TimeSpan.FromSeconds(-5));
                break;
            case Keys.Right:
                e.Handled = true;
                await Media.SeekRelativeAsync(TimeSpan.FromSeconds(5));
                break;
            case Keys.Up:
                e.Handled = true;
                AdjustVolume(_bar.Settings.VolumeStepPercent / 100f);
                break;
            case Keys.Down:
                e.Handled = true;
                AdjustVolume(-_bar.Settings.VolumeStepPercent / 100f);
                break;
            case Keys.M:
                e.Handled = true;
                ToggleMute();
                break;
            case Keys.S:
                e.Handled = true;
                await Media.ToggleShuffleAsync();
                break;
            case Keys.R:
                e.Handled = true;
                await Media.CycleRepeatAsync();
                break;
            case Keys.T:
                e.Handled = true;
                if (IsCompact) OpenWithLyrics();
                else ToggleLyrics();
                break;
            case Keys.P:
                e.Handled = true;
                TogglePin();
                break;
            case Keys.C:
                e.Handled = true;
                ToggleCompactMode();
                break;
        }
    }

    void UpdateHoverTooltip(string text)
    {
        if (string.Equals(_lastTipText, text, StringComparison.Ordinal)) return;
        _lastTipText = text;
        try
        {
            _tip.SetToolTip(this, text);
        }
        catch { }
    }

    void TogglePin()
    {
        _pinned = !_pinned;
        Invalidate(_headerRect);
    }

    void HandleSourceChipClick()
    {
        var sessions = Media.GetSessions();
        if (sessions.Count <= 1)
        {
            if (Media.HasSession)
            {
                Media.FocusSourceApp();
                if (!_pinned) CloseSafe();
            }
            return;
        }

        if (_popupMenuOpen || IsDisposed || _closing) return;
        _popupMenuOpen = true;
        PlayerBar.DisposeMenuItems(_sourceMenu.Items);

        if (Media.HasSession)
        {
            _sourceMenu.Items.Add(_bar.MenuRenderer.CreateItem(
                Strings.SwitchToApp(Media.FriendlyAppName),
                iconGlyph: "\uE8A7",
                onClick: () => { Media.FocusSourceApp(); if (!_pinned) CloseSafe(); }));
            _sourceMenu.Items.Add(_bar.MenuRenderer.CreateSeparator());
        }

        foreach (var s in sessions)
        {
            string label = (s.IsPlaying ? "▶  " : "⏸  ") + s.DisplayName;
            string aumid = s.Aumid;
            _sourceMenu.Items.Add(_bar.MenuRenderer.CreateItem(
                label,
                isChecked: s.IsCurrent,
                onClick: () => Media.SelectSessionByAumid(aumid)));
        }

        _sourceMenu.Items.Add(_bar.MenuRenderer.CreateSeparator());
        _sourceMenu.Items.Add(_bar.MenuRenderer.CreateItem(
            Strings.AutoSelectActive,
            iconGlyph: "\uE8AB",
            onClick: () => Media.SelectSessionByAumid(null)));

        FluentMenuRenderer.NormalizeWidths(_sourceMenu.Items);
        var pt = PointToScreen(new Point(_sourceChipRect.Left, _sourceChipRect.Bottom + P(4)));
        _sourceMenu.Show(pt);
    }

    void CopyTrackToClipboard()
    {
        if (!Media.HasSession || string.IsNullOrWhiteSpace(Media.Title)) return;
        string text = string.IsNullOrWhiteSpace(Media.Artist)
            ? Media.Title
            : $"{Media.Artist} — {Media.Title}";
        try
        {
            Clipboard.SetText(text);
            _toastText = Strings.CopiedToast;
            _toastUntilTick = Environment.TickCount64 + 1350;
            EnsureFxTimer();
            Invalidate(_cover);
        }
        catch { }
    }

    void SearchTrackInBrowser()
    {
        if (!Media.HasSession || string.IsNullOrWhiteSpace(Media.Title)) return;
        string q = string.IsNullOrWhiteSpace(Media.Artist) ? Media.Title : $"{Media.Artist} {Media.Title}";
        try
        {
            string url = "https://www.google.com/search?q=" + Uri.EscapeDataString(q);
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    void ShowAudioDeviceMenu()
    {
        if (_popupMenuOpen || IsDisposed || _closing) return;
        _popupMenuOpen = true;

        // Instant zero-COM path when AudioDeviceMonitor cache is already warm (~0ms)
        if (AudioOutputSwitcher.IsCacheReady)
        {
            ShowDeviceMenuWithList(AudioOutputSwitcher.GetCachedOutputDevices(), AudioOutputSwitcher.CacheVersion);
            return;
        }

        // Rare fallback if clicked in the first milliseconds of app startup before warmup completes
        _ = Task.Run(() =>
        {
            var devices = AudioOutputSwitcher.GetActiveOutputDevices();
            if (IsDisposed || _closing || !IsHandleCreated) { _popupMenuOpen = false; return; }
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed || _closing || !Visible) { _popupMenuOpen = false; return; }
                    ShowDeviceMenuWithList(devices, AudioOutputSwitcher.CacheVersion);
                });
            }
            catch
            {
                _popupMenuOpen = false;
            }
        });
    }

    void ShowDeviceMenuWithList(IReadOnlyList<AudioOutputDevice> devices, int cacheVersion)
    {
        bool needRebuild = _deviceMenu.Items.Count == 0
            || _deviceMenuVersion != cacheVersion
            || _deviceMenuLight != _bar.Light
            || _deviceMenuLang != _bar.Settings.Language;

        if (needRebuild)
        {
            _deviceMenuVersion = cacheVersion;
            _deviceMenuLight = _bar.Light;
            _deviceMenuLang = _bar.Settings.Language;

            PlayerBar.DisposeMenuItems(_deviceMenu.Items);
            _deviceMenu.Items.Add(_bar.MenuRenderer.CreateHeader(Strings.OutputDevicesHeader, ""));
            _deviceMenu.Items.Add(_bar.MenuRenderer.CreateSeparator());

            if (devices.Count == 0)
            {
                var empty = _bar.MenuRenderer.CreateItem(Strings.NoOutputDevices);
                empty.Enabled = false;
                _deviceMenu.Items.Add(empty);
            }
            else
            {
                for (int i = 0; i < devices.Count; i++)
                {
                    var dev = devices[i];
                    string id = dev.Id;
                    _deviceMenu.Items.Add(_bar.MenuRenderer.CreateItem(
                        dev.FriendlyName,
                        isChecked: dev.IsDefault,
                        onClick: () =>
                        {
                            AudioOutputSwitcher.MarkDefaultOptimistic(id);
                            _ = Task.Run(() => AudioOutputSwitcher.SetDefaultOutputDevice(id));
                        }));
                }
            }

            FluentMenuRenderer.NormalizeWidths(_deviceMenu.Items);
        }

        var screenPt = PointToScreen(new Point(_volTarget.Left + _volTarget.Width / 2, _volTarget.Top));
        var pref = _deviceMenu.GetPreferredSize(Size.Empty);
        _deviceMenu.Show(new Point(screenPt.X - pref.Width / 2, screenPt.Y - pref.Height - P(4)));
    }

    // ---------- Synced Lyrics ----------
    void ToggleLyrics()
    {
        if (!Media.HasSession) return;
        _showLyrics = !_showLyrics;
        _hoverLyricIdx = -1;
        _hoverLyricsCtrl = 0;
        if (_showLyrics)
            RequestLyricsForCurrentTrack();
        EnsureFxTimer();
        Invalidate(_cover);
        Invalidate(_actionsRect);
    }

    void CancelLyricsRequest()
    {
        var cts = _lyricsCts;
        _lyricsCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
        _lyricsLoading = false;
    }

    void RequestLyricsForCurrentTrack()
    {
        if (!Media.HasSession || string.IsNullOrWhiteSpace(Media.Title))
        {
            CancelLyricsRequest();
            _lyricsTrackKey = "";
            _lyricsResult = null;
            _lyricsLayout.Clear();
            return;
        }

        string title = Media.Title;
        string artist = Media.Artist;
        string album = Media.AlbumTitle;
        TimeSpan duration = Media.Duration;
        string key = LyricsService.BuildKey(title, artist);

        if (string.Equals(_lyricsTrackKey, key, StringComparison.Ordinal) && (_lyricsLoading || _lyricsResult != null))
            return;

        CancelLyricsRequest();
        _lyricsTrackKey = key;
        _lyricsResult = null;
        _lyricsLayout.Clear();
        _lyricsScrollY = 0;
        _lyricsTargetScrollY = 0;
        _lyricsManualUntilTick = 0;
        _hoverLyricIdx = -1;

        if (LyricsService.TryGetCached(title, artist, out var cached) && cached != null)
        {
            _lyricsResult = cached;
            RebuildLyricsLayout();
            UpdateLyricsTargetScroll(snap: true);
            Invalidate(_cover);
            return;
        }

        _lyricsLoading = true;
        var cts = new CancellationTokenSource();
        _lyricsCts = cts;
        var ct = cts.Token;
        EnsureFxTimer();
        Invalidate(_cover);

        _ = Task.Run(async () =>
        {
            try
            {
                var res = await LyricsService.GetLyricsAsync(title, artist, album, duration, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || IsDisposed || _closing) return;
                if (!IsHandleCreated) return;
                BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested || IsDisposed || _closing || !string.Equals(_lyricsTrackKey, key, StringComparison.Ordinal))
                        return;
                    _lyricsLoading = false;
                    _lyricsResult = res;
                    RebuildLyricsLayout();
                    UpdateLyricsTargetScroll(snap: true);
                    EnsureFxTimer();
                    Invalidate(_cover);
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                if (!IsDisposed && !_closing && IsHandleCreated)
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            if (IsDisposed || _closing || !string.Equals(_lyricsTrackKey, key, StringComparison.Ordinal)) return;
                            _lyricsLoading = false;
                            _lyricsResult = new LyricsResult(false, false, Array.Empty<LyricLine>(), key);
                            EnsureFxTimer();
                            Invalidate(_cover);
                        });
                    }
                    catch { }
                }
            }
        });
    }

    void RebuildLyricsLayout()
    {
        _lyricsLayout.Clear();
        _lyricsTotalHeight = 0f;
        if (_lyricsResult is not { Found: true } res || res.Lines.Count == 0 || _lyricsViewport.Width <= 20)
            return;

        int maxW = Math.Max(40, _lyricsViewport.Width - P(16));
        float lineGap = P(10);

        var g = ThemeAndGraphics.GetMeasurementGraphics(_bar.DeviceDpi);
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Near,
            Trimming = StringTrimming.Word
        };

        float y = P(8);
        for (int i = 0; i < res.Lines.Count; i++)
        {
            var line = res.Lines[i];
            var sz = g.MeasureString(line.Text, _fLyricActive, maxW, sf);
            float h = Math.Max(P(20), (float)Math.Ceiling(sz.Height) + P(4));
            _lyricsLayout.Add(new LyricLayoutItem(i, line.Time, line.Text, y, h));
            y += h + lineGap;
        }
        _lyricsTotalHeight = y + P(8);
    }

    int GetActiveLyricIndex()
    {
        if (_lyricsResult is not { Found: true, IsSynced: true } res || res.Lines.Count == 0)
            return -1;

        var pos = _seeking && Media.Duration > TimeSpan.Zero
            ? TimeSpan.FromSeconds(Media.Duration.TotalSeconds * _seekFrac)
            : Media.CurrentPosition();

        int offsetMs = LyricsService.GetOffsetMs(_lyricsTrackKey);
        return LyricsService.FindActiveLineIndex(res.Lines, pos, offsetMs);
    }

    void UpdateLyricsTargetScroll(bool snap = false)
    {
        if (_lyricsLayout.Count == 0 || _lyricsViewport.Height <= 0) return;

        if (_lyricsResult is { IsSynced: true } && Environment.TickCount64 >= _lyricsManualUntilTick)
        {
            int active = GetActiveLyricIndex();
            if (active >= 0 && active < _lyricsLayout.Count)
            {
                var item = _lyricsLayout[active];
                float desired = item.TopY + item.Height * 0.5f - _lyricsViewport.Height * 0.48f;
                float minS = -_lyricsViewport.Height * 0.25f;
                float maxS = Math.Max(minS, _lyricsTotalHeight - _lyricsViewport.Height * 0.65f);
                _lyricsTargetScrollY = Math.Clamp(desired, minS, maxS);
                if (snap) _lyricsScrollY = _lyricsTargetScrollY;
            }
        }
    }

    // ---------- Non-blocking Event-Driven Volume Management ----------
    void AttachVolumeEvents(VolumeController vol)
    {
        vol.VolumeChanged += v => OnWasapiVolumeChanged(vol, v);
        vol.SessionDisconnected += () => OnWasapiSessionDisconnected(vol);
    }

    void DetachVolumeEvents(VolumeController? vol)
    {
        // VolumeController.Dispose clears/unregisters native callbacks; identity guard handles any in-flight Task.Run
        _ = vol;
    }

    void OnWasapiVolumeChanged(VolumeController src, float value)
    {
        if (IsDisposed || !Visible || _closing || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed || !Visible || _closing || _dragVol || _volWriteBusy || !ReferenceEquals(_vol, src)) return;
                if (Math.Abs(value - _volValue) > 0.005f)
                {
                    _volValue = value;
                    _volInit = true;
                    EnsureFxTimer();
                    Invalidate(_volSectionRect);
                }
            });
        }
        catch { }
    }

    void OnWasapiSessionDisconnected(VolumeController src)
    {
        if (IsDisposed || !Visible || _closing || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed || !Visible || _closing || !ReferenceEquals(_vol, src)) return;
                EnsureVolumeAsync(force: true);
            });
        }
        catch { }
    }

    void EnsureVolumeAsync(bool force = false, bool syncExisting = false)
    {
        string? targetAumid = Media.Aumid;
        var existing = _vol;
        if (!force && existing != null && string.Equals(_volAumid, targetAumid, StringComparison.OrdinalIgnoreCase))
        {
            if (syncExisting)
            {
                _ = Task.Run(() =>
                {
                    float cur = existing.Get();
                    OnWasapiVolumeChanged(existing, cur);
                });
            }
            return;
        }

        int gen = Interlocked.Increment(ref _volGen);
        _volAumid = targetAumid;

        _ = Task.Run(() =>
        {
            var created = new VolumeController(targetAumid);
            float initial = created.Get();

            if (IsDisposed || _closing || gen != Volatile.Read(ref _volGen))
            {
                created.Dispose();
                return;
            }

            try
            {
                if (!IsHandleCreated) { created.Dispose(); return; }
                BeginInvoke(() =>
                {
                    if (IsDisposed || _closing || gen != Volatile.Read(ref _volGen))
                    {
                        VolumeController.DisposeAsync(created);
                        return;
                    }
                    var old = _vol;
                    _vol = created;
                    AttachVolumeEvents(created);
                    if (!_dragVol)
                    {
                        _volValue = initial;
                        if (!_volInit)
                        {
                            _displayVolValue = initial;
                            _volInit = true;
                        }
                        else
                        {
                            EnsureFxTimer();
                        }
                    }
                    DetachVolumeEvents(old);
                    VolumeController.DisposeAsync(old);
                    Invalidate(_volSectionRect);
                });
            }
            catch
            {
                created.Dispose();
            }
        });
    }

    void QueueVolumeSet(float value)
    {
        var vol = _vol;
        if (vol == null) return;

        bool startWorker = false;
        lock (_volWriteLock)
        {
            _pendingVolSet = value;
            if (!_volWriteBusy)
            {
                _volWriteBusy = true;
                startWorker = true;
            }
        }

        if (startWorker)
        {
            _ = Task.Run(() =>
            {
                while (true)
                {
                    float target;
                    lock (_volWriteLock)
                    {
                        if (_pendingVolSet == null || IsDisposed)
                        {
                            _volWriteBusy = false;
                            return;
                        }
                        target = _pendingVolSet.Value;
                        _pendingVolSet = null;
                    }
                    try { _vol?.Set(target); } catch { }
                }
            });
        }
    }

    void AdjustVolume(float delta)
    {
        var vol = _vol;
        if (vol == null) return;

        float optimistic = (float)Math.Round(Math.Clamp(_volValue + delta, 0f, 1f) * 100f) / 100f;
        _volValue = optimistic;
        _volInit = true;
        EnsureFxTimer();
        Invalidate(_volSectionRect);
        QueueVolumeSet(optimistic);
    }

    void ToggleMute()
    {
        var vol = _vol;
        if (vol == null) return;

        _ = Task.Run(() =>
        {
            float next = vol.ToggleMute();
            if (!IsDisposed && !_closing && IsHandleCreated)
            {
                try
                {
                    BeginInvoke(() =>
                    {
                        if (IsDisposed || _closing || !ReferenceEquals(_vol, vol)) return;
                        _volValue = next;
                        _volInit = true;
                        EnsureFxTimer();
                        Invalidate(_volSectionRect);
                    });
                }
                catch { }
            }
        });
    }

    // ---------- State Updates ----------
    void OnSessionSwitched()
    {
        if (IsDisposed) return;
        _layoutDirty = true;
        EnsureVolumeAsync(force: true);
        if (!Media.HasSession && _showLyrics) { _showLyrics = false; CancelLyricsRequest(); }
        else if (_showLyrics) RequestLyricsForCurrentTrack();
        EnsureFxTimer();
        Invalidate();
    }

    void OnSessionsListChanged()
    {
        if (IsDisposed) return;
        _layoutDirty = true;
        Invalidate(_headerRect);
    }

    void OnMediaState()
    {
        if (IsDisposed) return;
        _titleMarquee = 0;
        _artistMarquee = 0;
        _titleMarqueePauseSec = 0.30f;
        _artistMarqueePauseSec = 0.30f;
        _cachedTitle = "";
        _cachedSubtitle = "";
        _layoutDirty = true;
        EnsureVolumeAsync(force: false);
        SyncVisualizerState();
        if (!Media.HasSession && _showLyrics) { _showLyrics = false; CancelLyricsRequest(); }
        else if (_showLyrics) RequestLyricsForCurrentTrack();
        EnsureFxTimer();
        Invalidate();
    }

    void OnMediaTimeline()
    {
        if (IsDisposed || _seeking) return;
        if (!_progInit && Media.Duration > TimeSpan.Zero)
        {
            _displayProgFrac = GetTargetProgFrac();
            _progInit = true;
        }
        EnsureFxTimer();
        Invalidate(_progSectionRect);
        if (_showLyrics && _lyricsResult is { IsSynced: true })
        {
            UpdateLyricsTargetScroll();
            EnsureFxTimer();
            Invalidate(_cover);
        }
    }

    void OnThemeOrSetting()
    {
        if (IsDisposed) return;
        if (IsHandleCreated)
        {
            if (_lastLight != _bar.Light)
            {
                _lastLight = _bar.Light;
                NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
            }
            ApplyBackdrop();
        }
        else
        {
            BackColor = _bar.Bg;
        }
        if (Visible && _lastCompact != IsCompact)
            ApplyLayoutModeChange();
        InvalidateBgCache();
        SyncVisualizerState();
        EnsureFxTimer();
        Invalidate();
    }

    void OnLanguageChanged()
    {
        if (IsDisposed) return;
        _layoutDirty = true;
        EnsureVolumeAsync(force: true);
        Invalidate();
    }

    void OnAudioDeviceChanged()
    {
        if (IsDisposed || _closing) return;
        EnsureVolumeAsync(force: true);
        _viz.RestartIfRunning();
    }

    void OnAccentChanged()
    {
        if (IsDisposed) return;
        Invalidate();
    }

    void SyncVisualizerState()
    {
        if (_bar.Settings.ShowVisualizer && Media.Playing && !_closing)
            _viz.Start();
        else
            _viz.Stop();
    }

    void OnTick(object? sender, EventArgs e)
    {
        if (_wasActive && !_closing && !_pinned && !_popupMenuOpen && NativeMethods.GetForegroundWindow() != Handle
            && !_bar.Bounds.Contains(Cursor.Position) && !Bounds.Contains(Cursor.Position))
        {
            CloseSafe();
            return;
        }

        if (Media.Playing && Media.Duration > TimeSpan.Zero && !_seeking)
        {
            EnsureFxTimer();
            Invalidate(_progSectionRect);
            if (_showLyrics && _lyricsResult is { IsSynced: true })
            {
                UpdateLyricsTargetScroll();
                EnsureFxTimer();
                Invalidate(_cover);
            }
        }
    }

    // ---------- Smart 60 FPS Animation Loop ----------
    double GetTargetProgFrac()
    {
        if (Media.Duration <= TimeSpan.Zero) return 0;
        return _seeking
            ? _seekFrac
            : Math.Clamp(Media.CurrentPosition().TotalSeconds / Media.Duration.TotalSeconds, 0, 1);
    }

    string GetSubtitleText()
    {
        if (string.IsNullOrEmpty(Media.AlbumTitle) || string.Equals(Media.AlbumTitle, Media.Title, StringComparison.OrdinalIgnoreCase))
            return Media.Artist;
        return string.IsNullOrEmpty(Media.Artist) ? Media.AlbumTitle : $"{Media.Artist} · {Media.AlbumTitle}";
    }

    void EnsureTitleCaches()
    {
        if (!string.Equals(_cachedTitle, Media.Title, StringComparison.Ordinal))
        {
            _cachedTitle = Media.Title;
            _cachedTitleWidth = ThemeAndGraphics.MeasureGdiPlusWidth(_cachedTitle, _fTitle, _bar.DeviceDpi);
        }
        string sub = GetSubtitleText();
        if (!string.Equals(_cachedSubtitle, sub, StringComparison.Ordinal))
        {
            _cachedSubtitle = sub;
            _cachedSubtitleWidth = ThemeAndGraphics.MeasureGdiPlusWidth(_cachedSubtitle, _fArtist, _bar.DeviceDpi);
        }
    }

    bool NeedsFxTimer()
    {
        if (IsDisposed || _closing) return false;

        if (_bar.Settings.ShowVisualizer && (Media.Playing || _vizHadEnergy) && _lyricsFadeAnim < 0.98f)
            return true;

        EnsureTitleCaches();
        bool titleOver = _title.Width > 0 && _cachedTitleWidth > _title.Width + 2;
        bool subOver = _artist.Width > 0 && _cachedSubtitleWidth > _artist.Width + 2;
        if ((_hoverTitleArea && _bar.Settings.EnableMarquee && (titleOver || subOver))
            || _titleMarquee > 0.25f || _artistMarquee > 0.25f)
            return true;

        float progTarget = (_hoverProg || _seeking) ? 1f : 0f;
        float volTarget = (_hoverVol || _dragVol) ? 1f : 0f;
        if (Math.Abs(_progHoverAnim - progTarget) > 0.004f || Math.Abs(_volHoverAnim - volTarget) > 0.004f)
            return true;

        if (Media.Duration > TimeSpan.Zero && Math.Abs(_displayProgFrac - GetTargetProgFrac()) > 0.0004)
            return true;
        if (_volInit && Math.Abs(_displayVolValue - _volValue) > 0.002f)
            return true;

        for (int i = 1; i < _btnAnim.Length; i++)
        {
            float bt = (_hoverBtn == i) ? 1f : 0f;
            if (Math.Abs(_btnAnim[i] - bt) > 0.004f) return true;
        }

        float lyrTarget = _showLyrics ? 1f : 0f;
        if (Math.Abs(_lyricsFadeAnim - lyrTarget) > 0.004f) return true;
        if (_showLyrics && (_lyricsLoading || Math.Abs(_lyricsScrollY - _lyricsTargetScrollY) > 0.35f))
            return true;

        if (_coverFade < 0.995f) return true;
        bool toastTarget = _toastUntilTick > Environment.TickCount64;
        if (toastTarget || _toastAnim > 0.01f) return true;

        return false;
    }

    void EnsureFxTimer()
    {
        if (NeedsFxTimer())
        {
            if (!_fxTimer.Enabled)
            {
                _fxSw.Restart();
                _fxTimer.Start();
            }
        }
        else
        {
            if (_fxTimer.Enabled) _fxTimer.Stop();
        }
    }

    static float ExpLerp(float rate, float dt) => 1f - MathF.Exp(-rate * dt);

    static bool StepFloat(ref float cur, float target, float rate, float dt)
    {
        float diff = target - cur;
        if (Math.Abs(diff) <= 0.004f)
        {
            if (cur != target) { cur = target; return true; }
            return false;
        }
        cur += diff * ExpLerp(rate, dt);
        return true;
    }

    void OnFxTick(object? sender, EventArgs e)
    {
        if (IsDisposed || _closing || !Visible) { _fxTimer.Stop(); return; }

        float dt = Math.Clamp((float)_fxSw.Elapsed.TotalSeconds, 0.001f, 0.05f);
        _fxSw.Restart();

        // 1. Live spectrum visualizer (~30 FPS when visible & not obscured by lyrics; FFT already computed in background)
        if (_bar.Settings.ShowVisualizer && _lyricsFadeAnim < 0.98f)
        {
            _vizAccumSec += dt;
            if (_vizAccumSec >= 0.032f)
            {
                _vizAccumSec = 0f;
                bool hasEnergy = false;
                _viz.Sample(_vizBands, _vizPeaks, Media.Playing);
                for (int i = 0; i < _vizBands.Length; i++)
                    if (_vizBands[i] > 0.008f || _vizPeaks[i] > 0.008f) { hasEnergy = true; break; }

                // Low-end bass energy for AmbientPulse style
                float bass = (_vizBands[0] * 1.15f + _vizBands[1] * 1.1f + _vizBands[2] + _vizBands[3] * 0.8f + _vizBands[4] * 0.6f) / 4.65f;
                _pulseEnergy = _pulseEnergy * 0.55f + Math.Clamp(bass, 0f, 1f) * 0.45f;

                if (hasEnergy || _vizHadEnergy)
                {
                    _vizHadEnergy = hasEnergy;
                    if (_bar.Settings.VisualizerStyle == VisualizerStyle.AmbientPulse)
                        Invalidate(_cover);
                    else
                        Invalidate(new Rectangle(_cover.X, _cover.Bottom - P(68), _cover.Width, P(68)));
                }
            }
        }
        else if (_vizHadEnergy)
        {
            _vizHadEnergy = false;
            _pulseEnergy = 0f;
            Invalidate(_cover);
        }

        // 2. Hover-only seamless marquee for overflowing Title & Artist (dt-based smooth speed & ease-back)
        EnsureTitleCaches();
        bool textDirty = false;
        int loopGap = P(36);

        if (_hoverTitleArea && _bar.Settings.EnableMarquee && _title.Width > 0)
        {
            if (_cachedTitleWidth > _title.Width + 2)
            {
                if (_titleMarqueePauseSec > 0f) _titleMarqueePauseSec -= dt;
                else
                {
                    _titleMarquee += 52f * S * dt;
                    float span = _cachedTitleWidth + loopGap;
                    if (_titleMarquee >= span)
                    {
                        _titleMarquee = 0;
                        _titleMarqueePauseSec = 0.60f;
                    }
                    textDirty = true;
                }
            }
            if (_cachedSubtitleWidth > _artist.Width + 2)
            {
                if (_artistMarqueePauseSec > 0f) _artistMarqueePauseSec -= dt;
                else
                {
                    _artistMarquee += 40f * S * dt;
                    float span = _cachedSubtitleWidth + loopGap;
                    if (_artistMarquee >= span)
                    {
                        _artistMarquee = 0;
                        _artistMarqueePauseSec = 0.60f;
                    }
                    textDirty = true;
                }
            }
        }
        else
        {
            float decay = MathF.Exp(-12f * dt);
            if (_titleMarquee > 0.25f)
            {
                _titleMarquee *= decay;
                if (_titleMarquee <= 0.35f) _titleMarquee = 0;
                textDirty = true;
            }
            if (_artistMarquee > 0.25f)
            {
                _artistMarquee *= decay;
                if (_artistMarquee <= 0.35f) _artistMarquee = 0;
                textDirty = true;
            }
        }
        if (textDirty) Invalidate(_titleArtistRect);

        // 3. Smooth slider hover/expansion & value interpolation (timeline + volume)
        bool progDirty = StepFloat(ref _progHoverAnim, (_hoverProg || _seeking) ? 1f : 0f, 16.5f, dt);
        if (Media.Duration > TimeSpan.Zero)
        {
            double targetProg = GetTargetProgFrac();
            double pDiff = targetProg - _displayProgFrac;
            if (Math.Abs(pDiff) > 0.0004)
            {
                _displayProgFrac += pDiff * ExpLerp(_seeking ? 32f : 15f, dt);
                progDirty = true;
            }
            else if (_displayProgFrac != targetProg)
            {
                _displayProgFrac = targetProg;
                progDirty = true;
            }
        }
        else if (_displayProgFrac != 0)
        {
            _displayProgFrac = 0;
            progDirty = true;
        }
        if (progDirty) Invalidate(_progSectionRect);

        bool volDirty = StepFloat(ref _volHoverAnim, (_hoverVol || _dragVol) ? 1f : 0f, 16.5f, dt);
        if (_volInit)
        {
            float vDiff = _volValue - _displayVolValue;
            if (Math.Abs(vDiff) > 0.002f)
            {
                _displayVolValue += vDiff * ExpLerp(_dragVol ? 32f : 16.5f, dt);
                volDirty = true;
            }
            else if (_displayVolValue != _volValue)
            {
                _displayVolValue = _volValue;
                volDirty = true;
            }
        }
        if (volDirty) Invalidate(_volSectionRect);

        // 4. Smooth button hover glows
        bool headerDirty = false, transportDirty = false, volBtnDirty = false;
        for (int i = 1; i < _btnAnim.Length; i++)
        {
            if (StepFloat(ref _btnAnim[i], _hoverBtn == i ? 1f : 0f, 18f, dt))
            {
                if (i == 7 || i == 8 || i == 9 || i == 10) headerDirty = true;
                else if (i == 4) volBtnDirty = true;
                else transportDirty = true;
            }
        }
        if (headerDirty) Invalidate(_headerRect);
        if (transportDirty) Invalidate(_transportRect);
        if (volBtnDirty) Invalidate(_volSectionRect);

        // 5. Cover art crossfade (200ms) + copy toast + lyrics overlay fade & auto-scroll
        bool coverDirty = false;
        if (_coverFade < 1f)
        {
            _coverFade = Math.Min(1f, _coverFade + dt / 0.21f);
            coverDirty = true;
            if (_coverFade >= 1f && _prevCoverBmp != null)
            {
                _prevCoverBmp.Dispose();
                _prevCoverBmp = null;
            }
        }

        float toastTarget = _toastUntilTick > Environment.TickCount64 ? 1f : 0f;
        if (StepFloat(ref _toastAnim, toastTarget, 16f, dt))
            coverDirty = true;

        if (StepFloat(ref _lyricsFadeAnim, _showLyrics ? 1f : 0f, 13.5f, dt))
            coverDirty = true;

        if (_showLyrics)
        {
            if (_lyricsLoading)
            {
                _lyricsPulseSec = (_lyricsPulseSec + dt) % 2.0f;
                int dots = (int)(_lyricsPulseSec / 0.30f) % 4;
                if (dots != _lyricsLastDots)
                {
                    _lyricsLastDots = dots;
                    coverDirty = true;
                }
            }
            else if (_lyricsLayout.Count > 0)
            {
                UpdateLyricsTargetScroll();
                float sDiff = _lyricsTargetScrollY - _lyricsScrollY;
                if (Math.Abs(sDiff) > 0.35f)
                {
                    _lyricsScrollY += sDiff * ExpLerp(10.5f, dt);
                    coverDirty = true;
                }
                else if (_lyricsScrollY != _lyricsTargetScrollY)
                {
                    _lyricsScrollY = _lyricsTargetScrollY;
                    coverDirty = true;
                }
            }
        }
        if (coverDirty) Invalidate(_cover);

        if (!NeedsFxTimer())
            _fxTimer.Stop();
    }

    // ---------- Layout ----------
    void EnsureLayout()
    {
        if (_layoutDirty)
        {
            DoLayout();
            _layoutDirty = false;
        }
    }

    void DoLayout()
    {
        if (IsCompact) DoCompactLayout();
        else DoFullLayout();
    }

    string GetSourceChipLabel()
    {
        var sessions = Media.GetSessions();
        string app = Media.HasSession ? Media.FriendlyAppName : "MicroBeat";
        string prefix = Media.HasSession ? (Media.Playing ? "▶ " : "⏸ ") : "";
        string suffix = sessions.Count > 1 ? $" ({sessions.Count}) ▾" : "";
        return prefix + app + suffix;
    }

    void DoFullLayout()
    {
        int pad = P(20), w = Width;

        // Top header row: unified Source chip (left) + utility cluster [Lyrics | Compact | Pin | Settings] (right)
        int headerY = P(12);
        int headerH = P(28);
        int btnSz = P(28);
        int btnGap = P(5);
        _headerRect = new Rectangle(0, headerY - P(2), w, headerH + P(4));

        _settingsBtn = new Rectangle(w - pad - btnSz, headerY, btnSz, btnSz);
        _pinBtn = new Rectangle(_settingsBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _compactBtn = new Rectangle(_pinBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _lyricsBtn = new Rectangle(_compactBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _actionsRect = _headerRect;

        int maxChipW = Math.Max(P(64), _lyricsBtn.Left - pad - P(8));
        int chipTextW = ThemeAndGraphics.MeasureTextWidth(GetSourceChipLabel(), _fTiny, _backdropActive) + P(30);
        int chipW = Math.Clamp(chipTextW, P(72), maxChipW);
        _sourceChipRect = new Rectangle(pad, headerY, chipW, headerH);

        // Album art stage + ambient glow footprint + in-place lyrics viewport & timing offset controls
        int coverY = headerY + headerH + P(10);
        int coverSize = w - 2 * pad;
        _cover = new Rectangle(pad, coverY, coverSize, coverSize);
        _coverShadowRect = Rectangle.Inflate(_cover, P(16), P(18));
        _coverGlowBounds = Rectangle.Inflate(_cover, P(48), P(44));
        _lyricsHeaderRect = new Rectangle(_cover.X + P(12), _cover.Y + P(8), _cover.Width - P(24), P(26));
        _lyricsCloseRect = new Rectangle(_cover.Right - P(34), _cover.Y + P(9), P(24), P(24));
        int ctrlY = _cover.Y + P(11);
        int ctrlH = P(20);
        _lyricsPlusRect = new Rectangle(_lyricsCloseRect.Left - P(6) - P(20), ctrlY, P(20), ctrlH);
        _lyricsOffsetRect = new Rectangle(_lyricsPlusRect.Left - P(2) - P(42), ctrlY, P(42), ctrlH);
        _lyricsMinusRect = new Rectangle(_lyricsOffsetRect.Left - P(2) - P(20), ctrlY, P(20), ctrlH);
        _lyricsViewport = new Rectangle(_cover.X + P(10), _cover.Y + P(36), _cover.Width - P(20), _cover.Height - P(46));

        // Full-width Title & Artist (no side button stealing horizontal space!)
        int infoY = _cover.Bottom + P(13);
        int textW = w - 2 * pad;
        _title = new Rectangle(pad, infoY, textW, P(28));
        _artist = new Rectangle(pad, infoY + P(28), textW, P(21));
        _titleArtistRect = Rectangle.Union(_title, _artist);

        // Interactive seekbar + hover/scrub time preview tooltip zone + timestamps
        int progY = _artist.Bottom + P(14);
        _progBase = new Rectangle(pad, progY, w - 2 * pad, P(6));
        _progHit = new Rectangle(pad - P(6), progY - P(10), w - 2 * pad + P(12), P(26));
        _times = new Rectangle(pad, progY + P(10), w - 2 * pad, P(17));
        _progSectionRect = new Rectangle(0, progY - P(36), w, _times.Bottom - (progY - P(36)) + P(6));

        // Transport row: Shuffle | Prev | Play | Next | Repeat
        int cy = _times.Bottom + P(32);
        int ps = P(52), bs = P(40), ss = P(32);
        _play = new Rectangle(w / 2 - ps / 2, cy - ps / 2, ps, ps);
        _prev = new Rectangle(_play.Left - P(14) - bs, cy - bs / 2, bs, bs);
        _next = new Rectangle(_play.Right + P(14), cy - bs / 2, bs, bs);
        _shuffle = new Rectangle(_prev.Left - P(10) - ss, cy - ss / 2, ss, ss);
        _repeat = new Rectangle(_next.Right + P(10), cy - ss / 2, ss, ss);
        _transportRect = new Rectangle(0, _play.Top - P(14), w, _play.Height + P(28));

        // Volume row + sleek centered audio output device pill
        int volY = _play.Bottom + P(10);
        int vh = P(26);
        _volIcon = new Rectangle(pad, volY, vh, vh);
        _volText = new Rectangle(w - pad - P(38), volY, P(38), vh);
        int sx = _volIcon.Right + P(8);
        _volSliderBase = new Rectangle(sx, volY + (vh - P(6)) / 2, Math.Max(20, _volText.Left - P(8) - sx), P(6));
        _volHit = Rectangle.Inflate(_volSliderBase, P(6), P(10));
        int chipPillW = Math.Min(w - 2 * pad, P(240));
        _volTarget = new Rectangle((w - chipPillW) / 2, volY + vh + P(4), chipPillW, P(22));
        _volSectionRect = new Rectangle(0, volY - P(6), w, (_volTarget.Bottom - (volY - P(6))) + P(6));

        if (_lyricsResult is { Found: true })
            RebuildLyricsLayout();
    }

    void DoCompactLayout()
    {
        int pad = P(14), w = Width;

        // Compact header: Source chip (left) + [Expand | Pin | Settings] (right)
        int headerY = P(9);
        int headerH = P(24);
        int btnSz = P(24);
        int btnGap = P(4);
        _headerRect = new Rectangle(0, headerY - P(2), w, headerH + P(4));

        _settingsBtn = new Rectangle(w - pad - btnSz, headerY, btnSz, btnSz);
        _pinBtn = new Rectangle(_settingsBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _compactBtn = new Rectangle(_pinBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _lyricsBtn = Rectangle.Empty;
        _actionsRect = _headerRect;

        int maxChipW = Math.Max(P(64), _compactBtn.Left - pad - P(8));
        int chipTextW = ThemeAndGraphics.MeasureTextWidth(GetSourceChipLabel(), _fTiny, _backdropActive) + P(18);
        int chipW = Math.Clamp(chipTextW, P(64), maxChipW);
        _sourceChipRect = new Rectangle(pad, headerY, chipW, headerH);

        // Horizontal stage: square cover left + track info, seekbar, transport & volume right
        int coverY = headerY + headerH + P(8);
        int coverSize = Height - coverY - P(14);
        _cover = new Rectangle(pad, coverY, coverSize, coverSize);
        _coverShadowRect = Rectangle.Inflate(_cover, P(10), P(10));
        _coverGlowBounds = Rectangle.Inflate(_cover, P(28), P(24));
        _lyricsHeaderRect = Rectangle.Empty;
        _lyricsCloseRect = Rectangle.Empty;
        _lyricsMinusRect = Rectangle.Empty;
        _lyricsOffsetRect = Rectangle.Empty;
        _lyricsPlusRect = Rectangle.Empty;
        _lyricsViewport = Rectangle.Empty;

        int rx = _cover.Right + P(14);
        int rw = Math.Max(P(120), w - rx - pad);

        _title = new Rectangle(rx, coverY - P(1), rw, P(24));
        _artist = new Rectangle(rx, _title.Bottom, rw, P(19));
        _titleArtistRect = Rectangle.Union(_title, _artist);

        int progY = _artist.Bottom + P(11);
        _progBase = new Rectangle(rx, progY, rw, P(5));
        _progHit = new Rectangle(rx - P(4), progY - P(8), rw + P(8), P(21));
        _times = new Rectangle(rx, progY + P(7), rw, P(15));
        _progSectionRect = new Rectangle(rx - P(6), progY - P(32), rw + P(12), _times.Bottom - (progY - P(32)) + P(4));

        // Bottom compact row: [Prev | Play | Next]  +  [VolIcon | VolSlider | OutputDeviceBtn]
        int rowCy = _cover.Bottom - P(17);
        int ps = P(34), bs = P(28);
        _prev = new Rectangle(rx, rowCy - bs / 2, bs, bs);
        _play = new Rectangle(_prev.Right + P(4), rowCy - ps / 2, ps, ps);
        _next = new Rectangle(_play.Right + P(4), rowCy - bs / 2, bs, bs);
        _shuffle = Rectangle.Empty;
        _repeat = Rectangle.Empty;
        _transportRect = Rectangle.Inflate(Rectangle.Union(_prev, Rectangle.Union(_play, _next)), P(8), P(8));

        int devSz = P(24);
        _volTarget = new Rectangle(w - pad - devSz, rowCy - devSz / 2, devSz, devSz);
        int viSz = P(24);
        _volIcon = new Rectangle(_next.Right + P(10), rowCy - viSz / 2, viSz, viSz);
        int vsx = _volIcon.Right + P(4);
        int vsw = Math.Max(P(28), _volTarget.Left - P(6) - vsx);
        _volSliderBase = new Rectangle(vsx, rowCy - P(3), vsw, P(5));
        _volHit = Rectangle.Inflate(_volSliderBase, P(4), P(9));
        _volText = Rectangle.Empty;
        _volSectionRect = new Rectangle(_volIcon.Left - P(4), rowCy - P(16), w - pad - (_volIcon.Left - P(4)) + P(4), P(32));
    }

    // ---------- Cached Background & Rounded Cover Layers ----------
    void InvalidateBgCache()
    {
        _bgCacheW = 0;
    }

    void EnsureBackgroundCache(Color accent, Color accent2, bool light)
    {
        int acc1 = accent.ToArgb();
        int acc2 = accent2.ToArgb();
        bool blurOn = _bar.Settings.BlurredCoverBackdrop;
        bool glass = IsCrystalGlass;
        var coverThumb = blurOn ? (Media.CoverSmall ?? Media.Cover) : null;
        if (_bgCacheBmp != null
            && _bgCacheW == Width && _bgCacheH == Height
            && _bgCacheAccent == acc1 && _bgCacheAccent2 == acc2
            && _bgCacheLight == light && _bgCacheBackdrop == _backdropActive
            && _bgCacheBlurEnabled == blurOn && _bgCacheCompact == IsCompact && _bgCacheGlass == glass
            && ReferenceEquals(_bgCacheCoverSrc, coverThumb)
            && _bgCacheCover == _cover)
            return;

        if (Width <= 0 || Height <= 0) return;

        if (_bgCacheBmp == null || _bgCacheBmp.Width != Width || _bgCacheBmp.Height != Height)
        {
            _bgCacheBmp?.Dispose();
            _bgCacheBmp = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        }

        _bgCacheW = Width;
        _bgCacheH = Height;
        _bgCacheAccent = acc1;
        _bgCacheAccent2 = acc2;
        _bgCacheLight = light;
        _bgCacheBackdrop = _backdropActive;
        _bgCacheBlurEnabled = blurOn;
        _bgCacheCompact = IsCompact;
        _bgCacheGlass = glass;
        _bgCacheCoverSrc = coverThumb;
        _bgCacheCover = _cover;

        using var bg = Graphics.FromImage(_bgCacheBmp);
        bg.Clear(Color.Transparent);
        bg.SmoothingMode = SmoothingMode.AntiAlias;
        bg.PixelOffsetMode = PixelOffsetMode.HighQuality;

        // 0. Soft heavily blurred album artwork backdrop melting seamlessly into glass
        if (coverThumb != null)
        {
            var blurRect = new Rectangle(0, 0, Width, IsCompact ? Height : P(390));
            ThemeAndGraphics.DrawBlurredCoverBackdrop(bg, coverThumb, blurRect, light, _backdropActive);
        }

        // 1. Subtle ambient top glass tint + specular highlight sheen (or full crystal diagonal reflection in Glass mode)
        var topWash = new Rectangle(0, 0, Width, IsCompact ? Height : P(340));
        int washAlpha = glass
            ? (light ? 22 : 30)
            : (_backdropActive ? (light ? 26 : 38) : (light ? 46 : 62));
        using (var lg = new LinearGradientBrush(topWash, Color.FromArgb(washAlpha, accent), Color.FromArgb(0, accent), 90f))
            bg.FillRectangle(lg, topWash);

        if (glass)
        {
            ThemeAndGraphics.DrawCrystalGlassOverlay(bg, new Rectangle(0, 0, Width, Height), light);
        }
        else
        {
            var sheen = new Rectangle(0, 0, Width, P(52));
            int sheenAlpha = light ? 70 : (_backdropActive ? 22 : 16);
            using (var lg = new LinearGradientBrush(sheen, Color.FromArgb(sheenAlpha, Color.White), Color.FromArgb(0, Color.White), 90f))
                bg.FillRectangle(lg, sheen);
        }

        // 2. Dual-color radial ambient glow behind album artwork
        int g1 = _backdropActive ? (light ? 48 : 84) : (light ? 64 : 104);
        int g2 = _backdropActive ? (light ? 38 : 68) : (light ? 52 : 86);
        if (IsCompact)
        {
            var glow1 = new Rectangle(_cover.X - P(22), _cover.Y - P(16), _cover.Width + P(36), _cover.Height + P(28));
            ThemeAndGraphics.DrawRadialGlow(bg, glow1, accent, g1);
        }
        else
        {
            var glow1 = new Rectangle(_cover.X - P(34), _cover.Y - P(26), _cover.Width + P(20), _cover.Height + P(10));
            var glow2 = new Rectangle(_cover.X + P(14), _cover.Y + P(16), _cover.Width + P(24), _cover.Height + P(24));
            ThemeAndGraphics.DrawRadialGlow(bg, glow1, accent, g1);
            ThemeAndGraphics.DrawRadialGlow(bg, glow2, accent2, g2);
        }

        // 3. Soft multi-layer shadow behind cover stage
        ThemeAndGraphics.DrawSoftShadow(bg, _cover, IsCompact ? P(12) : P(16), layers: IsCompact ? 3 : 4, offsetY: P(4), light);
    }

    Bitmap? GetCachedRoundedCover(Bitmap? src, int w, int h, int rad)
    {
        if (src == null || w <= 0 || h <= 0)
        {
            if (_roundedCoverSrc != null)
            {
                _roundedCoverSrc = null;
                _roundedCoverBmp?.Dispose();
                _roundedCoverBmp = null;
            }
            _prevCoverBmp?.Dispose();
            _prevCoverBmp = null;
            _coverFade = 1f;
            return null;
        }

        if (_roundedCoverBmp != null
            && ReferenceEquals(_roundedCoverSrc, src)
            && _roundedCoverW == w && _roundedCoverH == h && _roundedCoverRad == rad)
            return _roundedCoverBmp;

        // Smooth 200ms crossfade when switching to a different track cover of the same size
        if (_roundedCoverBmp != null && _roundedCoverSrc != null && !ReferenceEquals(_roundedCoverSrc, src)
            && _roundedCoverBmp.Width == w && _roundedCoverBmp.Height == h && Visible)
        {
            _prevCoverBmp?.Dispose();
            _prevCoverBmp = _roundedCoverBmp;
            _roundedCoverBmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            _coverFade = 0f;
            EnsureFxTimer();
        }
        else if (_roundedCoverBmp == null || _roundedCoverBmp.Width != w || _roundedCoverBmp.Height != h)
        {
            _roundedCoverBmp?.Dispose();
            _roundedCoverBmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            _prevCoverBmp?.Dispose();
            _prevCoverBmp = null;
            _coverFade = 1f;
        }

        _roundedCoverSrc = src;
        _roundedCoverW = w;
        _roundedCoverH = h;
        _roundedCoverRad = rad;

        using var cg = Graphics.FromImage(_roundedCoverBmp);
        cg.Clear(Color.Transparent);
        cg.SmoothingMode = SmoothingMode.AntiAlias;
        cg.PixelOffsetMode = PixelOffsetMode.HighQuality;
        cg.InterpolationMode = InterpolationMode.HighQualityBilinear;
        ThemeAndGraphics.FillBitmapRounded(cg, src, new Rectangle(0, 0, w, h), rad);
        return _roundedCoverBmp;
    }

    // ---------- Painting ----------
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        EnsureLayout();

        var clip = e.ClipRectangle;
        Color accent = _bar.Accent, accent2 = _bar.Accent2, fg = _bar.Fg, fg2 = _bar.Fg2;
        bool light = _bar.Light;

        // 1-2. Blit cached ambient wash + specular sheen + dual radial glows + cover shadow (pixel-exact, zero blur)
        EnsureBackgroundCache(accent, accent2, light);
        if (_bgCacheBmp != null)
            ThemeAndGraphics.BlitRegionPixelExact(g, _bgCacheBmp, clip);

        // 3. Header: Session pills + Open App button
        if (clip.IntersectsWith(_headerRect))
            DrawHeader(g, accent, fg, fg2, light);

        // 4. Album art + inner glass sheen + optional visualizer + in-place synced lyrics
        if (clip.IntersectsWith(_cover))
            DrawCoverStage(g, accent, accent2, fg, light);

        // 5. Full-width Title & Artist (edge-fade + hover marquee)
        if (clip.IntersectsWith(_titleArtistRect))
            DrawTitleAndArtist(g, fg, fg2, light);

        // 6. Responsive Seekbar + floating exact time tooltip + timestamps
        if (clip.IntersectsWith(_progSectionRect))
            DrawSeekBar(g, accent, accent2, fg, fg2, light);

        // 7. Transport controls with smooth hover glows & Play bloom
        if (clip.IntersectsWith(_transportRect))
            DrawTransport(g, accent, accent2, fg, fg2, light);

        // 8. Responsive Volume slider + source label
        if (clip.IntersectsWith(_volSectionRect))
            DrawVolume(g, accent, accent2, fg, fg2, light);

        // 9. Crisp 1px translucent gradient glassmorphism border (double-beveled catchlight in Crystal Glass mode)
        ThemeAndGraphics.DrawGlassBorder(g, new Rectangle(0, 0, Width, Height), P(8), accent, light, IsCrystalGlass);
    }

    void DrawHeader(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        bool glass = IsCrystalGlass;

        // Left: unified Source switcher chip with live status dot & frosted glass surface
        using (var path = ThemeAndGraphics.RoundRect(_sourceChipRect, _sourceChipRect.Height / 2))
        {
            bool active = Media.HasSession;
            Color baseFill = light
                ? Color.FromArgb(_hoverSourceChip ? 210 : (glass ? 165 : (active ? 175 : 140)), 255, 255, 255)
                : Color.FromArgb(_hoverSourceChip ? 178 : (glass ? 132 : (active ? 148 : 108)), 16, 17, 22);
            using (var baseBr = new SolidBrush(baseFill)) g.FillPath(baseBr, path);

            if (active)
            {
                using var tintBr = new SolidBrush(Color.FromArgb(light ? (_hoverSourceChip ? 58 : 38) : (_hoverSourceChip ? 88 : 56), accent));
                g.FillPath(tintBr, path);
                using var pen = new Pen(Color.FromArgb(light ? 145 : 175, accent), 1f);
                g.DrawPath(pen, path);
            }
            else
            {
                using var pen = new Pen(Color.FromArgb(light ? 48 : 62, fg), 1f);
                g.DrawPath(pen, path);
            }

            // Live status indicator dot on left of chip
            int dotSz = P(6);
            int dotX = _sourceChipRect.X + P(9);
            int dotY = _sourceChipRect.Y + (_sourceChipRect.Height - dotSz) / 2;
            Color dotCol = !active ? Color.FromArgb(120, fg2)
                : Media.Playing ? ThemeAndGraphics.Mix(accent, Color.LimeGreen, 0.35)
                : Color.FromArgb(180, fg2);
            if (active && Media.Playing)
            {
                int haloSz = dotSz + P(4);
                using var hbr = new SolidBrush(Color.FromArgb(85, dotCol));
                g.FillEllipse(hbr, dotX - P(2), dotY - P(2), haloSz, haloSz);
            }
            using (var dbr = new SolidBrush(dotCol))
                g.FillEllipse(dbr, dotX, dotY, dotSz, dotSz);

            var sessions = Media.GetSessions();
            bool multi = sessions.Count > 1;
            string appLabel = active ? Media.FriendlyAppName : "MicroBeat";
            int textLeft = dotX + dotSz + P(6);
            int textRight = multi ? _sourceChipRect.Right - P(18) : _sourceChipRect.Right - P(8);
            var lblRect = new Rectangle(textLeft, _sourceChipRect.Y, Math.Max(12, textRight - textLeft), _sourceChipRect.Height);
            ThemeAndGraphics.DrawText(g, appLabel, _fTiny, lblRect, active ? fg : fg2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
                _backdropActive, light, dropShadow: true);

            if (multi)
            {
                var chevR = new Rectangle(_sourceChipRect.Right - P(17), _sourceChipRect.Y + P(1), P(13), _sourceChipRect.Height);
                ThemeAndGraphics.DrawText(g, "\uE70D", _fIconTiny, chevR, active ? fg : fg2, cf, _backdropActive, light);
            }
        }

        // Right: tactile frosted glass squircle utility buttons [Lyrics | Compact/Expand | Pin | Settings]
        void DrawHeaderBtn(Rectangle r, int id, string glyph, bool isActive, bool enabled = true)
        {
            if (r.IsEmpty) return;
            float a = enabled ? _btnAnim[id] : 0f;
            float press = (_pressedBtn == id && enabled) ? -P(1.4f) : 0f;
            var rf = new Rectangle(
                (int)Math.Round(r.X - press * 0.5f),
                (int)Math.Round(r.Y - press * 0.5f),
                (int)Math.Round(r.Width + press),
                (int)Math.Round(r.Height + press));
            int rad = P(8);

            // Soft active ambient bloom behind active buttons
            if (isActive && enabled)
                ThemeAndGraphics.DrawRadialGlow(g, Rectangle.Inflate(rf, P(5), P(5)), accent, light ? 45 : 70);

            using var path = ThemeAndGraphics.RoundRect(rf, rad);

            // Tactile frosted surface fill (subtle top-down glass gradient)
            Color topFill, botFill;
            if (isActive && enabled)
            {
                int aTop = (int)Math.Round((light ? 56 : 82) + 34 * a);
                int aBot = (int)Math.Round((light ? 34 : 46) + 22 * a);
                topFill = Color.FromArgb(aTop, accent);
                botFill = Color.FromArgb(aBot, accent);
            }
            else
            {
                int baseA = glass ? (light ? 44 : 36) : (light ? 22 : 24);
                int hovA = (int)Math.Round((light ? 42 : 44) * a);
                topFill = Color.FromArgb(Math.Clamp(baseA + hovA + 10, 0, 220), light ? Color.White : Color.White);
                botFill = Color.FromArgb(Math.Clamp(baseA + hovA - 4, 0, 220), light ? Color.White : Color.FromArgb(200, 205, 220));
            }
            using (var grad = new LinearGradientBrush(rf, topFill, botFill, 90f))
                g.FillPath(grad, path);

            // Crisp specular 1px border (brighter at top-left, accent when active)
            Color borderTop = isActive && enabled
                ? Color.FromArgb(light ? 175 : 210, ThemeAndGraphics.Mix(accent, Color.White, 0.25))
                : Color.FromArgb((int)Math.Round((light ? 65 : 58) + 65 * a), Color.White);
            Color borderBot = isActive && enabled
                ? Color.FromArgb(light ? 90 : 120, accent)
                : Color.FromArgb((int)Math.Round((light ? 28 : 22) + 25 * a), fg);
            using (var bGrad = new LinearGradientBrush(rf, borderTop, borderBot, 135f))
            using (var pen = new Pen(bGrad, 1f))
                g.DrawPath(pen, path);

            // Proper Segoe Fluent Icons vector glyph (crisp & centered!)
            Color ic = !enabled ? Color.FromArgb(80, fg2)
                : isActive ? (light ? accent : ThemeAndGraphics.Mix(accent, Color.White, 0.45))
                : a > 0.35f ? fg : Color.FromArgb(228, fg);
            ThemeAndGraphics.DrawText(g, glyph, _fIconSmall, rf, ic, cf, _backdropActive, light);

            // Tiny luminous active dot indicator at bottom edge of active button
            if (isActive && enabled)
            {
                int dot = Math.Max(3, P(3));
                using var dbr = new SolidBrush(light ? accent : ThemeAndGraphics.Mix(accent, Color.White, 0.35));
                g.FillEllipse(dbr, rf.X + (rf.Width - dot) / 2, rf.Bottom - dot - P(1.5f), dot, dot);
            }
        }

        if (!IsCompact && !_lyricsBtn.IsEmpty)
            DrawHeaderBtn(_lyricsBtn, 8, "\uE720", _showLyrics && Media.HasSession, enabled: Media.HasSession);
        DrawHeaderBtn(_compactBtn, 10, IsCompact ? "\uE740" : "\uE73F", IsCompact);
        DrawHeaderBtn(_pinBtn, 9, _pinned ? "\uE77A" : "\uE718", _pinned);
        DrawHeaderBtn(_settingsBtn, 7, "\uE713", false);
    }

    void DrawCoverStage(Graphics g, Color accent, Color accent2, Color fg, bool light)
    {
        int rad = IsCompact ? P(12) : P(16);
        var cachedCover = GetCachedRoundedCover(Media.Cover, _cover.Width, _cover.Height, rad);
        if (cachedCover != null)
        {
            if (_prevCoverBmp != null && _coverFade < 0.995f)
            {
                ThemeAndGraphics.BlitPixelExact(g, _prevCoverBmp, _cover.X, _cover.Y);
                using var ia = new ImageAttributes();
                var cm = new ColorMatrix { Matrix33 = Math.Clamp(_coverFade, 0f, 1f) };
                ia.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                var prevOff = g.PixelOffsetMode;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.DrawImage(cachedCover, _cover, 0, 0, cachedCover.Width, cachedCover.Height, GraphicsUnit.Pixel, ia);
                g.PixelOffsetMode = prevOff;
            }
            else
            {
                ThemeAndGraphics.BlitPixelExact(g, cachedCover, _cover.X, _cover.Y);
            }
        }
        else
        {
            using var path = ThemeAndGraphics.RoundRect(_cover, rad);
            using var bg = new LinearGradientBrush(_cover, Color.FromArgb(72, accent), Color.FromArgb(42, accent2), 135f);
            g.FillPath(bg, path);
            ThemeAndGraphics.DrawText(g, "\uE8D6", IsCompact ? _fIconBig : _fIconHuge, _cover, accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);
        }

        if (_bar.Settings.ShowVisualizer && _lyricsFadeAnim < 0.98f)
            DrawVisualizerOverlay(g, _cover, rad, accent, accent2, 1f - _lyricsFadeAnim);

        if (!IsCompact && _lyricsFadeAnim > 0.01f)
            DrawLyricsOverlay(g, rad, accent, light);

        // Animated "Copied" toast pill at bottom of cover stage
        if (_toastAnim > 0.02f && !string.IsNullOrEmpty(_toastText))
            DrawToastPill(g, accent, light);

        // Subtle 1px inner specular highlight rim around cover artwork
        var rimRect = new Rectangle(_cover.X, _cover.Y, _cover.Width - 1, _cover.Height - 1);
        using var rimPath = ThemeAndGraphics.RoundRect(rimRect, rad);
        using var rimBrush = new LinearGradientBrush(_cover,
            Color.FromArgb(light ? 120 : 72, Color.White),
            Color.FromArgb(light ? 30 : 18, Color.White), 135f);
        using var rimPen = new Pen(rimBrush, 1f);
        g.DrawPath(rimPen, rimPath);
    }

    void DrawToastPill(Graphics g, Color accent, bool light)
    {
        float a = Math.Clamp(_toastAnim, 0f, 1f);
        int tw = ThemeAndGraphics.MeasureTextWidth(_toastText, _fTiny, alphaSafe: true) + P(24);
        int th = P(26);
        int slide = (int)Math.Round((1f - a) * P(8));
        var pill = new Rectangle(_cover.X + (_cover.Width - tw) / 2, _cover.Bottom - th - P(12) + slide, tw, th);

        using var path = ThemeAndGraphics.RoundRect(pill, th / 2);
        using (var bg = new SolidBrush(Color.FromArgb((int)(228 * a), 18, 19, 24)))
            g.FillPath(bg, path);
        using (var pen = new Pen(Color.FromArgb((int)(155 * a), accent), 1.1f))
            g.DrawPath(pen, path);

        ThemeAndGraphics.DrawText(g, "✓  " + _toastText, _fTiny, pill,
            Color.FromArgb((int)(255 * a), Color.White),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
            alphaSafe: true, isLight: false);
    }

    void DrawVisualizerOverlay(Graphics g, Rectangle cover, int radius, Color accent, Color accent2, float opacity)
    {
        bool any = false;
        for (int i = 0; i < _vizBands.Length; i++)
            if (_vizBands[i] > 0.01f || _vizPeaks[i] > 0.01f) { any = true; break; }
        if (!any || opacity <= 0.02f) return;

        var saved = g.Save();
        using var clipPath = ThemeAndGraphics.RoundRect(cover, radius);
        g.SetClip(clipPath);

        var style = _bar.Settings.VisualizerStyle;
        if (style == VisualizerStyle.AmbientPulse)
        {
            float p = Math.Clamp(_pulseEnergy, 0f, 1f);
            if (p > 0.02f)
            {
                // Soft breathing inner edge glow pulsing with low-end bass
                int rimThickness = Math.Max(2, P(2 + 4 * p));
                int glowA = Math.Clamp((int)Math.Round((45 + 150 * p) * opacity), 0, 220);
                using var grad = new LinearGradientBrush(cover, Color.FromArgb(glowA, accent), Color.FromArgb(glowA, accent2), 135f);
                using var glowPen = new Pen(grad, rimThickness * 2f);
                g.DrawPath(glowPen, clipPath);

                int bottomH = P(32 + 34 * p);
                var bottomRect = new Rectangle(cover.X, cover.Bottom - bottomH, cover.Width, bottomH);
                using var bGrad = new LinearGradientBrush(bottomRect, Color.FromArgb(0, accent), Color.FromArgb((int)(105 * p * opacity), accent), 90f);
                g.FillRectangle(bGrad, bottomRect);
            }
            g.Restore(saved);
            return;
        }

        int overlayH = P(64);
        var scrim = new Rectangle(cover.X, cover.Bottom - overlayH, cover.Width, overlayH);
        using (var lg = new LinearGradientBrush(scrim, Color.FromArgb(0, 0, 0, 0), Color.FromArgb((int)(155 * opacity), 0, 0, 0), 90f))
            g.FillRectangle(lg, scrim);

        int count = _vizBands.Length;
        int padX = P(12);
        int availW = cover.Width - 2 * padX;
        int gap = Math.Max(2, P(3));
        int barW = Math.Max(3, (availW - gap * (count - 1)) / count);
        int totalW = barW * count + gap * (count - 1);
        int startX = cover.X + (cover.Width - totalW) / 2;

        if (style == VisualizerStyle.MirrorWave)
        {
            int centerY = cover.Bottom - P(28);
            int maxHalfH = P(22);

            using (var linePen = new Pen(Color.FromArgb((int)(75 * opacity), Color.White), 1f))
                g.DrawLine(linePen, startX, centerY, startX + totalW, centerY);

            Color topCol = ThemeAndGraphics.Mix(accent, Color.White, 0.35);
            Color botCol = ThemeAndGraphics.Mix(accent2, Color.White, 0.15);
            using var topBr = new SolidBrush(Color.FromArgb((int)(225 * opacity), topCol));
            using var botBr = new SolidBrush(Color.FromArgb((int)(140 * opacity), botCol));

            for (int i = 0; i < count; i++)
            {
                // Symmetric ordering from center outward
                int bandIdx = Math.Abs(i - (count / 2));
                bandIdx = Math.Clamp(bandIdx * 2, 0, count - 1);
                float val = (_vizBands[bandIdx] + _vizBands[Math.Min(count - 1, bandIdx + 1)]) * 0.5f;
                int x = startX + i * (barW + gap);
                int hh = Math.Max(P(2), (int)(maxHalfH * val));

                _vizPath.Reset();
                ThemeAndGraphics.AddRoundRect(_vizPath, new Rectangle(x, centerY - hh, barW, hh), barW / 2);
                g.FillPath(topBr, _vizPath);

                int bh = Math.Max(P(2), (int)(hh * 0.72f));
                _vizPath.Reset();
                ThemeAndGraphics.AddRoundRect(_vizPath, new Rectangle(x, centerY + 1, barW, bh), barW / 2);
                g.FillPath(botBr, _vizPath);
            }

            g.Restore(saved);
            return;
        }

        // Classic Bars + peak caps
        int baseY = cover.Bottom - P(8);
        int maxH = P(38);
        int capH = Math.Max(2, P(2));

        Color brightAccent = ThemeAndGraphics.Mix(accent, Color.White, 0.35);
        using var br = new SolidBrush(Color.FromArgb((int)(215 * opacity), brightAccent));
        using var peakBr = new SolidBrush(Color.FromArgb((int)(230 * opacity), Color.White));
        for (int i = 0; i < count; i++)
        {
            int x = startX + i * (barW + gap);
            int h = Math.Max(P(3), (int)(maxH * _vizBands[i]));
            var brRect = new Rectangle(x, baseY - h, barW, h);
            _vizPath.Reset();
            ThemeAndGraphics.AddRoundRect(_vizPath, brRect, barW / 2);
            g.FillPath(br, _vizPath);

            if (_vizPeaks[i] > 0.04f)
            {
                int peakY = baseY - Math.Max(h + P(3), (int)(maxH * _vizPeaks[i]) + P(2));
                g.FillRectangle(peakBr, x, peakY - capH, barW, capH);
            }
        }

        g.Restore(saved);
    }

    void DrawLyricsOverlay(Graphics g, int radius, Color accent, bool light)
    {
        float alpha = Math.Clamp(_lyricsFadeAnim, 0f, 1f);
        var saved = g.Save();
        using var clipPath = ThemeAndGraphics.RoundRect(_cover, radius);
        g.SetClip(clipPath);

        // Rich dark frosted scrim over cover art so lyrics stay ultra-readable over any album cover
        using (var scrim = new LinearGradientBrush(
            _cover,
            Color.FromArgb((int)(216 * alpha), 12, 13, 18),
            Color.FromArgb((int)(228 * alpha), 10, 10, 15),
            90f))
        {
            g.FillRectangle(scrim, _cover);
        }

        // Soft accent glow at top of lyrics pane
        var topAccent = new Rectangle(_cover.X, _cover.Y, _cover.Width, P(90));
        using (var ag = new LinearGradientBrush(topAccent, Color.FromArgb((int)(65 * alpha), accent), Color.FromArgb(0, accent), 90f))
            g.FillRectangle(ag, topAccent);

        // Header label + optional Synced dot + timing offset (-0.5s / 0.0s / +0.5s) + Close X
        Color hdrCol = Color.FromArgb((int)(215 * alpha), 240, 240, 246);
        bool hasSynced = _lyricsResult is { Found: true, IsSynced: true };
        string hdrText = hasSynced
            ? $"●  {Strings.LyricsTitle}"
            : Strings.LyricsTitle;
        var hdrLabelRect = hasSynced
            ? new Rectangle(_lyricsHeaderRect.X, _lyricsHeaderRect.Y, Math.Max(20, _lyricsMinusRect.Left - _lyricsHeaderRect.X - P(6)), _lyricsHeaderRect.Height)
            : _lyricsHeaderRect;
        ThemeAndGraphics.DrawText(g, hdrText, _fTiny, hdrLabelRect, hdrCol,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
            alphaSafe: true, isLight: false, dropShadow: false);

        if (hasSynced)
        {
            int offMs = LyricsService.GetOffsetMs(_lyricsTrackKey);
            string offTxt = offMs == 0 ? "0.0s" : (offMs > 0 ? $"+{offMs / 1000.0:0.0}s" : $"{offMs / 1000.0:0.0}s");
            var cfCenter = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

            // Unified frosted glass mini-capsule around [- | 0.0s | +]
            var capsule = Rectangle.Union(_lyricsMinusRect, _lyricsPlusRect);
            using (var capPath = ThemeAndGraphics.RoundRect(capsule, capsule.Height / 2))
            {
                using var capBg = new SolidBrush(Color.FromArgb((int)(28 * alpha), Color.White));
                g.FillPath(capBg, capPath);
                Color capBorder = offMs != 0
                    ? Color.FromArgb((int)(140 * alpha), accent)
                    : Color.FromArgb((int)(52 * alpha), Color.White);
                using var capPen = new Pen(capBorder, 1f);
                g.DrawPath(capPen, capPath);
            }

            void DrawOffsetPart(Rectangle r, string label, int ctrlId, bool accented)
            {
                bool hov = _hoverLyricsCtrl == ctrlId;
                if (hov || accented)
                {
                    using var bp = ThemeAndGraphics.RoundRect(Rectangle.Inflate(r, -1, -1), P(7));
                    using var bbr = new SolidBrush(Color.FromArgb((int)((hov ? 64 : 42) * alpha), accented ? accent : Color.White));
                    g.FillPath(bbr, bp);
                }
                Color tc = accented ? ThemeAndGraphics.Mix(accent, Color.White, 0.55) : Color.FromArgb((int)((hov ? 255 : 210) * alpha), Color.White);
                ThemeAndGraphics.DrawText(g, label, _fTiny, r, tc, cfCenter, alphaSafe: true, isLight: false);
            }

            DrawOffsetPart(_lyricsMinusRect, "−", 1, false);
            DrawOffsetPart(_lyricsOffsetRect, offTxt, 2, offMs != 0);
            DrawOffsetPart(_lyricsPlusRect, "+", 3, false);

            using var sepPen = new Pen(Color.FromArgb((int)(34 * alpha), Color.White), 1f);
            g.DrawLine(sepPen, _lyricsOffsetRect.Left, capsule.Top + P(4), _lyricsOffsetRect.Left, capsule.Bottom - P(4));
            g.DrawLine(sepPen, _lyricsPlusRect.Left, capsule.Top + P(4), _lyricsPlusRect.Left, capsule.Bottom - P(4));
        }

        if (_hoverLyricsCtrl == 4)
        {
            using var cbr = new SolidBrush(Color.FromArgb((int)(48 * alpha), Color.White));
            g.FillEllipse(cbr, _lyricsCloseRect);
        }
        ThemeAndGraphics.DrawText(g, "\uE711", _fIconSmall, _lyricsCloseRect,
            Color.FromArgb((int)((_hoverLyricsCtrl == 4 ? 250 : 195) * alpha), Color.White),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
            alphaSafe: true, isLight: false);

        // Subtle divider below lyrics header
        using (var divPen = new Pen(Color.FromArgb((int)(30 * alpha), Color.White), 1f))
            g.DrawLine(divPen, _cover.X + P(12), _lyricsHeaderRect.Bottom + P(1), _cover.Right - P(12), _lyricsHeaderRect.Bottom + P(1));

        // Body content
        g.SetClip(_lyricsViewport, CombineMode.Intersect);
        if (_lyricsLoading)
        {
            int dots = Math.Max(0, _lyricsLastDots);
            string loadingText = Strings.LyricsLoading.TrimEnd('…', '.') + new string('.', dots);
            ThemeAndGraphics.DrawText(g, loadingText, _fArtist, _lyricsViewport,
                Color.FromArgb((int)(210 * alpha), 235, 235, 245),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
                alphaSafe: true, isLight: false);
        }
        else if (_lyricsResult is not { Found: true } || _lyricsLayout.Count == 0)
        {
            var iconRect = new Rectangle(_lyricsViewport.X, _lyricsViewport.Y + _lyricsViewport.Height / 2 - P(34), _lyricsViewport.Width, P(32));
            var msgRect = new Rectangle(_lyricsViewport.X, _lyricsViewport.Y + _lyricsViewport.Height / 2 + P(2), _lyricsViewport.Width, P(24));
            ThemeAndGraphics.DrawText(g, "\uE720", _fIconBig, iconRect,
                Color.FromArgb((int)(135 * alpha), Color.White),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
                alphaSafe: true, isLight: false);
            ThemeAndGraphics.DrawText(g, Strings.LyricsNotFound, _fArtist, msgRect,
                Color.FromArgb((int)(175 * alpha), 220, 220, 230),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
                alphaSafe: true, isLight: false);
        }
        else
        {
            bool synced = _lyricsResult.IsSynced;
            int activeIdx = synced ? GetActiveLyricIndex() : -1;
            float fadeZone = P(32);
            int padX = P(8);

            var prevHint = g.TextRenderingHint;
            var prevOffset = g.PixelOffsetMode;
            int prevContrast = g.TextContrast;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.TextContrast = 4;

            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.Word
            };

            for (int i = 0; i < _lyricsLayout.Count; i++)
            {
                var item = _lyricsLayout[i];
                float drawY = _lyricsViewport.Y + item.TopY - _lyricsScrollY;
                if (drawY + item.Height < _lyricsViewport.Y - P(10) || drawY > _lyricsViewport.Bottom + P(10))
                    continue;

                float midY = drawY + item.Height * 0.5f;
                float topFade = Math.Clamp((midY - _lyricsViewport.Y) / fadeZone, 0f, 1f);
                float botFade = Math.Clamp((_lyricsViewport.Bottom - midY) / fadeZone, 0f, 1f);
                float edge = Math.Min(topFade, botFade);
                if (edge <= 0.02f) continue;

                bool isActive = synced && i == activeIdx;
                bool isHovered = synced && i == _hoverLyricIdx;
                int dist = activeIdx >= 0 ? Math.Abs(i - activeIdx) : 0;

                float baseAlpha = !synced ? 225f
                    : isActive ? 255f
                    : isHovered ? 230f
                    : dist == 1 ? 155f
                    : dist == 2 ? 102f
                    : 68f;

                int finalAlpha = Math.Clamp((int)Math.Round(baseAlpha * edge * alpha), 0, 255);
                var lineRect = new RectangleF(_lyricsViewport.X + padX, drawY, _lyricsViewport.Width - 2 * padX, item.Height);

                if (isActive)
                {
                    var pillRect = RectangleF.Inflate(lineRect, P(4), P(2));
                    using var pillPath = RoundRectF(pillRect, P(8));
                    using var pillBr = new SolidBrush(Color.FromArgb(Math.Clamp((int)(52 * edge * alpha), 0, 120), accent));
                    g.FillPath(pillBr, pillPath);
                }
                else if (isHovered)
                {
                    var pillRect = RectangleF.Inflate(lineRect, P(4), P(2));
                    using var pillPath = RoundRectF(pillRect, P(8));
                    using var pillBr = new SolidBrush(Color.FromArgb(Math.Clamp((int)(24 * edge * alpha), 0, 80), Color.White));
                    g.FillPath(pillBr, pillPath);
                }

                var font = isActive ? _fLyricActive : _fLyric;
                Color textColor = isActive
                    ? Color.FromArgb(finalAlpha, Color.White)
                    : Color.FromArgb(finalAlpha, 232, 234, 244);

                using var tbr = new SolidBrush(textColor);
                g.DrawString(item.Text, font, tbr, lineRect, sf);
            }

            g.TextRenderingHint = prevHint;
            g.PixelOffsetMode = prevOffset;
            g.TextContrast = prevContrast;
        }

        g.Restore(saved);
    }

    void DrawTitleAndArtist(Graphics g, Color fg, Color fg2, bool light)
    {
        EnsureTitleCaches();

        bool titleOver = _cachedTitleWidth > _title.Width + 2;
        if (titleOver || _titleMarquee > 0.25f)
        {
            bool scrolling = _titleMarquee > 0.5f;
            ThemeAndGraphics.DrawFadedText(
                g,
                Media.Title,
                _fTitle,
                _title,
                fg,
                light,
                dropShadow: true,
                scrollOffset: _titleMarquee,
                fadeLeft: scrolling,
                fadeRight: true,
                fadeWidthPx: P(24),
                loopGapPx: scrolling ? P(36) : 0);
        }
        else
        {
            ThemeAndGraphics.DrawText(g, Media.Title, _fTitle, _title, fg,
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoClipping,
                _backdropActive, light, dropShadow: true);
        }

        string sub = _cachedSubtitle;
        bool subOver = _cachedSubtitleWidth > _artist.Width + 2;
        if (subOver || _artistMarquee > 0.25f)
        {
            bool scrolling = _artistMarquee > 0.5f;
            ThemeAndGraphics.DrawFadedText(
                g,
                sub,
                _fArtist,
                _artist,
                fg2,
                light,
                dropShadow: true,
                scrollOffset: _artistMarquee,
                fadeLeft: scrolling,
                fadeRight: true,
                fadeWidthPx: P(20),
                loopGapPx: scrolling ? P(36) : 0);
        }
        else
        {
            ThemeAndGraphics.DrawText(g, sub, _fArtist, _artist, fg2,
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoClipping,
                _backdropActive, light, dropShadow: true);
        }
    }

    void DrawQuickActions(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        bool enabled = Media.HasSession;

        // Lyrics toggle button with active accent highlight & dot indicator
        float lyrHover = _btnAnim[8];
        float lyrPress = _pressedBtn == 8 ? -P(1.5f) : 0f;
        var lyrRectF = new RectangleF(
            _lyricsBtn.X - lyrPress * 0.5f,
            _lyricsBtn.Y - lyrPress * 0.5f,
            _lyricsBtn.Width + lyrPress,
            _lyricsBtn.Height + lyrPress);

        if (enabled && (_showLyrics || lyrHover > 0.02f))
        {
            int bgA = _showLyrics
                ? (int)Math.Round((light ? 36 : 52) + 24 * lyrHover)
                : (int)Math.Round((light ? 28 : 38) * lyrHover);
            Color bgCol = _showLyrics ? accent : fg;
            using var br = new SolidBrush(Color.FromArgb(bgA, bgCol));
            g.FillEllipse(br, lyrRectF);
        }
        if (enabled && (_showLyrics || lyrHover > 0.05f))
        {
            int penA = _showLyrics ? 135 : (int)(65 * lyrHover);
            using var pen = new Pen(Color.FromArgb(penA, _showLyrics ? accent : fg), 1f);
            g.DrawEllipse(pen, lyrRectF);
        }

        Color lyrCol = !enabled ? Color.FromArgb(75, fg2)
            : _showLyrics ? accent
            : lyrHover > 0.4f ? fg : fg2;
        ThemeAndGraphics.DrawText(g, "\uE720", _fIcon, Rectangle.Round(lyrRectF), lyrCol, cf, _backdropActive, light);

        if (_showLyrics && enabled)
        {
            int dot = P(3.5f);
            using var dbr = new SolidBrush(accent);
            g.FillEllipse(dbr, _lyricsBtn.X + (_lyricsBtn.Width - dot) / 2f, _lyricsBtn.Bottom - dot - P(1), dot, dot);
        }
    }

    void DrawSeekBar(Graphics g, Color accent, Color accent2, Color fg, Color fg2, bool light)
    {
        double frac = Media.Duration > TimeSpan.Zero ? Math.Clamp(_displayProgFrac, 0, 1) : 0;

        float anim = _progHoverAnim;
        float trackH = (4f + 3f * anim) * S;
        float centerY = _progBase.Y + _progBase.Height * 0.5f;
        var trackRect = new RectangleF(_progBase.X, centerY - trackH * 0.5f, _progBase.Width, trackH);

        using (var track = RoundRectF(trackRect, trackH * 0.5f))
        using (var br = new SolidBrush(Color.FromArgb(light ? 42 : 56, fg)))
            g.FillPath(br, track);

        if (Media.Duration > TimeSpan.Zero)
        {
            float fw = Math.Max(trackH, (float)(trackRect.Width * frac));
            var fillRect = new RectangleF(trackRect.X, trackRect.Y, fw, trackH);
            using (var fill = RoundRectF(fillRect, trackH * 0.5f))
            {
                Color endCol = ThemeAndGraphics.Mix(accent, accent2, 0.35);
                if (anim > 0.05f) endCol = ThemeAndGraphics.Mix(endCol, Color.White, 0.14 * anim);
                using var br = new LinearGradientBrush(trackRect, accent, endCol, 0f);
                g.FillPath(br, fill);
            }

            float kx = Math.Clamp(trackRect.X + (float)(trackRect.Width * frac), trackRect.X, trackRect.Right);
            float kd = (9.5f + 5f * anim) * S;

            // Soft accent halo around thumb when hovered or scrubbing
            if (anim > 0.04f)
            {
                float halo = kd + 7f * S * anim;
                using var hbr = new SolidBrush(Color.FromArgb((int)(78 * anim), accent));
                g.FillEllipse(hbr, kx - halo * 0.5f, centerY - halo * 0.5f, halo, halo);
            }

            using (var kb = new SolidBrush(fg))
                g.FillEllipse(kb, kx - kd * 0.5f, centerY - kd * 0.5f, kd, kd);

            var cur = TimeSpan.FromSeconds(Media.Duration.TotalSeconds * frac);
            ThemeAndGraphics.DrawText(g, ThemeAndGraphics.FormatTime(cur), _fSmall, _times, fg2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);
            ThemeAndGraphics.DrawText(g, ThemeAndGraphics.FormatTime(Media.Duration), _fSmall, _times, fg2,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);

            // Smooth animated floating exact time tooltip pill (on hover or while dragging)
            if (anim > 0.04f)
            {
                double previewFrac = _seeking ? _seekFrac : _hoverProgFrac;
                int anchorX = _seeking ? (int)Math.Round(kx) : _hoverProgX;
                var previewTime = TimeSpan.FromSeconds(Media.Duration.TotalSeconds * previewFrac);
                string txt = ThemeAndGraphics.FormatTime(previewTime);
                DrawFloatingTooltipPill(g, txt, anchorX, (int)(centerY - trackH * 0.5f), _progBase.X, _progBase.Right, anim, accent, light);
            }
        }
    }

    void DrawFloatingTooltipPill(Graphics g, string text, int anchorX, int trackTopY, int minX, int maxX, float anim, Color accent, bool light)
    {
        int tw = ThemeAndGraphics.MeasureTextWidth(text, _fTiny, alphaSafe: true) + P(14);
        int th = P(21);
        int px = Math.Clamp(anchorX - tw / 2, minX, Math.Max(minX, maxX - tw));
        int slideOffset = (int)Math.Round((1f - anim) * P(5));
        int py = trackTopY - th - P(8) + slideOffset;
        var pill = new Rectangle(px, py, tw, th);

        int bgA = Math.Clamp((int)Math.Round(240 * anim), 0, 245);
        int txtA = Math.Clamp((int)Math.Round(255 * anim), 0, 255);
        Color bgCol = light ? Color.FromArgb(bgA, 22, 22, 28) : Color.FromArgb(bgA, 246, 247, 252);
        Color fgCol = light ? Color.FromArgb(txtA, Color.White) : Color.FromArgb(txtA, 18, 18, 24);

        using var path = ThemeAndGraphics.RoundRect(pill, P(6));
        using (var bg = new SolidBrush(bgCol))
            g.FillPath(bg, path);
        using (var pen = new Pen(Color.FromArgb(Math.Clamp((int)(120 * anim), 0, 150), accent), 1f))
            g.DrawPath(pen, path);

        ThemeAndGraphics.DrawText(g, text, _fTiny, pill, fgCol,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
            alphaSafe: true, isLight: !light);
    }

    void DrawTransport(Graphics g, Color accent, Color accent2, Color fg, Color fg2, bool light)
    {
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

        if (!_shuffle.IsEmpty)
            DrawSecondaryToggleBtn(g, _shuffle, 5, "\uE8B1", Media.CanShuffle, Media.ShuffleActive, accent, fg, fg2, light, cf);
        DrawMainBtn(g, _prev, 1, "\uE892", Media.CanSkipPrev, fg, fg2, light, cf);
        DrawMainBtn(g, _next, 3, "\uE893", Media.CanSkipNext, fg, fg2, light, cf);

        // Play / Pause with smooth radial bloom, hover expansion, and press feedback
        float playHover = _btnAnim[2];
        float delta = playHover * P(IsCompact ? 1.8f : 2.5f) - (_pressedBtn == 2 ? P(1.8f) : 0f);
        var playRectF = new RectangleF(
            _play.X - delta * 0.5f,
            _play.Y - delta * 0.5f,
            _play.Width + delta,
            _play.Height + delta);

        // Ambient radial accent glow behind Play/Pause button
        int bloomA = (int)Math.Round((light ? 50 : 76) + (light ? 42 : 54) * playHover);
        ThemeAndGraphics.DrawRadialGlow(g, Rectangle.Inflate(_play, P(IsCompact ? 8 : 13), P(IsCompact ? 8 : 13)), accent, bloomA);

        Color startCol = ThemeAndGraphics.Mix(accent, light ? Color.Black : Color.White, 0.14 * playHover);
        Color endCol = ThemeAndGraphics.Mix(accent, accent2, 0.25);
        using (var br = new LinearGradientBrush(playRectF, startCol, endCol, 135f))
            g.FillEllipse(br, playRectF);

        using (var rim = new Pen(Color.FromArgb(light ? 60 : 88, Color.White), 1f))
            g.DrawEllipse(rim, playRectF);

        bool lightPlayBg = startCol.GetBrightness() > 0.6f;
        var glyph = lightPlayBg ? Color.FromArgb(22, 22, 26) : Color.White;
        ThemeAndGraphics.DrawText(g, Media.Playing ? "\uE769" : "\uE768", IsCompact ? _fIcon : _fIconBig, Rectangle.Round(playRectF), glyph, cf, _backdropActive, lightPlayBg);

        if (!_repeat.IsEmpty)
        {
            string repGlyph = Media.RepeatMode == MediaPlaybackAutoRepeatMode.Track ? "\uE8ED" : "\uE8EE";
            bool repActive = Media.RepeatMode != MediaPlaybackAutoRepeatMode.None;
            DrawSecondaryToggleBtn(g, _repeat, 6, repGlyph, Media.CanRepeat, repActive, accent, fg, fg2, light, cf);
        }
    }

    void DrawMainBtn(Graphics g, Rectangle r, int id, string glyph, bool enabled, Color fg, Color fg2, bool light, TextFormatFlags cf)
    {
        float a = enabled ? _btnAnim[id] : 0f;
        float press = (_pressedBtn == id && enabled) ? -P(1.5f) : 0f;
        var rf = new RectangleF(r.X - press * 0.5f, r.Y - press * 0.5f, r.Width + press, r.Height + press);

        if (a > 0.02f)
        {
            using var br = new SolidBrush(Color.FromArgb((int)Math.Round((light ? 30 : 42) * a), fg));
            g.FillEllipse(br, rf);
            using var pen = new Pen(Color.FromArgb((int)Math.Round(55 * a), fg), 1f);
            g.DrawEllipse(pen, rf);
        }
        ThemeAndGraphics.DrawText(g, glyph, IsCompact ? _fIcon : _fIconBig, Rectangle.Round(rf), enabled ? fg : Color.FromArgb(90, fg2), cf, _backdropActive, light);
    }

    void DrawSecondaryToggleBtn(Graphics g, Rectangle r, int id, string glyph, bool enabled, bool active, Color accent, Color fg, Color fg2, bool light, TextFormatFlags cf)
    {
        float a = enabled ? _btnAnim[id] : 0f;
        float press = (_pressedBtn == id && enabled) ? -P(1.5f) : 0f;
        var rf = new RectangleF(r.X - press * 0.5f, r.Y - press * 0.5f, r.Width + press, r.Height + press);

        if (a > 0.02f)
        {
            using var br = new SolidBrush(Color.FromArgb((int)Math.Round((light ? 28 : 38) * a), active ? accent : fg));
            g.FillEllipse(br, rf);
            using var pen = new Pen(Color.FromArgb((int)Math.Round(55 * a), active ? accent : fg), 1f);
            g.DrawEllipse(pen, rf);
        }
        Color col = !enabled ? Color.FromArgb(70, fg2) : active ? accent : (a > 0.4f ? fg : fg2);
        ThemeAndGraphics.DrawText(g, glyph, _fIcon, Rectangle.Round(rf), col, cf, _backdropActive, light);
        if (active && enabled)
        {
            int dot = P(4);
            using var br = new SolidBrush(accent);
            g.FillEllipse(br, r.X + (r.Width - dot) / 2, r.Bottom - dot - P(1), dot, dot);
        }
    }

    void DrawVolume(Graphics g, Color accent, Color accent2, Color fg, Color fg2, bool light)
    {
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        float shownVol = Math.Clamp(_volInit ? _displayVolValue : _volValue, 0f, 1f);
        string vi = shownVol <= 0.001f ? "\uE74F" : shownVol < 0.34f ? "\uE993" : shownVol < 0.67f ? "\uE994" : "\uE995";

        float iconAnim = _btnAnim[4];
        if (iconAnim > 0.02f)
        {
            using var br = new SolidBrush(Color.FromArgb((int)Math.Round((light ? 28 : 38) * iconAnim), fg));
            g.FillEllipse(br, _volIcon);
        }
        ThemeAndGraphics.DrawText(g, vi, _fIcon, _volIcon, shownVol <= 0.001f ? fg2 : fg, cf, _backdropActive, light);

        float anim = _volHoverAnim;
        float trackH = (4f + 3f * anim) * S;
        float centerY = _volSliderBase.Y + _volSliderBase.Height * 0.5f;
        var trackRect = new RectangleF(_volSliderBase.X, centerY - trackH * 0.5f, _volSliderBase.Width, trackH);

        using (var track = RoundRectF(trackRect, trackH * 0.5f))
        using (var br = new SolidBrush(Color.FromArgb(light ? 42 : 56, fg)))
            g.FillPath(br, track);

        float vw = trackRect.Width * shownVol;
        if (vw > 0.5f)
        {
            var fillRect = new RectangleF(trackRect.X, trackRect.Y, Math.Max(trackH, vw), trackH);
            using var fill = RoundRectF(fillRect, trackH * 0.5f);
            Color endCol = ThemeAndGraphics.Mix(accent, accent2, 0.3);
            using var br = new LinearGradientBrush(trackRect, accent, endCol, 0f);
            g.FillPath(br, fill);
        }

        float vx = Math.Clamp(trackRect.X + vw, trackRect.X, trackRect.Right);
        float vk = (9.5f + 4.5f * anim) * S;
        if (anim > 0.04f)
        {
            float halo = vk + 6.5f * S * anim;
            using var hbr = new SolidBrush(Color.FromArgb((int)(72 * anim), accent));
            g.FillEllipse(hbr, vx - halo * 0.5f, centerY - halo * 0.5f, halo, halo);
        }

        using (var kb = new SolidBrush(fg))
            g.FillEllipse(kb, vx - vk * 0.5f, centerY - vk * 0.5f, vk, vk);

        if (!_volText.IsEmpty)
        {
            ThemeAndGraphics.DrawText(g, $"{(int)Math.Round(shownVol * 100)}%", _fSmall, _volText, fg2,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);
        }

        if (IsCompact)
        {
            if (_vol != null && !_volTarget.IsEmpty)
            {
                using (var dp = ThemeAndGraphics.RoundRect(_volTarget, P(7)))
                {
                    int bgA = _hoverVolTarget ? (light ? 36 : 44) : (light ? 16 : 22);
                    using var br = new SolidBrush(Color.FromArgb(bgA, fg));
                    g.FillPath(br, dp);
                    using var pen = new Pen(Color.FromArgb(_hoverVolTarget ? (light ? 65 : 85) : (light ? 26 : 36), fg), 1f);
                    g.DrawPath(pen, dp);
                }
                ThemeAndGraphics.DrawText(g, "\uE7F6", _fIconSmall, _volTarget, _hoverVolTarget ? accent : fg2, cf, _backdropActive, light);
            }
            return;
        }

        // Clean tactile frosted glass pill for audio output device switching
        if (_vol != null && !_volTarget.IsEmpty)
        {
            string devLabel = !string.IsNullOrEmpty(_vol.DeviceName) ? _vol.DeviceName : _vol.TargetLabel;
            string pillText = (_vol.IsMaster || string.Equals(_vol.TargetLabel, Media.FriendlyAppName, StringComparison.OrdinalIgnoreCase))
                ? devLabel
                : $"{_vol.TargetLabel} · {devLabel}";

            int pillW = Math.Clamp(ThemeAndGraphics.MeasureTextWidth(pillText, _fTiny, _backdropActive) + P(46), P(108), Width - P(40));
            var chip = new Rectangle((Width - pillW) / 2, _volTarget.Y, pillW, _volTarget.Height);
            using (var tp = ThemeAndGraphics.RoundRect(chip, chip.Height / 2))
            {
                int aTop = _hoverVolTarget ? (light ? 52 : 52) : (IsCrystalGlass ? (light ? 44 : 34) : (light ? 24 : 26));
                int aBot = _hoverVolTarget ? (light ? 32 : 34) : (light ? 14 : 16);
                using var grad = new LinearGradientBrush(chip, Color.FromArgb(aTop, light ? Color.White : Color.White), Color.FromArgb(aBot, fg), 90f);
                g.FillPath(grad, tp);
                Color bCol = _hoverVolTarget ? Color.FromArgb(light ? 130 : 155, accent) : Color.FromArgb(light ? 42 : 48, Color.White);
                using var tpen = new Pen(bCol, 1f);
                g.DrawPath(tpen, tp);
            }

            var iconR = new Rectangle(chip.X + P(9), chip.Y, P(16), chip.Height);
            var chevR = new Rectangle(chip.Right - P(19), chip.Y + P(1), P(13), chip.Height);
            var textR = new Rectangle(iconR.Right + P(4), chip.Y, Math.Max(16, chevR.Left - iconR.Right - P(6)), chip.Height);
            ThemeAndGraphics.DrawText(g, "\uE7F6", _fIconSmall, iconR, _hoverVolTarget ? accent : fg2, cf, _backdropActive, light);
            ThemeAndGraphics.DrawText(g, pillText, _fTiny, textR, _hoverVolTarget ? fg : Color.FromArgb(232, fg2),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding, _backdropActive, light);
            ThemeAndGraphics.DrawText(g, "\uE70D", _fIconTiny, chevR, _hoverVolTarget ? fg : fg2, cf, _backdropActive, light);
        }
    }

    static GraphicsPath RoundRectF(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0) return p;
        float d = Math.Max(1.5f, Math.Min(radius * 2f, Math.Min(r.Width, r.Height)));
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ---------- Mouse Interaction ----------
    int HitButton(Point p) =>
        _prev.Contains(p) ? 1 :
        _play.Contains(p) ? 2 :
        _next.Contains(p) ? 3 :
        _volIcon.Contains(p) ? 4 :
        (!_shuffle.IsEmpty && _shuffle.Contains(p)) ? 5 :
        (!_repeat.IsEmpty && _repeat.Contains(p)) ? 6 :
        _settingsBtn.Contains(p) ? 7 :
        (!_lyricsBtn.IsEmpty && Media.HasSession && _lyricsBtn.Contains(p)) ? 8 :
        _pinBtn.Contains(p) ? 9 :
        _compactBtn.Contains(p) ? 10 : 0;

    int HitLyricsHeaderCtrl(Point p)
    {
        if (!_showLyrics || IsCompact) return 0;
        if (_lyricsCloseRect.Contains(p)) return 4;
        if (_lyricsResult is { Found: true, IsSynced: true })
        {
            if (_lyricsMinusRect.Contains(p)) return 1;
            if (_lyricsOffsetRect.Contains(p)) return 2;
            if (_lyricsPlusRect.Contains(p)) return 3;
        }
        return 0;
    }

    int HitLyricLine(Point p)
    {
        if (!_showLyrics || IsCompact || _lyricsResult is not { Found: true, IsSynced: true } || Media.Duration <= TimeSpan.Zero)
            return -1;
        if (!_lyricsViewport.Contains(p)) return -1;

        for (int i = 0; i < _lyricsLayout.Count; i++)
        {
            var item = _lyricsLayout[i];
            float drawY = _lyricsViewport.Y + item.TopY - _lyricsScrollY;
            if (p.Y >= drawY && p.Y <= drawY + item.Height)
                return i;
        }
        return -1;
    }

    double ProgFrac(int x) => Math.Clamp((x - _progBase.X) / (double)Math.Max(1, _progBase.Width), 0, 1);

    void SetVolFromX(int x)
    {
        float v = (float)Math.Clamp((x - _volSliderBase.X) / (double)Math.Max(1, _volSliderBase.Width), 0, 1);
        v = (float)Math.Round(v * 100f) / 100f;
        _volValue = v;
        _volInit = true;
        QueueVolumeSet(v);
        EnsureFxTimer();
        Invalidate(_volSectionRect);
    }

    void InvalidateButtonSection(int btn)
    {
        if (btn == 7 || btn == 8 || btn == 9 || btn == 10) Invalidate(_headerRect);
        else if (btn == 4) Invalidate(_volSectionRect);
        else if (btn != 0) Invalidate(_transportRect);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right)
        {
            if (Media.HasSession && _titleArtistRect.Contains(e.Location))
                SearchTrackInBrowser();
            return;
        }
        if (e.Button != MouseButtons.Left) return;

        if (_progHit.Contains(e.Location) && Media.Duration > TimeSpan.Zero)
        {
            _seeking = true;
            _seekFrac = ProgFrac(e.X);
            _hoverProgX = e.X;
            Capture = true;
            EnsureFxTimer();
            Invalidate(_progSectionRect);
            return;
        }

        if (_volHit.Contains(e.Location))
        {
            _dragVol = true;
            Capture = true;
            SetVolFromX(e.X);
            EnsureFxTimer();
            return;
        }

        int btn = HitButton(e.Location);
        if (btn != 0)
        {
            _pressedBtn = btn;
            InvalidateButtonSection(btn);
            return;
        }

        // Allow dragging pinned flyout by empty header space
        if (_pinned && _headerRect.Contains(e.Location) && !_sourceChipRect.Contains(e.Location))
        {
            _draggingWin = true;
            _dragWinStartScreen = Cursor.Position;
            _dragWinStartLoc = Location;
            Capture = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_draggingWin)
        {
            var cur = Cursor.Position;
            Location = new Point(_dragWinStartLoc.X + cur.X - _dragWinStartScreen.X, _dragWinStartLoc.Y + cur.Y - _dragWinStartScreen.Y);
            _targetY = Top;
            return;
        }
        if (_seeking)
        {
            _seekFrac = ProgFrac(e.X);
            _hoverProgX = e.X;
            EnsureFxTimer();
            Invalidate(_progSectionRect);
            if (_showLyrics && _lyricsResult is { IsSynced: true })
            {
                _lyricsManualUntilTick = 0;
                UpdateLyricsTargetScroll();
                Invalidate(_cover);
            }
            return;
        }
        if (_dragVol)
        {
            SetVolFromX(e.X);
            return;
        }

        int h = HitButton(e.Location);
        bool hSrc = _sourceChipRect.Contains(e.Location) && (Media.HasSession || Media.GetSessions().Count > 0);
        bool hp = _progHit.Contains(e.Location) && Media.Duration > TimeSpan.Zero;
        bool hv = _volHit.Contains(e.Location);
        bool hvt = _vol != null && !_volTarget.IsEmpty && _volTarget.Contains(e.Location);
        bool ht = _titleArtistRect.Contains(e.Location);
        int hLyrCtrl = HitLyricsHeaderCtrl(e.Location);
        int hLyric = hLyrCtrl != 0 ? -1 : HitLyricLine(e.Location);
        bool hc = Media.HasSession && !_showLyrics && _cover.Contains(e.Location);
        bool hDrag = _pinned && _headerRect.Contains(e.Location) && h == 0 && !hSrc;

        Cursor = hDrag ? Cursors.SizeAll
            : (h != 0 || hSrc || hp || hv || hvt || (ht && Media.HasSession) || hc || hLyrCtrl != 0 || hLyric >= 0) ? Cursors.Hand
            : Cursors.Default;

        // Contextual hover tooltip (only updates when text changes — zero flicker)
        string tip = h switch
        {
            5 => Strings.ShuffleTip,
            6 => Strings.RepeatTip,
            7 => Strings.OpenSettingsTip,
            8 => Strings.LyricsBtnTip,
            9 => _pinned ? Strings.UnpinFlyout : Strings.PinFlyout,
            10 => IsCompact ? Strings.ExpandModeTip : Strings.CompactModeTip,
            _ => hSrc ? Strings.SwitchSourceTip
                : hvt ? Strings.SwitchDeviceTip
                : (ht && Media.HasSession) ? Strings.CopyTrackTip
                : hLyrCtrl == 1 ? Strings.LyricsOffsetMinusTip
                : hLyrCtrl == 2 ? Strings.LyricsOffsetResetTip
                : hLyrCtrl == 3 ? Strings.LyricsOffsetPlusTip
                : ""
        };
        UpdateHoverTooltip(tip);

        bool progMoved = hp && Math.Abs(e.X - _hoverProgX) >= 2;
        if (hp)
        {
            _hoverProgFrac = ProgFrac(e.X);
            _hoverProgX = e.X;
        }

        if (ht && !_hoverTitleArea)
        {
            _titleMarqueePauseSec = 0.30f;
            _artistMarqueePauseSec = 0.30f;
        }

        bool changed = h != _hoverBtn || hSrc != _hoverSourceChip || hp != _hoverProg || hv != _hoverVol
            || hvt != _hoverVolTarget || ht != _hoverTitleArea || hLyric != _hoverLyricIdx || hLyrCtrl != _hoverLyricsCtrl;

        if (changed || progMoved)
        {
            bool headerChanged = hSrc != _hoverSourceChip;
            bool coverChanged = hLyric != _hoverLyricIdx || hLyrCtrl != _hoverLyricsCtrl;
            bool volTargetChanged = hvt != _hoverVolTarget;

            _hoverBtn = h;
            _hoverSourceChip = hSrc;
            _hoverProg = hp;
            _hoverVol = hv;
            _hoverVolTarget = hvt;
            _hoverTitleArea = ht;
            _hoverLyricIdx = hLyric;
            _hoverLyricsCtrl = hLyrCtrl;

            if (progMoved) Invalidate(_progSectionRect);
            if (headerChanged) Invalidate(_headerRect);
            if (coverChanged) Invalidate(_cover);
            if (volTargetChanged) Invalidate(_volSectionRect);
            EnsureFxTimer();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        UpdateHoverTooltip("");
        if (_hoverBtn != 0 || _hoverSourceChip || _hoverProg || _hoverVol || _hoverVolTarget || _hoverTitleArea || _hoverLyricIdx != -1 || _hoverLyricsCtrl != 0)
        {
            _hoverBtn = 0;
            _hoverSourceChip = false;
            _hoverProg = false;
            _hoverVol = false;
            _hoverVolTarget = false;
            _hoverTitleArea = false;
            _hoverLyricIdx = -1;
            _hoverLyricsCtrl = 0;
            EnsureFxTimer();
            Invalidate();
        }
    }

    protected override async void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        Capture = false;

        if (_draggingWin)
        {
            _draggingWin = false;
            return;
        }

        if (_pressedBtn != 0)
        {
            int prevBtn = _pressedBtn;
            _pressedBtn = 0;
            InvalidateButtonSection(prevBtn);
        }

        if (_seeking)
        {
            _seeking = false;
            await Media.SeekAsync(_seekFrac);
            EnsureFxTimer();
            Invalidate(_progSectionRect);
            return;
        }
        if (_dragVol)
        {
            _dragVol = false;
            EnsureFxTimer();
            Invalidate(_volSectionRect);
            return;
        }

        if (_sourceChipRect.Contains(e.Location) && (Media.HasSession || Media.GetSessions().Count > 0))
        {
            HandleSourceChipClick();
            return;
        }

        switch (HitButton(e.Location))
        {
            case 1: await Media.PrevAsync(); return;
            case 2: await Media.TogglePlayPauseAsync(); return;
            case 3: await Media.NextAsync(); return;
            case 4: ToggleMute(); return;
            case 5: await Media.ToggleShuffleAsync(); return;
            case 6: await Media.CycleRepeatAsync(); return;
            case 7: _bar.OpenSettings(); if (!_pinned) CloseSafe(); return;
            case 8: ToggleLyrics(); return;
            case 9: TogglePin(); return;
            case 10: ToggleCompactMode(); return;
        }

        if (_vol != null && !_volTarget.IsEmpty && _volTarget.Contains(e.Location))
        {
            ShowAudioDeviceMenu();
            return;
        }

        if (Media.HasSession && _titleArtistRect.Contains(e.Location))
        {
            CopyTrackToClipboard();
            return;
        }

        if (_showLyrics && !IsCompact)
        {
            int ctrl = HitLyricsHeaderCtrl(e.Location);
            if (ctrl == 4) { ToggleLyrics(); return; }
            if (ctrl == 1) { LyricsService.AdjustOffsetMs(_lyricsTrackKey, -500); UpdateLyricsTargetScroll(); EnsureFxTimer(); Invalidate(_cover); return; }
            if (ctrl == 2) { LyricsService.ResetOffsetMs(_lyricsTrackKey); UpdateLyricsTargetScroll(); EnsureFxTimer(); Invalidate(_cover); return; }
            if (ctrl == 3) { LyricsService.AdjustOffsetMs(_lyricsTrackKey, 500); UpdateLyricsTargetScroll(); EnsureFxTimer(); Invalidate(_cover); return; }

            int lyrIdx = HitLyricLine(e.Location);
            if (lyrIdx >= 0 && lyrIdx < _lyricsLayout.Count && Media.Duration > TimeSpan.Zero)
            {
                var line = _lyricsLayout[lyrIdx];
                double frac = Math.Clamp(line.Time.TotalSeconds / Media.Duration.TotalSeconds, 0, 1);
                _lyricsManualUntilTick = 0;
                await Media.SeekAsync(frac);
                return;
            }
            return;
        }

        if (Media.HasSession && _cover.Contains(e.Location))
        {
            Media.FocusSourceApp();
            if (!_pinned) CloseSafe();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        if (_showLyrics && _cover.Contains(e.Location) && _lyricsLayout.Count > 0)
        {
            float stepY = -Math.Sign(e.Delta) * P(42);
            float minS = _lyricsResult is { IsSynced: true } ? -_lyricsViewport.Height * 0.25f : 0f;
            float maxS = Math.Max(minS, _lyricsTotalHeight - _lyricsViewport.Height * 0.65f);
            _lyricsTargetScrollY = Math.Clamp(_lyricsTargetScrollY + stepY, minS, maxS);
            _lyricsManualUntilTick = Environment.TickCount64 + 4500;
            EnsureFxTimer();
            return;
        }

        float step = _bar.Settings.VolumeStepPercent / 100f;
        AdjustVolume(e.Delta > 0 ? step : -step);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Increment(ref _volGen);
            CancelLyricsRequest();
            DetachEvents();
            _timer.Stop(); _timer.Dispose();
            _anim.Stop(); _anim.Dispose();
            _fxTimer.Stop(); _fxTimer.Dispose();
            _viz.Dispose();
            _vizPath.Dispose();
            _bgCacheBmp?.Dispose();
            _bgCacheBmp = null;
            _roundedCoverBmp?.Dispose();
            _roundedCoverBmp = null;
            _prevCoverBmp?.Dispose();
            _prevCoverBmp = null;
            _roundedCoverSrc = null;
            PlayerBar.DisposeMenuItems(_deviceMenu.Items);
            _deviceMenu.Dispose();
            PlayerBar.DisposeMenuItems(_sourceMenu.Items);
            _sourceMenu.Dispose();
            _tip.Dispose();
            VolumeController.DisposeAsync(_vol);
            _vol = null;
            _fTitle.Dispose();
            _fArtist.Dispose();
            _fSmall.Dispose();
            _fTiny.Dispose();
            _fLyricActive.Dispose();
            _fLyric.Dispose();
            _fIconTiny.Dispose();
            _fIconSmall.Dispose();
            _fIcon.Dispose();
            _fIconBig.Dispose();
            _fIconHuge.Dispose();
        }
        base.Dispose(disposing);
    }
}
