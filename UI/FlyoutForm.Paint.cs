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

        // Blurred cover backdrop
        if (coverThumb != null)
        {
            var blurRect = new Rectangle(0, 0, Width, IsCompact ? Height : P(390));
            ThemeAndGraphics.DrawBlurredCoverBackdrop(bg, coverThumb, blurRect, light, _backdropActive);
        }

        // Top accent wash and glass reflection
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

        // Radial glow behind cover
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

        // Drop shadow under cover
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

        EnsureBackgroundCache(accent, accent2, light);
        if (_bgCacheBmp != null)
            ThemeAndGraphics.BlitRegionPixelExact(g, _bgCacheBmp, clip);

        if (clip.IntersectsWith(_headerRect))
            DrawHeader(g, accent, fg, fg2, light);

        if (clip.IntersectsWith(_cover))
            DrawCoverStage(g, accent, accent2, fg, light);

        if (clip.IntersectsWith(_titleArtistRect))
            DrawTitleAndArtist(g, fg, fg2, light);

        if (clip.IntersectsWith(_progSectionRect))
            DrawSeekBar(g, accent, accent2, fg, fg2, light);

        if (clip.IntersectsWith(_transportRect))
            DrawTransport(g, accent, accent2, fg, fg2, light);

        if (clip.IntersectsWith(_volSectionRect))
            DrawVolume(g, accent, accent2, fg, fg2, light);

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

        // Right: utility buttons [Lyrics | Compact/Expand | Pin | Settings]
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

            if (isActive && enabled)
                ThemeAndGraphics.DrawRadialGlow(g, Rectangle.Inflate(rf, P(5), P(5)), accent, light ? 45 : 70);

            using var path = ThemeAndGraphics.RoundRect(rf, rad);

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

        // Play / Pause button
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

        // Audio output device selector pill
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

}
