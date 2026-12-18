using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace TaskbarPlayer;

sealed partial class FlyoutForm
{
    void ToggleLyrics()
    {
        if (!Media.HasSession) return;
        _showLyrics = !_showLyrics;
        _hoverLyricIdx = -1;
        _hoverLyricsCtrl = 0;
        if (_showLyrics)
            RequestLyricsForCurrentTrack();
        EnsureFxTimer();
        Invalidate(_cover);
        Invalidate(_actionsRect);
    }

    void CancelLyricsRequest()
    {
        var cts = _lyricsCts;
        _lyricsCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
        _lyricsLoading = false;
    }

    void RequestLyricsForCurrentTrack()
    {
        if (!Media.HasSession || string.IsNullOrWhiteSpace(Media.Title))
        {
            CancelLyricsRequest();
            _lyricsTrackKey = "";
            _lyricsResult = null;
            _lyricsLayout.Clear();
            return;
        }

        string title = Media.Title;
        string artist = Media.Artist;
        string album = Media.AlbumTitle;
        TimeSpan duration = Media.Duration;
        string key = LyricsService.BuildKey(title, artist);

        if (string.Equals(_lyricsTrackKey, key, StringComparison.Ordinal) && (_lyricsLoading || _lyricsResult != null))
            return;

        CancelLyricsRequest();
        _lyricsTrackKey = key;
        _lyricsResult = null;
        _lyricsLayout.Clear();
        _lyricsScrollY = 0;
        _lyricsTargetScrollY = 0;
        _lyricsManualUntilTick = 0;
        _hoverLyricIdx = -1;

        if (LyricsService.TryGetCached(title, artist, out var cached) && cached != null)
        {
            _lyricsResult = cached;
            RebuildLyricsLayout();
            UpdateLyricsTargetScroll(snap: true);
            Invalidate(_cover);
            return;
        }

        _lyricsLoading = true;
        var cts = new CancellationTokenSource();
        _lyricsCts = cts;
        var ct = cts.Token;
        EnsureFxTimer();
        Invalidate(_cover);

        _ = Task.Run(async () =>
        {
            try
            {
                var res = await LyricsService.GetLyricsAsync(title, artist, album, duration, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || IsDisposed || _closing) return;
                if (!IsHandleCreated) return;
                BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested || IsDisposed || _closing || !string.Equals(_lyricsTrackKey, key, StringComparison.Ordinal))
                        return;
                    _lyricsLoading = false;
                    _lyricsResult = res;
                    RebuildLyricsLayout();
                    UpdateLyricsTargetScroll(snap: true);
                    EnsureFxTimer();
                    Invalidate(_cover);
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                if (!IsDisposed && !_closing && IsHandleCreated)
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            if (IsDisposed || _closing || !string.Equals(_lyricsTrackKey, key, StringComparison.Ordinal)) return;
                            _lyricsLoading = false;
                            _lyricsResult = new LyricsResult(false, false, Array.Empty<LyricLine>(), key);
                            EnsureFxTimer();
                            Invalidate(_cover);
                        });
                    }
                    catch { }
                }
            }
        });
    }

    void RebuildLyricsLayout()
    {
        _lyricsLayout.Clear();
        _lyricsTotalHeight = 0f;
        if (_lyricsResult is not { Found: true } res || res.Lines.Count == 0 || _lyricsViewport.Width <= 20)
            return;

        int maxW = Math.Max(40, _lyricsViewport.Width - P(16));
        float lineGap = P(10);

        var g = ThemeAndGraphics.GetMeasurementGraphics(_bar.DeviceDpi);
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Near,
            Trimming = StringTrimming.Word
        };

        float y = P(8);
        for (int i = 0; i < res.Lines.Count; i++)
        {
            var line = res.Lines[i];
            var sz = g.MeasureString(line.Text, _fLyricActive, maxW, sf);
            float h = Math.Max(P(20), (float)Math.Ceiling(sz.Height) + P(4));
            _lyricsLayout.Add(new LyricLayoutItem(i, line.Time, line.Text, y, h));
            y += h + lineGap;
        }
        _lyricsTotalHeight = y + P(8);
    }

    int GetActiveLyricIndex()
    {
        if (_lyricsResult is not { Found: true, IsSynced: true } res || res.Lines.Count == 0)
            return -1;

        var pos = _seeking && Media.Duration > TimeSpan.Zero
            ? TimeSpan.FromSeconds(Media.Duration.TotalSeconds * _seekFrac)
            : Media.CurrentPosition();

        int offsetMs = LyricsService.GetOffsetMs(_lyricsTrackKey);
        return LyricsService.FindActiveLineIndex(res.Lines, pos, offsetMs);
    }

    void UpdateLyricsTargetScroll(bool snap = false)
    {
        if (_lyricsLayout.Count == 0 || _lyricsViewport.Height <= 0) return;

        if (_lyricsResult is { IsSynced: true } && Environment.TickCount64 >= _lyricsManualUntilTick)
        {
            int active = GetActiveLyricIndex();
            if (active >= 0 && active < _lyricsLayout.Count)
            {
                var item = _lyricsLayout[active];
                float desired = item.TopY + item.Height * 0.5f - _lyricsViewport.Height * 0.48f;
                float minS = -_lyricsViewport.Height * 0.25f;
                float maxS = Math.Max(minS, _lyricsTotalHeight - _lyricsViewport.Height * 0.65f);
                _lyricsTargetScrollY = Math.Clamp(desired, minS, maxS);
                if (snap) _lyricsScrollY = _lyricsTargetScrollY;
            }
        }
    }


    void DrawLyricsOverlay(Graphics g, int radius, Color accent, bool light)
    {
        float alpha = Math.Clamp(_lyricsFadeAnim, 0f, 1f);
        var saved = g.Save();
        using var clipPath = ThemeAndGraphics.RoundRect(_cover, radius);
        g.SetClip(clipPath);

        // Dark scrim over cover art for contrast
        using (var scrim = new LinearGradientBrush(
            _cover,
            Color.FromArgb((int)(216 * alpha), 12, 13, 18),
            Color.FromArgb((int)(228 * alpha), 10, 10, 15),
            90f))
        {
            g.FillRectangle(scrim, _cover);
        }

        // Soft accent glow at top of lyrics pane
        var topAccent = new Rectangle(_cover.X, _cover.Y, _cover.Width, P(90));
        using (var ag = new LinearGradientBrush(topAccent, Color.FromArgb((int)(65 * alpha), accent), Color.FromArgb(0, accent), 90f))
            g.FillRectangle(ag, topAccent);

        // Header label + optional Synced dot + timing offset (-0.5s / 0.0s / +0.5s) + Close X
        Color hdrCol = Color.FromArgb((int)(215 * alpha), 240, 240, 246);
        bool hasSynced = _lyricsResult is { Found: true, IsSynced: true };
        string hdrText = hasSynced
            ? $"●  {Strings.LyricsTitle}"
            : Strings.LyricsTitle;
        var hdrLabelRect = hasSynced
            ? new Rectangle(_lyricsHeaderRect.X, _lyricsHeaderRect.Y, Math.Max(20, _lyricsMinusRect.Left - _lyricsHeaderRect.X - P(6)), _lyricsHeaderRect.Height)
            : _lyricsHeaderRect;
        ThemeAndGraphics.DrawText(g, hdrText, _fTiny, hdrLabelRect, hdrCol,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
            alphaSafe: true, isLight: false, dropShadow: false);

        if (hasSynced)
        {
            int offMs = LyricsService.GetOffsetMs(_lyricsTrackKey);
            string offTxt = offMs == 0 ? "0.0s" : (offMs > 0 ? $"+{offMs / 1000.0:0.0}s" : $"{offMs / 1000.0:0.0}s");
            var cfCenter = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

            // Unified frosted glass mini-capsule around [- | 0.0s | +]
            var capsule = Rectangle.Union(_lyricsMinusRect, _lyricsPlusRect);
            using (var capPath = ThemeAndGraphics.RoundRect(capsule, capsule.Height / 2))
            {
                using var capBg = new SolidBrush(Color.FromArgb((int)(28 * alpha), Color.White));
                g.FillPath(capBg, capPath);
                Color capBorder = offMs != 0
                    ? Color.FromArgb((int)(140 * alpha), accent)
                    : Color.FromArgb((int)(52 * alpha), Color.White);
                using var capPen = new Pen(capBorder, 1f);
                g.DrawPath(capPen, capPath);
            }

            void DrawOffsetPart(Rectangle r, string label, int ctrlId, bool accented)
            {
                bool hov = _hoverLyricsCtrl == ctrlId;
                if (hov || accented)
                {
                    using var bp = ThemeAndGraphics.RoundRect(Rectangle.Inflate(r, -1, -1), P(7));
                    using var bbr = new SolidBrush(Color.FromArgb((int)((hov ? 64 : 42) * alpha), accented ? accent : Color.White));
                    g.FillPath(bbr, bp);
                }
                Color tc = accented ? ThemeAndGraphics.Mix(accent, Color.White, 0.55) : Color.FromArgb((int)((hov ? 255 : 210) * alpha), Color.White);
                ThemeAndGraphics.DrawText(g, label, _fTiny, r, tc, cfCenter, alphaSafe: true, isLight: false);
            }

            DrawOffsetPart(_lyricsMinusRect, "−", 1, false);
            DrawOffsetPart(_lyricsOffsetRect, offTxt, 2, offMs != 0);
            DrawOffsetPart(_lyricsPlusRect, "+", 3, false);

            using var sepPen = new Pen(Color.FromArgb((int)(34 * alpha), Color.White), 1f);
            g.DrawLine(sepPen, _lyricsOffsetRect.Left, capsule.Top + P(4), _lyricsOffsetRect.Left, capsule.Bottom - P(4));
            g.DrawLine(sepPen, _lyricsPlusRect.Left, capsule.Top + P(4), _lyricsPlusRect.Left, capsule.Bottom - P(4));
        }

        if (_hoverLyricsCtrl == 4)
        {
            using var cbr = new SolidBrush(Color.FromArgb((int)(48 * alpha), Color.White));
            g.FillEllipse(cbr, _lyricsCloseRect);
        }
        ThemeAndGraphics.DrawText(g, "\uE711", _fIconSmall, _lyricsCloseRect,
            Color.FromArgb((int)((_hoverLyricsCtrl == 4 ? 250 : 195) * alpha), Color.White),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
            alphaSafe: true, isLight: false);

        // Subtle divider below lyrics header
        using (var divPen = new Pen(Color.FromArgb((int)(30 * alpha), Color.White), 1f))
            g.DrawLine(divPen, _cover.X + P(12), _lyricsHeaderRect.Bottom + P(1), _cover.Right - P(12), _lyricsHeaderRect.Bottom + P(1));

        // Body content
        g.SetClip(_lyricsViewport, CombineMode.Intersect);
        if (_lyricsLoading)
        {
            int dots = Math.Max(0, _lyricsLastDots);
            string loadingText = Strings.LyricsLoading.TrimEnd('…', '.') + new string('.', dots);
            ThemeAndGraphics.DrawText(g, loadingText, _fArtist, _lyricsViewport,
                Color.FromArgb((int)(210 * alpha), 235, 235, 245),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
                alphaSafe: true, isLight: false);
        }
        else if (_lyricsResult is not { Found: true } || _lyricsLayout.Count == 0)
        {
            var iconRect = new Rectangle(_lyricsViewport.X, _lyricsViewport.Y + _lyricsViewport.Height / 2 - P(34), _lyricsViewport.Width, P(32));
            var msgRect = new Rectangle(_lyricsViewport.X, _lyricsViewport.Y + _lyricsViewport.Height / 2 + P(2), _lyricsViewport.Width, P(24));
            ThemeAndGraphics.DrawText(g, "\uE720", _fIconBig, iconRect,
                Color.FromArgb((int)(135 * alpha), Color.White),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
                alphaSafe: true, isLight: false);
            ThemeAndGraphics.DrawText(g, Strings.LyricsNotFound, _fArtist, msgRect,
                Color.FromArgb((int)(175 * alpha), 220, 220, 230),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
                alphaSafe: true, isLight: false);
        }
        else
        {
            bool synced = _lyricsResult.IsSynced;
            int activeIdx = synced ? GetActiveLyricIndex() : -1;
            float fadeZone = P(32);
            int padX = P(8);

            var prevHint = g.TextRenderingHint;
            var prevOffset = g.PixelOffsetMode;
            int prevContrast = g.TextContrast;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.TextContrast = 4;

            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.Word
            };

            for (int i = 0; i < _lyricsLayout.Count; i++)
            {
                var item = _lyricsLayout[i];
                float drawY = _lyricsViewport.Y + item.TopY - _lyricsScrollY;
                if (drawY + item.Height < _lyricsViewport.Y - P(10) || drawY > _lyricsViewport.Bottom + P(10))
                    continue;

                float midY = drawY + item.Height * 0.5f;
                float topFade = Math.Clamp((midY - _lyricsViewport.Y) / fadeZone, 0f, 1f);
                float botFade = Math.Clamp((_lyricsViewport.Bottom - midY) / fadeZone, 0f, 1f);
                float edge = Math.Min(topFade, botFade);
                if (edge <= 0.02f) continue;

                bool isActive = synced && i == activeIdx;
                bool isHovered = synced && i == _hoverLyricIdx;
                int dist = activeIdx >= 0 ? Math.Abs(i - activeIdx) : 0;

                float baseAlpha = !synced ? 225f
                    : isActive ? 255f
                    : isHovered ? 230f
                    : dist == 1 ? 155f
                    : dist == 2 ? 102f
                    : 68f;

                int finalAlpha = Math.Clamp((int)Math.Round(baseAlpha * edge * alpha), 0, 255);
                var lineRect = new RectangleF(_lyricsViewport.X + padX, drawY, _lyricsViewport.Width - 2 * padX, item.Height);

                if (isActive)
                {
                    var pillRect = RectangleF.Inflate(lineRect, P(4), P(2));
                    using var pillPath = RoundRectF(pillRect, P(8));
                    using var pillBr = new SolidBrush(Color.FromArgb(Math.Clamp((int)(52 * edge * alpha), 0, 120), accent));
                    g.FillPath(pillBr, pillPath);
                }
                else if (isHovered)
                {
                    var pillRect = RectangleF.Inflate(lineRect, P(4), P(2));
                    using var pillPath = RoundRectF(pillRect, P(8));
                    using var pillBr = new SolidBrush(Color.FromArgb(Math.Clamp((int)(24 * edge * alpha), 0, 80), Color.White));
                    g.FillPath(pillBr, pillPath);
                }

                var font = isActive ? _fLyricActive : _fLyric;
                Color textColor = isActive
                    ? Color.FromArgb(finalAlpha, Color.White)
                    : Color.FromArgb(finalAlpha, 232, 234, 244);

                using var tbr = new SolidBrush(textColor);
                g.DrawString(item.Text, font, tbr, lineRect, sf);
            }

            g.TextRenderingHint = prevHint;
            g.PixelOffsetMode = prevOffset;
            g.TextContrast = prevContrast;
        }

        g.Restore(saved);
    }

}
