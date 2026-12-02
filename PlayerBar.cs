using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace TaskbarPlayer;

sealed class PlayerBar : Form
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    internal AppSettings Settings { get; }
    internal MediaController Media { get; }

    // Theme state
    bool _light;
    Color _bg, _fg, _fg2, _border;
    Color _accent, _targetAccent;
    bool _accentInit;

    internal Color Accent => _accent;
    internal Color Bg => _bg;
    internal Color Fg => _fg;
    internal Color Fg2 => _fg2;
    internal Color BorderCol => _border;
    internal bool Light => _light;

    internal event Action? ThemeOrAccentChanged;

    // Fonts & UI helpers
    readonly Font _fTitle, _fArtist, _fSmall, _fIcon;
    readonly NotifyIcon _tray = new();
    readonly ToolTip _tip = new();
    readonly ContextMenuStrip _menu = new();
    readonly FluentMenuRenderer _menuRenderer;
    Icon? _trayIcon;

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

    // Flyout coordination
    FlyoutForm? _fly;
    long _lastFlyClose;
    bool _openOnDown;

    // Inline Volume OSD (on mouse wheel over bar)
    VolumeController? _barVol;
    string? _barVolAumid;
    float _osdVol;
    string _osdLabel = "";
    long _osdUntilTick;

    // Marquee & animation
    float _marqueeOffset;
    int _marqueePauseTicks;
    int _eqPhase;

    // Timers
    readonly System.Windows.Forms.Timer _tickTimer = new() { Interval = 500 };
    readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 40 };

    public PlayerBar()
    {
        Settings = AppSettings.Load();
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

        ApplyTheme(immediateAccent: true);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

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
    }

    // ---------- Theme & Accent ----------
    void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                ApplyTheme(immediateAccent: false);
                Invalidate();
                ThemeOrAccentChanged?.Invoke();
            });
        }
        catch { }
    }

    internal void ApplyTheme(bool immediateAccent = false)
    {
        _light = ThemeAndGraphics.IsLightTheme(Settings.Theme);
        _bg = _light ? Color.FromArgb(248, 248, 250) : Color.FromArgb(36, 36, 38);
        _fg = _light ? Color.FromArgb(24, 24, 26) : Color.FromArgb(248, 248, 250);
        _fg2 = _light ? Color.FromArgb(98, 98, 104) : Color.FromArgb(170, 170, 176);
        _border = _light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(32, 255, 255, 255);
        BackColor = _bg;
        if (IsHandleCreated) NativeMethods.ApplyDarkModeAttribute(Handle, !_light);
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
        _tip.SetToolTip(this, tipText);
        string trayTip = Media.HasSession ? $"MicroBeat — {tipText}" : "MicroBeat";
        _tray.Text = trayTip.Length > 63 ? trayTip[..60] + "..." : trayTip;

        UpdatePosition();
        EnsureAnimTimer();
        Invalidate();
        ThemeOrAccentChanged?.Invoke();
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
            ThemeOrAccentChanged?.Invoke();
            dirty = true;
        }

        // Mini playing indicator bars
        if (Media.Playing && Visible)
        {
            _eqPhase = (_eqPhase + 1) % 360;
            Invalidate(_cRect);
        }

        // Hover marquee for overflowing title
        if (Settings.EnableMarquee && _hoverWidget && Visible && !_draggingPos)
        {
            int textW = TextRenderer.MeasureText(Media.Title, _fTitle, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding).Width;
            int overflow = textW - _text.Width;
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

    // ---------- Taskbar Positioning ----------
    internal void UpdatePosition()
    {
        var tb = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (tb == IntPtr.Zero || !NativeMethods.GetWindowRect(tb, out var r)) { HideAll(); return; }

        int w = r.Width, h = r.Height;
        NativeMethods.SHQueryUserNotificationState(out int st);
        bool fullscreen = st == 2 || st == 3 || st == 4;
        bool hiddenByIdle = Settings.HideWhenIdle && !Media.HasSession;
        if (h > w || fullscreen || hiddenByIdle) { HideAll(); return; }

        float s = DeviceDpi / 96f;
        int m = (int)(Settings.VerticalMargin * s);
        int barW = (int)(Settings.BarWidth * s);
        int barH = Math.Max((int)(28 * s), h - 2 * m);

        int x = Settings.PositionMode switch
        {
            BarPositionMode.Left => r.Left + (int)(12 * s),
            BarPositionMode.LeftAfterStart => r.Left + (int)(64 * s),
            BarPositionMode.RightBeforeTray => ComputeRightBeforeTrayX(tb, r, barW, s),
            BarPositionMode.Custom => r.Left + (int)(Settings.CustomOffsetX * s),
            _ => r.Left + (int)(12 * s)
        };

        x = Math.Clamp(x, r.Left + (int)(4 * s), Math.Max(r.Left + (int)(4 * s), r.Right - barW - (int)(4 * s)));
        var bounds = new Rectangle(x, r.Top + (h - barH) / 2, barW, barH);
        if (Bounds != bounds) Bounds = bounds;
        if (!Visible)
        {
            Show();
            EnsureAnimTimer();
        }
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    static int ComputeRightBeforeTrayX(IntPtr taskbarHwnd, NativeMethods.RECT tbRect, int barW, float s)
    {
        IntPtr tray = NativeMethods.FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray != IntPtr.Zero && NativeMethods.GetWindowRect(tray, out var tr) && tr.Left > tbRect.Left + barW)
            return tr.Left - barW - (int)(10 * s);
        return tbRect.Right - barW - (int)(180 * s);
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
        _menu.Opening += (_, _) => PopulateMenu();

        _tray.Text = "MicroBeat";
        _tray.ContextMenuStrip = _menu;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ToggleFlyoutFromTray();
        };
        RefreshTrayIcon();
        _tray.Visible = true;
    }

    void PopulateMenu()
    {
        _menu.SuspendLayout();
        _menu.Items.Clear();

        // Branded MicroBeat header with live playback subtitle
        string sub = Media.HasSession
            ? (string.IsNullOrEmpty(Media.Artist) ? Media.Title : $"{Media.Title} — {Media.Artist}")
            : "v1.0 · Ожидание воспроизведения";
        _menu.Items.Add(_menuRenderer.CreateHeader("MicroBeat", sub));
        _menu.Items.Add(_menuRenderer.CreateSeparator());

        // Quick controls
        bool flyOpen = _fly is { IsDisposed: false };
        _menu.Items.Add(_menuRenderer.CreateItem(
            flyOpen ? "Свернуть мини-плеер" : "Открыть мини-плеер",
            iconGlyph: flyOpen ? "\uE73F" : "\uE740",
            onClick: ToggleFlyoutFromTray));

        if (Media.HasSession)
        {
            _menu.Items.Add(_menuRenderer.CreateItem(
                Media.Playing ? "Пауза" : "Воспроизвести",
                iconGlyph: Media.Playing ? "\uE769" : "\uE768",
                onClick: () => _ = Media.TogglePlayPauseAsync()));

            _menu.Items.Add(_menuRenderer.CreateItem(
                $"Перейти в {Media.FriendlyAppName}",
                iconGlyph: "\uE8A7",
                onClick: () => Media.FocusSourceApp()));
        }

        // Active media sessions switcher
        var sessions = Media.GetSessions();
        if (sessions.Count > 0)
        {
            var sessMenu = _menuRenderer.CreateSubMenu($"Источник звука ({sessions.Count})", "\uE7F6");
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
                    "Автовыбор активного",
                    iconGlyph: "\uE8AB",
                    onClick: () => Media.SelectSessionByAumid(null)));
            }
            _menu.Items.Add(sessMenu);
        }

        _menu.Items.Add(_menuRenderer.CreateSeparator());

        // Appearance & layout submenu (keeps root menu clean and uncluttered)
        var lookMenu = _menuRenderer.CreateSubMenu("Внешний вид", "\uE790");

        var posMenu = _menuRenderer.CreateSubMenu("Позиция на панели", "\uE759");
        AddPosItem(posMenu, "Слева", BarPositionMode.Left);
        AddPosItem(posMenu, "После кнопки «Пуск»", BarPositionMode.LeftAfterStart);
        AddPosItem(posMenu, "Перед областью трея", BarPositionMode.RightBeforeTray);
        AddPosItem(posMenu, "Своя (Ctrl + перетащить)", BarPositionMode.Custom);
        lookMenu.DropDownItems.Add(posMenu);

        var widthMenu = _menuRenderer.CreateSubMenu("Ширина виджета", "\uE76F");
        AddWidthItem(widthMenu, "Компактная (280 px)", 280);
        AddWidthItem(widthMenu, "Стандартная (360 px)", 360);
        AddWidthItem(widthMenu, "Широкая (440 px)", 440);
        lookMenu.DropDownItems.Add(widthMenu);

        var themeMenu = _menuRenderer.CreateSubMenu("Тема оформления", "\uE771");
        AddThemeItem(themeMenu, "Как в системе", ThemeOverride.System);
        AddThemeItem(themeMenu, "Тёмная", ThemeOverride.Dark);
        AddThemeItem(themeMenu, "Светлая", ThemeOverride.Light);
        lookMenu.DropDownItems.Add(themeMenu);

        lookMenu.DropDownItems.Add(_menuRenderer.CreateSeparator());

        AddToggle(lookMenu.DropDownItems, "Акцент из обложки", Settings.DynamicAccent, v =>
        {
            Settings.DynamicAccent = v; Settings.Save();
            UpdateTargetAccent(false); Invalidate(); ThemeOrAccentChanged?.Invoke();
        });
        AddToggle(lookMenu.DropDownItems, "Спектр-визуализатор", Settings.ShowVisualizer, v =>
        {
            Settings.ShowVisualizer = v; Settings.Save();
            ThemeOrAccentChanged?.Invoke();
        });
        AddToggle(lookMenu.DropDownItems, "Бегущая строка", Settings.EnableMarquee, v =>
        {
            Settings.EnableMarquee = v; Settings.Save();
        });
        AddToggle(lookMenu.DropDownItems, "Скрывать при простое", Settings.HideWhenIdle, v =>
        {
            Settings.HideWhenIdle = v; Settings.Save();
            UpdatePosition();
        });

        _menu.Items.Add(lookMenu);

        bool auto = IsAutostart();
        _menu.Items.Add(_menuRenderer.CreateItem(
            "Запускать с Windows",
            iconGlyph: "\uE7E8",
            isChecked: auto,
            onClick: () => SetAutostart(!auto)));

        _menu.Items.Add(_menuRenderer.CreateSeparator());

        _menu.Items.Add(_menuRenderer.CreateItem(
            "Выход",
            iconGlyph: "\uE711",
            isDanger: true,
            onClick: () =>
            {
                _tray.Visible = false;
                Application.Exit();
            }));

        FluentMenuRenderer.NormalizeWidths(_menu.Items);
        _menu.ResumeLayout(true);
    }

    void AddPosItem(ToolStripMenuItem parent, string text, BarPositionMode mode)
    {
        parent.DropDownItems.Add(_menuRenderer.CreateItem(
            text,
            isChecked: Settings.PositionMode == mode,
            onClick: () =>
            {
                Settings.PositionMode = mode;
                Settings.Save();
                UpdatePosition();
            }));
    }

    void AddWidthItem(ToolStripMenuItem parent, string text, int width)
    {
        parent.DropDownItems.Add(_menuRenderer.CreateItem(
            text,
            isChecked: Settings.BarWidth == width,
            onClick: () =>
            {
                Settings.BarWidth = width;
                Settings.Save();
                UpdatePosition();
                Invalidate();
            }));
    }

    void AddThemeItem(ToolStripMenuItem parent, string text, ThemeOverride theme)
    {
        parent.DropDownItems.Add(_menuRenderer.CreateItem(
            text,
            isChecked: Settings.Theme == theme,
            onClick: () =>
            {
                Settings.Theme = theme;
                Settings.Save();
                ApplyTheme(immediateAccent: false);
                Invalidate();
                ThemeOrAccentChanged?.Invoke();
            }));
    }

    void AddToggle(ToolStripItemCollection target, string text, bool current, Action<bool> onChanged)
    {
        target.Add(_menuRenderer.CreateItem(
            text,
            isChecked: current,
            onClick: () => onChanged(!current)));
    }

    // ---------- Inline Bar Volume ----------
    VolumeController EnsureBarVolume()
    {
        if (_barVol == null || !string.Equals(_barVolAumid, Media.Aumid, StringComparison.OrdinalIgnoreCase))
        {
            _barVol?.Dispose();
            _barVol = new VolumeController(Media.Aumid);
            _barVolAumid = Media.Aumid;
        }
        return _barVol;
    }

    void DisposeBarVolume()
    {
        _barVol?.Dispose();
        _barVol = null;
        _barVolAumid = null;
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
        {
            _menu.Show(Cursor.Position);
            return;
        }

        if (e.Button == MouseButtons.Middle)
        {
            _ = Media.TogglePlayPauseAsync();
            return;
        }

        if (e.Button != MouseButtons.Left) return;

        // Ctrl + Drag to reposition horizontally along the taskbar
        if ((ModifierKeys & Keys.Control) == Keys.Control)
        {
            var tb = NativeMethods.FindWindow("Shell_TrayWnd", null);
            int tbLeft = (tb != IntPtr.Zero && NativeMethods.GetWindowRect(tb, out var r)) ? r.Left : 0;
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
        var vol = EnsureBarVolume();
        float step = Settings.VolumeStepPercent / 100f;
        _osdVol = vol.Adjust(e.Delta > 0 ? step : -step);
        _osdLabel = vol.TargetLabel;
        _osdUntilTick = Environment.TickCount64 + 1400;
        EnsureAnimTimer();
        Invalidate();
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
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        ComputeLayout();
        float s = DeviceDpi / 96f;

        // Subtle ambient accent tint on left side + crisp 1px border
        var tintRect = new Rectangle(0, 0, Math.Min(Width, (int)(160 * s)), Height);
        using (var lg = new LinearGradientBrush(tintRect, Color.FromArgb(_light ? 26 : 36, _accent), Color.FromArgb(0, _accent), 0f))
            g.FillRectangle(lg, tintRect);

        // Cover art
        int cRad = (int)(6 * s);
        if (Media.Cover != null)
        {
            ThemeAndGraphics.FillBitmapRounded(g, Media.Cover, _cRect, cRad);
        }
        else
        {
            using var path = ThemeAndGraphics.RoundRect(_cRect, cRad);
            using var br = new SolidBrush(Color.FromArgb(65, _accent));
            g.FillPath(br, path);
            TextRenderer.DrawText(g, "\uE8D6", _fIcon, _cRect, _accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // Animated mini equalizer badge on cover when playing
        if (Media.Playing)
        {
            DrawMiniEqBadge(g, _cRect, s);
        }

        // Inline Volume OSD or Track Info
        bool showOsd = _osdUntilTick > Environment.TickCount64;
        if (showOsd)
        {
            DrawInlineVolumeOsd(g, s);
        }
        else
        {
            DrawTrackText(g, s);
        }

        // Transport controls
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        DrawRoundBtn(g, _prev, 1, "\uE892", cf, Media.CanSkipPrev);
        DrawRoundBtn(g, _next, 3, "\uE893", cf, Media.CanSkipNext);

        var playFill = _hover == 2 ? ThemeAndGraphics.Mix(_accent, _light ? Color.Black : Color.White, 0.15) : _accent;
        using (var br = new SolidBrush(playFill)) g.FillEllipse(br, _play);
        var glyph = playFill.GetBrightness() > 0.6f ? Color.FromArgb(24, 24, 24) : Color.White;
        TextRenderer.DrawText(g, Media.Playing ? "\uE769" : "\uE768", _fIcon, _play, glyph, cf);

        // Progress bar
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
            TextRenderer.DrawText(g, Media.Artist, _fArtist, new Rectangle(_text.X, ty + lh, _text.Width, lh), _fg2, tf);
        }
    }

    void DrawTitleWithOptionalMarquee(Graphics g, Rectangle rect, TextFormatFlags defaultFlags)
    {
        if (_marqueeOffset > 0.5f)
        {
            var saved = g.Save();
            g.SetClip(rect);
            var shifted = new Rectangle(rect.X - (int)_marqueeOffset, rect.Y, rect.Width + (int)_marqueeOffset + 200, rect.Height);
            TextRenderer.DrawText(g, Media.Title, _fTitle, shifted, _fg,
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            g.Restore(saved);
        }
        else
        {
            TextRenderer.DrawText(g, Media.Title, _fTitle, rect, _fg, defaultFlags);
        }
    }

    void DrawInlineVolumeOsd(Graphics g, float s)
    {
        string icon = _osdVol <= 0.001f ? "\uE74F" : _osdVol < 0.34f ? "\uE993" : _osdVol < 0.67f ? "\uE994" : "\uE995";
        int lh = (int)(15 * s);
        int top = (_text.Height - lh * 2) / 2;

        var labelRect = new Rectangle(_text.X, top, _text.Width, lh);
        string text = $"{_osdLabel} · {(int)Math.Round(_osdVol * 100)}%";
        TextRenderer.DrawText(g, text, _fSmall, labelRect, _fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

        int iconW = (int)(16 * s);
        var iconRect = new Rectangle(_text.X, top + lh, iconW, lh);
        TextRenderer.DrawText(g, icon, _fIcon, iconRect, _accent,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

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
        TextRenderer.DrawText(g, glyph, _fIcon, r, col, cf);
    }

    // ---------- Autostart ----------
    static bool IsAutostart()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue("MicroBeat") != null;
        }
        catch { return false; }
    }

    static void SetAutostart(bool on)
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
            Media.StateChanged -= OnMediaStateChanged;
            Media.TimelineChanged -= OnMediaTimelineChanged;
            Media.SessionSwitched -= OnSessionSwitched;

            _tickTimer.Stop(); _tickTimer.Dispose();
            _animTimer.Stop(); _animTimer.Dispose();
            if (_fly is { IsDisposed: false }) _fly.Close();
            DisposeBarVolume();
            Media.Dispose();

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
