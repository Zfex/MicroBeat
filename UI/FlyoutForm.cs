using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Windows.Media;

namespace TaskbarPlayer;

sealed partial class FlyoutForm : Form
{
    readonly record struct LyricLayoutItem(int Index, TimeSpan Time, string Text, float TopY, float Height);

    readonly PlayerBar _bar;
    MediaController Media => _bar.Media;
    AudioVisualizer Viz => _bar.Visualizer;
    bool UseDirect2D => _bar.Settings.HardwareAcceleration && Direct2DDevice.IsAvailable;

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

    // Focus guard and passive progress sync
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };

    // Animation, visualizer, vinyl and marquee timer (auto-scaled to monitor Hz up to 144 FPS)
    readonly System.Windows.Forms.Timer _fxTimer = new() { Interval = 16 };
    readonly Stopwatch _fxSw = new();
    bool _hiResTimerHeld;
    readonly float[] _vizBands = new float[AudioVisualizer.BandCount];
    readonly float[] _vizPeaks = new float[AudioVisualizer.BandCount];
    readonly GraphicsPath _vizPath = new();
    bool _vizHadEnergy;
    float _vizAccumSec;

    // Direct2D 1.1 GPU surface for vinyl and visualizer cover stage
    readonly Direct2DSurface _d2dCover = new();

    // Vinyl turntable inertia
    float _vinylAngle;
    float _vinylVelocity;
    Bitmap? _vinylLabelBmp;
    Bitmap? _vinylLabelSrc;
    int _vinylLabelSize;

    // Track change slide/fade transition
    string _flyTrackKey = "";
    string _prevFlyTitle = "";
    string _prevFlySub = "";
    float _trackSlideAnim = 1f;
    int _trackSlideDir = 1;

    // Per-app glass audio mixer popup
    AudioMixerPopup? _mixerPopup;

    // Cached offscreen layers (eliminates per-frame SoftShadow and blurred backdrop cost)
    Bitmap? _bgCacheBmp;
    int _bgCacheW, _bgCacheH;
    bool _bgCacheLight, _bgCacheBackdrop, _bgCacheBlurEnabled, _bgCacheCompact, _bgCacheGlass, _bgCacheVinyl;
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

    // Animation state (0..1) and smoothed slider values
    float _progHoverAnim;
    float _volHoverAnim;
    double _displayProgFrac;
    bool _progInit;
    float _displayVolValue;
    bool _volInit;
    readonly float[] _btnAnim = new float[12]; // 1 prev, 2 play, 3 next, 4 volIcon, 5 shuffle, 6 repeat, 7 settings, 8 lyrics, 9 pin, 10 compact, 11 mixer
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
    Rectangle _headerRect, _sourceChipRect, _cover;
    Rectangle _title, _artist, _titleArtistRect, _lyricsBtn, _actionsRect;
    Rectangle _lyricsViewport, _lyricsHeaderRect, _lyricsCloseRect, _lyricsMinusRect, _lyricsOffsetRect, _lyricsPlusRect;
    Rectangle _progBase, _progHit, _times, _progSectionRect;
    Rectangle _shuffle, _prev, _play, _next, _repeat, _transportRect;
    Rectangle _volIcon, _volSliderBase, _volHit, _volText, _volTarget, _mixerBtn, _volSectionRect;
    Rectangle _settingsBtn, _pinBtn, _compactBtn;
    bool _lastCompact;

    bool IsCompact => _bar.Settings.CompactFlyout;

    // Fonts (4 clean text steps + tabular mono for timecodes/percentages)
    readonly Font _fTitle, _fArtist, _fSmall, _fTiny, _fMono, _fLyricActive, _fLyric, _fIconTiny, _fIconSmall, _fIcon, _fIconBig, _fIconHuge;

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

        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Display Semibold", "Segoe UI Semibold", "Segoe UI" }, 13.5f);
        _fArtist = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 9.5f);
        _fSmall = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Small", "Segoe UI" }, 8.5f);
        _fTiny = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Small Semibold", "Segoe UI Semibold", "Segoe UI" }, 8.25f);
        _fMono = ThemeAndGraphics.PickMonoFont(8.25f);
        _fLyricActive = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" }, 10.5f);
        _fLyric = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 9.5f);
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
        // Hide default OS border; we draw a custom 1px rim in OnPaint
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

    Size ComputeDesiredSize() => IsCompact ? new Size(P(400), P(176)) : new Size(P(336), P(584));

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
        _flyTrackKey = Media.HasSession ? $"{Media.Title}|{GetSubtitleText()}" : "";
        _trackSlideAnim = 1f;
        if (Media.Playing && _bar.Settings.VinylCover && _vinylVelocity < 1f)
            _vinylVelocity = 18f;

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
        CloseMixerPopup();
        Viz.SetConsumer(AudioVisualizer.ConsumerFlyout, false);
        CancelLyricsRequest();
        if (!IsHandleCreated) { CompleteHide(); return; }
        StartAnim(false);
    }

    void CompleteHide()
    {
        CloseMixerPopup();
        _anim.Stop();
        _timer.Stop();
        _fxTimer.Stop();
        ReleaseFxHighResTimer();
        Viz.SetConsumer(AudioVisualizer.ConsumerFlyout, false);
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
        _mixerPopup?.NotifyAudioDeviceChanged();
        if (IsShown)
        {
            EnsureVolumeAsync(force: true);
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
        CloseMixerPopup();
        _timer.Stop();
        _anim.Stop();
        _fxTimer.Stop();
        ReleaseFxHighResTimer();
        Viz.SetConsumer(AudioVisualizer.ConsumerFlyout, false);
        CancelLyricsRequest();
        DetachEvents();
    }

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
            case Keys.V:
                e.Handled = true;
                ToggleAudioMixer();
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

    void ToggleAudioMixer()
    {
        if (IsDisposed || _closing) return;
        if (_mixerPopup is { IsDisposed: false, Visible: true })
        {
            CloseMixerPopup();
            return;
        }

        _popupMenuOpen = true;
        if (_mixerPopup is null or { IsDisposed: true })
        {
            var mp = new AudioMixerPopup(_bar, this);
            mp.PopupClosed += () =>
            {
                _popupMenuOpen = false;
                if (!IsDisposed && Visible && !_closing)
                {
                    Invalidate(_volSectionRect);
                    EnsureVolumeAsync(force: false, syncExisting: true);
                }
            };
            _mixerPopup = mp;
        }

        var anchor = PointToScreen(new Point(_mixerBtn.Left + _mixerBtn.Width / 2, _mixerBtn.Top));
        _mixerPopup.ShowNear(anchor, Bounds);
        Invalidate(_volSectionRect);
    }

    void CloseMixerPopup()
    {
        if (_mixerPopup is { IsDisposed: false, Visible: true })
            _mixerPopup.ClosePopup();
        _popupMenuOpen = false;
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

        string sub = GetSubtitleText();
        string nextKey = Media.HasSession ? $"{Media.Title}|{sub}" : "";
        if (!string.IsNullOrEmpty(_flyTrackKey) && !string.Equals(_flyTrackKey, nextKey, StringComparison.Ordinal) && Visible)
        {
            int sep = _flyTrackKey.IndexOf('|');
            _prevFlyTitle = sep >= 0 ? _flyTrackKey[..sep] : _flyTrackKey;
            _prevFlySub = sep >= 0 ? _flyTrackKey[(sep + 1)..] : "";
            _trackSlideDir = Media.LastSkipDirection;
            _trackSlideAnim = 0f;
        }
        _flyTrackKey = nextKey;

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
        _mixerPopup?.NotifyAudioDeviceChanged();
    }

    void OnAccentChanged()
    {
        if (IsDisposed) return;
        Invalidate();
    }

    void SyncVisualizerState()
    {
        bool needAudio = _bar.Settings.ShowVisualizer && Media.Playing && !_closing && Visible;
        Viz.SetConsumer(AudioVisualizer.ConsumerFlyout, needAudio);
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

        if (_bar.Settings.VinylCover && (Media.Playing || _vinylVelocity > 0.15f))
            return true;

        if (_trackSlideAnim < 0.995f)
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

    void ReleaseFxHighResTimer()
    {
        if (_hiResTimerHeld)
        {
            _hiResTimerHeld = false;
            NativeMethods.ReleaseHighResTimer();
        }
    }

    void EnsureFxTimer()
    {
        if (NeedsFxTimer())
        {
            int interval = NativeMethods.GetFrameIntervalMs(Screen.FromControl(this));
            if (_fxTimer.Interval != interval)
                _fxTimer.Interval = interval;
            if (interval < 15 && !_hiResTimerHeld)
            {
                _hiResTimerHeld = true;
                NativeMethods.AcquireHighResTimer();
            }
            else if (interval >= 15 && _hiResTimerHeld)
            {
                ReleaseFxHighResTimer();
            }
            if (!_fxTimer.Enabled)
            {
                _fxSw.Restart();
                _fxTimer.Start();
            }
        }
        else
        {
            if (_fxTimer.Enabled) _fxTimer.Stop();
            ReleaseFxHighResTimer();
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

        // Spectrum visualizer (runs at monitor Hz when Direct2D GPU is active, ~30 FPS on GDI+)
        if (_bar.Settings.ShowVisualizer && _lyricsFadeAnim < 0.98f)
        {
            _vizAccumSec += dt;
            float vizStep = UseDirect2D ? 0.014f : 0.030f;
            if (_vizAccumSec >= vizStep)
            {
                _vizAccumSec = 0f;
                bool hasEnergy = false;
                Viz.Sample(_vizBands, _vizPeaks, Media.Playing);
                for (int i = 0; i < _vizBands.Length; i++)
                    if (_vizBands[i] > 0.008f || _vizPeaks[i] > 0.008f) { hasEnergy = true; break; }

                if (hasEnergy || _vizHadEnergy)
                {
                    _vizHadEnergy = hasEnergy;
                    if (_bar.Settings.VinylCover)
                        Invalidate(_cover);
                    else
                        Invalidate(new Rectangle(_cover.X, _cover.Bottom - P(68), _cover.Width, P(68)));
                }
            }
        }
        else if (_vizHadEnergy)
        {
            _vizHadEnergy = false;
            Invalidate(_cover);
        }

        // Vinyl turntable smooth spin with inertia on play/pause
        if (_bar.Settings.VinylCover)
        {
            float targetVel = Media.Playing ? 34f : 0f;
            float vDiff = targetVel - _vinylVelocity;
            if (Math.Abs(vDiff) > 0.08f)
                _vinylVelocity += vDiff * ExpLerp(4.0f, dt);
            else
                _vinylVelocity = targetVel;

            if (_vinylVelocity > 0.08f)
            {
                _vinylAngle = (_vinylAngle + _vinylVelocity * dt) % 360f;
                Invalidate(_cover);
            }
        }

        // Track text slide/fade transition
        if (_trackSlideAnim < 1f)
        {
            _trackSlideAnim = Math.Min(1f, _trackSlideAnim + dt / 0.22f);
            Invalidate(_titleArtistRect);
        }

        // Hover marquee for overflowing title and artist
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

        // Slider hover and value interpolation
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

        // Button hover transitions
        bool headerDirty = false, transportDirty = false, volBtnDirty = false;
        for (int i = 1; i < _btnAnim.Length; i++)
        {
            if (StepFloat(ref _btnAnim[i], _hoverBtn == i ? 1f : 0f, 18f, dt))
            {
                if (i == 7 || i == 8 || i == 9 || i == 10) headerDirty = true;
                else if (i == 4 || i == 11) volBtnDirty = true;
                else transportDirty = true;
            }
        }
        if (headerDirty) Invalidate(_headerRect);
        if (transportDirty) Invalidate(_transportRect);
        if (volBtnDirty) Invalidate(_volSectionRect);

        // Cover crossfade, toast, and lyrics fade/scroll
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
        {
            _fxTimer.Stop();
            ReleaseFxHighResTimer();
        }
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

        // Update tooltip only when text changes to avoid flicker
        string tip = h switch
        {
            5 => Strings.ShuffleTip,
            6 => Strings.RepeatTip,
            7 => Strings.OpenSettingsTip,
            8 => Strings.LyricsBtnTip,
            9 => _pinned ? Strings.UnpinFlyout : Strings.PinFlyout,
            10 => IsCompact ? Strings.ExpandModeTip : Strings.CompactModeTip,
            11 => Strings.AudioMixerTip,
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
            case 11: ToggleAudioMixer(); return;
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
            CloseMixerPopup();
            if (_mixerPopup is { IsDisposed: false }) _mixerPopup.DisposePopup();
            CancelLyricsRequest();
            DetachEvents();
            _timer.Stop(); _timer.Dispose();
            _anim.Stop(); _anim.Dispose();
            _fxTimer.Stop(); _fxTimer.Dispose();
            ReleaseFxHighResTimer();
            Viz.SetConsumer(AudioVisualizer.ConsumerFlyout, false);
            _d2dCover.Dispose();
            _vizPath.Dispose();
            _bgCacheBmp?.Dispose();
            _bgCacheBmp = null;
            _roundedCoverBmp?.Dispose();
            _roundedCoverBmp = null;
            _prevCoverBmp?.Dispose();
            _prevCoverBmp = null;
            _roundedCoverSrc = null;
            _vinylLabelBmp?.Dispose();
            _vinylLabelBmp = null;
            _vinylLabelSrc = null;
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
            _fMono.Dispose();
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
