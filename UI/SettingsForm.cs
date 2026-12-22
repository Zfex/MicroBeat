using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace TaskbarPlayer;

sealed class SettingsForm : Form
{
    readonly PlayerBar _bar;
    AppSettings S => _bar.Settings;

    readonly Font _fTitle, _fTab, _fLabel, _fPill, _fMono, _fIcon;
    bool _lastLight;
    BackdropMode _lastBackdrop;
    bool _backdropActive;

    // 3 segmented tabs: 0 = Widget, 1 = Appearance, 2 = Controls
    int _activeTab;
    float _tabAnimPos;
    int _hoverTab = -1;
    Rectangle _tabTrackRect;
    readonly Rectangle[] _tabRects = new Rectangle[3];

    // Hit-testable interactive elements rebuilt per active tab
    sealed record PillHit(Rectangle Rect, string Label, bool Selected, Action OnClick, bool IsDanger = false, float ProgressFill = -1f);
    sealed record ToggleHit(string Key, Rectangle RowRect, Rectangle SwitchRect, string Label, bool Value, Action OnToggle);
    sealed record HotkeyHit(int Id, Rectangle RowRect, Rectangle PillRect, string Label, HotkeyBinding Binding, Action<HotkeyBinding> OnSet);
    sealed record RowLabel(Rectangle Rect, string Text);

    enum UpdateUiState { Idle, Checking, UpToDate, NoReleases, Available, Downloading, Launching, Error }

    UpdateUiState _updateState = UpdateUiState.Idle;
    UpdateCheckResult? _updateInfo;
    int _updateProgressPct;
    CancellationTokenSource? _updateCts;

    readonly List<PillHit> _pills = new();
    readonly List<ToggleHit> _toggles = new();
    readonly List<HotkeyHit> _hotkeys = new();
    readonly List<RowLabel> _labels = new();
    readonly Dictionary<string, float> _toggleAnim = new(StringComparer.Ordinal);
    Rectangle _headerRect, _closeBtnRect, _dividerRect;

    int _hoverPill = -1;
    int _hoverToggle = -1;
    int _hoverHotkey = -1;
    int _recordingHotkeyId;
    bool _hoverClose;

    // 60 FPS animation timer for tab pill glide & smooth toggle switches (auto-pauses when settled)
    readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 16 };
    readonly Stopwatch _animSw = new();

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
        _lastBackdrop = bar.Settings.Backdrop;

        Text = "MicroBeat — " + Strings.SettingsWindowTitle;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = bar.Bg;

        _fTitle = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Display Semibold", "Segoe UI Semibold", "Segoe UI" }, 11f);
        _fTab = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" }, 8.75f);
        _fLabel = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Small Semibold", "Segoe UI Semibold", "Segoe UI" }, 8.5f);
        _fPill = ThemeAndGraphics.PickFont(new[] { "Segoe UI Variable Text", "Segoe UI" }, 8.5f);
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
        if (e.KeyCode == Keys.Escape)
            Close();
        else if (e.KeyCode == Keys.D1) SelectTab(0);
        else if (e.KeyCode == Keys.D2) SelectTab(1);
        else if (e.KeyCode == Keys.D3) SelectTab(2);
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
        RebuildLayout(resizeForm: true);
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
        _hoverPill = -1;
        _hoverToggle = -1;
        _hoverHotkey = -1;
        RebuildLayout(resizeForm: true);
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
        _pills.Clear();
        _toggles.Clear();
        _hotkeys.Clear();
        _labels.Clear();
        _dividerRect = Rectangle.Empty;

        int w = P(432);
        int pad = P(20);
        int contentW = w - 2 * pad;

        // Header (4px grid)
        int headerH = P(44);
        _headerRect = new Rectangle(0, 0, w, headerH);
        int closeSize = P(28);
        _closeBtnRect = new Rectangle(w - pad - closeSize + P(4), (headerH - closeSize) / 2, closeSize, closeSize);

        // Segmented tab bar (3 equal tabs)
        int tabY = headerH + P(4);
        int tabH = P(32);
        _tabTrackRect = new Rectangle(pad, tabY, contentW, tabH);
        int tabPad = P(3);
        int innerW = contentW - tabPad * 2;
        int singleW = innerW / 3;
        for (int i = 0; i < 3; i++)
        {
            int tx = pad + tabPad + i * singleW;
            int tw = (i == 2) ? (pad + tabPad + innerW - tx) : singleW;
            _tabRects[i] = new Rectangle(tx, tabY + tabPad, tw, tabH - tabPad * 2);
        }

        int y = _tabTrackRect.Bottom + P(16);

        void AddOptionRow(string title, (string Text, bool Selected, Action OnClick)[] options)
        {
            int lblH = P(16);
            _labels.Add(new RowLabel(new Rectangle(pad, y, contentW, lblH), title));
            y += lblH + P(6);

            int pillH = P(28);
            int gap = P(8);
            int count = options.Length;
            int pillW = (contentW - gap * (count - 1)) / count;
            for (int i = 0; i < count; i++)
            {
                int px = pad + i * (pillW + gap);
                int actualW = (i == count - 1) ? (pad + contentW - px) : pillW;
                var rect = new Rectangle(px, y, actualW, pillH);
                _pills.Add(new PillHit(rect, options[i].Text, options[i].Selected, options[i].OnClick));
            }
            y += pillH + P(12);
        }

        void AddDivider()
        {
            _dividerRect = new Rectangle(pad, y + P(2), contentW, 1);
            y += P(12);
        }

        void AddToggleRow(string key, string label, bool val, Action onToggle)
        {
            if (!_toggleAnim.ContainsKey(key))
                _toggleAnim[key] = val ? 1f : 0f;

            int rowH = P(32);
            int swW = P(38), swH = P(20);
            var rowRect = new Rectangle(pad - P(8), y, contentW + P(16), rowH);
            var swRect = new Rectangle(pad + contentW - swW, y + (rowH - swH) / 2, swW, swH);
            _toggles.Add(new ToggleHit(key, rowRect, swRect, label, val, onToggle));
            y += rowH + P(4);
        }

        if (_activeTab == 0)
        {
            // TAB 0: WIDGET (Position, Monitor, Width, Margin, Taskbar Lyrics, Hide When Idle)
            AddOptionRow(Strings.TaskbarPosition, new (string, bool, Action)[]
            {
                (Strings.PositionLeft, S.PositionMode == BarPositionMode.Left, () => ApplyPosition(BarPositionMode.Left)),
                (Strings.PositionAfterStart, S.PositionMode == BarPositionMode.LeftAfterStart, () => ApplyPosition(BarPositionMode.LeftAfterStart)),
                (Strings.PositionBeforeTray, S.PositionMode == BarPositionMode.RightBeforeTray, () => ApplyPosition(BarPositionMode.RightBeforeTray)),
                (Strings.PositionCustom, S.PositionMode == BarPositionMode.Custom, () => ApplyPosition(BarPositionMode.Custom))
            });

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

            AddOptionRow(Strings.WidgetWidth, new (string, bool, Action)[]
            {
                ("280 px", S.BarWidth == 280, () => ApplyWidth(280)),
                ("360 px", S.BarWidth == 360, () => ApplyWidth(360)),
                ("440 px", S.BarWidth == 440, () => ApplyWidth(440))
            });

            AddOptionRow(Strings.VerticalMargin, new (string, bool, Action)[]
            {
                ("0 px", S.VerticalMargin == 0, () => ApplyMargin(0)),
                ("3 px", S.VerticalMargin == 3, () => ApplyMargin(3)),
                ("5 px", S.VerticalMargin == 5, () => ApplyMargin(5)),
                ("8 px", S.VerticalMargin == 8, () => ApplyMargin(8))
            });

            AddDivider();

            AddToggleRow("taskbarViz", Strings.TaskbarVisualizer, S.TaskbarVisualizer, () =>
            {
                S.TaskbarVisualizer = !S.TaskbarVisualizer;
                _bar.ApplySettingsUpdate();
                RefreshSelf();
            });
            AddToggleRow("taskbarLyrics", Strings.TaskbarLyrics, S.TaskbarLyrics, () =>
            {
                S.TaskbarLyrics = !S.TaskbarLyrics;
                _bar.ApplySettingsUpdate(taskbarLyrics: true);
                RefreshSelf();
            });
            AddToggleRow("trackToast", Strings.TrackChangeToast, S.TrackChangeToast, () =>
            {
                S.TrackChangeToast = !S.TrackChangeToast;
                _bar.ApplySettingsUpdate();
                RefreshSelf();
            });
            AddToggleRow("hideIdle", Strings.HideWhenIdle, S.HideWhenIdle, () =>
            {
                S.HideWhenIdle = !S.HideWhenIdle;
                _bar.ApplySettingsUpdate(position: true);
                RefreshSelf();
            });
        }
        else if (_activeTab == 1)
        {
            // TAB 1: APPEARANCE (1-Click Presets, Theme, Backdrop, Visualizer Style, Toggles)
            AddOptionRow(Strings.PresetsTitle, new (string, bool, Action)[]
            {
                (Strings.PresetCrystalGlass, IsPresetCrystalGlass(), ApplyPresetCrystalGlass),
                (Strings.PresetMinimal280, IsPresetMinimal280(), ApplyPresetMinimal280),
                (Strings.PresetKaraoke, IsPresetKaraoke(), ApplyPresetKaraoke)
            });

            AddOptionRow(Strings.Theme, new (string, bool, Action)[]
            {
                (Strings.ThemeSystem, S.Theme == ThemeOverride.System, () => ApplyTheme(ThemeOverride.System)),
                (Strings.ThemeDark, S.Theme == ThemeOverride.Dark, () => ApplyTheme(ThemeOverride.Dark)),
                (Strings.ThemeLight, S.Theme == ThemeOverride.Light, () => ApplyTheme(ThemeOverride.Light))
            });

            if (NativeMethods.IsBackdropSupported)
            {
                AddOptionRow(Strings.WindowBackdrop, new (string, bool, Action)[]
                {
                    (Strings.BackdropAcrylic, S.Backdrop == BackdropMode.Acrylic, () => ApplyBackdrop(BackdropMode.Acrylic)),
                    (Strings.BackdropGlass, S.Backdrop == BackdropMode.Glass, () => ApplyBackdrop(BackdropMode.Glass)),
                    (Strings.BackdropMica, S.Backdrop == BackdropMode.Mica, () => ApplyBackdrop(BackdropMode.Mica)),
                    (Strings.BackdropSolid, S.Backdrop == BackdropMode.Solid, () => ApplyBackdrop(BackdropMode.Solid))
                });
            }

            AddOptionRow(Strings.VisualizerStyleTitle, new (string, bool, Action)[]
            {
                (Strings.VisualizerBars, S.VisualizerStyle == VisualizerStyle.Bars, () => ApplyVisualizerStyle(VisualizerStyle.Bars)),
                (Strings.VisualizerWave, S.VisualizerStyle == VisualizerStyle.MirrorWave, () => ApplyVisualizerStyle(VisualizerStyle.MirrorWave))
            });

            AddDivider();

            AddToggleRow("dynAccent", Strings.DynamicAccent, S.DynamicAccent, () =>
            {
                S.DynamicAccent = !S.DynamicAccent;
                _bar.ApplySettingsUpdate(accent: true, notifyFlyout: true);
                RefreshSelf();
            });
            AddToggleRow("blurCover", Strings.BlurredCoverBackdrop, S.BlurredCoverBackdrop, () =>
            {
                S.BlurredCoverBackdrop = !S.BlurredCoverBackdrop;
                _bar.ApplySettingsUpdate(notifyFlyout: true);
                RefreshSelf();
            });
            AddToggleRow("vinyl", Strings.VinylCover, S.VinylCover, () =>
            {
                S.VinylCover = !S.VinylCover;
                _bar.ApplySettingsUpdate(notifyFlyout: true);
                RefreshSelf();
            });
            AddToggleRow("visualizer", Strings.SpectrumVisualizer, S.ShowVisualizer, () =>
            {
                S.ShowVisualizer = !S.ShowVisualizer;
                _bar.ApplySettingsUpdate(notifyFlyout: true);
                RefreshSelf();
            });
            AddToggleRow("hwAccel", Strings.HardwareAcceleration(S.HardwareAcceleration ? Direct2DDevice.BackendLabel : "GDI+"), S.HardwareAcceleration, () =>
            {
                S.HardwareAcceleration = !S.HardwareAcceleration;
                _bar.ApplySettingsUpdate(notifyFlyout: true);
                RefreshSelf();
            });
            AddToggleRow("marquee", Strings.MarqueeTitle, S.EnableMarquee, () =>
            {
                S.EnableMarquee = !S.EnableMarquee;
                _bar.ApplySettingsUpdate();
                RefreshSelf();
            });
            AddToggleRow("compact", Strings.CompactMiniPlayer, S.CompactFlyout, () =>
            {
                S.CompactFlyout = !S.CompactFlyout;
                _bar.ApplySettingsUpdate(notifyFlyout: true);
                RefreshSelf();
            });
        }
        else
        {
            // TAB 2: CONTROLS (Volume Step, Language, Global Hotkeys, Autostart, Reset Defaults)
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

            AddDivider();

            AddToggleRow("hotkeys", Strings.GlobalHotkeys, S.GlobalHotkeys, () =>
            {
                S.GlobalHotkeys = !S.GlobalHotkeys;
                _bar.ApplySettingsUpdate(hotkeys: true);
                RefreshSelf();
            });

            if (S.GlobalHotkeys)
            {
                y += P(3);
                _labels.Add(new RowLabel(new Rectangle(pad, y, contentW, P(15)), Strings.HotkeysSectionTitle));
                y += P(18);

                void AddHotkeyRow(int id, string label, HotkeyBinding binding, Action<HotkeyBinding> onSet)
                {
                    int rowH = P(28);
                    int pillW = P(154);
                    int pillH = P(23);
                    var rowR = new Rectangle(pad - P(6), y, contentW + P(12), rowH);
                    var pillR = new Rectangle(pad + contentW - pillW, y + (rowH - pillH) / 2, pillW, pillH);
                    _hotkeys.Add(new HotkeyHit(id, rowR, pillR, label, binding, onSet));
                    y += rowH + P(2);
                }

                AddHotkeyRow(PlayerBar.HotkeyToggleFlyout, Strings.HotkeyFlyoutLabel, S.HotkeyFlyout, b => { S.HotkeyFlyout = b; _bar.ApplySettingsUpdate(hotkeys: true); RefreshSelf(); });
                AddHotkeyRow(PlayerBar.HotkeyToggleLyrics, Strings.HotkeyLyricsLabel, S.HotkeyLyrics, b => { S.HotkeyLyrics = b; _bar.ApplySettingsUpdate(hotkeys: true); RefreshSelf(); });
                AddHotkeyRow(PlayerBar.HotkeyVolUp, Strings.HotkeyVolUpLabel, S.HotkeyVolUp, b => { S.HotkeyVolUp = b; _bar.ApplySettingsUpdate(hotkeys: true); RefreshSelf(); });
                AddHotkeyRow(PlayerBar.HotkeyVolDown, Strings.HotkeyVolDownLabel, S.HotkeyVolDown, b => { S.HotkeyVolDown = b; _bar.ApplySettingsUpdate(hotkeys: true); RefreshSelf(); });
                y += P(4);
            }

            AddToggleRow("autostart", Strings.StartWithWindows, PlayerBar.IsAutostart(), () =>
            {
                PlayerBar.SetAutostart(!PlayerBar.IsAutostart());
                RefreshSelf();
            });

            y += P(8);
            int btnH = P(30);
            float dlProg = _updateState == UpdateUiState.Downloading ? _updateProgressPct / 100f
                : _updateState == UpdateUiState.Launching ? 1f : -1f;
            _pills.Add(new PillHit(
                new Rectangle(pad, y, contentW, btnH),
                GetUpdateButtonLabel(),
                Selected: _updateState == UpdateUiState.Available,
                OnClick: HandleUpdateButtonClick,
                IsDanger: false,
                ProgressFill: dlProg));
            y += btnH + P(6);

            _pills.Add(new PillHit(new Rectangle(pad, y, contentW, btnH), Strings.ResetDefaults, Selected: false, OnClick: ResetAllSettings, IsDanger: true));
            y += btnH + P(4);
        }

        int totalH = y + P(14);
        if (resizeForm || Size.Width != w || Size.Height != totalH)
            Size = new Size(w, totalH);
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
        RebuildLayout(resizeForm: true);
        EnsureAnimTimer();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        Color accent = _bar.Accent, fg = _bar.Fg, fg2 = _bar.Fg2;
        bool light = _bar.Light;
        bool crystalGlass = _backdropActive && S.Backdrop == BackdropMode.Glass;

        if (crystalGlass)
            ThemeAndGraphics.DrawCrystalGlassOverlay(g, new Rectangle(0, 0, Width, Height), light);

        // Quiet header: monochrome icon + title + close button (no colored badge tile, no top accent wash)
        int pad = P(20);
        int ctrlRad = P(6);
        var centerFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        var leftFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;

        var iconRect = new Rectangle(pad, 0, P(18), _headerRect.Height);
        ThemeAndGraphics.DrawText(g, "\uE713", _fIcon, iconRect, fg2, leftFlags, _backdropActive, light);

        var titleRect = new Rectangle(iconRect.Right + P(6), 0, _closeBtnRect.Left - iconRect.Right - P(12), _headerRect.Height);
        ThemeAndGraphics.DrawText(g, Strings.SettingsWindowTitle, _fTitle, titleRect, fg, leftFlags, _backdropActive, light);

        if (_hoverClose)
        {
            using var cp = ThemeAndGraphics.RoundRect(_closeBtnRect, ctrlRad);
            using var cbr = new SolidBrush(Color.FromArgb(light ? 20 : 24, fg));
            g.FillPath(cbr, cp);
        }
        ThemeAndGraphics.DrawText(g, "\uE8BB", _fIcon, _closeBtnRect, _hoverClose ? fg : fg2, centerFlags, _backdropActive, light);

        // Segmented tab bar: neutral track + clean raised active surface (no gradient, no colored border, no extra bar)
        using (var trackPath = ThemeAndGraphics.RoundRect(_tabTrackRect, P(8)))
        {
            using var tbg = new SolidBrush(Color.FromArgb(light ? 14 : 18, fg));
            g.FillPath(tbg, trackPath);
        }

        int tabPad = P(3);
        float singleW = (_tabTrackRect.Width - tabPad * 2) / 3f;
        var indRect = new Rectangle(
            (int)Math.Round(_tabTrackRect.X + tabPad + _tabAnimPos * singleW),
            _tabTrackRect.Y + tabPad,
            (int)Math.Round(singleW),
            _tabTrackRect.Height - tabPad * 2);
        using (var indPath = ThemeAndGraphics.RoundRect(indRect, ctrlRad))
        {
            using var ibr = new SolidBrush(light ? Color.FromArgb(240, Color.White) : Color.FromArgb(34, Color.White));
            g.FillPath(ibr, indPath);
            using var ipen = new Pen(Color.FromArgb(light ? 22 : 26, fg), 1f);
            g.DrawPath(ipen, indPath);
        }

        string[] tabLabels = { Strings.TabWidget, Strings.TabAppearance, Strings.TabControls };
        string[] tabGlyphs = { "\uE74C", "\uE790", "\uE713" };
        for (int i = 0; i < 3; i++)
        {
            bool sel = _activeTab == i;
            bool hov = _hoverTab == i && !sel;
            if (hov)
            {
                using var hp = ThemeAndGraphics.RoundRect(_tabRects[i], ctrlRad);
                using var hbr = new SolidBrush(Color.FromArgb(light ? 12 : 16, fg));
                g.FillPath(hbr, hp);
            }
            var r = _tabRects[i];
            int textW = ThemeAndGraphics.MeasureTextWidth(tabLabels[i], sel ? _fTab : _fPill, _backdropActive);
            int iconW = P(14);
            int gap = P(6);
            int totalW = Math.Min(r.Width - P(6), iconW + gap + textW);
            int sx = r.X + (r.Width - totalW) / 2;

            Color icCol = sel ? fg : fg2;
            Color tc = sel ? fg : (hov ? fg : fg2);
            ThemeAndGraphics.DrawText(g, tabGlyphs[i], _fIcon, new Rectangle(sx, r.Y, iconW, r.Height), icCol, centerFlags, _backdropActive, light);
            ThemeAndGraphics.DrawText(g, tabLabels[i], sel ? _fTab : _fPill, new Rectangle(sx + iconW + gap, r.Y, Math.Max(10, totalW - iconW - gap), r.Height), tc,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding,
                _backdropActive, light);
        }

        // Row labels
        foreach (var lbl in _labels)
            ThemeAndGraphics.DrawText(g, lbl.Text, _fLabel, lbl.Rect, fg2, leftFlags, _backdropActive, light);

        // Option controls (consistent 6px radius)
        var pillCenterFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
        for (int i = 0; i < _pills.Count; i++)
        {
            var pill = _pills[i];
            bool hover = _hoverPill == i;
            using var path = ThemeAndGraphics.RoundRect(pill.Rect, ctrlRad);

            if (pill.IsDanger)
            {
                Color dangerCol = light ? Color.FromArgb(185, 45, 34) : Color.FromArgb(240, 118, 112);
                using (var br = new SolidBrush(Color.FromArgb(hover ? 28 : 12, dangerCol)))
                    g.FillPath(br, path);
                using (var borderP = new Pen(Color.FromArgb(hover ? 95 : 48, dangerCol), 1f))
                    g.DrawPath(borderP, path);
                ThemeAndGraphics.DrawText(g, pill.Label, _fPill, pill.Rect, dangerCol, pillCenterFlags, _backdropActive, light);
                continue;
            }

            Color fill = pill.Selected
                ? accent
                : hover
                    ? Color.FromArgb(light ? 22 : 28, fg)
                    : Color.FromArgb(light ? 12 : 16, fg);
            using (var br = new SolidBrush(fill))
                g.FillPath(br, path);

            if (pill.ProgressFill >= 0f)
            {
                int fw = Math.Clamp((int)Math.Round(pill.Rect.Width * pill.ProgressFill), 0, pill.Rect.Width);
                if (fw > 2)
                {
                    var progRect = new Rectangle(pill.Rect.X, pill.Rect.Y, fw, pill.Rect.Height);
                    using var pPath = ThemeAndGraphics.RoundRect(progRect, ctrlRad);
                    using var pBr = new SolidBrush(Color.FromArgb(light ? 70 : 88, accent));
                    g.FillPath(pBr, pPath);
                }
            }

            if (!pill.Selected)
            {
                using var borderP = new Pen(Color.FromArgb(light ? 20 : 24, fg), 1f);
                g.DrawPath(borderP, path);
            }

            Color txtCol = pill.Selected
                ? (accent.GetBrightness() > 0.62f ? Color.FromArgb(20, 20, 24) : Color.White)
                : fg;
            ThemeAndGraphics.DrawText(g, pill.Label, _fPill, pill.Rect, txtCol, pillCenterFlags, _backdropActive, pill.Selected ? accent.GetBrightness() > 0.62f : light);
        }

        // Divider
        if (!_dividerRect.IsEmpty)
        {
            using var divPen = new Pen(Color.FromArgb(light ? 18 : 22, fg), 1f);
            g.DrawLine(divPen, _dividerRect.Left, _dividerRect.Top, _dividerRect.Right, _dividerRect.Top);
        }

        // Toggle rows
        for (int i = 0; i < _toggles.Count; i++)
        {
            var t = _toggles[i];
            if (_hoverToggle == i)
            {
                using var hp = ThemeAndGraphics.RoundRect(t.RowRect, ctrlRad);
                using var hbr = new SolidBrush(Color.FromArgb(light ? 12 : 16, fg));
                g.FillPath(hbr, hp);
            }

            var lblRect = new Rectangle(t.RowRect.X + P(8), t.RowRect.Y, t.SwitchRect.Left - t.RowRect.X - P(16), t.RowRect.Height);
            ThemeAndGraphics.DrawText(g, t.Label, _fPill, lblRect, fg, leftFlags, _backdropActive, light);

            float anim = Math.Clamp(_toggleAnim.TryGetValue(t.Key, out var av) ? av : (t.Value ? 1f : 0f), 0f, 1f);
            using var swPath = ThemeAndGraphics.RoundRect(t.SwitchRect, t.SwitchRect.Height / 2);

            Color offBg = Color.FromArgb(light ? 22 : 26, fg);
            using (var br = new SolidBrush(offBg))
                g.FillPath(br, swPath);

            if (anim > 0.02f)
            {
                using var onBr = new SolidBrush(Color.FromArgb((int)Math.Round(255 * anim), accent));
                g.FillPath(onBr, swPath);
            }

            if (anim < 0.98f)
            {
                int ba = (int)Math.Round((light ? 55 : 68) * (1f - anim));
                using var pen = new Pen(Color.FromArgb(ba, fg2), 1f);
                g.DrawPath(pen, swPath);
            }

            int knob = t.SwitchRect.Height - P(6);
            float minX = t.SwitchRect.X + P(3);
            float maxX = t.SwitchRect.Right - knob - P(3);
            float kx = minX + (maxX - minX) * anim;
            float ky = t.SwitchRect.Y + (t.SwitchRect.Height - knob) / 2f;

            Color onKnob = accent.GetBrightness() > 0.62f ? Color.FromArgb(20, 20, 24) : Color.White;
            Color offKnob = light ? Color.FromArgb(95, 95, 102) : Color.FromArgb(215, 215, 222);
            Color knobCol = ThemeAndGraphics.Mix(offKnob, onKnob, anim);
            using (var kbr = new SolidBrush(knobCol))
                g.FillEllipse(kbr, kx, ky, knob, knob);
        }

        // Interactive hotkey binding rows rendered as clean keyboard keycaps
        for (int i = 0; i < _hotkeys.Count; i++)
        {
            var hk = _hotkeys[i];
            bool rec = _recordingHotkeyId == hk.Id;
            bool hov = _hoverHotkey == i;
            bool conflict = !rec && _bar.IsHotkeyConflict(hk.Id);

            if (hov || rec)
            {
                using var hp = ThemeAndGraphics.RoundRect(hk.RowRect, ctrlRad);
                using var hbr = new SolidBrush(Color.FromArgb(rec ? (light ? 22 : 28) : (light ? 12 : 16), rec ? accent : fg));
                g.FillPath(hbr, hp);
            }

            var lblRect = new Rectangle(hk.RowRect.X + P(8), hk.RowRect.Y, hk.PillRect.Left - hk.RowRect.X - P(12), hk.RowRect.Height);
            ThemeAndGraphics.DrawText(g, hk.Label, _fPill, lblRect, fg, leftFlags, _backdropActive, light);

            if (rec || conflict || !hk.Binding.IsEnabled)
            {
                using var pp = ThemeAndGraphics.RoundRect(hk.PillRect, P(5));
                Color warnCol = light ? Color.FromArgb(190, 95, 24) : Color.FromArgb(245, 168, 86);
                Color pillBg = rec ? Color.FromArgb(light ? 36 : 48, accent)
                    : conflict ? Color.FromArgb(light ? 24 : 32, warnCol)
                    : Color.FromArgb(light ? 10 : 14, fg);
                using (var pbr = new SolidBrush(pillBg)) g.FillPath(pbr, pp);
                Color pillBorder = rec ? accent : (conflict ? Color.FromArgb(150, warnCol) : Color.FromArgb(light ? 20 : 24, fg));
                using (var ppen = new Pen(pillBorder, 1f)) g.DrawPath(ppen, pp);

                string txt = rec ? Strings.HotkeyPressKeys : (conflict ? $"{hk.Binding.FormatDisplay()} · {Strings.HotkeyConflict}" : Strings.HotkeyNone);
                Color tc = rec ? accent : (conflict ? warnCol : fg2);
                ThemeAndGraphics.DrawText(g, txt, _fMono, hk.PillRect, tc, pillCenterFlags, _backdropActive, light);
            }
            else
            {
                // Draw individual keycaps aligned right inside hk.PillRect
                string[] parts = hk.Binding.FormatDisplay().Split(" + ", StringSplitOptions.RemoveEmptyEntries);
                int capH = P(21);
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
                        using var cbr = new SolidBrush(Color.FromArgb(hov ? (light ? 24 : 30) : (light ? 14 : 20), fg));
                        g.FillPath(cbr, cp);
                        using var cpen = new Pen(Color.FromArgb(hov ? (light ? 44 : 52) : (light ? 26 : 32), fg), 1f);
                        g.DrawPath(cpen, cp);
                    }
                    // Subtle bottom keycap bevel line
                    using (var bpen = new Pen(Color.FromArgb(light ? 34 : 46, Color.Black), 1f))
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

        int hTab = -1, hp = -1, ht = -1, hhk = -1;
        bool hc = _closeBtnRect.Contains(e.Location);
        if (!hc)
        {
            for (int i = 0; i < 3; i++)
                if (_tabRects[i].Contains(e.Location)) { hTab = i; break; }
            if (hTab < 0)
            {
                for (int i = 0; i < _pills.Count; i++)
                    if (_pills[i].Rect.Contains(e.Location)) { hp = i; break; }
            }
            if (hTab < 0 && hp < 0)
            {
                for (int i = 0; i < _toggles.Count; i++)
                    if (_toggles[i].RowRect.Contains(e.Location)) { ht = i; break; }
            }
            if (hTab < 0 && hp < 0 && ht < 0)
            {
                for (int i = 0; i < _hotkeys.Count; i++)
                    if (_hotkeys[i].RowRect.Contains(e.Location)) { hhk = i; break; }
            }
        }

        Cursor = (hc || hTab >= 0 || hp >= 0 || ht >= 0 || hhk >= 0) ? Cursors.Hand : Cursors.Default;
        if (hTab != _hoverTab || hp != _hoverPill || ht != _hoverToggle || hhk != _hoverHotkey || hc != _hoverClose)
        {
            _hoverTab = hTab;
            _hoverPill = hp;
            _hoverToggle = ht;
            _hoverHotkey = hhk;
            _hoverClose = hc;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverTab != -1 || _hoverPill != -1 || _hoverToggle != -1 || _hoverHotkey != -1 || _hoverClose)
        {
            _hoverTab = -1;
            _hoverPill = -1;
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
            _animTimer.Stop();
            _animTimer.Dispose();
            _fTitle.Dispose();
            _fTab.Dispose();
            _fLabel.Dispose();
            _fPill.Dispose();
            _fMono.Dispose();
            _fIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
