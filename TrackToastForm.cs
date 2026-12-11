using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TaskbarPlayer;

/// <summary>
/// Non-activating, click-through Windows 11 glass corner toast for:
/// 1) Now Playing track change notifications (2.6s), and
/// 2) Per-app player volume OSD when adjusting music volume via global hotkeys in fullscreen/games (1.5s).
/// Reuses a single HWND and stops all timers when hidden (0% idle CPU).
/// </summary>
sealed class TrackToastForm : Form
{
    enum ToastMode { Track, Volume }

    readonly PlayerBar _bar;
    readonly Font _fTitle, _fSub, _fMeta, _fIcon;

    ToastMode _mode = ToastMode.Track;
    bool _lastLight;
    BackdropMode _lastBackdrop;
    bool _backdropActive;

    // Track toast content
    string _trackKey = "";
    string _title = "";
    string _artist = "";
    string _appName = "";
    Bitmap? _coverRounded;
    Bitmap? _coverSrc;
    int _coverSize;

    // Volume OSD content
    string _volLabel = "";
    float _volTarget;
    float _volDisplay;
    bool _volInit;

    // Animation state (slide-in -> hold -> slide-out)
    readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 16 };
    readonly Stopwatch _sw = new();
    int _targetX, _targetY, _slidePx;
    long _showStartTick;
    long _holdUntilTick;
    long _holdDurationMs = 2600;
    bool _hiding;
    float _animProgress; // 0 = offscreen, 1 = resting at target

    float S => _bar.DeviceDpi / 96f;
    int P(float v) => (int)Math.Round(v * S);
    bool IsCrystalGlass => _backdropActive && _bar.Settings.Backdrop == BackdropMode.Glass;

    public TrackToastForm(PlayerBar bar)
    {
        _bar = bar;
        _lastLight = bar.Light;
        _lastBackdrop = bar.Settings.Backdrop;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = bar.Bg;

        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" }, 10f);
        _fSub = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 8.75f);
        _fMeta = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Small Semibold", "Segoe UI Semibold", "Segoe UI" }, 7.75f);
        _fIcon = ThemeAndGraphics.PickFont(new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 13f);

        _animTimer.Tick += OnAnimTick;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW
                        | NativeMethods.WS_EX_NOACTIVATE
                        | NativeMethods.WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.ApplyWindowCorners(Handle, hideBorder: true);
        NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
        ApplyBackdrop();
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
        _lastLight = _bar.Light;
        _lastBackdrop = _bar.Settings.Backdrop;
        _backdropActive = NativeMethods.ApplySystemBackdrop(Handle, _lastBackdrop, _lastLight);
        BackColor = _backdropActive ? Color.Black : _bar.Bg;
    }

    void SyncThemeIfNeeded()
    {
        if (IsHandleCreated && (_lastLight != _bar.Light || _lastBackdrop != _bar.Settings.Backdrop))
        {
            NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
            ApplyBackdrop();
        }
        else if (!IsHandleCreated)
        {
            BackColor = _bar.Bg;
        }
    }

    Rectangle ComputeCornerBounds(int w, int h)
    {
        var screen = GetTargetScreen();
        var wa = screen.WorkingArea;
        int margin = P(16);
        int x = Math.Max(wa.Left + margin, wa.Right - w - margin);
        int y = Math.Max(wa.Top + margin, wa.Bottom - h - margin);
        return new Rectangle(x, y, w, h);
    }

    Screen GetTargetScreen()
    {
        int idx = _bar.Settings.MonitorIndex;
        var screens = Screen.AllScreens;
        if (idx >= 0 && idx < screens.Length) return screens[idx];
        return Screen.PrimaryScreen ?? Screen.FromPoint(Cursor.Position);
    }

    public void ShowTrack(string trackKey, string title, string artist, string appName, Bitmap? cover)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(title)) return;

        bool wasVisibleSameMode = Visible && !_hiding && _mode == ToastMode.Track;
        _mode = ToastMode.Track;
        _trackKey = trackKey;
        _title = title;
        _artist = artist;
        _appName = appName;
        UpdateRoundedCover(cover);
        _holdDurationMs = 2600;

        PresentToast(P(320), P(74), wasVisibleSameMode);
    }

    public void UpdateCoverIfShowing(string trackKey, Bitmap? cover)
    {
        if (IsDisposed || !Visible || _mode != ToastMode.Track) return;
        if (!string.Equals(_trackKey, trackKey, StringComparison.Ordinal)) return;
        UpdateRoundedCover(cover);
        Invalidate();
    }

    public void ShowVolume(string label, float volume)
    {
        if (IsDisposed) return;

        bool wasVisibleSameMode = Visible && !_hiding && _mode == ToastMode.Volume;
        _mode = ToastMode.Volume;
        _volLabel = string.IsNullOrWhiteSpace(label) ? Strings.SystemVolume : label;
        _volTarget = Math.Clamp(volume, 0f, 1f);
        if (!wasVisibleSameMode || !_volInit)
        {
            _volDisplay = _volTarget;
            _volInit = true;
        }
        _holdDurationMs = 1500;

        PresentToast(P(268), P(62), wasVisibleSameMode);
    }

    void PresentToast(int w, int h, bool keepCurrentPosition)
    {
        SyncThemeIfNeeded();

        var target = ComputeCornerBounds(w, h);
        _targetX = target.X;
        _targetY = target.Y;
        _slidePx = P(28);
        _hiding = false;
        _showStartTick = Environment.TickCount64;
        _holdUntilTick = _showStartTick + _holdDurationMs;

        bool useSolidFade = !_backdropActive;
        if (!keepCurrentPosition || !Visible)
        {
            _animProgress = 0f;
            if (useSolidFade) Opacity = 0.0;
            else if (Opacity < 1.0) Opacity = 1.0;
            Bounds = new Rectangle(_targetX + _slidePx, _targetY, w, h);
            Show();
        }
        else if (Size.Width != w || Size.Height != h)
        {
            Bounds = new Rectangle(_targetX, _targetY, w, h);
        }

        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        _sw.Restart();
        if (!_animTimer.Enabled) _animTimer.Start();
        Invalidate();
    }

    void UpdateRoundedCover(Bitmap? src)
    {
        int size = P(52);
        if (src == null || size <= 0)
        {
            _coverSrc = null;
            _coverRounded?.Dispose();
            _coverRounded = null;
            return;
        }
        if (_coverRounded != null && ReferenceEquals(_coverSrc, src) && _coverSize == size)
            return;

        if (_coverRounded == null || _coverRounded.Width != size || _coverRounded.Height != size)
        {
            _coverRounded?.Dispose();
            _coverRounded = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        }
        _coverSrc = src;
        _coverSize = size;

        using var cg = Graphics.FromImage(_coverRounded);
        cg.Clear(Color.Transparent);
        cg.SmoothingMode = SmoothingMode.AntiAlias;
        cg.PixelOffsetMode = PixelOffsetMode.HighQuality;
        cg.InterpolationMode = InterpolationMode.HighQualityBilinear;
        ThemeAndGraphics.FillBitmapRounded(cg, src, new Rectangle(0, 0, size, size), P(9));
    }

    void OnAnimTick(object? sender, EventArgs e)
    {
        if (IsDisposed || !Visible) { _animTimer.Stop(); return; }

        float dt = Math.Clamp((float)_sw.Elapsed.TotalSeconds, 0.001f, 0.05f);
        _sw.Restart();
        long now = Environment.TickCount64;

        if (!_hiding && now >= _holdUntilTick)
            _hiding = true;

        bool moved = false;
        if (!_hiding)
        {
            if (_animProgress < 1f)
            {
                _animProgress = Math.Min(1f, _animProgress + dt / 0.19f);
                moved = true;
            }
        }
        else
        {
            _animProgress = Math.Max(0f, _animProgress - dt / 0.17f);
            moved = true;
            if (_animProgress <= 0.001f)
            {
                _animTimer.Stop();
                _hiding = false;
                _volInit = false;
                Hide();
                return;
            }
        }

        if (moved)
        {
            float eased = _hiding
                ? _animProgress * _animProgress
                : 1f - MathF.Pow(1f - _animProgress, 3f);
            int curX = _targetX + (int)Math.Round(_slidePx * (1f - eased));
            if (Left != curX || Top != _targetY)
                Location = new Point(curX, _targetY);
            if (!_backdropActive)
                Opacity = eased;
        }

        if (_mode == ToastMode.Volume)
        {
            float vDiff = _volTarget - _volDisplay;
            if (Math.Abs(vDiff) > 0.002f)
            {
                _volDisplay += vDiff * (1f - MathF.Exp(-20f * dt));
                Invalidate();
            }
            else if (_volDisplay != _volTarget)
            {
                _volDisplay = _volTarget;
                Invalidate();
            }
        }
        else if (!_hiding)
        {
            // Refresh subtle bottom lifetime progress strip
            Invalidate(new Rectangle(0, Height - P(5), Width, P(5)));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        Color accent = _bar.Accent, accent2 = _bar.Accent2, fg = _bar.Fg, fg2 = _bar.Fg2;
        bool light = _bar.Light;
        bool crystalGlass = IsCrystalGlass;

        // Ambient blurred cover backdrop in Track mode
        if (_mode == ToastMode.Track && _bar.Settings.BlurredCoverBackdrop && _coverSrc != null)
            ThemeAndGraphics.DrawBlurredCoverBackdrop(g, _coverSrc, new Rectangle(0, 0, Width, Height), light, _backdropActive);

        // Soft left accent tint
        var tintRect = new Rectangle(0, 0, Math.Min(Width, P(170)), Height);
        using (var lg = new LinearGradientBrush(tintRect, Color.FromArgb(light ? 24 : 36, accent), Color.FromArgb(0, accent), 0f))
            g.FillRectangle(lg, tintRect);

        if (crystalGlass)
            ThemeAndGraphics.DrawCrystalGlassOverlay(g, new Rectangle(0, 0, Width, Height), light);

        if (_mode == ToastMode.Track)
            DrawTrackToast(g, accent, accent2, fg, fg2, light);
        else
            DrawVolumeToast(g, accent, accent2, fg, fg2, light);

        ThemeAndGraphics.DrawGlassBorder(g, new Rectangle(0, 0, Width, Height), P(8), accent, light, crystalGlass);
    }

    void DrawTrackToast(Graphics g, Color accent, Color accent2, Color fg, Color fg2, bool light)
    {
        int pad = P(11);
        int cs = P(52);
        var coverRect = new Rectangle(pad, (Height - cs) / 2, cs, cs);

        if (_coverRounded != null)
        {
            ThemeAndGraphics.BlitPixelExact(g, _coverRounded, coverRect.X, coverRect.Y);
        }
        else
        {
            using var p = ThemeAndGraphics.RoundRect(coverRect, P(9));
            using var br = new LinearGradientBrush(coverRect, Color.FromArgb(72, accent), Color.FromArgb(42, accent2), 135f);
            g.FillPath(br, p);
            ThemeAndGraphics.DrawText(g, "\uE8D6", _fIcon, coverRect, accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);
        }

        int tx = coverRect.Right + P(11);
        int tw = Math.Max(40, Width - tx - pad);
        int dotSz = P(5);
        int metaY = coverRect.Y + P(1);
        using (var dbr = new SolidBrush(ThemeAndGraphics.Mix(accent, Color.LimeGreen, 0.3)))
            g.FillEllipse(dbr, tx, metaY + P(4), dotSz, dotSz);

        var metaRect = new Rectangle(tx + dotSz + P(5), metaY, Math.Max(20, tw - dotSz - P(5)), P(13));
        string appLabel = string.IsNullOrEmpty(_appName) ? "MicroBeat" : _appName;
        ThemeAndGraphics.DrawText(g, appLabel, _fMeta, metaRect, ThemeAndGraphics.Mix(accent, fg, light ? 0.3 : 0.45),
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
            _backdropActive, light);

        var titleRect = new Rectangle(tx, metaRect.Bottom + P(1), tw, P(19));
        ThemeAndGraphics.DrawText(g, _title, _fTitle, titleRect, fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
            _backdropActive, light, dropShadow: true);

        if (!string.IsNullOrEmpty(_artist))
        {
            var artistRect = new Rectangle(tx, titleRect.Bottom, tw, P(17));
            ThemeAndGraphics.DrawText(g, _artist, _fSub, artistRect, fg2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
                _backdropActive, light);
        }

        // Subtle shrinking bottom lifetime bar
        if (!_hiding && _holdDurationMs > 0)
        {
            float frac = 1f - Math.Clamp((Environment.TickCount64 - _showStartTick) / (float)_holdDurationMs, 0f, 1f);
            int barW = (int)Math.Round((Width - P(16)) * frac);
            if (barW > 2)
            {
                using var br = new SolidBrush(Color.FromArgb(light ? 130 : 165, accent));
                g.FillRectangle(br, P(8), Height - P(3), barW, P(2));
            }
        }
    }

    void DrawVolumeToast(Graphics g, Color accent, Color accent2, Color fg, Color fg2, bool light)
    {
        float vol = Math.Clamp(_volDisplay, 0f, 1f);
        string glyph = vol <= 0.001f ? "\uE74F" : vol < 0.34f ? "\uE993" : vol < 0.67f ? "\uE994" : "\uE995";

        int pad = P(12);
        int icSz = P(34);
        var icRect = new Rectangle(pad, (Height - icSz) / 2, icSz, icSz);
        using (var br = new SolidBrush(Color.FromArgb(light ? 26 : 36, accent)))
            g.FillEllipse(br, icRect);
        ThemeAndGraphics.DrawText(g, glyph, _fIcon, icRect, vol <= 0.001f ? fg2 : accent,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);

        int rx = icRect.Right + P(10);
        int rw = Math.Max(40, Width - rx - pad);
        int topY = P(12);
        int pctW = P(38);
        var lblRect = new Rectangle(rx, topY, Math.Max(20, rw - pctW - P(4)), P(17));
        var pctRect = new Rectangle(rx + rw - pctW, topY, pctW, P(17));

        ThemeAndGraphics.DrawText(g, _volLabel, _fTitle, lblRect, fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
            _backdropActive, light, dropShadow: true);
        ThemeAndGraphics.DrawText(g, $"{(int)Math.Round(vol * 100)}%", _fSub, pctRect, fg2,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
            _backdropActive, light);

        int barH = Math.Max(5, P(5));
        var barRect = new Rectangle(rx, Height - P(17), rw, barH);
        using (var tp = ThemeAndGraphics.RoundRect(barRect, barH / 2))
        using (var tbr = new SolidBrush(Color.FromArgb(light ? 42 : 56, fg)))
            g.FillPath(tbr, tp);

        int fw = (int)Math.Round(barRect.Width * vol);
        if (fw > 0)
        {
            var fillRect = new Rectangle(barRect.X, barRect.Y, Math.Max(barH, fw), barH);
            using var fp = ThemeAndGraphics.RoundRect(fillRect, barH / 2);
            using var fbr = new LinearGradientBrush(barRect, accent, ThemeAndGraphics.Mix(accent, accent2, 0.35), 0f);
            g.FillPath(fbr, fp);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Stop();
            _animTimer.Dispose();
            _coverRounded?.Dispose();
            _coverRounded = null;
            _coverSrc = null;
            _fTitle.Dispose();
            _fSub.Dispose();
            _fMeta.Dispose();
            _fIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
