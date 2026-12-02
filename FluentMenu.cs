using System.Drawing.Drawing2D;

namespace TaskbarPlayer;

sealed record MenuItemMeta(string? IconGlyph = null, bool IsDanger = false, bool IsHeader = false);

/// <summary>
/// Custom Windows 11 Fluent renderer for ContextMenuStrip and its submenus.
/// Supports dynamic Light/Dark theme, DPI scaling, accent checkmarks, rounded hover pills, and DWM rounded corners.
/// </summary>
sealed class FluentMenuRenderer : ToolStripRenderer, IDisposable
{
    readonly Func<bool> _isLight;
    readonly Func<Color> _getAccent;
    readonly Func<float> _getDpiScale;
    readonly Font _fText;
    readonly Font _fHeader;
    readonly Font _fSubHeader;
    readonly Font _fIcon;
    readonly Font _fArrow;

    public FluentMenuRenderer(Func<bool> isLight, Func<Color> getAccent, Func<float> getDpiScale)
    {
        _isLight = isLight;
        _getAccent = getAccent;
        _getDpiScale = getDpiScale;
        _fText = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 9.25f);
        _fHeader = ThemeAndGraphics.PickFont(new[] { "Segoe UI Semibold", "Segoe UI" }, 9.5f);
        _fSubHeader = ThemeAndGraphics.PickFont(new[] { "Segoe UI" }, 8f);
        var icons = new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" };
        _fIcon = ThemeAndGraphics.PickFont(icons, 10f);
        _fArrow = ThemeAndGraphics.PickFont(icons, 7.5f);
    }

    int P(float v) => (int)Math.Round(v * _getDpiScale());

    Color Bg => _isLight() ? Color.FromArgb(249, 249, 251) : Color.FromArgb(36, 36, 40);
    Color Fg => _isLight() ? Color.FromArgb(24, 24, 28) : Color.FromArgb(244, 244, 248);
    Color FgMuted => _isLight() ? Color.FromArgb(108, 108, 116) : Color.FromArgb(156, 156, 166);
    Color BorderCol => _isLight() ? Color.FromArgb(216, 216, 224) : Color.FromArgb(62, 62, 68);
    Color SepCol => _isLight() ? Color.FromArgb(228, 228, 234) : Color.FromArgb(54, 54, 60);
    Color HoverFill => _isLight() ? Color.FromArgb(16, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255);
    Color DangerHoverFill => _isLight() ? Color.FromArgb(26, 210, 45, 45) : Color.FromArgb(46, 232, 65, 65);
    Color DangerFg => _isLight() ? Color.FromArgb(196, 36, 36) : Color.FromArgb(255, 118, 118);

    public void StyleDropDown(ToolStripDropDown menu)
    {
        menu.Renderer = this;
        menu.BackColor = Bg;
        menu.ForeColor = Fg;
        menu.Font = _fText;
        menu.Padding = new Padding(P(4), P(6), P(4), P(6));
        menu.DropShadowEnabled = true;

        if (menu is ToolStripDropDownMenu ddm)
        {
            ddm.ShowImageMargin = true;
            ddm.ShowCheckMargin = false;
        }

        if (menu.IsHandleCreated)
            ApplyDwm(menu);
        else
            menu.HandleCreated += (_, _) => ApplyDwm(menu);

        menu.Opening += (_, _) =>
        {
            menu.BackColor = Bg;
            menu.ForeColor = Fg;
            if (menu.IsHandleCreated) ApplyDwm(menu);
        };
    }

    void ApplyDwm(ToolStripDropDown menu)
    {
        try
        {
            bool light = _isLight();
            NativeMethods.ApplyWindowCorners(menu.Handle, hideBorder: false);
            NativeMethods.ApplyDarkModeAttribute(menu.Handle, !light);
            NativeMethods.ApplyBorderColor(menu.Handle, BorderCol);
        }
        catch { }
    }

    public ToolStripMenuItem CreateItem(string text, string? iconGlyph = null, bool isChecked = false, bool isDanger = false, Action? onClick = null)
    {
        int w = Math.Max(P(236), TextRenderer.MeasureText(text, _fText).Width + P(66));
        var item = new ToolStripMenuItem(text)
        {
            Font = _fText,
            ForeColor = isDanger ? DangerFg : Fg,
            Checked = isChecked,
            AutoSize = false,
            Size = new Size(w, P(32)),
            Tag = new MenuItemMeta(iconGlyph, isDanger, false)
        };
        if (onClick != null) item.Click += (_, _) => onClick();
        return item;
    }

    public ToolStripMenuItem CreateSubMenu(string text, string? iconGlyph = null)
    {
        int w = Math.Max(P(236), TextRenderer.MeasureText(text, _fText).Width + P(74));
        var item = new ToolStripMenuItem(text)
        {
            Font = _fText,
            ForeColor = Fg,
            AutoSize = false,
            Size = new Size(w, P(32)),
            Tag = new MenuItemMeta(iconGlyph, false, false)
        };
        StyleDropDown(item.DropDown);
        return item;
    }

    public ToolStripMenuItem CreateHeader(string title, string subtitle)
    {
        return new ToolStripMenuItem(title + "\n" + subtitle)
        {
            Enabled = false,
            AutoSize = false,
            Size = new Size(P(244), P(46)),
            Tag = new MenuItemMeta(null, false, IsHeader: true)
        };
    }

    public ToolStripSeparator CreateSeparator()
    {
        return new ToolStripSeparator
        {
            AutoSize = false,
            Size = new Size(P(236), P(10))
        };
    }

    /// <summary>
    /// Equalizes widths of all items inside a menu so hover pills align cleanly edge-to-edge.
    /// </summary>
    public static void NormalizeWidths(ToolStripItemCollection items)
    {
        int maxW = 0;
        foreach (ToolStripItem it in items)
            if (it.Width > maxW) maxW = it.Width;
        if (maxW <= 0) return;

        foreach (ToolStripItem it in items)
        {
            if (it is ToolStripMenuItem mi)
            {
                mi.Width = maxW;
                if (mi.HasDropDownItems) NormalizeWidths(mi.DropDownItems);
            }
            else if (it is ToolStripSeparator sep)
            {
                sep.Width = maxW;
            }
        }
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var br = new SolidBrush(Bg);
        e.Graphics.FillRectangle(br, e.AffectedBounds);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var br = new SolidBrush(Bg);
        e.Graphics.FillRectangle(br, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var r = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        using var pen = new Pen(BorderCol, 1f);
        e.Graphics.DrawRectangle(pen, r);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        int pad = P(12);
        using var pen = new Pen(SepCol, 1f);
        e.Graphics.DrawLine(pen, pad, y, e.Item.Width - pad, y);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var meta = e.Item.Tag as MenuItemMeta;

        if (meta?.IsHeader == true)
        {
            DrawHeader(g, e.Item);
            return;
        }

        if (e.Item.Selected && e.Item.Enabled)
        {
            var r = new Rectangle(P(4), P(1), e.Item.Width - P(8), e.Item.Height - P(2));
            using var path = ThemeAndGraphics.RoundRect(r, P(6));
            using var br = new SolidBrush(meta?.IsDanger == true ? DangerHoverFill : HoverFill);
            g.FillPath(br, path);
        }

        var mi = e.Item as ToolStripMenuItem;
        bool isChecked = mi?.Checked == true;
        string? glyph = isChecked ? "\uE73E" : meta?.IconGlyph;

        if (!string.IsNullOrEmpty(glyph))
        {
            var iconRect = new Rectangle(P(10), 0, P(22), e.Item.Height);
            Color col = isChecked
                ? _getAccent()
                : meta?.IsDanger == true
                    ? DangerFg
                    : e.Item.Enabled ? FgMuted : Color.FromArgb(100, FgMuted);

            TextRenderer.DrawText(g, glyph, _fIcon, iconRect, col,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    void DrawHeader(Graphics g, ToolStripItem item)
    {
        Color accent = _getAccent();
        var parts = (item.Text ?? "MicroBeat").Split('\n', 2);
        string title = parts[0];
        string sub = parts.Length > 1 ? parts[1] : "";

        int bs = P(28);
        var badge = new Rectangle(P(10), (item.Height - bs) / 2, bs, bs);
        using (var path = ThemeAndGraphics.RoundRect(badge, P(7)))
        using (var lg = new LinearGradientBrush(badge, accent, ThemeAndGraphics.Mix(accent, Color.Black, 0.28), 42f))
            g.FillPath(lg, path);

        // MicroBeat glyph inside header badge (2 beat bars + play triangle)
        using (var fgBr = new SolidBrush(Color.White))
        {
            float bx = badge.X, by = badge.Y, bsz = badge.Width;
            using (var b1 = ThemeAndGraphics.RoundRect(new Rectangle((int)(bx + bsz * 0.20f), (int)(by + bsz * 0.38f), Math.Max(2, (int)(bsz * 0.09f)), Math.Max(4, (int)(bsz * 0.24f))), 1))
                g.FillPath(fgBr, b1);
            using (var b2 = ThemeAndGraphics.RoundRect(new Rectangle((int)(bx + bsz * 0.34f), (int)(by + bsz * 0.28f), Math.Max(2, (int)(bsz * 0.09f)), Math.Max(6, (int)(bsz * 0.44f))), 1))
                g.FillPath(fgBr, b2);
            var tri = new PointF[]
            {
                new(bx + bsz * 0.52f, by + bsz * 0.30f),
                new(bx + bsz * 0.80f, by + bsz * 0.50f),
                new(bx + bsz * 0.52f, by + bsz * 0.70f)
            };
            g.FillPolygon(fgBr, tri);
            using var triPen = new Pen(Color.White, Math.Max(1f, bsz * 0.05f)) { LineJoin = LineJoin.Round };
            g.DrawPolygon(triPen, tri);
        }

        int tx = badge.Right + P(10);
        int tw = Math.Max(P(40), item.Width - tx - P(10));
        var titleRect = new Rectangle(tx, P(5), tw, P(18));
        var subRect = new Rectangle(tx, P(23), tw, P(16));

        var tf = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
        TextRenderer.DrawText(g, title, _fHeader, titleRect, Fg, tf);
        if (!string.IsNullOrEmpty(sub))
            TextRenderer.DrawText(g, sub, _fSubHeader, subRect, FgMuted, tf);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        // Rendered inside OnRenderMenuItemBackground with Segoe Fluent Icons
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        var meta = e.Item.Tag as MenuItemMeta;
        if (meta?.IsHeader == true) return;

        int left = P(38);
        int rightPad = (e.Item is ToolStripMenuItem mi && mi.HasDropDownItems) ? P(28) : P(14);
        var rect = new Rectangle(left, 0, Math.Max(P(20), e.Item.Width - left - rightPad), e.Item.Height);
        Color col = meta?.IsDanger == true
            ? DangerFg
            : e.Item.Enabled ? Fg : FgMuted;

        TextRenderer.DrawText(e.Graphics, e.Text, _fText, rect, col,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        var rect = new Rectangle(e.Item.Width - P(22), 0, P(16), e.Item.Height);
        TextRenderer.DrawText(e.Graphics, "\uE76C", _fArrow, rect, FgMuted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    public void Dispose()
    {
        _fText.Dispose();
        _fHeader.Dispose();
        _fSubHeader.Dispose();
        _fIcon.Dispose();
        _fArrow.Dispose();
    }
}
