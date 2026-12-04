using System.Drawing.Drawing2D;

namespace TaskbarPlayer;

/// <summary>
/// Native Windows 11 Fluent settings & appearance window with instant live preview.
/// Replaces fragile multi-level cascading WinForms context submenus.
/// </summary>
sealed class SettingsForm : Form
{
    readonly PlayerBar _bar;
    AppSettings S => _bar.Settings;

    readonly Font _fTitle, _fLabel, _fPill, _fIcon;
    bool _lastLight;

    // Hit-testable interactive elements rebuilt on layout/state change
    sealed record PillHit(Rectangle Rect, string Label, bool Selected, Action OnClick);
    sealed record ToggleHit(Rectangle RowRect, Rectangle SwitchRect, string Label, bool Value, Action OnToggle);
    sealed record RowLabel(Rectangle Rect, string Text);

    readonly List<PillHit> _pills = new();
    readonly List<ToggleHit> _toggles = new();
    readonly List<RowLabel> _labels = new();
    Rectangle _headerRect, _closeBtnRect, _dividerRect;

    int _hoverPill = -1;
    int _hoverToggle = -1;
    bool _hoverClose;

    // Window drag by custom header
    bool _dragging;
    Point _dragStartScreen;
    Point _dragStartWin;

    float DpiScale => DeviceDpi / 96f;
    int P(float v) => (int)Math.Round(v * DpiScale);

    public SettingsForm(PlayerBar bar)
    {
        _bar = bar;
        _lastLight = bar.Light;

        Text = "MicroBeat — " + Strings.SettingsWindowTitle;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = bar.Bg;

        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Semibold", "Segoe UI" }, 11.5f);
        _fLabel = ThemeAndGraphics.PickFont(new[] { "Segoe UI Semibold", "Segoe UI" }, 8.75f);
        _fPill = ThemeAndGraphics.PickFont(new[] { "Segoe UI" }, 8.5f);
        _fIcon = ThemeAndGraphics.PickFont(new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 9.5f);

        _bar.ThemeOrSettingChanged += OnParentUpdated;
        _bar.LanguageChanged += OnParentUpdated;
        _bar.AccentChanged += OnAccentUpdated;

        RebuildLayout(resizeForm: true);
        PositionOnCurrentScreen();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.ApplyWindowCorners(Handle, hideBorder: false);
        NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        RebuildLayout(resizeForm: true);
        Invalidate();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _bar.ThemeOrSettingChanged -= OnParentUpdated;
        _bar.LanguageChanged -= OnParentUpdated;
        _bar.AccentChanged -= OnAccentUpdated;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
            Close();
    }

    void OnParentUpdated()
    {
        if (IsDisposed) return;
        BackColor = _bar.Bg;
        Text = "MicroBeat — " + Strings.SettingsWindowTitle;
        if (IsHandleCreated && _lastLight != _bar.Light)
        {
            _lastLight = _bar.Light;
            NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
        }
        RebuildLayout(resizeForm: false);
        Invalidate();
    }

    void OnAccentUpdated()
    {
        if (!IsDisposed) Invalidate();
    }

    void PositionOnCurrentScreen()
    {
        var screen = Screen.FromPoint(Cursor.Position);
        var wa = screen.WorkingArea;
        int x = Math.Clamp(wa.Left + (wa.Width - Width) / 2, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - Width - 8));
        int y = Math.Clamp(wa.Top + (wa.Height - Height) / 2, wa.Top + 8, Math.Max(wa.Top + 8, wa.Bottom - Height - 8));
        Location = new Point(x, y);
    }

    void RebuildLayout(bool resizeForm)
    {
        _pills.Clear();
        _toggles.Clear();
        _labels.Clear();

        int w = P(430);
        int pad = P(20);
        int contentW = w - 2 * pad;

        // Header
        int headerH = P(44);
        _headerRect = new Rectangle(0, 0, w, headerH);
        int closeSize = P(28);
        _closeBtnRect = new Rectangle(w - pad + P(4) - closeSize, (headerH - closeSize) / 2, closeSize, closeSize);

        int y = headerH + P(6);

        void AddOptionRow(string title, (string Text, bool Selected, Action OnClick)[] options)
        {
            int lblH = P(16);
            _labels.Add(new RowLabel(new Rectangle(pad, y, contentW, lblH), title));
            y += lblH + P(4);

            int pillH = P(27);
            int gap = P(6);
            int count = options.Length;
            int pillW = (contentW - gap * (count - 1)) / count;
            for (int i = 0; i < count; i++)
            {
                int px = pad + i * (pillW + gap);
                int actualW = (i == count - 1) ? (pad + contentW - px) : pillW;
                var rect = new Rectangle(px, y, actualW, pillH);
                _pills.Add(new PillHit(rect, options[i].Text, options[i].Selected, options[i].OnClick));
            }
            y += pillH + P(9);
        }

        // 1. Taskbar position
        AddOptionRow(Strings.TaskbarPosition, new (string, bool, Action)[]
        {
            (Strings.PositionLeft, S.PositionMode == BarPositionMode.Left, () => ApplyPosition(BarPositionMode.Left)),
            (Strings.PositionAfterStart, S.PositionMode == BarPositionMode.LeftAfterStart, () => ApplyPosition(BarPositionMode.LeftAfterStart)),
            (Strings.PositionBeforeTray, S.PositionMode == BarPositionMode.RightBeforeTray, () => ApplyPosition(BarPositionMode.RightBeforeTray)),
            (Strings.PositionCustom, S.PositionMode == BarPositionMode.Custom, () => ApplyPosition(BarPositionMode.Custom))
        });

        // 2. Monitor (shown when multiple screens exist or non-primary selected)
        var screens = Screen.AllScreens;
        if (screens.Length > 1 || S.MonitorIndex >= 0)
        {
            var monOpts = new List<(string, bool, Action)>
            {
                (Strings.MonitorPrimary, S.MonitorIndex == -1, () => ApplyMonitor(-1))
            };
            for (int i = 0; i < Math.Min(screens.Length, 4); i++)
            {
                int idx = i;
                monOpts.Add((Strings.MonitorShort(i + 1), S.MonitorIndex == idx, () => ApplyMonitor(idx)));
            }
            AddOptionRow(Strings.Monitor, monOpts.ToArray());
        }

        // 3. Width
        AddOptionRow(Strings.WidgetWidth, new (string, bool, Action)[]
        {
            ("280 px", S.BarWidth == 280, () => ApplyWidth(280)),
            ("360 px", S.BarWidth == 360, () => ApplyWidth(360)),
            ("440 px", S.BarWidth == 440, () => ApplyWidth(440))
        });

        // 4. Vertical margin
        AddOptionRow(Strings.VerticalMargin, new (string, bool, Action)[]
        {
            ("0 px", S.VerticalMargin == 0, () => ApplyMargin(0)),
            ("3 px", S.VerticalMargin == 3, () => ApplyMargin(3)),
            ("5 px", S.VerticalMargin == 5, () => ApplyMargin(5)),
            ("8 px", S.VerticalMargin == 8, () => ApplyMargin(8))
        });

        // 5. Theme
        AddOptionRow(Strings.Theme, new (string, bool, Action)[]
        {
            (Strings.ThemeSystem, S.Theme == ThemeOverride.System, () => ApplyTheme(ThemeOverride.System)),
            (Strings.ThemeDark, S.Theme == ThemeOverride.Dark, () => ApplyTheme(ThemeOverride.Dark)),
            (Strings.ThemeLight, S.Theme == ThemeOverride.Light, () => ApplyTheme(ThemeOverride.Light))
        });

        // 6. Window backdrop
        if (NativeMethods.IsBackdropSupported)
        {
            AddOptionRow(Strings.WindowBackdrop, new (string, bool, Action)[]
            {
                (Strings.BackdropAcrylic, S.Backdrop == BackdropMode.Acrylic, () => ApplyBackdrop(BackdropMode.Acrylic)),
                (Strings.BackdropMica, S.Backdrop == BackdropMode.Mica, () => ApplyBackdrop(BackdropMode.Mica)),
                (Strings.BackdropSolid, S.Backdrop == BackdropMode.Solid, () => ApplyBackdrop(BackdropMode.Solid))
            });
        }

        // 7. Volume step & Language side-by-side or stacked cleanly
        AddOptionRow(Strings.VolumeStep, new (string, bool, Action)[]
        {
            ("2%", S.VolumeStepPercent == 2, () => ApplyVolumeStep(2)),
            ("5%", S.VolumeStepPercent == 5, () => ApplyVolumeStep(5)),
            ("10%", S.VolumeStepPercent == 10, () => ApplyVolumeStep(10))
        });

        AddOptionRow(Strings.Language, new (string, bool, Action)[]
        {
            (Strings.LanguageSystem, S.Language == AppLanguage.System, () => ApplyLanguage(AppLanguage.System)),
            ("English", S.Language == AppLanguage.English, () => ApplyLanguage(AppLanguage.English)),
            ("Русский", S.Language == AppLanguage.Russian, () => ApplyLanguage(AppLanguage.Russian))
        });

        // Divider before toggles
        _dividerRect = new Rectangle(pad, y + P(2), contentW, 1);
        y += P(10);

        void AddToggleRow(string label, bool val, Action onToggle)
        {
            int rowH = P(29);
            int swW = P(38), swH = P(19);
            var rowRect = new Rectangle(pad - P(6), y, contentW + P(12), rowH);
            var swRect = new Rectangle(pad + contentW - swW, y + (rowH - swH) / 2, swW, swH);
            _toggles.Add(new ToggleHit(rowRect, swRect, label, val, onToggle));
            y += rowH + P(2);
        }

        AddToggleRow(Strings.DynamicAccent, S.DynamicAccent, () =>
        {
            S.DynamicAccent = !S.DynamicAccent;
            _bar.ApplySettingsUpdate(accent: true, notifyFlyout: true);
            RefreshSelf();
        });
        AddToggleRow(Strings.SpectrumVisualizer, S.ShowVisualizer, () =>
        {
            S.ShowVisualizer = !S.ShowVisualizer;
            _bar.ApplySettingsUpdate(notifyFlyout: true);
            RefreshSelf();
        });
        AddToggleRow(Strings.MarqueeTitle, S.EnableMarquee, () =>
        {
            S.EnableMarquee = !S.EnableMarquee;
            _bar.ApplySettingsUpdate();
            RefreshSelf();
        });
        AddToggleRow(Strings.HideWhenIdle, S.HideWhenIdle, () =>
        {
            S.HideWhenIdle = !S.HideWhenIdle;
            _bar.ApplySettingsUpdate(position: true);
            RefreshSelf();
        });
        AddToggleRow(Strings.StartWithWindows, PlayerBar.IsAutostart(), () =>
        {
            PlayerBar.SetAutostart(!PlayerBar.IsAutostart());
            RefreshSelf();
        });

        int totalH = y + P(12);
        if (resizeForm || Size.Width != w || Size.Height != totalH)
            Size = new Size(w, totalH);
    }

    // ---------- Settings Apply Actions ----------
    void ApplyPosition(BarPositionMode mode)
    {
        S.PositionMode = mode;
        _bar.ApplySettingsUpdate(position: true);
        RefreshSelf();
    }

    void ApplyMonitor(int monitorIndex)
    {
        S.MonitorIndex = monitorIndex;
        _bar.ApplySettingsUpdate(position: true, resetMonitor: true, closeFlyout: true);
        RefreshSelf();
    }

    void ApplyWidth(int width)
    {
        S.BarWidth = width;
        _bar.ApplySettingsUpdate(position: true);
        RefreshSelf();
    }

    void ApplyMargin(int margin)
    {
        S.VerticalMargin = margin;
        _bar.ApplySettingsUpdate(position: true);
        RefreshSelf();
    }

    void ApplyTheme(ThemeOverride theme)
    {
        S.Theme = theme;
        _bar.ApplySettingsUpdate(theme: true, notifyFlyout: true);
        RefreshSelf();
    }

    void ApplyBackdrop(BackdropMode mode)
    {
        S.Backdrop = mode;
        _bar.ApplySettingsUpdate(backdrop: true, closeFlyout: true, notifyFlyout: true);
        RefreshSelf();
    }

    void ApplyVolumeStep(int percent)
    {
        S.VolumeStepPercent = percent;
        _bar.ApplySettingsUpdate();
        RefreshSelf();
    }

    void ApplyLanguage(AppLanguage language)
    {
        S.Language = language;
        _bar.ApplySettingsUpdate(language: true);
        RefreshSelf();
    }

    void RefreshSelf()
    {
        RebuildLayout(resizeForm: false);
        Invalidate();
    }

    // ---------- Painting ----------
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        Color accent = _bar.Accent, fg = _bar.Fg, fg2 = _bar.Fg2;
        bool light = _bar.Light;

        // Subtle ambient top accent tint
        var topTint = new Rectangle(0, 0, Width, P(96));
        using (var lg = new LinearGradientBrush(topTint, Color.FromArgb(light ? 24 : 38, accent), Color.FromArgb(0, accent), 90f))
            g.FillRectangle(lg, topTint);

        // Header badge + title + close button
        int pad = P(20);
        int bs = P(24);
        var badge = new Rectangle(pad, (_headerRect.Height - bs) / 2, bs, bs);
        using (var bp = ThemeAndGraphics.RoundRect(badge, P(6)))
        using (var bbg = new LinearGradientBrush(badge, accent, ThemeAndGraphics.Mix(accent, Color.Black, 0.28), 42f))
            g.FillPath(bbg, bp);

        TextRenderer.DrawText(g, "\uE790", _fIcon, badge, Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        var titleRect = new Rectangle(badge.Right + P(10), 0, _closeBtnRect.Left - badge.Right - P(16), _headerRect.Height);
        TextRenderer.DrawText(g, Strings.SettingsWindowTitle, _fTitle, titleRect, fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        if (_hoverClose)
        {
            using var cp = ThemeAndGraphics.RoundRect(_closeBtnRect, P(6));
            using var cbr = new SolidBrush(Color.FromArgb(light ? 26 : 36, fg));
            g.FillPath(cbr, cp);
        }
        TextRenderer.DrawText(g, "\uE8BB", _fIcon, _closeBtnRect, _hoverClose ? fg : fg2,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        using (var sepPen = new Pen(Color.FromArgb(light ? 20 : 26, fg), 1f))
            g.DrawLine(sepPen, pad, _headerRect.Bottom - 1, Width - pad, _headerRect.Bottom - 1);

        // Row labels
        var leftFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
        foreach (var lbl in _labels)
            TextRenderer.DrawText(g, lbl.Text, _fLabel, lbl.Rect, fg2, leftFlags);

        // Option pills
        var centerFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
        for (int i = 0; i < _pills.Count; i++)
        {
            var pill = _pills[i];
            bool hover = _hoverPill == i;
            using var path = ThemeAndGraphics.RoundRect(pill.Rect, P(7));

            Color fill = pill.Selected
                ? accent
                : hover
                    ? Color.FromArgb(light ? 26 : 36, fg)
                    : Color.FromArgb(light ? 13 : 18, fg);
            using (var br = new SolidBrush(fill))
                g.FillPath(br, path);

            if (!pill.Selected)
            {
                using var borderP = new Pen(Color.FromArgb(light ? 24 : 28, fg), 1f);
                g.DrawPath(borderP, path);
            }

            Color txtCol = pill.Selected
                ? (accent.GetBrightness() > 0.62f ? Color.FromArgb(24, 24, 24) : Color.White)
                : fg;
            TextRenderer.DrawText(g, pill.Label, _fPill, pill.Rect, txtCol, centerFlags);
        }

        // Divider
        using (var divPen = new Pen(Color.FromArgb(light ? 22 : 28, fg), 1f))
            g.DrawLine(divPen, _dividerRect.Left, _dividerRect.Top, _dividerRect.Right, _dividerRect.Top);

        // Toggle rows
        for (int i = 0; i < _toggles.Count; i++)
        {
            var t = _toggles[i];
            if (_hoverToggle == i)
            {
                using var hp = ThemeAndGraphics.RoundRect(t.RowRect, P(7));
                using var hbr = new SolidBrush(Color.FromArgb(light ? 14 : 18, fg));
                g.FillPath(hbr, hp);
            }

            var lblRect = new Rectangle(t.RowRect.X + P(6), t.RowRect.Y, t.SwitchRect.Left - t.RowRect.X - P(14), t.RowRect.Height);
            TextRenderer.DrawText(g, t.Label, _fPill, lblRect, fg, leftFlags);

            // Fluent toggle switch pill
            using var swPath = ThemeAndGraphics.RoundRect(t.SwitchRect, t.SwitchRect.Height / 2);
            if (t.Value)
            {
                using var br = new SolidBrush(accent);
                g.FillPath(br, swPath);
            }
            else
            {
                using var br = new SolidBrush(Color.FromArgb(light ? 22 : 28, fg));
                g.FillPath(br, swPath);
                using var pen = new Pen(Color.FromArgb(light ? 75 : 95, fg2), 1.2f);
                g.DrawPath(pen, swPath);
            }

            int knob = t.SwitchRect.Height - P(6);
            int kx = t.Value ? (t.SwitchRect.Right - knob - P(3)) : (t.SwitchRect.X + P(3));
            int ky = t.SwitchRect.Y + (t.SwitchRect.Height - knob) / 2;
            Color knobCol = t.Value
                ? (accent.GetBrightness() > 0.62f ? Color.FromArgb(24, 24, 24) : Color.White)
                : (light ? Color.FromArgb(95, 95, 102) : Color.FromArgb(215, 215, 222));
            using (var kbr = new SolidBrush(knobCol))
                g.FillEllipse(kbr, kx, ky, knob, knob);
        }

        // Outer crisp border
        using var outerPen = new Pen(_bar.BorderCol, 1f);
        g.DrawRectangle(outerPen, 0, 0, Width - 1, Height - 1);
    }

    // ---------- Mouse Interaction ----------
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        if (_headerRect.Contains(e.Location) && !_closeBtnRect.Contains(e.Location))
        {
            _dragging = true;
            _dragStartScreen = Cursor.Position;
            _dragStartWin = Location;
            Capture = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging)
        {
            var cur = Cursor.Position;
            Location = new Point(_dragStartWin.X + cur.X - _dragStartScreen.X, _dragStartWin.Y + cur.Y - _dragStartScreen.Y);
            return;
        }

        int hp = -1, ht = -1;
        bool hc = _closeBtnRect.Contains(e.Location);
        if (!hc)
        {
            for (int i = 0; i < _pills.Count; i++)
                if (_pills[i].Rect.Contains(e.Location)) { hp = i; break; }
            if (hp < 0)
            {
                for (int i = 0; i < _toggles.Count; i++)
                    if (_toggles[i].RowRect.Contains(e.Location)) { ht = i; break; }
            }
        }

        Cursor = (hc || hp >= 0 || ht >= 0) ? Cursors.Hand : Cursors.Default;
        if (hp != _hoverPill || ht != _hoverToggle || hc != _hoverClose)
        {
            _hoverPill = hp;
            _hoverToggle = ht;
            _hoverClose = hc;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverPill != -1 || _hoverToggle != -1 || _hoverClose)
        {
            _hoverPill = -1;
            _hoverToggle = -1;
            _hoverClose = false;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;

        if (_dragging)
        {
            _dragging = false;
            Capture = false;
            return;
        }

        if (_closeBtnRect.Contains(e.Location))
        {
            Close();
            return;
        }

        for (int i = 0; i < _pills.Count; i++)
        {
            if (_pills[i].Rect.Contains(e.Location))
            {
                _pills[i].OnClick();
                return;
            }
        }

        for (int i = 0; i < _toggles.Count; i++)
        {
            if (_toggles[i].RowRect.Contains(e.Location))
            {
                _toggles[i].OnToggle();
                return;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fTitle.Dispose();
            _fLabel.Dispose();
            _fPill.Dispose();
            _fIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
