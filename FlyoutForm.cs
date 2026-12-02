using System.Diagnostics;
using System.Drawing.Drawing2D;
using Windows.Media;

namespace TaskbarPlayer;

sealed class FlyoutForm : Form
{
    readonly PlayerBar _bar;
    MediaController Media => _bar.Media;

    bool _closing, _wasActive;

    // Open / close slide + fade animation
    readonly System.Windows.Forms.Timer _anim = new() { Interval = 15 };
    readonly Stopwatch _sw = new();
    bool _animOpening;
    int _targetY, _slide, _fromOffset;
    double _fromOpacity;
    const int OpenMs = 210, CloseMs = 140;

    // Periodic timer (focus guard, volume sync, progress)
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };

    // Visualizer & marquee timer (~30 FPS only when needed)
    readonly System.Windows.Forms.Timer _fxTimer = new() { Interval = 33 };
    readonly AudioVisualizer _viz = new();
    readonly float[] _vizBands = new float[AudioVisualizer.BandCount];
    float _titleMarquee;
    int _titleMarqueePause = 35;

    // Volume
    VolumeController? _vol;
    string? _volAumid;
    float _volValue;
    bool _dragVol;

    // Seeking & hover
    bool _seeking;
    double _seekFrac;
    bool _hoverProg;
    double _hoverProgFrac;
    int _hoverProgX;
    bool _hoverVol;
    int _hoverBtn; // 1 prev, 2 play, 3 next, 4 volIcon, 5 shuffle, 6 repeat, 7 openApp
    int _hoverSessionIdx = -1;

    // Layout rects
    Rectangle _cover, _title, _artist, _prog, _progHit, _times;
    Rectangle _shuffle, _prev, _play, _next, _repeat;
    Rectangle _volIcon, _volSlider, _volHit, _volText, _volTarget;
    Rectangle _openAppBtn;
    readonly List<(Rectangle Rect, SessionSummary Session)> _sessionPills = new();

    // Fonts (properly disposed)
    readonly Font _fTitle, _fArtist, _fSmall, _fTiny, _fIcon, _fIconBig, _fIconHuge;

    float S => _bar.DeviceDpi / 96f;
    int P(float v) => (int)Math.Round(v * S);

    public FlyoutForm(PlayerBar bar)
    {
        _bar = bar;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = bar.Bg;

        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Semibold", "Segoe UI" }, 13f);
        _fArtist = ThemeAndGraphics.PickFont(new[] { "Segoe UI" }, 10f);
        _fSmall = ThemeAndGraphics.PickFont(new[] { "Segoe UI" }, 8.5f);
        _fTiny = ThemeAndGraphics.PickFont(new[] { "Segoe UI Semibold", "Segoe UI" }, 7.5f);
        var icons = new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" };
        _fIcon = ThemeAndGraphics.PickFont(icons, 11.5f);
        _fIconBig = ThemeAndGraphics.PickFont(icons, 16f);
        _fIconHuge = ThemeAndGraphics.PickFont(icons, 48f);

        _timer.Tick += OnTick;
        _anim.Tick += AnimTick;
        _fxTimer.Tick += OnFxTick;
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
        NativeMethods.ApplyWindowCorners(Handle, hideBorder: false);
        NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
    }

    public void ShowAbove()
    {
        int w = P(332), h = P(572), gap = P(10);
        var wa = Screen.FromRectangle(_bar.Bounds).WorkingArea;
        int x = Math.Clamp(_bar.Left, wa.Left + gap, Math.Max(wa.Left + gap, wa.Right - w - gap));
        int y = Math.Max(wa.Top + gap, wa.Bottom - h - gap);
        _targetY = y;
        _slide = P(16);
        Opacity = 0;
        Bounds = new Rectangle(x, y + _slide, w, h);

        EnsureVolume(force: true);
        _bar.ThemeOrAccentChanged += OnThemeOrState;
        Media.StateChanged += OnMediaState;
        Media.TimelineChanged += OnMediaTimeline;
        Media.SessionSwitched += OnSessionSwitched;

        Show();
        Activate();
        NativeMethods.SetForegroundWindow(Handle);

        _timer.Start();
        SyncVisualizerState();
        _fxTimer.Start();
        StartAnim(true);
    }

    void StartAnim(bool opening)
    {
        _animOpening = opening;
        _fromOffset = Top - _targetY;
        _fromOpacity = Opacity;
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
            Opacity = _fromOpacity + (1 - _fromOpacity) * k;
            Top = _targetY + (int)Math.Round(_fromOffset * (1 - k));
            if (t >= 1) { _anim.Stop(); Opacity = 1; Top = _targetY; }
        }
        else
        {
            double k = t * t;
            Opacity = _fromOpacity * (1 - k);
            Top = _targetY + (int)Math.Round(_fromOffset + (_slide * 0.6 - _fromOffset) * k);
            if (t >= 1) { _anim.Stop(); Close(); }
        }
    }

    public void CloseSafe()
    {
        if (_closing || IsDisposed) return;
        _closing = true;
        _viz.Stop();
        if (!IsHandleCreated || !Visible) { Close(); return; }
        StartAnim(false);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        _wasActive = true;
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (_closing || IsDisposed) return;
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
        _bar.ThemeOrAccentChanged -= OnThemeOrState;
        Media.StateChanged -= OnMediaState;
        Media.TimelineChanged -= OnMediaTimeline;
        Media.SessionSwitched -= OnSessionSwitched;
    }

    // ---------- Keyboard Shortcuts ----------
    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Escape:
                CloseSafe();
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
        }
    }

    // ---------- State Updates ----------
    void EnsureVolume(bool force = false)
    {
        if (!force && _vol != null && string.Equals(_volAumid, Media.Aumid, StringComparison.OrdinalIgnoreCase))
            return;
        _vol?.Dispose();
        _vol = new VolumeController(Media.Aumid);
        _volAumid = Media.Aumid;
        _volValue = _vol.Get();
    }

    void OnSessionSwitched()
    {
        if (IsDisposed) return;
        EnsureVolume(force: true);
        Invalidate();
    }

    void OnMediaState()
    {
        if (IsDisposed) return;
        _titleMarquee = 0;
        _titleMarqueePause = 35;
        EnsureVolume(force: false);
        SyncVisualizerState();
        Invalidate();
    }

    void OnMediaTimeline()
    {
        if (IsDisposed || _seeking) return;
        Invalidate(Rectangle.Union(_progHit, _times));
    }

    void OnThemeOrState()
    {
        if (IsDisposed) return;
        BackColor = _bar.Bg;
        if (IsHandleCreated) NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
        SyncVisualizerState();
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
        if (_wasActive && !_closing && NativeMethods.GetForegroundWindow() != Handle
            && !_bar.Bounds.Contains(Cursor.Position) && !Bounds.Contains(Cursor.Position))
        {
            CloseSafe();
            return;
        }

        if (!_dragVol && _vol != null)
        {
            float v = _vol.Get();
            if (Math.Abs(v - _volValue) > 0.005f)
            {
                _volValue = v;
                Invalidate(_volIcon);
                Invalidate(_volHit);
                Invalidate(_volText);
            }
        }

        if (Media.Playing && Media.Duration > TimeSpan.Zero && !_seeking)
            Invalidate(Rectangle.Union(_progHit, _times));
    }

    void OnFxTick(object? sender, EventArgs e)
    {
        if (IsDisposed || _closing) return;

        // Spectrum visualizer update
        if (_bar.Settings.ShowVisualizer)
        {
            bool hasEnergy = false;
            _viz.Sample(_vizBands, Media.Playing);
            for (int i = 0; i < _vizBands.Length; i++)
                if (_vizBands[i] > 0.008f) { hasEnergy = true; break; }

            if (hasEnergy || Media.Playing)
            {
                var vizBandRect = new Rectangle(_cover.X, _cover.Bottom - P(58), _cover.Width, P(58));
                Invalidate(vizBandRect);
            }
        }

        // Title marquee when title overflows
        if (_bar.Settings.EnableMarquee && _title.Width > 0)
        {
            int textW = TextRenderer.MeasureText(Media.Title, _fTitle, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding).Width;
            int overflow = textW - _title.Width;
            if (overflow > 4)
            {
                if (_titleMarqueePause > 0) _titleMarqueePause--;
                else
                {
                    _titleMarquee += 0.9f;
                    if (_titleMarquee >= overflow + P(20))
                    {
                        _titleMarquee = 0;
                        _titleMarqueePause = 45;
                    }
                    Invalidate(_title);
                }
            }
            else if (_titleMarquee != 0)
            {
                _titleMarquee = 0;
                Invalidate(_title);
            }
        }
    }

    // ---------- Layout ----------
    void DoLayout()
    {
        int pad = P(20), w = Width;

        // Top header row: session pills / source app badge + open app button
        int headerY = P(12);
        int headerH = P(24);
        _openAppBtn = new Rectangle(w - pad - P(24), headerY, P(24), headerH);

        _sessionPills.Clear();
        var sessions = Media.GetSessions();
        int px = pad;
        int maxRight = _openAppBtn.Left - P(6);
        for (int i = 0; i < sessions.Count && px < maxRight - P(40); i++)
        {
            var s = sessions[i];
            string label = (s.IsPlaying ? "▶ " : "") + s.DisplayName;
            int tw = TextRenderer.MeasureText(label, _fTiny, new Size(int.MaxValue, headerH), TextFormatFlags.NoPadding).Width;
            int pw = Math.Min(maxRight - px, tw + P(16));
            if (pw < P(36)) break;
            _sessionPills.Add((new Rectangle(px, headerY + P(1), pw, headerH - P(2)), s));
            px += pw + P(6);
        }

        int coverY = headerY + headerH + P(10);
        int coverSize = w - 2 * pad;
        _cover = new Rectangle(pad, coverY, coverSize, coverSize);

        int y = _cover.Bottom + P(16);
        _title = new Rectangle(pad, y, w - 2 * pad, P(24));
        y += P(24);
        _artist = new Rectangle(pad, y, w - 2 * pad, P(20));
        y += P(20) + P(14);

        int progH = (_hoverProg || _seeking) ? P(6) : P(4);
        _prog = new Rectangle(pad, y + (P(6) - progH) / 2, w - 2 * pad, progH);
        _progHit = new Rectangle(pad - P(4), y - P(8), w - 2 * pad + P(8), P(22));
        _times = new Rectangle(pad, y + P(10), w - 2 * pad, P(16));
        y = _times.Bottom + P(8);

        // Transport row: Shuffle | Prev | Play | Next | Repeat
        int cy = y + P(28);
        int ps = P(54), bs = P(42), ss = P(34);
        _play = new Rectangle(w / 2 - ps / 2, cy - ps / 2, ps, ps);
        _prev = new Rectangle(_play.Left - P(14) - bs, cy - bs / 2, bs, bs);
        _next = new Rectangle(_play.Right + P(14), cy - bs / 2, bs, bs);
        _shuffle = new Rectangle(_prev.Left - P(10) - ss, cy - ss / 2, ss, ss);
        _repeat = new Rectangle(_next.Right + P(10), cy - ss / 2, ss, ss);

        // Volume row
        y = cy + P(28) + P(12);
        int vh = P(28);
        _volIcon = new Rectangle(pad, y, vh, vh);
        _volText = new Rectangle(w - pad - P(38), y, P(38), vh);
        int sx = _volIcon.Right + P(8);
        int volTrackH = (_hoverVol || _dragVol) ? P(5) : P(4);
        _volSlider = new Rectangle(sx, y + (vh - volTrackH) / 2, Math.Max(20, _volText.Left - P(8) - sx), volTrackH);
        _volHit = Rectangle.Inflate(_volSlider, P(6), P(10));
        _volTarget = new Rectangle(pad, y + vh - P(2), w - 2 * pad, P(15));
    }

    // ---------- Painting ----------
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        DoLayout();

        Color accent = _bar.Accent, fg = _bar.Fg, fg2 = _bar.Fg2;
        bool light = _bar.Light;

        // Ambient cover color glow at top
        var glow = new Rectangle(0, 0, Width, P(340));
        using (var lg = new LinearGradientBrush(glow, Color.FromArgb(light ? 65 : 88, accent), Color.FromArgb(0, accent), 90f))
            g.FillRectangle(lg, glow);

        // Header: Session pills + Open App button
        DrawHeader(g, accent, fg, fg2, light);

        // Cover art + soft drop shadow + optional live spectrum overlay
        int rad = P(14);
        ThemeAndGraphics.DrawSoftShadow(g, _cover, rad, layers: 4, offsetY: P(4), light);
        if (Media.Cover != null)
        {
            ThemeAndGraphics.FillBitmapRounded(g, Media.Cover, _cover, rad);
        }
        else
        {
            using var path = ThemeAndGraphics.RoundRect(_cover, rad);
            using var br = new SolidBrush(Color.FromArgb(55, accent));
            g.FillPath(br, path);
            TextRenderer.DrawText(g, "\uE8D6", _fIconHuge, _cover, accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        if (_bar.Settings.ShowVisualizer)
            DrawVisualizerOverlay(g, _cover, rad, accent);

        // Title (with optional marquee) & Artist
        DrawTitleAndArtist(g, fg, fg2);

        // Seekbar + hover time preview + timestamps
        DrawSeekBar(g, accent, fg, fg2, light);

        // Transport controls
        DrawTransport(g, accent, fg, fg2, light);

        // Volume controls + source label
        DrawVolume(g, accent, fg, fg2, light);

        // Subtle crisp outer border
        using var bp = new Pen(_bar.BorderCol, 1f);
        g.DrawRectangle(bp, 0, 0, Width - 1, Height - 1);
    }

    void DrawHeader(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        for (int i = 0; i < _sessionPills.Count; i++)
        {
            var (rect, s) = _sessionPills[i];
            bool active = s.IsCurrent;
            bool hover = _hoverSessionIdx == i;
            using var path = ThemeAndGraphics.RoundRect(rect, rect.Height / 2);
            Color fill = active
                ? Color.FromArgb(light ? 45 : 65, accent)
                : hover ? Color.FromArgb(light ? 26 : 36, fg) : Color.FromArgb(light ? 14 : 20, fg);
            using (var br = new SolidBrush(fill)) g.FillPath(br, path);
            if (active)
            {
                using var pen = new Pen(Color.FromArgb(130, accent), 1f);
                g.DrawPath(pen, path);
            }

            string label = (s.IsPlaying ? "▶ " : "") + s.DisplayName;
            TextRenderer.DrawText(g, label, _fTiny, rect, active ? fg : fg2,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        if (Media.HasSession)
        {
            if (_hoverBtn == 7)
            {
                using var br = new SolidBrush(Color.FromArgb(light ? 26 : 36, fg));
                g.FillEllipse(br, _openAppBtn);
            }
            TextRenderer.DrawText(g, "\uE8A7", _fIcon, _openAppBtn, fg2,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    void DrawVisualizerOverlay(Graphics g, Rectangle cover, int radius, Color accent)
    {
        bool any = false;
        for (int i = 0; i < _vizBands.Length; i++)
            if (_vizBands[i] > 0.01f) { any = true; break; }
        if (!any) return;

        var saved = g.Save();
        using var clipPath = ThemeAndGraphics.RoundRect(cover, radius);
        g.SetClip(clipPath);

        int overlayH = P(56);
        var scrim = new Rectangle(cover.X, cover.Bottom - overlayH, cover.Width, overlayH);
        using (var lg = new LinearGradientBrush(scrim, Color.FromArgb(0, 0, 0, 0), Color.FromArgb(150, 0, 0, 0), 90f))
            g.FillRectangle(lg, scrim);

        int count = _vizBands.Length;
        int padX = P(12);
        int availW = cover.Width - 2 * padX;
        int gap = Math.Max(2, P(3));
        int barW = Math.Max(3, (availW - gap * (count - 1)) / count);
        int totalW = barW * count + gap * (count - 1);
        int startX = cover.X + (cover.Width - totalW) / 2;
        int baseY = cover.Bottom - P(8);
        int maxH = P(38);

        Color brightAccent = ThemeAndGraphics.Mix(accent, Color.White, 0.35);
        for (int i = 0; i < count; i++)
        {
            int h = Math.Max(P(3), (int)(maxH * _vizBands[i]));
            var brRect = new Rectangle(startX + i * (barW + gap), baseY - h, barW, h);
            using var p = ThemeAndGraphics.RoundRect(brRect, barW / 2);
            using var br = new SolidBrush(Color.FromArgb(215, brightAccent));
            g.FillPath(br, p);
        }

        g.Restore(saved);
    }

    void DrawTitleAndArtist(Graphics g, Color fg, Color fg2)
    {
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.Left
               | TextFormatFlags.VerticalCenter | TextFormatFlags.NoClipping;

        if (_titleMarquee > 0.5f)
        {
            var saved = g.Save();
            g.SetClip(_title);
            var shifted = new Rectangle(_title.X - (int)_titleMarquee, _title.Y, _title.Width + (int)_titleMarquee + 300, _title.Height);
            TextRenderer.DrawText(g, Media.Title, _fTitle, shifted, fg,
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            g.Restore(saved);
        }
        else
        {
            TextRenderer.DrawText(g, Media.Title, _fTitle, _title, fg, tf);
        }

        string sub = string.IsNullOrEmpty(Media.AlbumTitle) || string.Equals(Media.AlbumTitle, Media.Title, StringComparison.OrdinalIgnoreCase)
            ? Media.Artist
            : string.IsNullOrEmpty(Media.Artist) ? Media.AlbumTitle : $"{Media.Artist} · {Media.AlbumTitle}";
        TextRenderer.DrawText(g, sub, _fArtist, _artist, fg2, tf);
    }

    void DrawSeekBar(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        double frac = 0;
        if (Media.Duration > TimeSpan.Zero)
            frac = _seeking ? _seekFrac : Math.Clamp(Media.CurrentPosition().TotalSeconds / Media.Duration.TotalSeconds, 0, 1);

        using (var track = ThemeAndGraphics.RoundRect(_prog, _prog.Height / 2))
        using (var br = new SolidBrush(Color.FromArgb(light ? 42 : 58, fg)))
            g.FillPath(br, track);

        if (Media.Duration > TimeSpan.Zero)
        {
            int fw = Math.Max(_prog.Height, (int)(_prog.Width * frac));
            using (var fill = ThemeAndGraphics.RoundRect(new Rectangle(_prog.X, _prog.Y, fw, _prog.Height), _prog.Height / 2))
            using (var br = new SolidBrush(accent))
                g.FillPath(br, fill);

            int kd = (_hoverProg || _seeking) ? P(13) : P(10);
            int kx = Math.Clamp(_prog.X + (int)(_prog.Width * frac), _prog.X, _prog.Right);
            using (var kb = new SolidBrush(fg))
                g.FillEllipse(kb, kx - kd / 2, _prog.Y + _prog.Height / 2 - kd / 2, kd, kd);

            var cur = TimeSpan.FromSeconds(Media.Duration.TotalSeconds * frac);
            TextRenderer.DrawText(g, ThemeAndGraphics.FormatTime(cur), _fSmall, _times, fg2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, ThemeAndGraphics.FormatTime(Media.Duration), _fSmall, _times, fg2,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            // Floating hover time preview pill
            if (_hoverProg && !_seeking)
            {
                var previewTime = TimeSpan.FromSeconds(Media.Duration.TotalSeconds * _hoverProgFrac);
                string txt = ThemeAndGraphics.FormatTime(previewTime);
                int tw = TextRenderer.MeasureText(txt, _fTiny, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding).Width + P(12);
                int th = P(18);
                int px = Math.Clamp(_hoverProgX - tw / 2, _prog.X, _prog.Right - tw);
                var pill = new Rectangle(px, _prog.Y - th - P(6), tw, th);
                using var p = ThemeAndGraphics.RoundRect(pill, P(5));
                using (var bg = new SolidBrush(light ? Color.FromArgb(235, 30, 30, 34) : Color.FromArgb(235, 245, 245, 248)))
                    g.FillPath(bg, p);
                TextRenderer.DrawText(g, txt, _fTiny, pill, light ? Color.White : Color.FromArgb(20, 20, 22),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
    }

    void DrawTransport(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

        // Shuffle
        DrawSecondaryToggleBtn(g, _shuffle, 5, "\uE8B1", Media.CanShuffle, Media.ShuffleActive, accent, fg, fg2, light, cf);

        // Prev & Next
        DrawMainBtn(g, _prev, 1, "\uE892", Media.CanSkipPrev, fg, fg2, light, cf);
        DrawMainBtn(g, _next, 3, "\uE893", Media.CanSkipNext, fg, fg2, light, cf);

        // Play / Pause
        var playFill = _hoverBtn == 2 ? ThemeAndGraphics.Mix(accent, light ? Color.Black : Color.White, 0.14) : accent;
        using (var br = new SolidBrush(playFill)) g.FillEllipse(br, _play);
        var glyph = playFill.GetBrightness() > 0.6f ? Color.FromArgb(24, 24, 24) : Color.White;
        TextRenderer.DrawText(g, Media.Playing ? "\uE769" : "\uE768", _fIconBig, _play, glyph, cf);

        // Repeat
        string repGlyph = Media.RepeatMode == MediaPlaybackAutoRepeatMode.Track ? "\uE8ED" : "\uE8EE";
        bool repActive = Media.RepeatMode != MediaPlaybackAutoRepeatMode.None;
        DrawSecondaryToggleBtn(g, _repeat, 6, repGlyph, Media.CanRepeat, repActive, accent, fg, fg2, light, cf);
    }

    void DrawMainBtn(Graphics g, Rectangle r, int id, string glyph, bool enabled, Color fg, Color fg2, bool light, TextFormatFlags cf)
    {
        if (_hoverBtn == id && enabled)
            using (var br = new SolidBrush(Color.FromArgb(light ? 26 : 36, fg))) g.FillEllipse(br, r);
        TextRenderer.DrawText(g, glyph, _fIconBig, r, enabled ? fg : Color.FromArgb(90, fg2), cf);
    }

    void DrawSecondaryToggleBtn(Graphics g, Rectangle r, int id, string glyph, bool enabled, bool active, Color accent, Color fg, Color fg2, bool light, TextFormatFlags cf)
    {
        if (_hoverBtn == id && enabled)
            using (var br = new SolidBrush(Color.FromArgb(light ? 26 : 36, fg))) g.FillEllipse(br, r);
        Color col = !enabled ? Color.FromArgb(70, fg2) : active ? accent : fg2;
        TextRenderer.DrawText(g, glyph, _fIcon, r, col, cf);
        if (active && enabled)
        {
            int dot = P(4);
            using var br = new SolidBrush(accent);
            g.FillEllipse(br, r.X + (r.Width - dot) / 2, r.Bottom - dot - P(1), dot, dot);
        }
    }

    void DrawVolume(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        string vi = _volValue <= 0.001f ? "\uE74F" : _volValue < 0.34f ? "\uE993" : _volValue < 0.67f ? "\uE994" : "\uE995";

        if (_hoverBtn == 4)
            using (var br = new SolidBrush(Color.FromArgb(light ? 26 : 36, fg))) g.FillEllipse(br, _volIcon);
        TextRenderer.DrawText(g, vi, _fIcon, _volIcon, _volValue <= 0.001f ? fg2 : fg, cf);

        using (var track = ThemeAndGraphics.RoundRect(_volSlider, _volSlider.Height / 2))
        using (var br = new SolidBrush(Color.FromArgb(light ? 42 : 58, fg)))
            g.FillPath(br, track);

        int vw = (int)(_volSlider.Width * _volValue);
        if (vw > 0)
        {
            using var fill = ThemeAndGraphics.RoundRect(new Rectangle(_volSlider.X, _volSlider.Y, Math.Max(_volSlider.Height, vw), _volSlider.Height), _volSlider.Height / 2);
            using var br = new SolidBrush(accent);
            g.FillPath(br, fill);
        }

        int vk = (_hoverVol || _dragVol) ? P(13) : P(11);
        using (var kb = new SolidBrush(fg))
            g.FillEllipse(kb, _volSlider.X + vw - vk / 2, _volSlider.Y + _volSlider.Height / 2 - vk / 2, vk, vk);

        TextRenderer.DrawText(g, $"{(int)Math.Round(_volValue * 100)}%", _fSmall, _volText, fg2,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        string target = _vol != null ? $"Громкость: {_vol.TargetLabel}" : "";
        TextRenderer.DrawText(g, target, _fTiny, _volTarget, Color.FromArgb(170, fg2),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    // ---------- Mouse Interaction ----------
    int HitButton(Point p) =>
        _prev.Contains(p) ? 1 :
        _play.Contains(p) ? 2 :
        _next.Contains(p) ? 3 :
        _volIcon.Contains(p) ? 4 :
        _shuffle.Contains(p) ? 5 :
        _repeat.Contains(p) ? 6 :
        (Media.HasSession && _openAppBtn.Contains(p)) ? 7 : 0;

    int HitSessionPill(Point p)
    {
        for (int i = 0; i < _sessionPills.Count; i++)
            if (_sessionPills[i].Rect.Contains(p)) return i;
        return -1;
    }

    double ProgFrac(int x) => Math.Clamp((x - _prog.X) / (double)Math.Max(1, _prog.Width), 0, 1);

    void SetVolFromX(int x)
    {
        float v = (float)Math.Clamp((x - _volSlider.X) / (double)Math.Max(1, _volSlider.Width), 0, 1);
        v = (float)Math.Round(v * 100f) / 100f;
        _volValue = v;
        _vol?.Set(v);
        Invalidate(_volHit);
        Invalidate(_volIcon);
        Invalidate(_volText);
    }

    void AdjustVolume(float delta)
    {
        if (_vol == null) return;
        _volValue = _vol.Adjust(delta);
        Invalidate(_volHit);
        Invalidate(_volIcon);
        Invalidate(_volText);
    }

    void ToggleMute()
    {
        if (_vol == null) return;
        _volValue = _vol.ToggleMute();
        Invalidate(_volHit);
        Invalidate(_volIcon);
        Invalidate(_volText);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        if (_progHit.Contains(e.Location) && Media.Duration > TimeSpan.Zero)
        {
            _seeking = true;
            _seekFrac = ProgFrac(e.X);
            Capture = true;
            Invalidate(Rectangle.Union(_progHit, _times));
        }
        else if (_volHit.Contains(e.Location))
        {
            _dragVol = true;
            Capture = true;
            SetVolFromX(e.X);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_seeking)
        {
            _seekFrac = ProgFrac(e.X);
            Invalidate(Rectangle.Union(_progHit, _times));
            return;
        }
        if (_dragVol)
        {
            SetVolFromX(e.X);
            return;
        }

        int h = HitButton(e.Location);
        int sp = HitSessionPill(e.Location);
        bool hp = _progHit.Contains(e.Location) && Media.Duration > TimeSpan.Zero;
        bool hv = _volHit.Contains(e.Location);
        bool hc = Media.HasSession && _cover.Contains(e.Location);

        Cursor = (h != 0 || sp >= 0 || hp || hv || hc) ? Cursors.Hand : Cursors.Default;

        bool progMoved = hp && Math.Abs(e.X - _hoverProgX) >= 2;
        if (hp)
        {
            _hoverProgFrac = ProgFrac(e.X);
            _hoverProgX = e.X;
        }

        if (h != _hoverBtn || sp != _hoverSessionIdx || hp != _hoverProg || hv != _hoverVol || progMoved)
        {
            _hoverBtn = h;
            _hoverSessionIdx = sp;
            _hoverProg = hp;
            _hoverVol = hv;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverBtn != 0 || _hoverSessionIdx != -1 || _hoverProg || _hoverVol)
        {
            _hoverBtn = 0;
            _hoverSessionIdx = -1;
            _hoverProg = false;
            _hoverVol = false;
            Invalidate();
        }
    }

    protected override async void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        Capture = false;

        if (_seeking)
        {
            _seeking = false;
            await Media.SeekAsync(_seekFrac);
            Invalidate();
            return;
        }
        if (_dragVol)
        {
            _dragVol = false;
            Invalidate();
            return;
        }

        int sp = HitSessionPill(e.Location);
        if (sp >= 0 && sp < _sessionPills.Count)
        {
            var chosen = _sessionPills[sp].Session;
            if (chosen.IsCurrent) Media.FocusSourceApp();
            else Media.SelectSessionByAumid(chosen.Aumid);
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
            case 7: Media.FocusSourceApp(); CloseSafe(); return;
        }

        if (Media.HasSession && _cover.Contains(e.Location))
        {
            Media.FocusSourceApp();
            CloseSafe();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        float step = _bar.Settings.VolumeStepPercent / 100f;
        AdjustVolume(e.Delta > 0 ? step : -step);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop(); _timer.Dispose();
            _anim.Stop(); _anim.Dispose();
            _fxTimer.Stop(); _fxTimer.Dispose();
            _viz.Dispose();
            _vol?.Dispose(); _vol = null;
            _fTitle.Dispose();
            _fArtist.Dispose();
            _fSmall.Dispose();
            _fTiny.Dispose();
            _fIcon.Dispose();
            _fIconBig.Dispose();
            _fIconHuge.Dispose();
        }
        base.Dispose(disposing);
    }
}
