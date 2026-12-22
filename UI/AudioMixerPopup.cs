using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TaskbarPlayer;

// Compact glass per-application WASAPI volume mixer popup attached to FlyoutForm
sealed class AudioMixerPopup : Form
{
    sealed class RowState
    {
        public string Key = "";
        public string DisplayName = "";
        public bool IsMaster;
        public bool IsActive;
        public float Volume;
        public float DisplayVolume;
        public bool IsMuted;
        public string ExePath = "";
        public Rectangle RowRect;
        public Rectangle IconRect;
        public Rectangle SliderRect;
        public Rectangle SliderHitRect;
        public Rectangle PctRect;
        public float HoverAnim;
    }

    readonly PlayerBar _bar;
    readonly FlyoutForm _ownerFlyout;
    readonly AudioMixerController _mixer = new();
    readonly Font _fTitle, _fApp, _fSmall, _fMono, _fIcon;
    readonly Dictionary<string, Bitmap?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    readonly List<RowState> _rows = new();
    bool _loading = true;
    int _loadSeq;
    int _scrollOffset;
    int _maxScroll;

    bool _lastLight;
    BackdropMode _lastBackdrop;
    bool _backdropActive;
    bool _forceClose;

    Rectangle _headerRect, _refreshRect, _closeRect, _listViewport;
    bool _hoverRefresh, _hoverClose;
    int _hoverRow = -1;
    int _hoverIconRow = -1;
    int _dragRow = -1;

    // Coalesced background volume writes so slider dragging never stalls the UI thread
    readonly object _writeLock = new();
    readonly Dictionary<string, float> _pendingWrites = new(StringComparer.OrdinalIgnoreCase);
    bool _writeWorkerBusy;

    readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 16 };
    readonly Stopwatch _animSw = new();

    public event Action? PopupClosed;

    float S => _bar.DeviceDpi / 96f;
    int P(float v) => (int)Math.Round(v * S);
    bool IsCrystalGlass => _backdropActive && _bar.Settings.Backdrop == BackdropMode.Glass;

    public AudioMixerPopup(PlayerBar bar, FlyoutForm ownerFlyout)
    {
        _bar = bar;
        _ownerFlyout = ownerFlyout;
        _lastLight = bar.Light;
        _lastBackdrop = bar.Settings.Backdrop;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = bar.Bg;

        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" }, 9.5f);
        _fApp = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" }, 8.75f);
        _fSmall = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Small", "Segoe UI" }, 8.25f);
        _fMono = ThemeAndGraphics.PickMonoFont(8.25f);
        _fIcon = ThemeAndGraphics.PickFont(new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 10f);

        _animTimer.Tick += OnAnimTick;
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

    public void ShowNear(Point anchorScreen, Rectangle flyoutBounds)
    {
        if (IsDisposed) return;

        if (IsHandleCreated && (_lastLight != _bar.Light || _lastBackdrop != _bar.Settings.Backdrop))
        {
            NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
            ApplyBackdrop();
        }
        else if (!IsHandleCreated)
        {
            BackColor = _bar.Bg;
        }

        _dragRow = -1;
        _hoverRow = -1;
        _hoverIconRow = -1;
        _scrollOffset = 0;

        LayoutAndPosition(anchorScreen, flyoutBounds);
        if (!Visible) Show();
        Activate();
        NativeMethods.SetForegroundWindow(Handle);
        ReloadAsync();
    }

    public void NotifyAudioDeviceChanged()
    {
        if (!IsDisposed && Visible)
            ReloadAsync();
    }

    public void ClosePopup()
    {
        if (IsDisposed || !Visible) return;
        _animTimer.Stop();
        _dragRow = -1;
        Hide();
        PopupClosed?.Invoke();
    }

    public void DisposePopup()
    {
        _forceClose = true;
        if (!IsDisposed) Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_forceClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            ClosePopup();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!IsDisposed && Visible)
            ClosePopup();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            ClosePopup();
        }
    }

    void ReloadAsync()
    {
        int seq = Interlocked.Increment(ref _loadSeq);
        _loading = _rows.Count == 0;
        Invalidate();

        _ = Task.Run(() =>
        {
            var entries = _mixer.Reload();
            if (IsDisposed || seq != Volatile.Read(ref _loadSeq)) return;
            try
            {
                if (!IsHandleCreated) return;
                BeginInvoke(() =>
                {
                    if (IsDisposed || seq != Volatile.Read(ref _loadSeq)) return;
                    _loading = false;
                    ApplyEntries(entries);
                });
            }
            catch { }
        });
    }

    void ApplyEntries(List<AudioMixerEntry> entries)
    {
        var oldAnim = new Dictionary<string, (float Disp, float Hov)>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _rows)
            oldAnim[r.Key] = (r.DisplayVolume, r.HoverAnim);

        _rows.Clear();
        foreach (var e in entries)
        {
            oldAnim.TryGetValue(e.Key, out var prev);
            _rows.Add(new RowState
            {
                Key = e.Key,
                DisplayName = e.DisplayName,
                IsMaster = e.IsMaster,
                IsActive = e.IsActive,
                Volume = e.Volume,
                DisplayVolume = oldAnim.ContainsKey(e.Key) ? prev.Disp : e.Volume,
                IsMuted = e.IsMuted,
                ExePath = e.ExePath,
                HoverAnim = prev.Hov
            });
        }

        Point anchor = new(Left + Width / 2, Bottom);
        LayoutAndPosition(anchor, _ownerFlyout.Bounds, keepHorizontal: true);
        EnsureAnimTimer();
        Invalidate();
    }

    void LayoutAndPosition(Point anchorScreen, Rectangle flyoutBounds, bool keepHorizontal = false)
    {
        int w = P(288);
        int pad = P(16);
        int headerH = P(40);
        int rowH = P(48);
        int visibleRows = Math.Clamp(Math.Max(1, _rows.Count), 1, 6);
        int listH = visibleRows * rowH;
        int totalH = headerH + listH + P(12);

        _headerRect = new Rectangle(0, 0, w, headerH);
        int btnSz = P(24);
        _closeRect = new Rectangle(w - pad - btnSz + P(4), (headerH - btnSz) / 2, btnSz, btnSz);
        _refreshRect = new Rectangle(_closeRect.Left - P(4) - btnSz, (headerH - btnSz) / 2, btnSz, btnSz);
        _listViewport = new Rectangle(0, headerH, w, listH);

        int contentH = _rows.Count * rowH;
        _maxScroll = Math.Max(0, contentH - listH);
        _scrollOffset = Math.Clamp(_scrollOffset, 0, _maxScroll);

        RebuildRowRects();

        var screen = Screen.FromRectangle(flyoutBounds);
        var wa = screen.WorkingArea;
        int gap = P(8);

        int x;
        int y;
        if (keepHorizontal && Visible)
        {
            x = Math.Clamp(Left, wa.Left + gap, Math.Max(wa.Left + gap, wa.Right - w - gap));
            y = Math.Clamp(Bottom - totalH, wa.Top + gap, Math.Max(wa.Top + gap, wa.Bottom - totalH - gap));
        }
        else
        {
            // Prefer sitting neatly beside the flyout if there's space, otherwise directly above the mixer button
            if (flyoutBounds.Right + gap + w <= wa.Right - gap)
            {
                x = flyoutBounds.Right + gap;
                y = Math.Clamp(flyoutBounds.Bottom - totalH, wa.Top + gap, Math.Max(wa.Top + gap, wa.Bottom - totalH - gap));
            }
            else if (flyoutBounds.Left - gap - w >= wa.Left + gap)
            {
                x = flyoutBounds.Left - gap - w;
                y = Math.Clamp(flyoutBounds.Bottom - totalH, wa.Top + gap, Math.Max(wa.Top + gap, wa.Bottom - totalH - gap));
            }
            else
            {
                x = Math.Clamp(anchorScreen.X - w / 2, wa.Left + gap, Math.Max(wa.Left + gap, wa.Right - w - gap));
                y = Math.Clamp(anchorScreen.Y - totalH - P(6), wa.Top + gap, Math.Max(wa.Top + gap, wa.Bottom - totalH - gap));
            }
        }

        Bounds = new Rectangle(x, y, w, totalH);
    }

    void RebuildRowRects()
    {
        int pad = P(16);
        int rowH = P(48);
        int iconSz = P(28);
        int y = _listViewport.Top - _scrollOffset;

        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            r.RowRect = new Rectangle(pad - P(8), y + P(2), Width - 2 * pad + P(16), rowH - P(4));
            r.IconRect = new Rectangle(pad, y + (rowH - iconSz) / 2, iconSz, iconSz);
            int rightX = Width - pad;
            int sx = r.IconRect.Right + P(12);
            int pctW = P(36);
            r.PctRect = new Rectangle(rightX - pctW, y + P(6), pctW, P(16));
            int sw = Math.Max(P(60), rightX - sx);
            int sy = y + P(28);
            r.SliderRect = new Rectangle(sx, sy, sw, P(4));
            r.SliderHitRect = Rectangle.Inflate(r.SliderRect, P(4), P(9));
            y += rowH;
        }
    }

    Bitmap? GetCachedAppIcon(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        if (_iconCache.TryGetValue(exePath, out var existing))
            return existing;

        Bitmap? bmp = null;
        try
        {
            if (File.Exists(exePath))
            {
                using var ico = Icon.ExtractAssociatedIcon(exePath);
                if (ico != null)
                {
                    int sz = P(18);
                    bmp = new Bitmap(sz, sz, PixelFormat.Format32bppPArgb);
                    using var g = Graphics.FromImage(bmp);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawIcon(ico, new Rectangle(0, 0, sz, sz));
                }
            }
        }
        catch { }

        _iconCache[exePath] = bmp;
        return bmp;
    }

    void QueueVolumeWrite(string key, float value)
    {
        bool start = false;
        lock (_writeLock)
        {
            _pendingWrites[key] = value;
            if (!_writeWorkerBusy)
            {
                _writeWorkerBusy = true;
                start = true;
            }
        }
        if (start)
            _ = Task.Run(DrainWritesWorker);
    }

    void DrainWritesWorker()
    {
        while (true)
        {
            KeyValuePair<string, float> next;
            lock (_writeLock)
            {
                if (_pendingWrites.Count == 0 || IsDisposed)
                {
                    _writeWorkerBusy = false;
                    return;
                }
                var en = _pendingWrites.GetEnumerator();
                en.MoveNext();
                next = en.Current;
                _pendingWrites.Remove(next.Key);
            }
            _mixer.SetVolume(next.Key, next.Value);
        }
    }

    void SetRowVolumeFromX(int idx, int x)
    {
        if (idx < 0 || idx >= _rows.Count) return;
        var r = _rows[idx];
        float v = (float)Math.Clamp((x - r.SliderRect.X) / (double)Math.Max(1, r.SliderRect.Width), 0, 1);
        v = (float)Math.Round(v * 100f) / 100f;
        r.Volume = v;
        r.IsMuted = v <= 0.001f;
        QueueVolumeWrite(r.Key, v);
        EnsureAnimTimer();
        Invalidate();
    }

    void ToggleRowMute(int idx)
    {
        if (idx < 0 || idx >= _rows.Count) return;
        var r = _rows[idx];
        string key = r.Key;
        _ = Task.Run(() =>
        {
            var (vol, muted) = _mixer.ToggleMute(key);
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed) return;
                    var row = _rows.Find(it => string.Equals(it.Key, key, StringComparison.OrdinalIgnoreCase));
                    if (row != null)
                    {
                        row.Volume = vol;
                        row.IsMuted = muted;
                        EnsureAnimTimer();
                        Invalidate();
                    }
                });
            }
            catch { }
        });
    }

    bool NeedsAnim()
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            float targetH = (_hoverRow == i || _dragRow == i) ? 1f : 0f;
            if (Math.Abs(r.HoverAnim - targetH) > 0.005f) return true;
            if (Math.Abs(r.DisplayVolume - r.Volume) > 0.002f) return true;
        }
        return false;
    }

    void EnsureAnimTimer()
    {
        if (NeedsAnim())
        {
            int interval = NativeMethods.GetFrameIntervalMs(Screen.FromControl(this));
            if (_animTimer.Interval != interval) _animTimer.Interval = interval;
            if (!_animTimer.Enabled)
            {
                _animSw.Restart();
                _animTimer.Start();
            }
        }
        else if (_animTimer.Enabled)
        {
            _animTimer.Stop();
        }
    }

    void OnAnimTick(object? sender, EventArgs e)
    {
        if (IsDisposed || !Visible) { _animTimer.Stop(); return; }
        float dt = Math.Clamp((float)_animSw.Elapsed.TotalSeconds, 0.001f, 0.05f);
        _animSw.Restart();
        float hK = 1f - MathF.Exp(-18f * dt);
        float vK = 1f - MathF.Exp(-24f * dt);
        bool dirty = false;

        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            float targetH = (_hoverRow == i || _dragRow == i) ? 1f : 0f;
            if (Math.Abs(r.HoverAnim - targetH) > 0.005f) { r.HoverAnim += (targetH - r.HoverAnim) * hK; dirty = true; }
            else if (r.HoverAnim != targetH) { r.HoverAnim = targetH; dirty = true; }

            if (Math.Abs(r.DisplayVolume - r.Volume) > 0.002f) { r.DisplayVolume += (r.Volume - r.DisplayVolume) * vK; dirty = true; }
            else if (r.DisplayVolume != r.Volume) { r.DisplayVolume = r.Volume; dirty = true; }
        }

        if (dirty) Invalidate();
        if (!NeedsAnim()) _animTimer.Stop();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        if (_closeRect.Contains(e.Location)) { ClosePopup(); return; }
        if (_refreshRect.Contains(e.Location)) { ReloadAsync(); return; }

        if (!_listViewport.Contains(e.Location)) return;

        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            if (r.IconRect.Contains(e.Location))
            {
                ToggleRowMute(i);
                return;
            }
            if (r.SliderHitRect.Contains(e.Location))
            {
                _dragRow = i;
                Capture = true;
                SetRowVolumeFromX(i, e.X);
                return;
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragRow >= 0)
        {
            SetRowVolumeFromX(_dragRow, e.X);
            return;
        }

        bool hr = _refreshRect.Contains(e.Location);
        bool hc = _closeRect.Contains(e.Location);
        int hRow = -1, hIcon = -1;
        if (_listViewport.Contains(e.Location))
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].RowRect.Contains(e.Location))
                {
                    hRow = i;
                    if (_rows[i].IconRect.Contains(e.Location)) hIcon = i;
                    break;
                }
            }
        }

        Cursor = (hr || hc || hIcon >= 0 || (hRow >= 0 && _rows[hRow].SliderHitRect.Contains(e.Location)))
            ? Cursors.Hand
            : Cursors.Default;

        if (hr != _hoverRefresh || hc != _hoverClose || hRow != _hoverRow || hIcon != _hoverIconRow)
        {
            _hoverRefresh = hr;
            _hoverClose = hc;
            _hoverRow = hRow;
            _hoverIconRow = hIcon;
            EnsureAnimTimer();
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragRow >= 0)
        {
            _dragRow = -1;
            Capture = false;
            EnsureAnimTimer();
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_dragRow >= 0) return;
        _hoverRefresh = false;
        _hoverClose = false;
        _hoverRow = -1;
        _hoverIconRow = -1;
        EnsureAnimTimer();
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        // Wheel over a row slider adjusts that app's volume directly; otherwise scrolls the list
        if (_hoverRow >= 0 && _hoverRow < _rows.Count)
        {
            var r = _rows[_hoverRow];
            float step = _bar.Settings.VolumeStepPercent / 100f;
            float next = (float)Math.Round(Math.Clamp(r.Volume + (e.Delta > 0 ? step : -step), 0f, 1f) * 100f) / 100f;
            r.Volume = next;
            r.IsMuted = next <= 0.001f;
            QueueVolumeWrite(r.Key, next);
            EnsureAnimTimer();
            Invalidate();
            return;
        }

        if (_maxScroll > 0)
        {
            _scrollOffset = Math.Clamp(_scrollOffset - Math.Sign(e.Delta) * P(32), 0, _maxScroll);
            RebuildRowRects();
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        Color accent = _bar.Accent, fg = _bar.Fg, fg2 = _bar.Fg2;
        bool light = _bar.Light;
        bool glass = IsCrystalGlass;
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

        if (glass)
            ThemeAndGraphics.DrawCrystalGlassOverlay(g, new Rectangle(0, 0, Width, Height), light);

        // Header title + Refresh & Close icons (quiet neutral chrome)
        var titleR = new Rectangle(P(16), 0, _refreshRect.Left - P(20), _headerRect.Height);
        ThemeAndGraphics.DrawText(g, Strings.AudioMixerTitle, _fTitle, titleR, fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
            _backdropActive, light);

        void DrawHdrIcon(Rectangle r, string glyph, bool hov)
        {
            if (hov)
            {
                using var p = ThemeAndGraphics.RoundRect(r, P(6));
                using var br = new SolidBrush(Color.FromArgb(light ? 20 : 24, fg));
                g.FillPath(br, p);
            }
            ThemeAndGraphics.DrawText(g, glyph, _fIcon, r, hov ? fg : fg2, cf, _backdropActive, light);
        }
        DrawHdrIcon(_refreshRect, "\uE72C", _hoverRefresh);
        DrawHdrIcon(_closeRect, "\uE711", _hoverClose);

        using (var sepPen = new Pen(Color.FromArgb(light ? 18 : 22, fg), 1f))
            g.DrawLine(sepPen, P(16), _headerRect.Bottom - 1, Width - P(16), _headerRect.Bottom - 1);

        if (_loading || _rows.Count == 0)
        {
            ThemeAndGraphics.DrawText(g, _loading ? Strings.AudioMixerLoading : Strings.AudioMixerEmpty, _fSmall, _listViewport, fg2, cf, _backdropActive, light);
            ThemeAndGraphics.DrawGlassBorder(g, new Rectangle(0, 0, Width, Height), P(8), light, glass);
            return;
        }

        var saved = g.Save();
        g.SetClip(_listViewport);

        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            if (r.RowRect.Bottom < _listViewport.Top || r.RowRect.Top > _listViewport.Bottom)
                continue;

            if (r.HoverAnim > 0.02f)
            {
                using var rp = ThemeAndGraphics.RoundRect(r.RowRect, P(6));
                using var rbr = new SolidBrush(Color.FromArgb((int)Math.Round((light ? 12 : 16) * r.HoverAnim), fg));
                g.FillPath(rbr, rp);
            }

            // Icon box (click to mute/unmute)
            bool iconHov = _hoverIconRow == i;
            using (var ip = ThemeAndGraphics.RoundRect(r.IconRect, P(6)))
            {
                int ia = iconHov ? (light ? 24 : 30) : (light ? 12 : 16);
                using var ibr = new SolidBrush(Color.FromArgb(ia, fg));
                g.FillPath(ibr, ip);
            }

            Bitmap? appBmp = !r.IsMaster ? GetCachedAppIcon(r.ExePath) : null;
            if (appBmp != null && !r.IsMuted)
            {
                int ix = r.IconRect.X + (r.IconRect.Width - appBmp.Width) / 2;
                int iy = r.IconRect.Y + (r.IconRect.Height - appBmp.Height) / 2;
                ThemeAndGraphics.BlitPixelExact(g, appBmp, ix, iy);
            }
            else
            {
                string glyph = r.IsMuted ? "\uE74F" : (r.IsMaster ? "\uE7F5" : "\uE8D6");
                Color ic = r.IsMuted ? fg2 : (r.IsMaster ? accent : fg);
                ThemeAndGraphics.DrawText(g, glyph, _fIcon, r.IconRect, ic, cf, _backdropActive, light);
            }

            // App name + live dot + tabular mono volume %
            int nameX = r.SliderRect.X;
            if (!r.IsMaster && r.IsActive)
            {
                int dot = P(5);
                Color dotCol = light ? Color.FromArgb(24, 148, 72) : Color.FromArgb(72, 206, 124);
                using var dbr = new SolidBrush(dotCol);
                g.FillEllipse(dbr, nameX, r.PctRect.Y + (r.PctRect.Height - dot) / 2, dot, dot);
                nameX += dot + P(6);
            }
            var nameR = new Rectangle(nameX, r.PctRect.Y, Math.Max(20, r.PctRect.Left - nameX - P(4)), r.PctRect.Height);
            ThemeAndGraphics.DrawText(g, r.DisplayName, _fApp, nameR, r.IsMuted ? fg2 : fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
                _backdropActive, light);

            float shown = Math.Clamp(r.DisplayVolume, 0f, 1f);
            ThemeAndGraphics.DrawText(g, $"{(int)Math.Round(shown * 100)}%", _fMono, r.PctRect, fg2,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);

            // Clean single-color slider track + fill + hover thumb (no gradients, no halos)
            float th = (3.5f + 1.5f * r.HoverAnim) * S;
            float cy = r.SliderRect.Y + r.SliderRect.Height * 0.5f;
            var trackRect = new RectangleF(r.SliderRect.X, cy - th * 0.5f, r.SliderRect.Width, th);
            using (var tp = RoundRectF(trackRect, th * 0.5f))
            using (var tbr = new SolidBrush(Color.FromArgb(light ? 28 : 36, fg)))
                g.FillPath(tbr, tp);

            float fw = trackRect.Width * shown;
            if (fw > 0.5f)
            {
                var fillRect = new RectangleF(trackRect.X, trackRect.Y, Math.Max(th, fw), th);
                using var fp = RoundRectF(fillRect, th * 0.5f);
                Color fillCol = r.IsMaster ? accent : Color.FromArgb(light ? 200 : 215, fg);
                using var fbr = new SolidBrush(fillCol);
                g.FillPath(fbr, fp);
            }

            float kx = Math.Clamp(trackRect.X + fw, trackRect.X, trackRect.Right);
            float kd = (8f + 3f * r.HoverAnim) * S;
            using (var kbr = new SolidBrush(r.IsMuted ? fg2 : fg))
                g.FillEllipse(kbr, kx - kd * 0.5f, cy - kd * 0.5f, kd, kd);
        }

        g.Restore(saved);
        ThemeAndGraphics.DrawGlassBorder(g, new Rectangle(0, 0, Width, Height), P(8), light, glass);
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Stop();
            _animTimer.Dispose();
            _mixer.Dispose();
            foreach (var b in _iconCache.Values) b?.Dispose();
            _iconCache.Clear();
            _fTitle.Dispose();
            _fApp.Dispose();
            _fSmall.Dispose();
            _fMono.Dispose();
            _fIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
