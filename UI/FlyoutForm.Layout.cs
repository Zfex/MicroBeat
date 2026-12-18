namespace TaskbarPlayer;

sealed partial class FlyoutForm
{
    void EnsureLayout()
    {
        if (_layoutDirty)
        {
            DoLayout();
            _layoutDirty = false;
        }
    }

    void DoLayout()
    {
        if (IsCompact) DoCompactLayout();
        else DoFullLayout();
    }

    string GetSourceChipLabel()
    {
        var sessions = Media.GetSessions();
        string app = Media.HasSession ? Media.FriendlyAppName : "MicroBeat";
        string prefix = Media.HasSession ? (Media.Playing ? "▶ " : "⏸ ") : "";
        string suffix = sessions.Count > 1 ? $" ({sessions.Count}) ▾" : "";
        return prefix + app + suffix;
    }

    void DoFullLayout()
    {
        int pad = P(20), w = Width;

        // Top header row: unified Source chip (left) + utility cluster [Lyrics | Compact | Pin | Settings] (right)
        int headerY = P(12);
        int headerH = P(28);
        int btnSz = P(28);
        int btnGap = P(5);
        _headerRect = new Rectangle(0, headerY - P(2), w, headerH + P(4));

        _settingsBtn = new Rectangle(w - pad - btnSz, headerY, btnSz, btnSz);
        _pinBtn = new Rectangle(_settingsBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _compactBtn = new Rectangle(_pinBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _lyricsBtn = new Rectangle(_compactBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _actionsRect = _headerRect;

        int maxChipW = Math.Max(P(64), _lyricsBtn.Left - pad - P(8));
        int chipTextW = ThemeAndGraphics.MeasureTextWidth(GetSourceChipLabel(), _fTiny, _backdropActive) + P(30);
        int chipW = Math.Clamp(chipTextW, P(72), maxChipW);
        _sourceChipRect = new Rectangle(pad, headerY, chipW, headerH);

        // Album art stage + ambient glow footprint + in-place lyrics viewport & timing offset controls
        int coverY = headerY + headerH + P(10);
        int coverSize = w - 2 * pad;
        _cover = new Rectangle(pad, coverY, coverSize, coverSize);
        _coverShadowRect = Rectangle.Inflate(_cover, P(16), P(18));
        _coverGlowBounds = Rectangle.Inflate(_cover, P(48), P(44));
        _lyricsHeaderRect = new Rectangle(_cover.X + P(12), _cover.Y + P(8), _cover.Width - P(24), P(26));
        _lyricsCloseRect = new Rectangle(_cover.Right - P(34), _cover.Y + P(9), P(24), P(24));
        int ctrlY = _cover.Y + P(11);
        int ctrlH = P(20);
        _lyricsPlusRect = new Rectangle(_lyricsCloseRect.Left - P(6) - P(20), ctrlY, P(20), ctrlH);
        _lyricsOffsetRect = new Rectangle(_lyricsPlusRect.Left - P(2) - P(42), ctrlY, P(42), ctrlH);
        _lyricsMinusRect = new Rectangle(_lyricsOffsetRect.Left - P(2) - P(20), ctrlY, P(20), ctrlH);
        _lyricsViewport = new Rectangle(_cover.X + P(10), _cover.Y + P(36), _cover.Width - P(20), _cover.Height - P(46));

        // Full-width Title & Artist (no side button stealing horizontal space!)
        int infoY = _cover.Bottom + P(13);
        int textW = w - 2 * pad;
        _title = new Rectangle(pad, infoY, textW, P(28));
        _artist = new Rectangle(pad, infoY + P(28), textW, P(21));
        _titleArtistRect = Rectangle.Union(_title, _artist);

        // Interactive seekbar + hover/scrub time preview tooltip zone + timestamps
        int progY = _artist.Bottom + P(14);
        _progBase = new Rectangle(pad, progY, w - 2 * pad, P(6));
        _progHit = new Rectangle(pad - P(6), progY - P(10), w - 2 * pad + P(12), P(26));
        _times = new Rectangle(pad, progY + P(10), w - 2 * pad, P(17));
        _progSectionRect = new Rectangle(0, progY - P(36), w, _times.Bottom - (progY - P(36)) + P(6));

        // Transport row: Shuffle | Prev | Play | Next | Repeat
        int cy = _times.Bottom + P(32);
        int ps = P(52), bs = P(40), ss = P(32);
        _play = new Rectangle(w / 2 - ps / 2, cy - ps / 2, ps, ps);
        _prev = new Rectangle(_play.Left - P(14) - bs, cy - bs / 2, bs, bs);
        _next = new Rectangle(_play.Right + P(14), cy - bs / 2, bs, bs);
        _shuffle = new Rectangle(_prev.Left - P(10) - ss, cy - ss / 2, ss, ss);
        _repeat = new Rectangle(_next.Right + P(10), cy - ss / 2, ss, ss);
        _transportRect = new Rectangle(0, _play.Top - P(14), w, _play.Height + P(28));

        // Volume row and audio output selector
        int volY = _play.Bottom + P(10);
        int vh = P(26);
        _volIcon = new Rectangle(pad, volY, vh, vh);
        _volText = new Rectangle(w - pad - P(38), volY, P(38), vh);
        int sx = _volIcon.Right + P(8);
        _volSliderBase = new Rectangle(sx, volY + (vh - P(6)) / 2, Math.Max(20, _volText.Left - P(8) - sx), P(6));
        _volHit = Rectangle.Inflate(_volSliderBase, P(6), P(10));
        int chipPillW = Math.Min(w - 2 * pad, P(240));
        _volTarget = new Rectangle((w - chipPillW) / 2, volY + vh + P(4), chipPillW, P(22));
        _volSectionRect = new Rectangle(0, volY - P(6), w, (_volTarget.Bottom - (volY - P(6))) + P(6));

        if (_lyricsResult is { Found: true })
            RebuildLyricsLayout();
    }

    void DoCompactLayout()
    {
        int pad = P(14), w = Width;

        // Compact header: Source chip (left) + [Expand | Pin | Settings] (right)
        int headerY = P(9);
        int headerH = P(24);
        int btnSz = P(24);
        int btnGap = P(4);
        _headerRect = new Rectangle(0, headerY - P(2), w, headerH + P(4));

        _settingsBtn = new Rectangle(w - pad - btnSz, headerY, btnSz, btnSz);
        _pinBtn = new Rectangle(_settingsBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _compactBtn = new Rectangle(_pinBtn.Left - btnGap - btnSz, headerY, btnSz, btnSz);
        _lyricsBtn = Rectangle.Empty;
        _actionsRect = _headerRect;

        int maxChipW = Math.Max(P(64), _compactBtn.Left - pad - P(8));
        int chipTextW = ThemeAndGraphics.MeasureTextWidth(GetSourceChipLabel(), _fTiny, _backdropActive) + P(18);
        int chipW = Math.Clamp(chipTextW, P(64), maxChipW);
        _sourceChipRect = new Rectangle(pad, headerY, chipW, headerH);

        // Horizontal stage: square cover left + track info, seekbar, transport & volume right
        int coverY = headerY + headerH + P(8);
        int coverSize = Height - coverY - P(14);
        _cover = new Rectangle(pad, coverY, coverSize, coverSize);
        _coverShadowRect = Rectangle.Inflate(_cover, P(10), P(10));
        _coverGlowBounds = Rectangle.Inflate(_cover, P(28), P(24));
        _lyricsHeaderRect = Rectangle.Empty;
        _lyricsCloseRect = Rectangle.Empty;
        _lyricsMinusRect = Rectangle.Empty;
        _lyricsOffsetRect = Rectangle.Empty;
        _lyricsPlusRect = Rectangle.Empty;
        _lyricsViewport = Rectangle.Empty;

        int rx = _cover.Right + P(14);
        int rw = Math.Max(P(120), w - rx - pad);

        _title = new Rectangle(rx, coverY - P(1), rw, P(24));
        _artist = new Rectangle(rx, _title.Bottom, rw, P(19));
        _titleArtistRect = Rectangle.Union(_title, _artist);

        int progY = _artist.Bottom + P(11);
        _progBase = new Rectangle(rx, progY, rw, P(5));
        _progHit = new Rectangle(rx - P(4), progY - P(8), rw + P(8), P(21));
        _times = new Rectangle(rx, progY + P(7), rw, P(15));
        _progSectionRect = new Rectangle(rx - P(6), progY - P(32), rw + P(12), _times.Bottom - (progY - P(32)) + P(4));

        // Bottom compact row: [Prev | Play | Next]  +  [VolIcon | VolSlider | OutputDeviceBtn]
        int rowCy = _cover.Bottom - P(17);
        int ps = P(34), bs = P(28);
        _prev = new Rectangle(rx, rowCy - bs / 2, bs, bs);
        _play = new Rectangle(_prev.Right + P(4), rowCy - ps / 2, ps, ps);
        _next = new Rectangle(_play.Right + P(4), rowCy - bs / 2, bs, bs);
        _shuffle = Rectangle.Empty;
        _repeat = Rectangle.Empty;
        _transportRect = Rectangle.Inflate(Rectangle.Union(_prev, Rectangle.Union(_play, _next)), P(8), P(8));

        int devSz = P(24);
        _volTarget = new Rectangle(w - pad - devSz, rowCy - devSz / 2, devSz, devSz);
        int viSz = P(24);
        _volIcon = new Rectangle(_next.Right + P(10), rowCy - viSz / 2, viSz, viSz);
        int vsx = _volIcon.Right + P(4);
        int vsw = Math.Max(P(28), _volTarget.Left - P(6) - vsx);
        _volSliderBase = new Rectangle(vsx, rowCy - P(3), vsw, P(5));
        _volHit = Rectangle.Inflate(_volSliderBase, P(4), P(9));
        _volText = Rectangle.Empty;
        _volSectionRect = new Rectangle(_volIcon.Left - P(4), rowCy - P(16), w - pad - (_volIcon.Left - P(4)) + P(4), P(32));
    }


    int HitButton(Point p) =>
        _prev.Contains(p) ? 1 :
        _play.Contains(p) ? 2 :
        _next.Contains(p) ? 3 :
        _volIcon.Contains(p) ? 4 :
        (!_shuffle.IsEmpty && _shuffle.Contains(p)) ? 5 :
        (!_repeat.IsEmpty && _repeat.Contains(p)) ? 6 :
        _settingsBtn.Contains(p) ? 7 :
        (!_lyricsBtn.IsEmpty && Media.HasSession && _lyricsBtn.Contains(p)) ? 8 :
        _pinBtn.Contains(p) ? 9 :
        _compactBtn.Contains(p) ? 10 : 0;

    int HitLyricsHeaderCtrl(Point p)
    {
        if (!_showLyrics || IsCompact) return 0;
        if (_lyricsCloseRect.Contains(p)) return 4;
        if (_lyricsResult is { Found: true, IsSynced: true })
        {
            if (_lyricsMinusRect.Contains(p)) return 1;
            if (_lyricsOffsetRect.Contains(p)) return 2;
            if (_lyricsPlusRect.Contains(p)) return 3;
        }
        return 0;
    }

    int HitLyricLine(Point p)
    {
        if (!_showLyrics || IsCompact || _lyricsResult is not { Found: true, IsSynced: true } || Media.Duration <= TimeSpan.Zero)
            return -1;
        if (!_lyricsViewport.Contains(p)) return -1;

        for (int i = 0; i < _lyricsLayout.Count; i++)
        {
            var item = _lyricsLayout[i];
            float drawY = _lyricsViewport.Y + item.TopY - _lyricsScrollY;
            if (p.Y >= drawY && p.Y <= drawY + item.Height)
                return i;
        }
        return -1;
    }

    double ProgFrac(int x) => Math.Clamp((x - _progBase.X) / (double)Math.Max(1, _progBase.Width), 0, 1);

    void SetVolFromX(int x)
    {
        float v = (float)Math.Clamp((x - _volSliderBase.X) / (double)Math.Max(1, _volSliderBase.Width), 0, 1);
        v = (float)Math.Round(v * 100f) / 100f;
        _volValue = v;
        _volInit = true;
        QueueVolumeSet(v);
        EnsureFxTimer();
        Invalidate(_volSectionRect);
    }

    void InvalidateButtonSection(int btn)
    {
        if (btn == 7 || btn == 8 || btn == 9 || btn == 10) Invalidate(_headerRect);
        else if (btn == 4) Invalidate(_volSectionRect);
        else if (btn != 0) Invalidate(_transportRect);
    }

}
