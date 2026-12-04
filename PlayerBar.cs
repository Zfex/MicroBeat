using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace TaskbarPlayer;

sealed class PlayerBar : Form
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    internal AppSettings Settings { get; }
    internal MediaController Media { get; }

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
    readonly Font _fTitle, _fArtist, _fSmall, _fIcon;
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

    // Layout rects
    Rectangle _cRect, _prev, _play, _next, _text, _bar, _barHit;
    int _hover; // 0 none, 1 prev, 2 play, 3 next
    bool _hoverBar;
    bool _hoverWidget;

    // Interaction state
    bool _seeking;
    double _seekFrac;
    bool _draggingPos;
    int _dragStartScreenX, _dragStartOffsetX;

    // Flyout & Settings coordination
    FlyoutForm? _fly;
    SettingsForm? _settingsForm;
    readonly Form _menuHost;
    long _lastFlyClose;
    bool _openOnDown;

    // Inline Volume OSD (on mouse wheel over bar — all WASAPI calls run off UI thread)
    readonly object _barVolLock = new();
    VolumeController? _barVol;
    string? _barVolAumid;
    int _barVolGen;
    float _pendingWheelDelta;
    string? _pendingWheelAumid;
    bool _barVolWorkerRunning;
    float _osdVol;
    string _osdLabel = "";
    long _osdUntilTick;

    // Marquee & animation
    float _marqueeOffset;
    int _marqueePauseTicks;
    string _cachedTitle = "";
    int _cachedTitleWidth;
    int _eqPhase;
    int _eqTickSkip;

    // Timers
    readonly System.Windows.Forms.Timer _tickTimer = new() { Interval = 500 };
    readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 40 };

    public PlayerBar()
    {
        Settings = AppSettings.Load();
        Strings.SetLanguage(Settings.Language);
        Media = new MediaController(this);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;

        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Semibold", "Segoe UI" }, 9f);
        _fArtist = ThemeAndGraphics.PickFont(new[] { "Segoe UI" }, 8f);
        _fSmall = ThemeAndGraphics.PickFont(new[] { "Segoe UI Semibold", "Segoe UI" }, 8f);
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

        _tickTimer.Tick += OnMainTick;
        _tickTimer.Start();

        _animTimer.Tick += OnAnimTick;

        Load += async (_, _) =>
        {
            UpdatePosition();
            await Media.InitializeAsync();
        };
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
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        _cachedTitle = "";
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

    // ---------- Theme, Backdrop & Accent ----------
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
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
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
        _bg = _light ? Color.FromArgb(248, 248, 250) : Color.FromArgb(36, 36, 38);
        _fg = _light ? Color.FromArgb(24, 24, 26) : Color.FromArgb(248, 248, 250);
        _fg2 = _light ? Color.FromArgb(98, 98, 104) : Color.FromArgb(170, 170, 176);
        _border = _light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(32, 255, 255, 255);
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
        Color raw = (Settings.DynamicAccent && Media.CoverAccent.HasValue)
            ? Media.CoverAccent.Value
            : ThemeAndGraphics.SystemAccent();
        _targetAccent = ThemeAndGraphics.AdjustAccentForTheme(raw, _light);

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

    // ---------- Media events ----------
    void OnMediaStateChanged()
    {
        if (IsDisposed) return;
        _marqueeOffset = 0;
        _marqueePauseTicks = 25;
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

        UpdatePosition();
        EnsureAnimTimer();
        Invalidate();
    }

    void OnMediaTimelineChanged()
    {
        if (IsDisposed) return;
        if (!_seeking && Visible) Invalidate(_barHit);
    }

    void OnSessionSwitched()
    {
        DisposeBarVolume();
    }

    // ---------- Timers ----------
    void OnMainTick(object? sender, EventArgs e)
    {
        UpdatePosition();
        if (Media.Playing && Visible && Media.Duration > TimeSpan.Zero && !_seeking)
            Invalidate(_barHit);
        if (_osdUntilTick > 0 && Environment.TickCount64 >= _osdUntilTick)
        {
            _osdUntilTick = 0;
            Invalidate();
        }
    }

    void EnsureAnimTimer()
    {
        bool needColor = _accent != _targetAccent;
        bool needOsd = _osdUntilTick > Environment.TickCount64;
        bool needMarquee = Settings.EnableMarquee && _hoverWidget && Visible;
        bool needEq = Media.Playing && Visible;

        if (needColor || needOsd || needMarquee || needEq)
        {
            if (!_animTimer.Enabled) _animTimer.Start();
        }
        else
        {
            if (_animTimer.Enabled) _animTimer.Stop();
        }
    }

    void OnAnimTick(object? sender, EventArgs e)
    {
        bool dirty = false;

        // Smooth accent color transition
        if (_accent != _targetAccent)
        {
            int dr = _targetAccent.R - _accent.R;
            int dg = _targetAccent.G - _accent.G;
            int db = _targetAccent.B - _accent.B;
            if (Math.Abs(dr) <= 2 && Math.Abs(dg) <= 2 && Math.Abs(db) <= 2)
            {
                _accent = _targetAccent;
                RefreshTrayIcon();
            }
            else
            {
                _accent = Color.FromArgb(
                    _accent.R + (int)Math.Round(dr * 0.22),
                    _accent.G + (int)Math.Round(dg * 0.22),
                    _accent.B + (int)Math.Round(db * 0.22));
            }
            AccentChanged?.Invoke();
            dirty = true;
        }

        // Mini playing indicator bars (~12.5 FPS is smooth while halving GDI+ repaints)
        if (Media.Playing && Visible)
        {
            _eqTickSkip = (_eqTickSkip + 1) & 1;
            if (_eqTickSkip == 0)
            {
                _eqPhase = (_eqPhase + 2) % 360;
                Invalidate(_cRect);
            }
        }

        // Hover marquee for overflowing title (cached title width)
        if (Settings.EnableMarquee && _hoverWidget && Visible && !_draggingPos)
        {
            if (!string.Equals(_cachedTitle, Media.Title, StringComparison.Ordinal))
            {
                _cachedTitle = Media.Title;
                _cachedTitleWidth = TextRenderer.MeasureText(_cachedTitle, _fTitle, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding).Width;
            }
            int overflow = _cachedTitleWidth - _text.Width;
            if (overflow > 4)
            {
                if (_marqueePauseTicks > 0) _marqueePauseTicks--;
                else
                {
                    _marqueeOffset += 1.1f;
                    if (_marqueeOffset >= overflow + 18)
                    {
                        _marqueeOffset = 0;
                        _marqueePauseTicks = 30;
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
        else if (_marqueeOffset != 0)
        {
            _marqueeOffset = 0;
            Invalidate(_text);
        }

        // Volume OSD expiration
        if (_osdUntilTick > 0 && Environment.TickCount64 >= _osdUntilTick)
        {
            _osdUntilTick = 0;
            dirty = true;
        }

        if (dirty) Invalidate();
        EnsureAnimTimer();
    }

    // ---------- Multi-monitor, Auto-hide & Win11 Centered Taskbar Positioning ----------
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
        NativeMethods.SHQueryUserNotificationState(out int st);
        bool fullscreen = st == 2 || st == 3 || st == 4;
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

        bool wasVisible = Visible;
        if (!wasVisible)
        {
            Show();
            EnsureAnimTimer();
        }

        // Avoid redundant SetWindowPos broadcasts when already above the target taskbar
        if (!wasVisible || boundsChanged || NativeMethods.IsWindowBehind(Handle, tb.Hwnd))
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
        IntPtr tray = NativeMethods.FindWindowEx(tb.Hwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray == IntPtr.Zero)
            tray = NativeMethods.FindWindowEx(tb.Hwnd, IntPtr.Zero, "ClockButton", null);

        if (tray != IntPtr.Zero && NativeMethods.GetWindowRect(tray, out var tr) && tr.Left > tb.Rect.Left + barW)
            return tr.Left - barW - (int)(10 * s);

        int fallbackMargin = tb.IsPrimary ? 180 : 96;
        return tb.Rect.Right - barW - (int)(fallbackMargin * s);
    }

    void HideAll()
    {
        if (_fly is { IsDisposed: false }) _fly.CloseSafe();
        if (Visible) Hide();
        if (_animTimer.Enabled) _animTimer.Stop();
    }

    // ---------- Context Menu & Tray ----------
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

    static void DisposeMenuItems(ToolStripItemCollection items)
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
        bool flyOpen = _fly is { IsDisposed: false };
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

        // Active media sessions switcher (from cached snapshot — zero WinRT IPC on UI thread)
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
        bool notifyFlyout = false)
    {
        Settings.Save();

        if (resetMonitor) _currentTaskbar = null;
        if (closeFlyout && _fly is { IsDisposed: false }) _fly.CloseSafe();
        if (language)
        {
            Strings.SetLanguage(Settings.Language);
            DisposeBarVolume();
            Media.RefreshLanguage();
        }
        if (theme) ApplyTheme(immediateAccent: false);
        else if (backdrop) ApplyBackdrop();
        else if (accent) UpdateTargetAccent(immediate: false);

        if (position) UpdatePosition();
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

    // ---------- Inline Bar Volume (non-blocking background worker) ----------
    void QueueBarVolumeDelta(float delta)
    {
        string? targetAumid = Media.Aumid;
        bool startWorker = false;
        lock (_barVolLock)
        {
            _pendingWheelDelta += delta;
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
                _pendingWheelDelta = 0f;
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
                        _osdVol = nextVal;
                        _osdLabel = label;
                        _osdUntilTick = Environment.TickCount64 + 1400;
                        EnsureAnimTimer();
                        Invalidate();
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

    // ---------- Mouse Interaction ----------
    int HitButton(Point p) => _prev.Contains(p) ? 1 : _play.Contains(p) ? 2 : _next.Contains(p) ? 3 : 0;

    double BarFrac(int x) => Math.Clamp((x - _bar.X) / (double)Math.Max(1, _bar.Width), 0, 1);

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hoverWidget = true;
        _marqueePauseTicks = 15;
        EnsureAnimTimer();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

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
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverWidget = false;
        if (_hover != 0 || _hoverBar)
        {
            _hover = 0;
            _hoverBar = false;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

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
            _seekFrac = BarFrac(e.X);
            Capture = true;
            Invalidate(_barHit);
            return;
        }

        _openOnDown = _fly is { IsDisposed: false } || Environment.TickCount64 - _lastFlyClose < 700;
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

        if (_draggingPos)
        {
            _draggingPos = false;
            Settings.Save();
            return;
        }

        if (_seeking)
        {
            _seeking = false;
            await Media.SeekAsync(_seekFrac);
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
            if (_fly is { IsDisposed: false }) _fly.CloseSafe();
            return;
        }
        OpenFlyout();
    }

    void ToggleFlyoutFromTray()
    {
        if (_fly is { IsDisposed: false })
        {
            _fly.CloseSafe();
            return;
        }
        OpenFlyout();
    }

    void OpenFlyout()
    {
        var f = new FlyoutForm(this);
        _fly = f;
        f.FormClosed += (_, _) =>
        {
            _lastFlyClose = Environment.TickCount64;
            if (_fly == f) _fly = null;
        };
        f.ShowAbove();
    }

    // ---------- Layout & Painting ----------
    void ComputeLayout()
    {
        float s = DeviceDpi / 96f;
        int pad = (int)(8 * s);
        int barZone = (int)(9 * s);
        int contentH = Height - barZone;
        int cs = Math.Max(16, contentH - (int)(8 * s));
        _cRect = new Rectangle(pad, (contentH - cs) / 2, cs, cs);

        int ps = Math.Min((int)(26 * s), Math.Max(16, contentH - (int)(6 * s)));
        int bs = Math.Max(14, ps - (int)(2 * s));
        int cy = contentH / 2;
        _next = new Rectangle(Width - pad - bs, cy - bs / 2, bs, bs);
        _play = new Rectangle(_next.Left - ps - (int)(2 * s), cy - ps / 2, ps, ps);
        _prev = new Rectangle(_play.Left - bs - (int)(2 * s), cy - bs / 2, bs, bs);

        int tx = _cRect.Right + (int)(10 * s);
        _text = new Rectangle(tx, 0, Math.Max(10, _prev.Left - tx - (int)(6 * s)), contentH);

        int bh = Math.Max(3, (int)((_hoverBar || _seeking ? 4.5f : 3f) * s));
        _bar = new Rectangle(pad + (int)(2 * s), Height - (int)(6.5f * s) - bh / 2, Width - 2 * pad - (int)(4 * s), bh);
        _barHit = Rectangle.Inflate(_bar, 0, (int)(5 * s));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        ComputeLayout();
        float s = DeviceDpi / 96f;
        var clip = e.ClipRectangle;

        // Subtle ambient accent tint on left side
        var tintRect = new Rectangle(0, 0, Math.Min(Width, (int)(160 * s)), Height);
        if (clip.IntersectsWith(tintRect))
        {
            using var lg = new LinearGradientBrush(tintRect, Color.FromArgb(_light ? 26 : 36, _accent), Color.FromArgb(0, _accent), 0f);
            g.FillRectangle(lg, tintRect);
        }

        // Cover art + mini equalizer badge (uses pre-scaled 64x64 thumbnail for fast repaints)
        if (clip.IntersectsWith(_cRect))
        {
            int cRad = (int)(6 * s);
            var coverBmp = Media.CoverSmall ?? Media.Cover;
            if (coverBmp != null)
            {
                ThemeAndGraphics.FillBitmapRounded(g, coverBmp, _cRect, cRad);
            }
            else
            {
                using var path = ThemeAndGraphics.RoundRect(_cRect, cRad);
                using var br = new SolidBrush(Color.FromArgb(65, _accent));
                g.FillPath(br, path);
                ThemeAndGraphics.DrawText(g, "\uE8D6", _fIcon, _cRect, _accent,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive);
            }

            if (Media.Playing)
                DrawMiniEqBadge(g, _cRect, s);
        }

        // Inline Volume OSD or Track Info
        if (clip.IntersectsWith(_text))
        {
            bool showOsd = _osdUntilTick > Environment.TickCount64;
            if (showOsd) DrawInlineVolumeOsd(g, s);
            else DrawTrackText(g, s);
        }

        // Transport controls
        var buttonsBounds = Rectangle.Union(Rectangle.Union(_prev, _play), _next);
        if (clip.IntersectsWith(buttonsBounds))
        {
            var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
            DrawRoundBtn(g, _prev, 1, "\uE892", cf, Media.CanSkipPrev);
            DrawRoundBtn(g, _next, 3, "\uE893", cf, Media.CanSkipNext);

            var playFill = _hover == 2 ? ThemeAndGraphics.Mix(_accent, _light ? Color.Black : Color.White, 0.15) : _accent;
            using (var br = new SolidBrush(playFill)) g.FillEllipse(br, _play);
            var glyph = playFill.GetBrightness() > 0.6f ? Color.FromArgb(24, 24, 24) : Color.White;
            ThemeAndGraphics.DrawText(g, Media.Playing ? "\uE769" : "\uE768", _fIcon, _play, glyph, cf, _backdropActive);
        }

        // Progress bar
        if (clip.IntersectsWith(_barHit))
        {
            using (var track = ThemeAndGraphics.RoundRect(_bar, _bar.Height / 2))
            using (var br = new SolidBrush(Color.FromArgb(_light ? 38 : 52, _fg)))
                g.FillPath(br, track);

            if (Media.Duration > TimeSpan.Zero)
            {
                double f = _seeking
                    ? _seekFrac
                    : Math.Clamp(Media.CurrentPosition().TotalSeconds / Media.Duration.TotalSeconds, 0, 1);
                int fw = Math.Max(_bar.Height, (int)(_bar.Width * f));
                using (var fill = ThemeAndGraphics.RoundRect(new Rectangle(_bar.X, _bar.Y, fw, _bar.Height), _bar.Height / 2))
                using (var br = new SolidBrush(_accent))
                    g.FillPath(br, fill);
            }
        }

        // Subtle inner border
        using var borderPen = new Pen(_border, 1f);
        g.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);
    }

    void DrawMiniEqBadge(Graphics g, Rectangle cover, float s)
    {
        int bw = (int)(13 * s);
        int bh = (int)(10 * s);
        var badge = new Rectangle(cover.Right - bw - (int)(2 * s), cover.Bottom - bh - (int)(2 * s), bw, bh);
        using (var p = ThemeAndGraphics.RoundRect(badge, (int)(3 * s)))
        using (var bg = new SolidBrush(Color.FromArgb(165, 16, 16, 20)))
            g.FillPath(bg, p);

        double phase = _eqPhase * 0.22;
        int barW = Math.Max(2, (int)(2 * s));
        int gap = Math.Max(1, (int)(1.5f * s));
        int startX = badge.X + (badge.Width - (barW * 3 + gap * 2)) / 2;
        int maxH = badge.Height - (int)(3 * s);

        using var barBr = new SolidBrush(Color.White);
        for (int i = 0; i < 3; i++)
        {
            double v = 0.35 + 0.65 * Math.Abs(Math.Sin(phase + i * 1.15));
            int h = Math.Max(2, (int)(maxH * v));
            g.FillRectangle(barBr, startX + i * (barW + gap), badge.Bottom - (int)(1.5f * s) - h, barW, h);
        }
    }

    void DrawTrackText(Graphics g, float s)
    {
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.Left
               | TextFormatFlags.VerticalCenter | TextFormatFlags.NoClipping;
        int lh = (int)(15 * s);
        int ty = (_text.Height - lh * 2) / 2;

        if (string.IsNullOrEmpty(Media.Artist))
        {
            DrawTitleWithOptionalMarquee(g, new Rectangle(_text.X, 0, _text.Width, _text.Height), tf);
        }
        else
        {
            DrawTitleWithOptionalMarquee(g, new Rectangle(_text.X, ty, _text.Width, lh), tf);
            ThemeAndGraphics.DrawText(g, Media.Artist, _fArtist, new Rectangle(_text.X, ty + lh, _text.Width, lh), _fg2, tf, _backdropActive);
        }
    }

    void DrawTitleWithOptionalMarquee(Graphics g, Rectangle rect, TextFormatFlags defaultFlags)
    {
        if (_marqueeOffset > 0.5f)
        {
            var saved = g.Save();
            g.SetClip(rect);
            var shifted = new Rectangle(rect.X - (int)_marqueeOffset, rect.Y, rect.Width + (int)_marqueeOffset + 200, rect.Height);
            ThemeAndGraphics.DrawText(g, Media.Title, _fTitle, shifted, _fg,
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine, _backdropActive);
            g.Restore(saved);
        }
        else
        {
            ThemeAndGraphics.DrawText(g, Media.Title, _fTitle, rect, _fg, defaultFlags, _backdropActive);
        }
    }

    void DrawInlineVolumeOsd(Graphics g, float s)
    {
        string icon = _osdVol <= 0.001f ? "\uE74F" : _osdVol < 0.34f ? "\uE993" : _osdVol < 0.67f ? "\uE994" : "\uE995";
        int lh = (int)(15 * s);
        int top = (_text.Height - lh * 2) / 2;

        var labelRect = new Rectangle(_text.X, top, _text.Width, lh);
        string text = $"{_osdLabel} · {(int)Math.Round(_osdVol * 100)}%";
        ThemeAndGraphics.DrawText(g, text, _fSmall, labelRect, _fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis, _backdropActive);

        int iconW = (int)(16 * s);
        var iconRect = new Rectangle(_text.X, top + lh, iconW, lh);
        ThemeAndGraphics.DrawText(g, icon, _fIcon, iconRect, _accent,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive);

        int trackH = Math.Max(4, (int)(4 * s));
        var trackRect = new Rectangle(iconRect.Right + (int)(4 * s), iconRect.Y + (lh - trackH) / 2,
            Math.Max(20, _text.Width - iconW - (int)(8 * s)), trackH);
        using (var track = ThemeAndGraphics.RoundRect(trackRect, trackH / 2))
        using (var br = new SolidBrush(Color.FromArgb(_light ? 40 : 55, _fg)))
            g.FillPath(br, track);

        int fw = (int)(trackRect.Width * _osdVol);
        if (fw > 0)
        {
            using var fill = ThemeAndGraphics.RoundRect(new Rectangle(trackRect.X, trackRect.Y, Math.Max(trackH, fw), trackH), trackH / 2);
            using var br = new SolidBrush(_accent);
            g.FillPath(br, fill);
        }
    }

    void DrawRoundBtn(Graphics g, Rectangle r, int id, string glyph, TextFormatFlags cf, bool enabled)
    {
        if (_hover == id && enabled)
            using (var br = new SolidBrush(Color.FromArgb(_light ? 26 : 36, _fg))) g.FillEllipse(br, r);
        Color col = enabled ? _fg : Color.FromArgb(100, _fg2);
        ThemeAndGraphics.DrawText(g, glyph, _fIcon, r, col, cf, _backdropActive);
    }

    // ---------- Autostart ----------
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

            _tickTimer.Stop(); _tickTimer.Dispose();
            _animTimer.Stop(); _animTimer.Dispose();
            if (_fly is { IsDisposed: false }) _fly.Close();
            if (_settingsForm is { IsDisposed: false }) _settingsForm.Close();
            _menuHost.Dispose();
            DisposeBarVolume();
            Media.Dispose();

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
            _fIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
