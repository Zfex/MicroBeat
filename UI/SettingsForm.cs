using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace TaskbarPlayer;

sealed class SettingsForm : Form
{
    readonly PlayerBar _bar;
    AppSettings S => _bar.Settings;

    readonly Font _fBrand, _fTitle, _fNav, _fNavActive, _fRow, _fSeg, _fSmall, _fMono, _fIcon;
    bool _lastLight;
    BackdropMode _lastBackdrop;
    bool _backdropActive;

    // 3 sidebar sections: 0 = Widget, 1 = Appearance, 2 = Controls
    int _activeTab;
    float _tabAnimPos;
    int _hoverTab = -1;
    Rectangle _sidebarRect, _headerRect, _closeBtnRect;
    readonly Rectangle[] _tabRects = new Rectangle[3];

    enum ButtonKind { Segment, Preset, Action }

    sealed record CardBox(Rectangle Rect, int[] DividersY);
    sealed record SegTrack(Rectangle Rect);
    sealed record ButtonHit(Rectangle Rect, string Label, bool Selected, Action OnClick, ButtonKind Kind, bool IsDanger = false, float ProgressFill = -1f);
    sealed record ToggleHit(string Key, Rectangle RowRect, Rectangle SwitchRect, string Label, bool Value, Action OnToggle);
    sealed record HotkeyHit(int Id, Rectangle RowRect, Rectangle PillRect, string Label, HotkeyBinding Binding, Action<HotkeyBinding> OnSet);
    sealed record TextItem(Rectangle Rect, string Text, bool Muted = false, bool Mono = false);

    enum UpdateUiState { Idle, Checking, UpToDate, NoReleases, Available, Downloading, Launching, Error }

    UpdateUiState _updateState = UpdateUiState.Idle;
    UpdateCheckResult? _updateInfo;
    int _updateProgressPct;
    CancellationTokenSource? _updateCts;

    readonly List<CardBox> _cards = new();
    readonly List<SegTrack> _tracks = new();
    readonly List<ButtonHit> _buttons = new();
    readonly List<ToggleHit> _toggles = new();
    readonly List<HotkeyHit> _hotkeys = new();
    readonly List<TextItem> _labels = new();
    readonly Dictionary<string, float> _toggleAnim = new(StringComparer.Ordinal);

    int _hoverBtn = -1;
    int _hoverToggle = -1;
    int _hoverHotkey = -1;
    int _recordingHotkeyId;
    bool _hoverClose;

    readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 16 };
    readonly Stopwatch _animSw = new();

    bool _dragging;
    Point _dragStartScreen;
    Point _dragStartWin;

    float DpiScale => DeviceDpi / 96f;
    int P(float v) => (int)Math.Round(v * DpiScale);

    public SettingsForm(PlayerBar bar)
    {
        _bar = bar;
        _lastLight = bar.Light;
        _lastBackdrop = bar.Settings.Backdrop;

        Text = "MicroBeat — " + Strings.SettingsWindowTitle;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = bar.Bg;

        _fBrand = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" }, 9.5f);
        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Display Semibold", "Segoe UI Semibold", "Segoe UI" }, 12f);
        _fNav = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 9f);
        _fNavActive = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" }, 9f);
        _fRow = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 8.75f);
        _fSeg = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 8.25f);
        _fSmall = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Small", "Segoe UI" }, 7.75f);
        _fMono = ThemeAndGraphics.PickMonoFont(8.0f);
        _fIcon = ThemeAndGraphics.PickFont(new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 9.5f);

        _animTimer.Tick += OnAnimTick;

        _bar.ThemeOrSettingChanged += OnParentUpdated;
        _bar.LanguageChanged += OnParentUpdated;
        _bar.AccentChanged += OnAccentUpdated;

        RebuildLayout(resizeForm: true);
        PositionOnCurrentScreen();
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
        _lastBackdrop = _bar.Settings.Backdrop;
        _backdropActive = NativeMethods.ApplySystemBackdrop(Handle, _lastBackdrop, _bar.Light);
        BackColor = _backdropActive ? Color.Black : _bar.Bg;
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
        StopHotkeyRecording();
        CancelUpdateTask();
        _animTimer.Stop();
        _bar.ThemeOrSettingChanged -= OnParentUpdated;
        _bar.LanguageChanged -= OnParentUpdated;
        _bar.AccentChanged -= OnAccentUpdated;
    }

    void CancelUpdateTask()
    {
        var cts = _updateCts;
        _updateCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    void HandleUpdateButtonClick()
    {
        if (_updateState is UpdateUiState.Checking or UpdateUiState.Downloading or UpdateUiState.Launching)
            return;

        if (_updateState == UpdateUiState.Available && _updateInfo != null)
        {
            StartUpdateDownload(_updateInfo);
            return;
        }

        StartUpdateCheck();
    }

    void StartUpdateCheck()
    {
        CancelUpdateTask();
        var cts = new CancellationTokenSource();
        _updateCts = cts;
        var ct = cts.Token;

        _updateState = UpdateUiState.Checking;
        _updateProgressPct = 0;
        RefreshSelf();

        _ = Task.Run(async () =>
        {
            try
            {
                var res = await UpdateService.CheckForUpdateAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || IsDisposed || !IsHandleCreated) return;
                BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested || IsDisposed) return;
                    _updateInfo = res;
                    _updateState = res.Status switch
                    {
                        UpdateCheckStatus.UpdateAvailable => UpdateUiState.Available,
                        UpdateCheckStatus.UpToDate => UpdateUiState.UpToDate,
                        UpdateCheckStatus.NoReleasesYet => UpdateUiState.NoReleases,
                        _ => UpdateUiState.Error
                    };
                    RefreshSelf();
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            if (IsDisposed) return;
                            _updateState = UpdateUiState.Error;
                            RefreshSelf();
                        });
                    }
                    catch { }
                }
            }
        });
    }

    void StartUpdateDownload(UpdateCheckResult info)
    {
        CancelUpdateTask();
        var cts = new CancellationTokenSource();
        _updateCts = cts;
        var ct = cts.Token;

        _updateState = UpdateUiState.Downloading;
        _updateProgressPct = 0;
        RefreshSelf();

        var progress = new Progress<int>(pct =>
        {
            if (IsDisposed || _updateState != UpdateUiState.Downloading) return;
            _updateProgressPct = pct;
            if (pct >= 100) _updateState = UpdateUiState.Launching;
            RefreshSelf();
        });

        _ = Task.Run(async () =>
        {
            try
            {
                bool ok = await UpdateService.DownloadAndLaunchInstallerAsync(info, progress, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || IsDisposed || !IsHandleCreated) return;
                BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested || IsDisposed) return;
                    _updateState = ok ? UpdateUiState.Launching : UpdateUiState.Error;
                    RefreshSelf();
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            if (IsDisposed) return;
                            _updateState = UpdateUiState.Error;
                            RefreshSelf();
                        });
                    }
                    catch { }
                }
            }
        });
    }

    string GetUpdateButtonLabel() => _updateState switch
    {
        UpdateUiState.Checking => Strings.CheckingUpdates,
        UpdateUiState.UpToDate => Strings.UpToDate(Strings.AppVersionDisplay),
        UpdateUiState.NoReleases => Strings.NoReleasesYet(Strings.AppVersionDisplay),
        UpdateUiState.Available => Strings.InstallUpdate(_updateInfo?.TagName ?? ""),
        UpdateUiState.Downloading => Strings.DownloadingUpdate(_updateInfo?.TagName ?? "", _updateProgressPct),
        UpdateUiState.Launching => Strings.LaunchingInstaller,
        UpdateUiState.Error => Strings.UpdateErrorRetry,
        _ => Strings.CheckUpdates(Strings.AppVersionDisplay)
    };

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (_recordingHotkeyId != 0)
        {
            StopHotkeyRecording();
            Invalidate();
        }
    }

    void StartHotkeyRecording(int id)
    {
        _recordingHotkeyId = id;
        _bar.SetHotkeysPaused(true);
        Invalidate();
    }

    void StopHotkeyRecording()
    {
        if (_recordingHotkeyId == 0) return;
        _recordingHotkeyId = 0;
        _bar.SetHotkeysPaused(false);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_recordingHotkeyId != 0)
        {
            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.Escape)
            {
                StopHotkeyRecording();
                Invalidate();
                return true;
            }
            if (key is Keys.Back or Keys.Delete)
            {
                CommitRecordedHotkey(new HotkeyBinding(0, 0));
                return true;
            }
            if (key is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey
                or Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey
                or Keys.Menu or Keys.LMenu or Keys.RMenu
                or Keys.LWin or Keys.RWin or Keys.None)
            {
                return true;
            }

            uint mods = 0;
            if ((keyData & Keys.Control) != 0) mods |= NativeMethods.MOD_CONTROL;
            if ((keyData & Keys.Alt) != 0) mods |= NativeMethods.MOD_ALT;
            if ((keyData & Keys.Shift) != 0) mods |= NativeMethods.MOD_SHIFT;
            if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) & 0x8000) != 0 ||
                (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN) & 0x8000) != 0)
                mods |= NativeMethods.MOD_WIN;

            if (mods != 0)
                CommitRecordedHotkey(new HotkeyBinding(mods, (uint)key));
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void CommitRecordedHotkey(HotkeyBinding next)
    {
        int id = _recordingHotkeyId;
        StopHotkeyRecording();
        foreach (var h in _hotkeys)
        {
            if (h.Id == id)
            {
                h.OnSet(next);
                break;
            }
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_recordingHotkeyId != 0) return;
        if (e.KeyCode == Keys.Escape) Close();
        else if (e.KeyCode == Keys.D1) SelectTab(0);
        else if (e.KeyCode == Keys.D2) SelectTab(1);
        else if (e.KeyCode == Keys.D3) SelectTab(2);
        else if (e.KeyCode == Keys.Up) SelectTab((_activeTab + 2) % 3);
        else if (e.KeyCode == Keys.Down) SelectTab((_activeTab + 1) % 3);
    }

    void OnParentUpdated()
    {
        if (IsDisposed) return;
        Text = "MicroBeat — " + Strings.SettingsWindowTitle;
        if (IsHandleCreated)
        {
            if (_lastLight != _bar.Light)
            {
                _lastLight = _bar.Light;
                NativeMethods.ApplyDarkModeAttribute(Handle, !_bar.Light);
            }
            ApplyBackdrop();
        }
        else
        {
            BackColor = _bar.Bg;
        }
        RebuildLayout(resizeForm: false);
        Invalidate();
    }

    void OnAccentUpdated()
    {
        if (!IsDisposed) Invalidate();
    }

    void SelectTab(int tab)
    {
        tab = Math.Clamp(tab, 0, 2);
        if (_activeTab == tab) return;
        StopHotkeyRecording();
        _activeTab = tab;
        _hoverBtn = -1;
        _hoverToggle = -1;
        _hoverHotkey = -1;
        RebuildLayout(resizeForm: false);
        EnsureAnimTimer();
        Invalidate();
    }

    void PositionOnCurrentScreen()
    {
        var screen = Screen.FromPoint(Cursor.Position);
        var wa = screen.WorkingArea;
        int x = Math.Clamp(wa.Left + (wa.Width - Width) / 2, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - Width - 8));
        int y = Math.Clamp(wa.Top + (wa.Height - Height) / 2, wa.Top + 8, Math.Max(wa.Top + 8, wa.Bottom - Height - 8));
        Location = new Point(x, y);
    }

    bool NeedsAnim()
    {
        if (Math.Abs(_tabAnimPos - _activeTab) > 0.005f) return true;
        foreach (var t in _toggles)
        {
            float target = t.Value ? 1f : 0f;
            float cur = _toggleAnim.TryGetValue(t.Key, out var v) ? v : target;
            if (Math.Abs(cur - target) > 0.005f) return true;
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
        if (IsDisposed) { _animTimer.Stop(); return; }
        float dt = Math.Clamp((float)_animSw.Elapsed.TotalSeconds, 0.001f, 0.05f);
        _animSw.Restart();
        float factor = 1f - MathF.Exp(-18f * dt);
        bool dirty = false;

        float tDiff = _activeTab - _tabAnimPos;
        if (Math.Abs(tDiff) > 0.005f)
        {
            _tabAnimPos += tDiff * factor;
            dirty = true;
        }
        else if (_tabAnimPos != _activeTab)
        {
            _tabAnimPos = _activeTab;
            dirty = true;
        }

        foreach (var t in _toggles)
        {
            float target = t.Value ? 1f : 0f;
            float cur = _toggleAnim.TryGetValue(t.Key, out var v) ? v : target;
            float diff = target - cur;
            if (Math.Abs(diff) > 0.005f)
            {
                _toggleAnim[t.Key] = cur + diff * factor;
                dirty = true;
            }
            else if (cur != target)
            {
                _toggleAnim[t.Key] = target;
                dirty = true;
            }
        }

        if (dirty) Invalidate();
        if (!NeedsAnim()) _animTimer.Stop();
    }

    void RebuildLayout(bool resizeForm)
    {
        _cards.Clear();
        _tracks.Clear();
        _buttons.Clear();
        _toggles.Clear();
        _hotkeys.Clear();
        _labels.Clear();

        // Fixed two-pane window on strict 4px grid (zero height jumping between tabs)
        int w = P(608);
        int h = P(512);
        int railW = P(168);
        int headerH = P(48);
        int pad = P(20);
        int contentX = railW + pad;
        int contentW = w - railW - 2 * pad;

        _sidebarRect = new Rectangle(0, 0, railW, h);
        _headerRect = new Rectangle(0, 0, w, headerH);
        int closeSize = P(28);
        _closeBtnRect = new Rectangle(w - P(12) - closeSize, (headerH - closeSize) / 2, closeSize, closeSize);

        // Sidebar nav items (32px tall, 4px gap, 12px side inset)
        int navY = P(64);
        int navH = P(32);
        int navGap = P(4);
        int navPad = P(12);
        for (int i = 0; i < 3; i++)
            _tabRects[i] = new Rectangle(navPad, navY + i * (navH + navGap), railW - 2 * navPad, navH);

        int y = headerH + P(4);
        int cardPadX = P(12);

        void BuildCard(Action<List<int>> populate)
        {
            int startY = y;
            var dividers = new List<int>();
            populate(dividers);
            _cards.Add(new CardBox(new Rectangle(contentX, startY, contentW, y - startY), dividers.ToArray()));
            y += P(12);
        }

        void AddInlineSegmentedRow(List<int> dividers, string label, int trackW, (string Text, bool Selected, Action OnClick)[] options, bool isFirst)
        {
            if (!isFirst) dividers.Add(y);
            int rowH = P(40);
            int trackH = P(28);
            int tx = contentX + contentW - cardPadX - trackW;
            int ty = y + (rowH - trackH) / 2;

            _labels.Add(new TextItem(new Rectangle(contentX + cardPadX, y, Math.Max(40, tx - contentX - cardPadX - P(8)), rowH), label));

            var trackRect = new Rectangle(tx, ty, trackW, trackH);
            _tracks.Add(new SegTrack(trackRect));

            int segPad = P(2);
            int innerW = trackW - 2 * segPad;
            int count = options.Length;
            int segW = innerW / count;
            for (int i = 0; i < count; i++)
            {
                int sx = tx + segPad + i * segW;
                int actualW = (i == count - 1) ? (tx + segPad + innerW - sx) : segW;
                _buttons.Add(new ButtonHit(new Rectangle(sx, ty + segPad, actualW, trackH - 2 * segPad),
                    options[i].Text, options[i].Selected, options[i].OnClick, ButtonKind.Segment));
            }
            y += rowH;
        }

        void AddStackedSegmentedRow(List<int> dividers, string label, (string Text, bool Selected, Action OnClick)[] options, bool isFirst)
        {
            if (!isFirst) dividers.Add(y);
            int lblY = y + P(8);
            int lblH = P(16);
            _labels.Add(new TextItem(new Rectangle(contentX + cardPadX, lblY, contentW - 2 * cardPadX, lblH), label));

            int trackY = lblY + lblH + P(8);
            int trackH = P(28);
            int trackW = contentW - 2 * cardPadX;
            var trackRect = new Rectangle(contentX + cardPadX, trackY, trackW, trackH);
            _tracks.Add(new SegTrack(trackRect));

            int segPad = P(2);
            int innerW = trackW - 2 * segPad;
            int count = options.Length;
            int segW = innerW / count;
            for (int i = 0; i < count; i++)
            {
                int sx = trackRect.X + segPad + i * segW;
                int actualW = (i == count - 1) ? (trackRect.X + segPad + innerW - sx) : segW;
                _buttons.Add(new ButtonHit(new Rectangle(sx, trackY + segPad, actualW, trackH - 2 * segPad),
                    options[i].Text, options[i].Selected, options[i].OnClick, ButtonKind.Segment));
            }
            y = trackY + trackH + P(8);
        }

        void AddToggleRow(List<int> dividers, string key, string label, bool val, Action onToggle, bool isFirst)
        {
            if (!isFirst) dividers.Add(y);
            if (!_toggleAnim.ContainsKey(key))
                _toggleAnim[key] = val ? 1f : 0f;

            int rowH = P(36);
            int swW = P(36), swH = P(20);
            var rowRect = new Rectangle(contentX, y, contentW, rowH);
            var swRect = new Rectangle(contentX + contentW - cardPadX - swW, y + (rowH - swH) / 2, swW, swH);
            _toggles.Add(new ToggleHit(key, rowRect, swRect, label, val, onToggle));
            y += rowH;
        }

        void AddHotkeyRow(List<int> dividers, int id, string label, HotkeyBinding binding, Action<HotkeyBinding> onSet)
        {
            dividers.Add(y);
            int rowH = P(36);
            int pillW = P(160);
            int pillH = P(24);
            var rowR = new Rectangle(contentX, y, contentW, rowH);
            var pillR = new Rectangle(contentX + contentW - cardPadX - pillW, y + (rowH - pillH) / 2, pillW, pillH);
            _hotkeys.Add(new HotkeyHit(id, rowR, pillR, label, binding, onSet));
            y += rowH;
        }

        if (_activeTab == 0)
        {
            // TAB 0: WIDGET
            BuildCard(divs =>
            {
                AddStackedSegmentedRow(divs, Strings.TaskbarPosition, new (string, bool, Action)[]
                {
                    (Strings.PositionLeft, S.PositionMode == BarPositionMode.Left, () => ApplyPosition(BarPositionMode.Left)),
                    (Strings.PositionAfterStart, S.PositionMode == BarPositionMode.LeftAfterStart, () => ApplyPosition(BarPositionMode.LeftAfterStart)),
                    (Strings.PositionBeforeTray, S.PositionMode == BarPositionMode.RightBeforeTray, () => ApplyPosition(BarPositionMode.RightBeforeTray)),
                    (Strings.PositionCustom, S.PositionMode == BarPositionMode.Custom, () => ApplyPosition(BarPositionMode.Custom))
                }, isFirst: true);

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
                    AddInlineSegmentedRow(divs, Strings.Monitor, P(228), monOpts.ToArray(), isFirst: false);
                }

                AddInlineSegmentedRow(divs, Strings.WidgetWidth, P(204), new (string, bool, Action)[]
                {
                    ("280 px", S.BarWidth == 280, () => ApplyWidth(280)),
                    ("360 px", S.BarWidth == 360, () => ApplyWidth(360)),
                    ("440 px", S.BarWidth == 440, () => ApplyWidth(440))
                }, isFirst: false);

                AddInlineSegmentedRow(divs, Strings.VerticalMargin, P(192), new (string, bool, Action)[]
                {
                    ("0", S.VerticalMargin == 0, () => ApplyMargin(0)),
                    ("3", S.VerticalMargin == 3, () => ApplyMargin(3)),
                    ("5", S.VerticalMargin == 5, () => ApplyMargin(5)),
                    ("8 px", S.VerticalMargin == 8, () => ApplyMargin(8))
                }, isFirst: false);
            });

            BuildCard(divs =>
            {
                AddToggleRow(divs, "taskbarViz", Strings.TaskbarVisualizer, S.TaskbarVisualizer, () =>
                {
                    S.TaskbarVisualizer = !S.TaskbarVisualizer;
                    _bar.ApplySettingsUpdate();
                    RefreshSelf();
                }, isFirst: true);
                AddToggleRow(divs, "taskbarLyrics", Strings.TaskbarLyrics, S.TaskbarLyrics, () =>
                {
                    S.TaskbarLyrics = !S.TaskbarLyrics;
                    _bar.ApplySettingsUpdate(taskbarLyrics: true);
                    RefreshSelf();
                }, isFirst: false);
                AddToggleRow(divs, "trackToast", Strings.TrackChangeToast, S.TrackChangeToast, () =>
                {
                    S.TrackChangeToast = !S.TrackChangeToast;
                    _bar.ApplySettingsUpdate();
                    RefreshSelf();
                }, isFirst: false);
                AddToggleRow(divs, "hideIdle", Strings.HideWhenIdle, S.HideWhenIdle, () =>
                {
                    S.HideWhenIdle = !S.HideWhenIdle;
                    _bar.ApplySettingsUpdate(position: true);
                    RefreshSelf();
                }, isFirst: false);
            });
        }
        else if (_activeTab == 1)
        {
            // TAB 1: APPEARANCE
            // Quiet 1-click presets row (3 equal neutral cards)
            int presetH = P(32);
            int presetGap = P(8);
            int presetW = (contentW - 2 * presetGap) / 3;
            var presets = new (string Label, bool Active, Action Apply)[]
            {
                (Strings.PresetCrystalGlass, IsPresetCrystalGlass(), ApplyPresetCrystalGlass),
                (Strings.PresetMinimal280, IsPresetMinimal280(), ApplyPresetMinimal280),
                (Strings.PresetKaraoke, IsPresetKaraoke(), ApplyPresetKaraoke)
            };
            for (int i = 0; i < 3; i++)
            {
                int px = contentX + i * (presetW + presetGap);
                int pw = (i == 2) ? (contentX + contentW - px) : presetW;
                _buttons.Add(new ButtonHit(new Rectangle(px, y, pw, presetH), presets[i].Label, presets[i].Active, presets[i].Apply, ButtonKind.Preset));
            }
            y += presetH + P(12);

            BuildCard(divs =>
            {
                AddInlineSegmentedRow(divs, Strings.Theme, P(216), new (string, bool, Action)[]
                {
                    (Strings.ThemeSystem, S.Theme == ThemeOverride.System, () => ApplyTheme(ThemeOverride.System)),
                    (Strings.ThemeDark, S.Theme == ThemeOverride.Dark, () => ApplyTheme(ThemeOverride.Dark)),
                    (Strings.ThemeLight, S.Theme == ThemeOverride.Light, () => ApplyTheme(ThemeOverride.Light))
                }, isFirst: true);

                if (NativeMethods.IsBackdropSupported)
                {
                    AddInlineSegmentedRow(divs, Strings.WindowBackdrop, P(248), new (string, bool, Action)[]
                    {
                        (Strings.BackdropAcrylic, S.Backdrop == BackdropMode.Acrylic, () => ApplyBackdrop(BackdropMode.Acrylic)),
                        (Strings.BackdropGlass, S.Backdrop == BackdropMode.Glass, () => ApplyBackdrop(BackdropMode.Glass)),
                        (Strings.BackdropMica, S.Backdrop == BackdropMode.Mica, () => ApplyBackdrop(BackdropMode.Mica)),
                        (Strings.BackdropSolid, S.Backdrop == BackdropMode.Solid, () => ApplyBackdrop(BackdropMode.Solid))
                    }, isFirst: false);
                }

                AddInlineSegmentedRow(divs, Strings.VisualizerStyleTitle, P(176), new (string, bool, Action)[]
                {
                    (Strings.VisualizerBars, S.VisualizerStyle == VisualizerStyle.Bars, () => ApplyVisualizerStyle(VisualizerStyle.Bars)),
                    (Strings.VisualizerWave, S.VisualizerStyle == VisualizerStyle.MirrorWave, () => ApplyVisualizerStyle(VisualizerStyle.MirrorWave))
                }, isFirst: false);
            });

            BuildCard(divs =>
            {
                AddToggleRow(divs, "dynAccent", Strings.DynamicAccent, S.DynamicAccent, () =>
                {
                    S.DynamicAccent = !S.DynamicAccent;
                    _bar.ApplySettingsUpdate(accent: true, notifyFlyout: true);
                    RefreshSelf();
                }, isFirst: true);
                AddToggleRow(divs, "blurCover", Strings.BlurredCoverBackdrop, S.BlurredCoverBackdrop, () =>
                {
                    S.BlurredCoverBackdrop = !S.BlurredCoverBackdrop;
                    _bar.ApplySettingsUpdate(notifyFlyout: true);
                    RefreshSelf();
                }, isFirst: false);
                AddToggleRow(divs, "vinyl", Strings.VinylCover, S.VinylCover, () =>
                {
                    S.VinylCover = !S.VinylCover;
                    _bar.ApplySettingsUpdate(notifyFlyout: true);
                    RefreshSelf();
                }, isFirst: false);
                AddToggleRow(divs, "visualizer", Strings.SpectrumVisualizer, S.ShowVisualizer, () =>
                {
                    S.ShowVisualizer = !S.ShowVisualizer;
                    _bar.ApplySettingsUpdate(notifyFlyout: true);
                    RefreshSelf();
                }, isFirst: false);
                AddToggleRow(divs, "hwAccel", Strings.HardwareAcceleration(S.HardwareAcceleration ? Direct2DDevice.BackendLabel : "GDI+"), S.HardwareAcceleration, () =>
                {
                    S.HardwareAcceleration = !S.HardwareAcceleration;
                    _bar.ApplySettingsUpdate(notifyFlyout: true);
                    RefreshSelf();
                }, isFirst: false);
                AddToggleRow(divs, "marquee", Strings.MarqueeTitle, S.EnableMarquee, () =>
                {
                    S.EnableMarquee = !S.EnableMarquee;
                    _bar.ApplySettingsUpdate();
                    RefreshSelf();
                }, isFirst: false);
                AddToggleRow(divs, "compact", Strings.CompactMiniPlayer, S.CompactFlyout, () =>
                {
                    S.CompactFlyout = !S.CompactFlyout;
                    _bar.ApplySettingsUpdate(notifyFlyout: true);
                    RefreshSelf();
                }, isFirst: false);
            });
        }
        else
        {
            // TAB 2: CONTROLS
            BuildCard(divs =>
            {
                AddInlineSegmentedRow(divs, Strings.VolumeStep, P(156), new (string, bool, Action)[]
                {
                    ("2%", S.VolumeStepPercent == 2, () => ApplyVolumeStep(2)),
                    ("5%", S.VolumeStepPercent == 5, () => ApplyVolumeStep(5)),
                    ("10%", S.VolumeStepPercent == 10, () => ApplyVolumeStep(10))
                }, isFirst: true);

                AddInlineSegmentedRow(divs, Strings.Language, P(216), new (string, bool, Action)[]
                {
                    (Strings.LanguageSystem, S.Language == AppLanguage.System, () => ApplyLanguage(AppLanguage.System)),
                    ("English", S.Language == AppLanguage.English, () => ApplyLanguage(AppLanguage.English)),
                    ("Русский", S.Language == AppLanguage.Russian, () => ApplyLanguage(AppLanguage.Russian))
                }, isFirst: false);

                AddToggleRow(divs, "autostart", Strings.StartWithWindows, PlayerBar.IsAutostart(), () =>
                {
                    PlayerBar.SetAutostart(!PlayerBar.IsAutostart());
                    RefreshSelf();
                }, isFirst: false);
            });

            BuildCard(divs =>
            {
                AddToggleRow(divs, "hotkeys", Strings.GlobalHotkeys, S.GlobalHotkeys, () =>
                {
                    S.GlobalHotkeys = !S.GlobalHotkeys;
                    _bar.ApplySettingsUpdate(hotkeys: true);
                    RefreshSelf();
                }, isFirst: true);

                if (S.GlobalHotkeys)
                {
                    AddHotkeyRow(divs, PlayerBar.HotkeyToggleFlyout, Strings.HotkeyFlyoutLabel, S.HotkeyFlyout, b => { S.HotkeyFlyout = b; _bar.ApplySettingsUpdate(hotkeys: true); RefreshSelf(); });
                    AddHotkeyRow(divs, PlayerBar.HotkeyToggleLyrics, Strings.HotkeyLyricsLabel, S.HotkeyLyrics, b => { S.HotkeyLyrics = b; _bar.ApplySettingsUpdate(hotkeys: true); RefreshSelf(); });
                    AddHotkeyRow(divs, PlayerBar.HotkeyVolUp, Strings.HotkeyVolUpLabel, S.HotkeyVolUp, b => { S.HotkeyVolUp = b; _bar.ApplySettingsUpdate(hotkeys: true); RefreshSelf(); });
                    AddHotkeyRow(divs, PlayerBar.HotkeyVolDown, Strings.HotkeyVolDownLabel, S.HotkeyVolDown, b => { S.HotkeyVolDown = b; _bar.ApplySettingsUpdate(hotkeys: true); RefreshSelf(); });

                    int hintH = P(24);
                    _labels.Add(new TextItem(new Rectangle(contentX + cardPadX, y, contentW - 2 * cardPadX, hintH), Strings.HotkeysHint, Muted: true));
                    y += hintH;
                }
            });

            // Footer actions pinned cleanly at bottom of Controls pane
            int btnH = P(32);
            int btnGap = P(8);
            int bottomY = h - P(20) - 2 * btnH - btnGap;
            int actionY = Math.Max(y + P(4), bottomY);

            float dlProg = _updateState == UpdateUiState.Downloading ? _updateProgressPct / 100f
                : _updateState == UpdateUiState.Launching ? 1f : -1f;
            _buttons.Add(new ButtonHit(
                new Rectangle(contentX, actionY, contentW, btnH),
                GetUpdateButtonLabel(),
                Selected: _updateState == UpdateUiState.Available,
                OnClick: HandleUpdateButtonClick,
                Kind: ButtonKind.Action,
                IsDanger: false,
                ProgressFill: dlProg));

            _buttons.Add(new ButtonHit(
                new Rectangle(contentX, actionY + btnH + btnGap, contentW, btnH),
                Strings.ResetDefaults,
                Selected: false,
                OnClick: ResetAllSettings,
                Kind: ButtonKind.Action,
                IsDanger: true));
        }

        if (resizeForm || Size.Width != w || Size.Height != h)
            Size = new Size(w, h);
    }

    bool IsPresetCrystalGlass() =>
        S.Backdrop == BackdropMode.Glass && S.DynamicAccent && S.BlurredCoverBackdrop
        && S.ShowVisualizer && S.VisualizerStyle == VisualizerStyle.Bars && !S.CompactFlyout;

    bool IsPresetMinimal280() =>
        S.Backdrop == BackdropMode.Mica && S.BarWidth == 280 && S.CompactFlyout
        && !S.ShowVisualizer && !S.BlurredCoverBackdrop && !S.VinylCover && !S.TaskbarLyrics;

    bool IsPresetKaraoke() =>
        S.Backdrop == BackdropMode.Acrylic && S.BarWidth == 440 && S.TaskbarLyrics
        && S.ShowVisualizer && S.VisualizerStyle == VisualizerStyle.MirrorWave && !S.CompactFlyout;

    void ApplyPresetCrystalGlass()
    {
        S.Backdrop = BackdropMode.Glass;
        S.Theme = ThemeOverride.System;
        S.DynamicAccent = true;
        S.BlurredCoverBackdrop = true;
        S.TaskbarVisualizer = true;
        S.ShowVisualizer = true;
        S.VisualizerStyle = VisualizerStyle.Bars;
        S.CompactFlyout = false;
        S.BarWidth = 360;
        S.VerticalMargin = 5;
        ApplyFullPresetRefresh();
    }

    void ApplyPresetMinimal280()
    {
        S.Backdrop = BackdropMode.Mica;
        S.BarWidth = 280;
        S.VerticalMargin = 4;
        S.CompactFlyout = true;
        S.ShowVisualizer = false;
        S.TaskbarVisualizer = false;
        S.BlurredCoverBackdrop = false;
        S.VinylCover = false;
        S.TaskbarLyrics = false;
        S.EnableMarquee = true;
        ApplyFullPresetRefresh();
    }

    void ApplyPresetKaraoke()
    {
        S.Backdrop = BackdropMode.Acrylic;
        S.BarWidth = 440;
        S.VerticalMargin = 4;
        S.TaskbarLyrics = true;
        S.ShowVisualizer = true;
        S.VisualizerStyle = VisualizerStyle.MirrorWave;
        S.BlurredCoverBackdrop = true;
        S.CompactFlyout = false;
        S.DynamicAccent = true;
        ApplyFullPresetRefresh();
    }

    void ApplyFullPresetRefresh()
    {
        _bar.ApplySettingsUpdate(
            position: true,
            theme: true,
            backdrop: true,
            accent: true,
            notifyFlyout: true,
            taskbarLyrics: true);
        ApplyBackdrop();
        RefreshSelf();
    }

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
        ApplyBackdrop();
        RefreshSelf();
    }

    void ApplyVolumeStep(int percent)
    {
        S.VolumeStepPercent = percent;
        _bar.ApplySettingsUpdate();
        RefreshSelf();
    }

    void ApplyVisualizerStyle(VisualizerStyle style)
    {
        S.VisualizerStyle = style;
        _bar.ApplySettingsUpdate(notifyFlyout: true);
        RefreshSelf();
    }

    void ApplyLanguage(AppLanguage language)
    {
        S.Language = language;
        _bar.ApplySettingsUpdate(language: true);
        RefreshSelf();
    }

    void ResetAllSettings()
    {
        S.ResetToDefaults();
        _bar.ApplySettingsUpdate(
            position: true,
            theme: true,
            backdrop: true,
            accent: true,
            language: true,
            resetMonitor: true,
            notifyFlyout: true,
            taskbarLyrics: true,
            hotkeys: true);
        ApplyBackdrop();
        RefreshSelf();
    }

    void RefreshSelf()
    {
        RebuildLayout(resizeForm: false);
        EnsureAnimTimer();
        Invalidate();
    }

    void DrawBrandMark(Graphics g, Rectangle r)
    {
        using (var path = ThemeAndGraphics.RoundRect(r, P(6)))
        {
            using var bg = new SolidBrush(Color.FromArgb(255, 24, 24, 28));
            g.FillPath(bg, path);
            using var rim = new Pen(Color.FromArgb(34, 255, 255, 255), 1f);
            g.DrawPath(rim, path);
        }

        float bx = r.X, by = r.Y, bs = r.Width;
        using var fgBr = new SolidBrush(Color.FromArgb(244, 244, 246));
        using (var b1 = ThemeAndGraphics.RoundRect(new Rectangle((int)(bx + bs * 0.21f), (int)(by + bs * 0.38f), Math.Max(2, (int)(bs * 0.09f)), Math.Max(4, (int)(bs * 0.24f))), 1))
            g.FillPath(fgBr, b1);
        using (var b2 = ThemeAndGraphics.RoundRect(new Rectangle((int)(bx + bs * 0.35f), (int)(by + bs * 0.28f), Math.Max(2, (int)(bs * 0.09f)), Math.Max(6, (int)(bs * 0.44f))), 1))
            g.FillPath(fgBr, b2);

        var tri = new PointF[]
        {
            new(bx + bs * 0.52f, by + bs * 0.30f),
            new(bx + bs * 0.79f, by + bs * 0.50f),
            new(bx + bs * 0.52f, by + bs * 0.70f)
        };
        g.FillPolygon(fgBr, tri);
        using var pen = new Pen(Color.FromArgb(244, 244, 246), Math.Max(1f, bs * 0.055f)) { LineJoin = LineJoin.Round };
        g.DrawPolygon(pen, tri);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        Color accent = _bar.Accent, fg = _bar.Fg, fg2 = _bar.Fg2;
        bool light = _bar.Light;
        bool crystalGlass = _backdropActive && S.Backdrop == BackdropMode.Glass;
        int ctrlRad = P(6);
        int cardRad = P(8);

        var centerFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        var leftFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
        var pillCenterFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;

        if (crystalGlass)
            ThemeAndGraphics.DrawCrystalGlassOverlay(g, new Rectangle(0, 0, Width, Height), light);

        // Left navigation rail (subtle surface step + 1px hairline separator)
        using (var railBr = new SolidBrush(light ? Color.FromArgb(14, 0, 0, 0) : Color.FromArgb(46, 0, 0, 0)))
            g.FillRectangle(railBr, _sidebarRect);
        using (var railSep = new Pen(Color.FromArgb(light ? 20 : 22, fg), 1f))
            g.DrawLine(railSep, _sidebarRect.Right - 1, 0, _sidebarRect.Right - 1, Height);

        // Brand mark + product name in sidebar header
        int markSz = P(24);
        var markRect = new Rectangle(P(16), (_headerRect.Height - markSz) / 2, markSz, markSz);
        DrawBrandMark(g, markRect);
        var brandRect = new Rectangle(markRect.Right + P(8), 0, _sidebarRect.Width - markRect.Right - P(16), _headerRect.Height);
        ThemeAndGraphics.DrawText(g, "MicroBeat", _fBrand, brandRect, fg, leftFlags, _backdropActive, light);

        // Sidebar navigation rows with smooth animated active indicator
        string[] tabLabels = { Strings.TabWidget, Strings.TabAppearance, Strings.TabControls };
        string[] tabGlyphs = { "\uE74C", "\uE790", "\uE765" };

        int navStep = _tabRects[1].Y - _tabRects[0].Y;
        int activeY = (int)Math.Round(_tabRects[0].Y + _tabAnimPos * navStep);
        var activeRowRect = new Rectangle(_tabRects[0].X, activeY, _tabRects[0].Width, _tabRects[0].Height);
        using (var ap = ThemeAndGraphics.RoundRect(activeRowRect, ctrlRad))
        {
            using var abr = new SolidBrush(light ? Color.FromArgb(225, Color.White) : Color.FromArgb(24, Color.White));
            g.FillPath(abr, ap);
            using var apen = new Pen(Color.FromArgb(light ? 20 : 24, fg), 1f);
            g.DrawPath(apen, ap);
        }
        Color activeChrome = light ? Color.FromArgb(24, 24, 27) : Color.FromArgb(236, 236, 240);
        int barH = P(14);
        int barW = Math.Max(3, P(3));
        var accentBar = new Rectangle(activeRowRect.X + P(2), activeRowRect.Y + (activeRowRect.Height - barH) / 2, barW, barH);
        using (var bp = ThemeAndGraphics.RoundRect(accentBar, barW / 2))
        using (var bbr = new SolidBrush(activeChrome))
            g.FillPath(bbr, bp);

        for (int i = 0; i < 3; i++)
        {
            bool sel = _activeTab == i;
            bool hov = _hoverTab == i && !sel;
            var r = _tabRects[i];
            if (hov)
            {
                using var hp = ThemeAndGraphics.RoundRect(r, ctrlRad);
                using var hbr = new SolidBrush(Color.FromArgb(light ? 12 : 14, fg));
                g.FillPath(hbr, hp);
            }

            var icRect = new Rectangle(r.X + P(10), r.Y, P(18), r.Height);
            var lblRect = new Rectangle(icRect.Right + P(8), r.Y, r.Right - icRect.Right - P(16), r.Height);
            Color icCol = sel ? fg : fg2;
            Color txtCol = sel ? fg : (hov ? fg : fg2);
            ThemeAndGraphics.DrawText(g, tabGlyphs[i], _fIcon, icRect, icCol, centerFlags, _backdropActive, light);
            ThemeAndGraphics.DrawText(g, tabLabels[i], sel ? _fNavActive : _fNav, lblRect, txtCol, leftFlags, _backdropActive, light);
        }

        // Quiet version footer in sidebar
        var verRect = new Rectangle(P(16), Height - P(28), _sidebarRect.Width - P(32), P(16));
        ThemeAndGraphics.DrawText(g, Strings.AppVersionDisplay, _fMono, verRect, Color.FromArgb(145, fg2), leftFlags, _backdropActive, light);

        // Right content header: current section title + Close button
        int contentX = _sidebarRect.Right + P(20);
        var pageTitleRect = new Rectangle(contentX, 0, _closeBtnRect.Left - contentX - P(12), _headerRect.Height);
        ThemeAndGraphics.DrawText(g, tabLabels[_activeTab], _fTitle, pageTitleRect, fg, leftFlags, _backdropActive, light);

        if (_hoverClose)
        {
            using var cp = ThemeAndGraphics.RoundRect(_closeBtnRect, ctrlRad);
            using var cbr = new SolidBrush(Color.FromArgb(light ? 20 : 24, fg));
            g.FillPath(cbr, cp);
        }
        ThemeAndGraphics.DrawText(g, "\uE711", _fIcon, _closeBtnRect, _hoverClose ? fg : fg2, centerFlags, _backdropActive, light);

        // Grouped surface cards + quiet internal row dividers
        Color cardFill = light ? Color.FromArgb(145, Color.White) : Color.FromArgb(14, Color.White);
        Color cardBorder = Color.FromArgb(light ? 22 : 22, fg);
        Color rowDiv = Color.FromArgb(light ? 16 : 16, fg);
        foreach (var card in _cards)
        {
            using var cp = ThemeAndGraphics.RoundRect(card.Rect, cardRad);
            using (var br = new SolidBrush(cardFill)) g.FillPath(br, cp);
            using (var pen = new Pen(cardBorder, 1f)) g.DrawPath(pen, cp);

            using var dpen = new Pen(rowDiv, 1f);
            foreach (int dy in card.DividersY)
                g.DrawLine(dpen, card.Rect.X + P(12), dy, card.Rect.Right - P(12), dy);
        }

        // Recessed segmented tracks
        foreach (var tr in _tracks)
        {
            using var tp = ThemeAndGraphics.RoundRect(tr.Rect, ctrlRad);
            using var tbr = new SolidBrush(Color.FromArgb(light ? 14 : 18, fg));
            g.FillPath(tbr, tp);
        }

        // Row labels & hints
        foreach (var lbl in _labels)
        {
            var font = lbl.Mono ? _fMono : (lbl.Muted ? _fSmall : _fRow);
            Color col = lbl.Muted ? Color.FromArgb(170, fg2) : fg;
            ThemeAndGraphics.DrawText(g, lbl.Text, font, lbl.Rect, col, leftFlags, _backdropActive, light);
        }

        // Segments, presets, and action buttons
        for (int i = 0; i < _buttons.Count; i++)
        {
            var btn = _buttons[i];
            bool hover = _hoverBtn == i;

            if (btn.Kind == ButtonKind.Segment)
            {
                if (btn.Selected)
                {
                    using var sp = ThemeAndGraphics.RoundRect(btn.Rect, P(5));
                    using var sbr = new SolidBrush(light ? Color.FromArgb(245, Color.White) : Color.FromArgb(38, Color.White));
                    g.FillPath(sbr, sp);
                    using var spen = new Pen(Color.FromArgb(light ? 22 : 28, fg), 1f);
                    g.DrawPath(spen, sp);
                }
                else if (hover)
                {
                    using var sp = ThemeAndGraphics.RoundRect(btn.Rect, P(5));
                    using var sbr = new SolidBrush(Color.FromArgb(light ? 12 : 16, fg));
                    g.FillPath(sbr, sp);
                }

                ThemeAndGraphics.DrawText(g, btn.Label, _fSeg, btn.Rect, btn.Selected ? fg : (hover ? fg : fg2), pillCenterFlags, _backdropActive, light);
                continue;
            }

            using var path = ThemeAndGraphics.RoundRect(btn.Rect, ctrlRad);

            if (btn.Kind == ButtonKind.Preset)
            {
                Color pFill = btn.Selected
                    ? (light ? Color.FromArgb(230, Color.White) : Color.FromArgb(28, Color.White))
                    : hover
                        ? (light ? Color.FromArgb(180, Color.White) : Color.FromArgb(20, Color.White))
                        : cardFill;
                using (var br = new SolidBrush(pFill)) g.FillPath(br, path);
                Color pBorder = btn.Selected ? Color.FromArgb(light ? 44 : 52, fg) : cardBorder;
                using (var pen = new Pen(pBorder, 1f)) g.DrawPath(pen, path);

                if (btn.Selected)
                {
                    int dot = P(5);
                    using var dbr = new SolidBrush(activeChrome);
                    g.FillEllipse(dbr, btn.Rect.X + P(10), btn.Rect.Y + (btn.Rect.Height - dot) / 2, dot, dot);
                }
                var tr = btn.Selected ? new Rectangle(btn.Rect.X + P(12), btn.Rect.Y, btn.Rect.Width - P(16), btn.Rect.Height) : btn.Rect;
                ThemeAndGraphics.DrawText(g, btn.Label, _fSeg, tr, btn.Selected ? fg : (hover ? fg : fg2), pillCenterFlags, _backdropActive, light);
                continue;
            }

            if (btn.IsDanger)
            {
                Color dangerCol = light ? Color.FromArgb(185, 45, 34) : Color.FromArgb(240, 118, 112);
                using (var br = new SolidBrush(Color.FromArgb(hover ? 26 : 10, dangerCol))) g.FillPath(br, path);
                using (var pen = new Pen(Color.FromArgb(hover ? 90 : 42, dangerCol), 1f)) g.DrawPath(pen, path);
                ThemeAndGraphics.DrawText(g, btn.Label, _fRow, btn.Rect, dangerCol, pillCenterFlags, _backdropActive, light);
                continue;
            }

            // Action button (high-contrast monochrome when an update is ready to install)
            Color aFill = btn.Selected
                ? activeChrome
                : hover
                    ? Color.FromArgb(light ? 22 : 26, fg)
                    : cardFill;
            using (var br = new SolidBrush(aFill)) g.FillPath(br, path);

            if (btn.ProgressFill >= 0f)
            {
                int fw = Math.Clamp((int)Math.Round(btn.Rect.Width * btn.ProgressFill), 0, btn.Rect.Width);
                if (fw > 2)
                {
                    using var pPath = ThemeAndGraphics.RoundRect(new Rectangle(btn.Rect.X, btn.Rect.Y, fw, btn.Rect.Height), ctrlRad);
                    using var pBr = new SolidBrush(Color.FromArgb(light ? 32 : 44, fg));
                    g.FillPath(pBr, pPath);
                }
            }

            if (!btn.Selected)
            {
                using var pen = new Pen(cardBorder, 1f);
                g.DrawPath(pen, path);
            }

            Color aTxt = btn.Selected
                ? (light ? Color.White : Color.FromArgb(20, 20, 24))
                : fg;
            ThemeAndGraphics.DrawText(g, btn.Label, _fRow, btn.Rect, aTxt, pillCenterFlags, _backdropActive, btn.Selected ? !light : light);
        }

        // Toggle rows inside cards
        for (int i = 0; i < _toggles.Count; i++)
        {
            var t = _toggles[i];
            if (_hoverToggle == i)
            {
                var hl = Rectangle.Inflate(t.RowRect, -P(4), -P(2));
                using var hp = ThemeAndGraphics.RoundRect(hl, ctrlRad);
                using var hbr = new SolidBrush(Color.FromArgb(light ? 10 : 12, fg));
                g.FillPath(hbr, hp);
            }

            var lblRect = new Rectangle(t.RowRect.X + P(12), t.RowRect.Y, t.SwitchRect.Left - t.RowRect.X - P(20), t.RowRect.Height);
            ThemeAndGraphics.DrawText(g, t.Label, _fRow, lblRect, fg, leftFlags, _backdropActive, light);

            float anim = Math.Clamp(_toggleAnim.TryGetValue(t.Key, out var av) ? av : (t.Value ? 1f : 0f), 0f, 1f);
            using var swPath = ThemeAndGraphics.RoundRect(t.SwitchRect, t.SwitchRect.Height / 2);

            using (var br = new SolidBrush(Color.FromArgb(light ? 22 : 26, fg)))
                g.FillPath(br, swPath);

            Color onTrack = light ? Color.FromArgb(24, 24, 27) : Color.FromArgb(228, 228, 231);
            if (anim > 0.02f)
            {
                using var onBr = new SolidBrush(Color.FromArgb((int)Math.Round(255 * anim), onTrack));
                g.FillPath(onBr, swPath);
            }

            if (anim < 0.98f)
            {
                int ba = (int)Math.Round((light ? 52 : 64) * (1f - anim));
                using var pen = new Pen(Color.FromArgb(ba, fg2), 1f);
                g.DrawPath(pen, swPath);
            }

            int knob = t.SwitchRect.Height - P(6);
            float minX = t.SwitchRect.X + P(3);
            float maxX = t.SwitchRect.Right - knob - P(3);
            float kx = minX + (maxX - minX) * anim;
            float ky = t.SwitchRect.Y + (t.SwitchRect.Height - knob) / 2f;

            Color onKnob = light ? Color.White : Color.FromArgb(24, 24, 27);
            Color offKnob = light ? Color.FromArgb(95, 95, 102) : Color.FromArgb(215, 215, 222);
            using var kbr = new SolidBrush(ThemeAndGraphics.Mix(offKnob, onKnob, anim));
            g.FillEllipse(kbr, kx, ky, knob, knob);
        }

        // Hotkey binding rows with tactile monospace keyboard keycaps
        for (int i = 0; i < _hotkeys.Count; i++)
        {
            var hk = _hotkeys[i];
            bool rec = _recordingHotkeyId == hk.Id;
            bool hov = _hoverHotkey == i;
            bool conflict = !rec && _bar.IsHotkeyConflict(hk.Id);

            if (hov || rec)
            {
                var hl = Rectangle.Inflate(hk.RowRect, -P(4), -P(2));
                using var hp = ThemeAndGraphics.RoundRect(hl, ctrlRad);
                using var hbr = new SolidBrush(Color.FromArgb(rec ? (light ? 18 : 24) : (light ? 10 : 12), fg));
                g.FillPath(hbr, hp);
            }

            var lblRect = new Rectangle(hk.RowRect.X + P(12), hk.RowRect.Y, hk.PillRect.Left - hk.RowRect.X - P(16), hk.RowRect.Height);
            ThemeAndGraphics.DrawText(g, hk.Label, _fRow, lblRect, fg, leftFlags, _backdropActive, light);

            if (rec || conflict || !hk.Binding.IsEnabled)
            {
                using var pp = ThemeAndGraphics.RoundRect(hk.PillRect, P(5));
                Color warnCol = light ? Color.FromArgb(190, 95, 24) : Color.FromArgb(245, 168, 86);
                Color pillBg = rec ? Color.FromArgb(light ? 24 : 32, fg)
                    : conflict ? Color.FromArgb(light ? 24 : 32, warnCol)
                    : Color.FromArgb(light ? 10 : 14, fg);
                using (var pbr = new SolidBrush(pillBg)) g.FillPath(pbr, pp);
                Color pillBorder = rec ? Color.FromArgb(light ? 120 : 150, fg) : (conflict ? Color.FromArgb(150, warnCol) : Color.FromArgb(light ? 20 : 24, fg));
                using (var ppen = new Pen(pillBorder, 1f)) g.DrawPath(ppen, pp);

                string txt = rec ? Strings.HotkeyPressKeys : (conflict ? $"{hk.Binding.FormatDisplay()} · {Strings.HotkeyConflict}" : Strings.HotkeyNone);
                Color tc = rec ? fg : (conflict ? warnCol : fg2);
                ThemeAndGraphics.DrawText(g, txt, _fMono, hk.PillRect, tc, pillCenterFlags, _backdropActive, light);
            }
            else
            {
                string[] parts = hk.Binding.FormatDisplay().Split(" + ", StringSplitOptions.RemoveEmptyEntries);
                int capH = P(22);
                int capY = hk.PillRect.Y + (hk.PillRect.Height - capH) / 2;
                int capGap = P(4);
                int curRight = hk.PillRect.Right;
                for (int k = parts.Length - 1; k >= 0; k--)
                {
                    string keyTxt = parts[k];
                    int kw = Math.Max(P(22), ThemeAndGraphics.MeasureTextWidth(keyTxt, _fMono, _backdropActive) + P(12));
                    int kx = curRight - kw;
                    var capRect = new Rectangle(kx, capY, kw, capH);
                    using (var cp = ThemeAndGraphics.RoundRect(capRect, P(4)))
                    {
                        using var cbr = new SolidBrush(Color.FromArgb(hov ? (light ? 22 : 28) : (light ? 14 : 18), fg));
                        g.FillPath(cbr, cp);
                        using var cpen = new Pen(Color.FromArgb(hov ? (light ? 42 : 50) : (light ? 26 : 30), fg), 1f);
                        g.DrawPath(cpen, cp);
                    }
                    using (var bpen = new Pen(Color.FromArgb(light ? 30 : 44, Color.Black), 1f))
                        g.DrawLine(bpen, capRect.X + P(3), capRect.Bottom, capRect.Right - P(3), capRect.Bottom);

                    ThemeAndGraphics.DrawText(g, keyTxt, _fMono, capRect, fg, centerFlags, _backdropActive, light);
                    curRight = kx - capGap;
                }
            }
        }

        ThemeAndGraphics.DrawGlassBorder(g, new Rectangle(0, 0, Width, Height), P(8), light, crystalGlass);
    }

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

        int hTab = -1, hb = -1, ht = -1, hhk = -1;
        bool hc = _closeBtnRect.Contains(e.Location);
        if (!hc)
        {
            for (int i = 0; i < 3; i++)
                if (_tabRects[i].Contains(e.Location)) { hTab = i; break; }
            if (hTab < 0)
            {
                for (int i = 0; i < _buttons.Count; i++)
                    if (_buttons[i].Rect.Contains(e.Location)) { hb = i; break; }
            }
            if (hTab < 0 && hb < 0)
            {
                for (int i = 0; i < _toggles.Count; i++)
                    if (_toggles[i].RowRect.Contains(e.Location)) { ht = i; break; }
            }
            if (hTab < 0 && hb < 0 && ht < 0)
            {
                for (int i = 0; i < _hotkeys.Count; i++)
                    if (_hotkeys[i].RowRect.Contains(e.Location)) { hhk = i; break; }
            }
        }

        Cursor = (hc || hTab >= 0 || hb >= 0 || ht >= 0 || hhk >= 0) ? Cursors.Hand : Cursors.Default;
        if (hTab != _hoverTab || hb != _hoverBtn || ht != _hoverToggle || hhk != _hoverHotkey || hc != _hoverClose)
        {
            _hoverTab = hTab;
            _hoverBtn = hb;
            _hoverToggle = ht;
            _hoverHotkey = hhk;
            _hoverClose = hc;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverTab != -1 || _hoverBtn != -1 || _hoverToggle != -1 || _hoverHotkey != -1 || _hoverClose)
        {
            _hoverTab = -1;
            _hoverBtn = -1;
            _hoverToggle = -1;
            _hoverHotkey = -1;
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

        for (int i = 0; i < _hotkeys.Count; i++)
        {
            if (_hotkeys[i].RowRect.Contains(e.Location))
            {
                if (_recordingHotkeyId == _hotkeys[i].Id)
                {
                    StopHotkeyRecording();
                    Invalidate();
                }
                else
                {
                    StartHotkeyRecording(_hotkeys[i].Id);
                }
                return;
            }
        }

        if (_recordingHotkeyId != 0)
        {
            StopHotkeyRecording();
            Invalidate();
        }

        for (int i = 0; i < 3; i++)
        {
            if (_tabRects[i].Contains(e.Location))
            {
                SelectTab(i);
                return;
            }
        }

        for (int i = 0; i < _buttons.Count; i++)
        {
            if (_buttons[i].Rect.Contains(e.Location))
            {
                _buttons[i].OnClick();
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
            _animTimer.Stop();
            _animTimer.Dispose();
            _fBrand.Dispose();
            _fTitle.Dispose();
            _fNav.Dispose();
            _fNavActive.Dispose();
            _fRow.Dispose();
            _fSeg.Dispose();
            _fSmall.Dispose();
            _fMono.Dispose();
            _fIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
