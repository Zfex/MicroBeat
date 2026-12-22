using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Windows.Media;

namespace TaskbarPlayer;

sealed partial class FlyoutForm
{
    void InvalidateBgCache()
    {
        _bgCacheW = 0;
    }

    void EnsureBackgroundCache(bool light)
    {
        bool blurOn = _bar.Settings.BlurredCoverBackdrop;
        bool vinylOn = _bar.Settings.VinylCover;
        bool glass = IsCrystalGlass;
        var coverThumb = blurOn ? (Media.CoverSmall ?? Media.Cover) : null;
        if (_bgCacheBmp != null
            && _bgCacheW == Width && _bgCacheH == Height
            && _bgCacheLight == light && _bgCacheBackdrop == _backdropActive
            && _bgCacheBlurEnabled == blurOn && _bgCacheVinyl == vinylOn
            && _bgCacheCompact == IsCompact && _bgCacheGlass == glass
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
        _bgCacheLight = light;
        _bgCacheBackdrop = _backdropActive;
        _bgCacheBlurEnabled = blurOn;
        _bgCacheVinyl = vinylOn;
        _bgCacheCompact = IsCompact;
        _bgCacheGlass = glass;
        _bgCacheCoverSrc = coverThumb;
        _bgCacheCover = _cover;

        using var bg = Graphics.FromImage(_bgCacheBmp);
        bg.Clear(Color.Transparent);
        bg.SmoothingMode = SmoothingMode.AntiAlias;
        bg.PixelOffsetMode = PixelOffsetMode.HighQuality;

        // Quiet background: optional soft blurred cover tint + restrained frosted surface + neutral cover shadow
        if (coverThumb != null)
        {
            var blurRect = new Rectangle(0, 0, Width, IsCompact ? Height : P(360));
            ThemeAndGraphics.DrawBlurredCoverBackdrop(bg, coverThumb, blurRect, light, _backdropActive);
        }

        if (glass)
            ThemeAndGraphics.DrawCrystalGlassOverlay(bg, new Rectangle(0, 0, Width, Height), light);

        // Soft neutral drop shadow under cover (circular in Vinyl mode, rounded square otherwise)
        if (vinylOn)
        {
            int layers = IsCompact ? 2 : 3;
            for (int i = layers; i >= 1; i--)
            {
                var sr = Rectangle.Inflate(_cover, i * 2, i * 2);
                sr.Offset(0, P(3) + i);
                int alpha = (light ? 12 : 24) / layers * (layers - i + 1);
                using var br = new SolidBrush(Color.FromArgb(Math.Clamp(alpha, 2, 48), Color.Black));
                bg.FillEllipse(br, sr);
            }
        }
        else
        {
            ThemeAndGraphics.DrawSoftShadow(bg, _cover, IsCompact ? P(8) : P(10), layers: IsCompact ? 2 : 3, offsetY: P(3), light);
        }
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

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        EnsureLayout();

        var clip = e.ClipRectangle;
        Color accent = _bar.Accent, fg = _bar.Fg, fg2 = _bar.Fg2;
        bool light = _bar.Light;

        EnsureBackgroundCache(light);
        if (_bgCacheBmp != null)
            ThemeAndGraphics.BlitRegionPixelExact(g, _bgCacheBmp, clip);

        if (clip.IntersectsWith(_headerRect))
            DrawHeader(g, accent, fg, fg2, light);

        if (clip.IntersectsWith(_cover))
            DrawCoverStage(g, accent, fg, light);

        if (clip.IntersectsWith(_titleArtistRect))
            DrawTitleAndArtist(g, fg, fg2, light);

        if (clip.IntersectsWith(_progSectionRect))
            DrawSeekBar(g, accent, fg, fg2, light);

        if (clip.IntersectsWith(_transportRect))
            DrawTransport(g, accent, fg, fg2, light);

        if (clip.IntersectsWith(_volSectionRect))
            DrawVolume(g, accent, fg, fg2, light);

        ThemeAndGraphics.DrawGlassBorder(g, new Rectangle(0, 0, Width, Height), P(8), light, IsCrystalGlass);
    }

    void DrawHeader(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        int ctrlRad = P(6);

        // Left: quiet neutral Source chip (6px control radius, hairline border, single crisp status dot)
        using (var path = ThemeAndGraphics.RoundRect(_sourceChipRect, ctrlRad))
        {
            bool active = Media.HasSession;
            int fillA = _hoverSourceChip ? (light ? 22 : 28) : (light ? 12 : 16);
            using (var baseBr = new SolidBrush(Color.FromArgb(fillA, fg))) g.FillPath(baseBr, path);
            using (var pen = new Pen(Color.FromArgb(_hoverSourceChip ? (light ? 34 : 42) : (light ? 20 : 24), fg), 1f))
                g.DrawPath(pen, path);

            int dotSz = P(5);
            int dotX = _sourceChipRect.X + P(8);
            int dotY = _sourceChipRect.Y + (_sourceChipRect.Height - dotSz) / 2;
            Color dotCol = !active ? Color.FromArgb(100, fg2)
                : Media.Playing ? (light ? Color.FromArgb(24, 148, 72) : Color.FromArgb(72, 206, 124))
                : Color.FromArgb(140, fg2);
            using (var dbr = new SolidBrush(dotCol))
                g.FillEllipse(dbr, dotX, dotY, dotSz, dotSz);

            var sessions = Media.GetSessions();
            bool multi = sessions.Count > 1;
            string appLabel = active ? Media.FriendlyAppName : "MicroBeat";
            int textLeft = dotX + dotSz + P(6);
            int textRight = multi ? _sourceChipRect.Right - P(16) : _sourceChipRect.Right - P(8);
            var lblRect = new Rectangle(textLeft, _sourceChipRect.Y, Math.Max(12, textRight - textLeft), _sourceChipRect.Height);
            ThemeAndGraphics.DrawText(g, appLabel, _fTiny, lblRect, active ? fg : fg2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
                _backdropActive, light);

            if (multi)
            {
                var chevR = new Rectangle(_sourceChipRect.Right - P(16), _sourceChipRect.Y + P(1), P(12), _sourceChipRect.Height);
                ThemeAndGraphics.DrawText(g, "\uE70D", _fIconTiny, chevR, fg2, cf, _backdropActive, light);
            }
        }

        // Right: quiet utility buttons [Lyrics | Compact/Expand | Pin | Settings] (surface step + hairline, zero glow)
        void DrawHeaderBtn(Rectangle r, int id, string glyph, bool isActive, bool enabled = true)
        {
            if (r.IsEmpty) return;
            float a = enabled ? _btnAnim[id] : 0f;
            var rf = (_pressedBtn == id && enabled) ? Rectangle.Inflate(r, -1, -1) : r;

            if (isActive && enabled)
            {
                using var path = ThemeAndGraphics.RoundRect(rf, ctrlRad);
                using var bg = new SolidBrush(Color.FromArgb(light ? 24 : 30, fg));
                g.FillPath(bg, path);
                using var pen = new Pen(Color.FromArgb(light ? 32 : 40, fg), 1f);
                g.DrawPath(pen, path);
            }
            else if (a > 0.02f)
            {
                using var path = ThemeAndGraphics.RoundRect(rf, ctrlRad);
                using var bg = new SolidBrush(Color.FromArgb((int)Math.Round((light ? 18 : 22) * a), fg));
                g.FillPath(bg, path);
            }

            Color ic = !enabled ? Color.FromArgb(75, fg2)
                : isActive ? accent
                : a > 0.35f ? fg : fg2;
            ThemeAndGraphics.DrawText(g, glyph, _fIconSmall, rf, ic, cf, _backdropActive, light);
        }

        if (!IsCompact && !_lyricsBtn.IsEmpty)
            DrawHeaderBtn(_lyricsBtn, 8, "\uE720", _showLyrics && Media.HasSession, enabled: Media.HasSession);
        DrawHeaderBtn(_compactBtn, 10, IsCompact ? "\uE740" : "\uE73F", IsCompact);
        DrawHeaderBtn(_pinBtn, 9, _pinned ? "\uE77A" : "\uE718", _pinned);
        DrawHeaderBtn(_settingsBtn, 7, "\uE713", false);
    }

    Bitmap? GetCachedVinylLabel(Bitmap? src, int size)
    {
        if (src == null || size <= 4)
        {
            _vinylLabelSrc = null;
            _vinylLabelBmp?.Dispose();
            _vinylLabelBmp = null;
            return null;
        }
        if (_vinylLabelBmp != null && ReferenceEquals(_vinylLabelSrc, src) && _vinylLabelSize == size)
            return _vinylLabelBmp;

        _vinylLabelBmp?.Dispose();
        _vinylLabelBmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        _vinylLabelSrc = src;
        _vinylLabelSize = size;

        using var cg = Graphics.FromImage(_vinylLabelBmp);
        cg.Clear(Color.Transparent);
        cg.SmoothingMode = SmoothingMode.AntiAlias;
        cg.PixelOffsetMode = PixelOffsetMode.HighQuality;
        cg.InterpolationMode = InterpolationMode.HighQualityBilinear;
        using var gp = new GraphicsPath();
        gp.AddEllipse(0, 0, size, size);
        using var tb = new TextureBrush(src) { WrapMode = WrapMode.Clamp };
        tb.ScaleTransform(size / (float)src.Width, size / (float)src.Height);
        cg.FillPath(tb, gp);
        return _vinylLabelBmp;
    }

    void DrawCoverStage(Graphics g, Color accent, Color fg, bool light)
    {
        int rad = IsCompact ? P(8) : P(10);
        bool vinylMode = _bar.Settings.VinylCover;

        if (vinylMode)
        {
            DrawVinylCoverStage(g, light);
        }
        else
        {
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
                using var bg = new SolidBrush(Color.FromArgb(light ? 16 : 24, fg));
                g.FillPath(bg, path);
                ThemeAndGraphics.DrawText(g, "\uE8D6", IsCompact ? _fIconBig : _fIconHuge, _cover, Color.FromArgb(145, fg),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);
            }
        }

        if (_bar.Settings.ShowVisualizer && _lyricsFadeAnim < 0.98f)
            DrawVisualizerOverlay(g, _cover, vinylMode ? _cover.Width / 2 : rad, accent, 1f - _lyricsFadeAnim, circular: vinylMode);

        if (!IsCompact && _lyricsFadeAnim > 0.01f)
            DrawLyricsOverlay(g, rad, accent, light);

        // Animated "Copied" toast pill at bottom of cover stage
        if (_toastAnim > 0.02f && !string.IsNullOrEmpty(_toastText))
            DrawToastPill(g, accent, light);

        // Quiet 1px hairline around cover artwork
        if (!vinylMode || _lyricsFadeAnim > 0.45f)
        {
            var rimRect = new Rectangle(_cover.X, _cover.Y, _cover.Width - 1, _cover.Height - 1);
            using var rimPath = ThemeAndGraphics.RoundRect(rimRect, rad);
            using var rimPen = new Pen(Color.FromArgb(light ? 28 : 28, light ? Color.Black : Color.White), 1f);
            g.DrawPath(rimPen, rimPath);
        }
    }

    void DrawVinylCoverStage(Graphics g, bool light)
    {
        int w = _cover.Width, h = _cover.Height;
        if (w <= 8 || h <= 8) return;

        float cx = w * 0.5f;
        float cy = h * 0.5f;
        float outerR = Math.Min(w, h) * 0.5f - 1.5f;
        float labelR = outerR * 0.64f;
        float holeR = Math.Max(3.5f * S, outerR * 0.075f);
        int labelDiam = Math.Max(16, (int)Math.Round(labelR * 2f));
        var labelBmp = GetCachedVinylLabel(Media.Cover, labelDiam);

        // Varied groove spacing mimics real LP track bands
        ReadOnlySpan<float> grooves = [0.70f, 0.73f, 0.76f, 0.80f, 0.83f, 0.86f, 0.90f, 0.93f, 0.96f];

        if (UseDirect2D && _d2dCover.EnsureReady(w, h) && _d2dCover.BeginDraw())
        {
            // Matte pressed black vinyl disc
            _d2dCover.FillEllipse(cx, cy, outerR, outerR, Color.FromArgb(252, 16, 16, 19));
            _d2dCover.FillRadialGlow(cx, cy, outerR, outerR, Color.FromArgb(36, 37, 42), 0.30f);

            for (int i = 0; i < grooves.Length; i++)
                _d2dCover.DrawEllipse(cx, cy, outerR * grooves[i], outerR * grooves[i], Color.FromArgb(i % 3 == 0 ? 18 : 12, 255, 255, 255), 0.8f);

            // Rotating album center label
            _d2dCover.SetRotationTransform(_vinylAngle, cx, cy);
            if (labelBmp != null)
            {
                _d2dCover.DrawCachedGdiBitmap(labelBmp, cx - labelR, cy - labelR, labelR * 2f, labelR * 2f, 1f);
            }
            else
            {
                _d2dCover.FillEllipse(cx, cy, labelR, labelR, Color.FromArgb(215, 34, 35, 40));
            }
            _d2dCover.SetIdentityTransform();

            // Subtle stationary studio light falloff across the vinyl grooves
            if (_d2dCover.PushEllipseClip(cx, cy, outerR, outerR))
            {
                _d2dCover.FillRadialGlow(cx - outerR * 0.45f, cy - outerR * 0.45f, outerR * 0.82f, outerR * 0.48f, Color.White, 0.09f);
                _d2dCover.FillRadialGlow(cx + outerR * 0.48f, cy + outerR * 0.48f, outerR * 0.68f, outerR * 0.38f, Color.White, 0.05f);
                _d2dCover.PopClip();
            }

            // Label edge, brushed spindle ring, center hole, and quiet outer bevel
            _d2dCover.DrawEllipse(cx, cy, labelR, labelR, Color.FromArgb(52, 255, 255, 255), 1f);
            _d2dCover.FillEllipse(cx, cy, holeR + 2.2f * S, holeR + 2.2f * S, Color.FromArgb(235, 28, 29, 34));
            _d2dCover.DrawEllipse(cx, cy, holeR + 2.2f * S, holeR + 2.2f * S, Color.FromArgb(90, 255, 255, 255), 0.9f);
            _d2dCover.FillEllipse(cx, cy, holeR, holeR, Color.FromArgb(250, 9, 9, 11));
            _d2dCover.DrawEllipse(cx, cy, outerR, outerR, Color.FromArgb(light ? 55 : 40, 255, 255, 255), 1f);

            if (_d2dCover.EndDrawAndBlit(g, _cover.X, _cover.Y))
            {
                if (labelBmp == null)
                    ThemeAndGraphics.DrawText(g, "\uE8D6", IsCompact ? _fIcon : _fIconBig, _cover, Color.FromArgb(180, Color.White),
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, false);
                return;
            }
        }

        // GDI+ fallback
        float gcx = _cover.X + cx, gcy = _cover.Y + cy;
        var discRect = new RectangleF(gcx - outerR, gcy - outerR, outerR * 2f, outerR * 2f);
        using (var dbr = new SolidBrush(Color.FromArgb(252, 16, 16, 19)))
            g.FillEllipse(dbr, discRect);
        using (var gpen = new Pen(Color.FromArgb(16, Color.White), 0.9f))
        {
            for (int i = 0; i < grooves.Length; i++)
            {
                float r = outerR * grooves[i];
                g.DrawEllipse(gpen, gcx - r, gcy - r, r * 2f, r * 2f);
            }
        }

        var st = g.Save();
        g.TranslateTransform(gcx, gcy);
        g.RotateTransform(_vinylAngle);
        if (labelBmp != null)
            g.DrawImage(labelBmp, -labelR, -labelR, labelR * 2f, labelR * 2f);
        else
        {
            using var lbr = new SolidBrush(Color.FromArgb(215, 34, 35, 40));
            g.FillEllipse(lbr, -labelR, -labelR, labelR * 2f, labelR * 2f);
        }
        g.Restore(st);

        using (var lrim = new Pen(Color.FromArgb(52, Color.White), 1f))
            g.DrawEllipse(lrim, gcx - labelR, gcy - labelR, labelR * 2f, labelR * 2f);
        using (var sbr = new SolidBrush(Color.FromArgb(235, 28, 29, 34)))
            g.FillEllipse(sbr, gcx - holeR - 2f, gcy - holeR - 2f, (holeR + 2f) * 2f, (holeR + 2f) * 2f);
        using (var hbr = new SolidBrush(Color.FromArgb(250, 9, 9, 11)))
            g.FillEllipse(hbr, gcx - holeR, gcy - holeR, holeR * 2f, holeR * 2f);
        using (var orim = new Pen(Color.FromArgb(light ? 55 : 40, Color.White), 1f))
            g.DrawEllipse(orim, discRect);
    }

    void DrawToastPill(Graphics g, Color accent, bool light)
    {
        float a = Math.Clamp(_toastAnim, 0f, 1f);
        int tw = ThemeAndGraphics.MeasureTextWidth(_toastText, _fTiny, alphaSafe: true) + P(24);
        int th = P(26);
        int slide = (int)Math.Round((1f - a) * P(8));
        var pill = new Rectangle(_cover.X + (_cover.Width - tw) / 2, _cover.Bottom - th - P(12) + slide, tw, th);

        using var path = ThemeAndGraphics.RoundRect(pill, P(6));
        using (var bg = new SolidBrush(Color.FromArgb((int)(228 * a), 18, 19, 24)))
            g.FillPath(bg, path);
        using (var pen = new Pen(Color.FromArgb((int)(42 * a), Color.White), 1f))
            g.DrawPath(pen, path);

        ThemeAndGraphics.DrawText(g, "✓  " + _toastText, _fTiny, pill,
            Color.FromArgb((int)(255 * a), Color.White),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
            alphaSafe: true, isLight: false);
    }

    bool TryDrawVisualizerDirect2D(
        Graphics g,
        Rectangle cover,
        int radius,
        Color accent,
        float opacity,
        bool circular,
        VisualizerStyle style)
    {
        if (!_d2dCover.EnsureReady(cover.Width, cover.Height) || !_d2dCover.BeginDraw())
            return false;

        float w = cover.Width, h = cover.Height;
        bool clipped = circular
            ? _d2dCover.PushEllipseClip(w * 0.5f, h * 0.5f, Math.Min(w, h) * 0.5f - 1f, Math.Min(w, h) * 0.5f - 1f)
            : _d2dCover.PushRoundedClip(0, 0, w, h, radius);

        float overlayH = P(64);
        _d2dCover.FillLinearRect(0, h - overlayH, w, overlayH, Color.FromArgb(0, 0, 0, 0), Color.FromArgb((int)(155 * opacity), 0, 0, 0));

        int count = _vizBands.Length;
        int padX = P(circular ? 26 : 12);
        int availW = Math.Max(20, cover.Width - 2 * padX);
        int gap = Math.Max(2, P(3));
        int barW = Math.Max(3, (availW - gap * (count - 1)) / count);
        int totalW = barW * count + gap * (count - 1);
        float startX = (w - totalW) * 0.5f;

        if (style == VisualizerStyle.MirrorWave)
        {
            float centerY = h - P(28);
            float maxHalfH = P(22);
            _d2dCover.DrawLine(startX, centerY, startX + totalW, centerY, Color.FromArgb((int)(78 * opacity), Color.White), 1f);

            Color topCol = Color.FromArgb((int)(230 * opacity), ThemeAndGraphics.Mix(accent, Color.White, 0.35));
            Color botCol = Color.FromArgb((int)(125 * opacity), accent);
            for (int i = 0; i < count; i++)
            {
                int bandIdx = Math.Clamp(Math.Abs(i - (count / 2)) * 2, 0, count - 1);
                float val = (_vizBands[bandIdx] + _vizBands[Math.Min(count - 1, bandIdx + 1)]) * 0.5f;
                float x = startX + i * (barW + gap);
                float hh = Math.Max(P(2), maxHalfH * val);
                _d2dCover.FillRoundedRect(x, centerY - hh, barW, hh, barW * 0.5f, topCol);
                float bh = Math.Max(P(2), hh * 0.72f);
                _d2dCover.FillRoundedRect(x, centerY + 1f, barW, bh, barW * 0.5f, botCol);
            }
        }
        else
        {
            float baseY = h - P(8);
            float maxH = P(38);
            float capH = Math.Max(2f, P(2));
            Color barCol = Color.FromArgb((int)(220 * opacity), ThemeAndGraphics.Mix(accent, Color.White, 0.35));
            Color peakCol = Color.FromArgb((int)(235 * opacity), Color.White);
            for (int i = 0; i < count; i++)
            {
                float x = startX + i * (barW + gap);
                float bh = Math.Max(P(3), maxH * _vizBands[i]);
                _d2dCover.FillRoundedRect(x, baseY - bh, barW, bh, barW * 0.5f, barCol);
                if (_vizPeaks[i] > 0.04f)
                {
                    float peakY = baseY - Math.Max(bh + P(3), maxH * _vizPeaks[i] + P(2));
                    _d2dCover.FillRoundedRect(x, peakY - capH, barW, capH, capH * 0.5f, peakCol);
                }
            }
        }

        if (clipped) _d2dCover.PopClip();
        return _d2dCover.EndDrawAndBlit(g, cover.X, cover.Y);
    }

    void DrawVisualizerOverlay(Graphics g, Rectangle cover, int radius, Color accent, float opacity, bool circular = false)
    {
        bool any = false;
        for (int i = 0; i < _vizBands.Length; i++)
            if (_vizBands[i] > 0.01f || _vizPeaks[i] > 0.01f) { any = true; break; }
        if (!any || opacity <= 0.02f) return;

        var style = _bar.Settings.VisualizerStyle;
        if (UseDirect2D && TryDrawVisualizerDirect2D(g, cover, radius, accent, opacity, circular, style))
            return;

        // GDI+ fallback
        var saved = g.Save();
        using var clipPath = circular ? new GraphicsPath() : ThemeAndGraphics.RoundRect(cover, radius);
        if (circular) clipPath.AddEllipse(cover);
        g.SetClip(clipPath);

        int overlayH = P(64);
        var scrim = new Rectangle(cover.X, cover.Bottom - overlayH, cover.Width, overlayH);
        using (var lg = new LinearGradientBrush(scrim, Color.FromArgb(0, 0, 0, 0), Color.FromArgb((int)(155 * opacity), 0, 0, 0), 90f))
            g.FillRectangle(lg, scrim);

        int count = _vizBands.Length;
        int padX = P(circular ? 26 : 12);
        int availW = Math.Max(20, cover.Width - 2 * padX);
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
            using var topBr = new SolidBrush(Color.FromArgb((int)(225 * opacity), topCol));
            using var botBr = new SolidBrush(Color.FromArgb((int)(125 * opacity), accent));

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


    void DrawTitleAndArtist(Graphics g, Color fg, Color fg2, bool light)
    {
        EnsureTitleCaches();

        if (_trackSlideAnim < 0.995f)
        {
            float t = Math.Clamp(_trackSlideAnim, 0f, 1f);
            float ease = 1f - MathF.Pow(1f - t, 3f);
            int shift = P(14);
            int dir = _trackSlideDir >= 0 ? 1 : -1;
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;

            var saved = g.Save();
            g.SetClip(_titleArtistRect);

            int outA = Math.Clamp((int)Math.Round(255f * (1f - ease)), 0, 255);
            if (outA > 6 && !string.IsNullOrEmpty(_prevFlyTitle))
            {
                int ox = (int)Math.Round(-dir * shift * ease);
                ThemeAndGraphics.DrawText(g, _prevFlyTitle, _fTitle, new Rectangle(_title.X + ox, _title.Y, _title.Width, _title.Height),
                    Color.FromArgb(outA, fg), flags, _backdropActive, light);
                if (!string.IsNullOrEmpty(_prevFlySub))
                    ThemeAndGraphics.DrawText(g, _prevFlySub, _fArtist, new Rectangle(_artist.X + ox, _artist.Y, _artist.Width, _artist.Height),
                        Color.FromArgb(outA, fg2), flags, _backdropActive, light);
            }

            int inA = Math.Clamp((int)Math.Round(255f * ease), 0, 255);
            if (inA > 6)
            {
                int ix = (int)Math.Round(dir * shift * (1f - ease));
                ThemeAndGraphics.DrawText(g, Media.Title, _fTitle, new Rectangle(_title.X + ix, _title.Y, _title.Width, _title.Height),
                    Color.FromArgb(inA, fg), flags, _backdropActive, light);
                if (!string.IsNullOrEmpty(_cachedSubtitle))
                    ThemeAndGraphics.DrawText(g, _cachedSubtitle, _fArtist, new Rectangle(_artist.X + ix, _artist.Y, _artist.Width, _artist.Height),
                        Color.FromArgb(inA, fg2), flags, _backdropActive, light);
            }

            g.Restore(saved);
            return;
        }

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
                dropShadow: false,
                scrollOffset: _titleMarquee,
                fadeLeft: scrolling,
                fadeRight: true,
                fadeWidthPx: P(20),
                loopGapPx: scrolling ? P(36) : 0);
        }
        else
        {
            ThemeAndGraphics.DrawText(g, Media.Title, _fTitle, _title, fg,
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoClipping,
                _backdropActive, light);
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
                dropShadow: false,
                scrollOffset: _artistMarquee,
                fadeLeft: scrolling,
                fadeRight: true,
                fadeWidthPx: P(18),
                loopGapPx: scrolling ? P(36) : 0);
        }
        else
        {
            ThemeAndGraphics.DrawText(g, sub, _fArtist, _artist, fg2,
                TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoClipping,
                _backdropActive, light);
        }
    }


    void DrawSeekBar(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        double frac = Media.Duration > TimeSpan.Zero ? Math.Clamp(_displayProgFrac, 0, 1) : 0;

        float anim = _progHoverAnim;
        float trackH = (3.5f + 2f * anim) * S;
        float centerY = _progBase.Y + _progBase.Height * 0.5f;
        var trackRect = new RectangleF(_progBase.X, centerY - trackH * 0.5f, _progBase.Width, trackH);

        using (var track = RoundRectF(trackRect, trackH * 0.5f))
        using (var br = new SolidBrush(Color.FromArgb(light ? 30 : 38, fg)))
            g.FillPath(br, track);

        if (Media.Duration > TimeSpan.Zero)
        {
            float fw = Math.Max(trackH, (float)(trackRect.Width * frac));
            var fillRect = new RectangleF(trackRect.X, trackRect.Y, fw, trackH);
            using (var fill = RoundRectF(fillRect, trackH * 0.5f))
            using (var br = new SolidBrush(accent))
                g.FillPath(br, fill);

            float kx = Math.Clamp(trackRect.X + (float)(trackRect.Width * frac), trackRect.X, trackRect.Right);
            float kd = (8f + 4f * anim) * S;
            if (anim > 0.04f || _seeking)
            {
                using var kb = new SolidBrush(fg);
                g.FillEllipse(kb, kx - kd * 0.5f, centerY - kd * 0.5f, kd, kd);
            }

            var cur = TimeSpan.FromSeconds(Media.Duration.TotalSeconds * frac);
            ThemeAndGraphics.DrawText(g, ThemeAndGraphics.FormatTime(cur), _fMono, _times, fg2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);
            ThemeAndGraphics.DrawText(g, ThemeAndGraphics.FormatTime(Media.Duration), _fMono, _times, fg2,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);

            // Exact time preview tooltip on hover or scrub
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
        int tw = ThemeAndGraphics.MeasureTextWidth(text, _fMono, alphaSafe: true) + P(12);
        int th = P(20);
        int px = Math.Clamp(anchorX - tw / 2, minX, Math.Max(minX, maxX - tw));
        int slideOffset = (int)Math.Round((1f - anim) * P(4));
        int py = trackTopY - th - P(6) + slideOffset;
        var pill = new Rectangle(px, py, tw, th);

        int bgA = Math.Clamp((int)Math.Round(235 * anim), 0, 240);
        int txtA = Math.Clamp((int)Math.Round(255 * anim), 0, 255);
        Color bgCol = light ? Color.FromArgb(bgA, 24, 24, 28) : Color.FromArgb(bgA, 242, 242, 246);
        Color fgCol = light ? Color.FromArgb(txtA, Color.White) : Color.FromArgb(txtA, 18, 18, 22);

        using var path = ThemeAndGraphics.RoundRect(pill, P(5));
        using (var bg = new SolidBrush(bgCol))
            g.FillPath(bg, path);

        ThemeAndGraphics.DrawText(g, text, _fMono, pill, fgCol,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
            alphaSafe: true, isLight: !light);
    }

    void DrawTransport(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

        if (!_shuffle.IsEmpty)
            DrawSecondaryToggleBtn(g, _shuffle, 5, "\uE8B1", Media.CanShuffle, Media.ShuffleActive, accent, fg, fg2, light, cf);
        DrawMainBtn(g, _prev, 1, "\uE892", Media.CanSkipPrev, fg, fg2, light, cf);
        DrawMainBtn(g, _next, 3, "\uE893", Media.CanSkipNext, fg, fg2, light, cf);

        // Play / Pause: clean high-contrast neutral disc (no glow, no hue gradient, crisp press step)
        float playHover = _btnAnim[2];
        float press = _pressedBtn == 2 ? -P(2f) : 0f;
        var playRectF = new RectangleF(
            _play.X - press * 0.5f,
            _play.Y - press * 0.5f,
            _play.Width + press,
            _play.Height + press);

        Color baseCol = light ? Color.FromArgb(24, 24, 28) : Color.FromArgb(242, 242, 246);
        Color fillCol = ThemeAndGraphics.Mix(baseCol, light ? Color.FromArgb(52, 52, 58) : Color.White, 0.4 * playHover);
        using (var br = new SolidBrush(fillCol))
            g.FillEllipse(br, playRectF);

        Color glyph = light ? Color.White : Color.FromArgb(18, 18, 22);
        ThemeAndGraphics.DrawText(g, Media.Playing ? "\uE769" : "\uE768", IsCompact ? _fIcon : _fIconBig, Rectangle.Round(playRectF), glyph, cf, _backdropActive, !light);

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
            using var br = new SolidBrush(Color.FromArgb((int)Math.Round((light ? 20 : 24) * a), fg));
            g.FillEllipse(br, rf);
        }
        ThemeAndGraphics.DrawText(g, glyph, IsCompact ? _fIcon : _fIconBig, Rectangle.Round(rf), enabled ? fg : Color.FromArgb(80, fg2), cf, _backdropActive, light);
    }

    void DrawSecondaryToggleBtn(Graphics g, Rectangle r, int id, string glyph, bool enabled, bool active, Color accent, Color fg, Color fg2, bool light, TextFormatFlags cf)
    {
        float a = enabled ? _btnAnim[id] : 0f;
        float press = (_pressedBtn == id && enabled) ? -P(1.2f) : 0f;
        var rf = new RectangleF(r.X - press * 0.5f, r.Y - press * 0.5f, r.Width + press, r.Height + press);

        if (a > 0.02f)
        {
            using var br = new SolidBrush(Color.FromArgb((int)Math.Round((light ? 18 : 22) * a), fg));
            g.FillEllipse(br, rf);
        }
        Color col = !enabled ? Color.FromArgb(65, fg2) : active ? accent : (a > 0.4f ? fg : fg2);
        ThemeAndGraphics.DrawText(g, glyph, _fIcon, Rectangle.Round(rf), col, cf, _backdropActive, light);
        if (active && enabled)
        {
            int dot = Math.Max(3, P(3));
            using var br = new SolidBrush(accent);
            g.FillEllipse(br, r.X + (r.Width - dot) / 2, r.Bottom - dot - P(1), dot, dot);
        }
    }

    void DrawVolume(Graphics g, Color accent, Color fg, Color fg2, bool light)
    {
        var cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        float shownVol = Math.Clamp(_volInit ? _displayVolValue : _volValue, 0f, 1f);
        string vi = shownVol <= 0.001f ? "\uE74F" : shownVol < 0.34f ? "\uE993" : shownVol < 0.67f ? "\uE994" : "\uE995";

        float iconAnim = _btnAnim[4];
        if (iconAnim > 0.02f)
        {
            using var br = new SolidBrush(Color.FromArgb((int)Math.Round((light ? 20 : 24) * iconAnim), fg));
            g.FillEllipse(br, _volIcon);
        }
        ThemeAndGraphics.DrawText(g, vi, _fIcon, _volIcon, shownVol <= 0.001f ? fg2 : fg, cf, _backdropActive, light);

        float anim = _volHoverAnim;
        float trackH = (3.5f + 2f * anim) * S;
        float centerY = _volSliderBase.Y + _volSliderBase.Height * 0.5f;
        var trackRect = new RectangleF(_volSliderBase.X, centerY - trackH * 0.5f, _volSliderBase.Width, trackH);

        using (var track = RoundRectF(trackRect, trackH * 0.5f))
        using (var br = new SolidBrush(Color.FromArgb(light ? 30 : 38, fg)))
            g.FillPath(br, track);

        float vw = trackRect.Width * shownVol;
        if (vw > 0.5f)
        {
            var fillRect = new RectangleF(trackRect.X, trackRect.Y, Math.Max(trackH, vw), trackH);
            using var fill = RoundRectF(fillRect, trackH * 0.5f);
            using var br = new SolidBrush(Color.FromArgb(light ? 210 : 225, fg));
            g.FillPath(br, fill);
        }

        float vx = Math.Clamp(trackRect.X + vw, trackRect.X, trackRect.Right);
        float vk = (8f + 3.5f * anim) * S;
        if (anim > 0.04f || _dragVol)
        {
            using var kb = new SolidBrush(fg);
            g.FillEllipse(kb, vx - vk * 0.5f, centerY - vk * 0.5f, vk, vk);
        }

        if (!_volText.IsEmpty)
        {
            ThemeAndGraphics.DrawText(g, $"{(int)Math.Round(shownVol * 100)}%", _fMono, _volText, fg2,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding, _backdropActive, light);
        }

        int ctrlRad = P(6);
        if (IsCompact)
        {
            if (_vol != null && !_volTarget.IsEmpty)
            {
                using (var dp = ThemeAndGraphics.RoundRect(_volTarget, ctrlRad))
                {
                    int bgA = _hoverVolTarget ? (light ? 24 : 30) : (light ? 12 : 16);
                    using var br = new SolidBrush(Color.FromArgb(bgA, fg));
                    g.FillPath(br, dp);
                    using var pen = new Pen(Color.FromArgb(_hoverVolTarget ? (light ? 36 : 44) : (light ? 20 : 24), fg), 1f);
                    g.DrawPath(pen, dp);
                }
                ThemeAndGraphics.DrawText(g, "\uE7F6", _fIconSmall, _volTarget, _hoverVolTarget ? fg : fg2, cf, _backdropActive, light);
            }
            DrawMixerButton(g, accent, fg, fg2, light, cf, radius: ctrlRad);
            return;
        }

        // Audio output device selector + per-app mixer button (quiet 6px neutral controls)
        if (_vol != null && !_volTarget.IsEmpty)
        {
            string devLabel = !string.IsNullOrEmpty(_vol.DeviceName) ? _vol.DeviceName : _vol.TargetLabel;
            string pillText = (_vol.IsMaster || string.Equals(_vol.TargetLabel, Media.FriendlyAppName, StringComparison.OrdinalIgnoreCase))
                ? devLabel
                : $"{_vol.TargetLabel} · {devLabel}";

            int maxPillW = Math.Max(P(96), Math.Min(Width - P(32) - _mixerBtn.Width - P(8), P(236)));
            int pillW = Math.Clamp(ThemeAndGraphics.MeasureTextWidth(pillText, _fTiny, _backdropActive) + P(44), P(96), maxPillW);
            int totalW = pillW + P(8) + _mixerBtn.Width;
            int startX = (Width - totalW) / 2;
            var chip = new Rectangle(startX, _volTarget.Y, pillW, _volTarget.Height);
            _volTarget = chip;
            _mixerBtn = new Rectangle(chip.Right + P(8), _mixerBtn.Y, _mixerBtn.Width, _mixerBtn.Height);

            using (var tp = ThemeAndGraphics.RoundRect(chip, ctrlRad))
            {
                using var br = new SolidBrush(Color.FromArgb(_hoverVolTarget ? (light ? 22 : 28) : (light ? 12 : 16), fg));
                g.FillPath(br, tp);
                using var tpen = new Pen(Color.FromArgb(_hoverVolTarget ? (light ? 34 : 42) : (light ? 20 : 24), fg), 1f);
                g.DrawPath(tpen, tp);
            }

            var iconR = new Rectangle(chip.X + P(8), chip.Y, P(16), chip.Height);
            var chevR = new Rectangle(chip.Right - P(18), chip.Y + P(1), P(12), chip.Height);
            var textR = new Rectangle(iconR.Right + P(4), chip.Y, Math.Max(16, chevR.Left - iconR.Right - P(4)), chip.Height);
            ThemeAndGraphics.DrawText(g, "\uE7F6", _fIconSmall, iconR, _hoverVolTarget ? fg : fg2, cf, _backdropActive, light);
            ThemeAndGraphics.DrawText(g, pillText, _fTiny, textR, _hoverVolTarget ? fg : fg2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding, _backdropActive, light);
            ThemeAndGraphics.DrawText(g, "\uE70D", _fIconTiny, chevR, fg2, cf, _backdropActive, light);
        }

        DrawMixerButton(g, accent, fg, fg2, light, cf, radius: ctrlRad);
    }

    void DrawMixerButton(Graphics g, Color accent, Color fg, Color fg2, bool light, TextFormatFlags cf, int radius)
    {
        if (_mixerBtn.IsEmpty) return;
        bool active = _mixerPopup is { IsDisposed: false, Visible: true };
        float ha = _btnAnim[11];
        var rf = _pressedBtn == 11 ? Rectangle.Inflate(_mixerBtn, -1, -1) : _mixerBtn;

        using (var path = ThemeAndGraphics.RoundRect(rf, radius))
        {
            int fillA = active ? (light ? 24 : 32) : (int)Math.Round((light ? 12 : 16) + 12 * ha);
            using var bg = new SolidBrush(Color.FromArgb(fillA, fg));
            g.FillPath(bg, path);
            int borderA = active ? (light ? 36 : 44) : (int)Math.Round((light ? 20 : 24) + 16 * ha);
            using var pen = new Pen(Color.FromArgb(borderA, fg), 1f);
            g.DrawPath(pen, path);
        }
        Color ic = active ? accent : (ha > 0.35f ? fg : fg2);
        ThemeAndGraphics.DrawText(g, "\uE9E9", _fIconSmall, rf, ic, cf, _backdropActive, light);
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

}
