using System.Text.Json;

namespace TaskbarPlayer;

enum BarPositionMode
{
    Left = 0,
    LeftAfterStart = 1,
    RightBeforeTray = 2,
    Custom = 3
}

enum ThemeOverride
{
    System = 0,
    Dark = 1,
    Light = 2
}

enum BackdropMode
{
    Solid = 0,
    Mica = 1,
    Acrylic = 2,
    Glass = 3
}

enum AppLanguage
{
    System = 0,
    English = 1,
    Russian = 2
}

enum VisualizerStyle
{
    Bars = 0,
    MirrorWave = 1,
    AmbientPulse = 2
}

sealed class HotkeyBinding
{
    public uint Modifiers { get; set; }
    public uint VirtualKey { get; set; }

    public HotkeyBinding() { }
    public HotkeyBinding(uint modifiers, uint vk)
    {
        Modifiers = modifiers & (NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT | NativeMethods.MOD_WIN);
        VirtualKey = vk;
    }

    public bool IsEnabled => VirtualKey != 0 && Modifiers != 0;

    public string FormatDisplay()
    {
        if (!IsEnabled) return Strings.HotkeyNone;
        var parts = new List<string>(5);
        if ((Modifiers & NativeMethods.MOD_WIN) != 0) parts.Add("Win");
        if ((Modifiers & NativeMethods.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((Modifiers & NativeMethods.MOD_ALT) != 0) parts.Add("Alt");
        if ((Modifiers & NativeMethods.MOD_SHIFT) != 0) parts.Add("Shift");
        parts.Add(FormatKeyName((Keys)VirtualKey));
        return string.Join(" + ", parts);
    }

    static string FormatKeyName(Keys key) => key switch
    {
        Keys.Up => "↑",
        Keys.Down => "↓",
        Keys.Left => "←",
        Keys.Right => "→",
        Keys.Space => "Space",
        Keys.Oemplus => "+",
        Keys.OemMinus => "−",
        Keys.OemOpenBrackets => "[",
        Keys.OemCloseBrackets => "]",
        Keys.Oemcomma => ",",
        Keys.OemPeriod => ".",
        Keys.OemQuestion => "/",
        Keys.Oemtilde => "`",
        >= Keys.D0 and <= Keys.D9 => ((char)('0' + (key - Keys.D0))).ToString(),
        >= Keys.NumPad0 and <= Keys.NumPad9 => "Num" + (key - Keys.NumPad0),
        _ => key.ToString()
    };
}

sealed class AppSettings
{
    public BarPositionMode PositionMode { get; set; } = BarPositionMode.Left;
    public int MonitorIndex { get; set; } = -1; // -1 = Primary monitor
    public int CustomOffsetX { get; set; } = 12;
    public int BarWidth { get; set; } = 360;
    public int VerticalMargin { get; set; } = 5;
    public ThemeOverride Theme { get; set; } = ThemeOverride.System;
    public BackdropMode Backdrop { get; set; } = BackdropMode.Acrylic;
    public AppLanguage Language { get; set; } = AppLanguage.System;
    public bool HideWhenIdle { get; set; } = false;
    public bool ShowVisualizer { get; set; } = true;
    public VisualizerStyle VisualizerStyle { get; set; } = VisualizerStyle.Bars;
    public bool BlurredCoverBackdrop { get; set; } = true;
    public bool CompactFlyout { get; set; } = false;
    public bool EnableMarquee { get; set; } = true;
    public bool DynamicAccent { get; set; } = true;
    public bool TaskbarLyrics { get; set; } = false;
    public bool TrackChangeToast { get; set; } = true;
    public bool GlobalHotkeys { get; set; } = true;
    public HotkeyBinding HotkeyFlyout { get; set; } = new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.M);
    public HotkeyBinding HotkeyLyrics { get; set; } = new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.L);
    public HotkeyBinding HotkeyVolUp { get; set; } = new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.Up);
    public HotkeyBinding HotkeyVolDown { get; set; } = new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.Down);
    public int VolumeStepPercent { get; set; } = 5;

    internal static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MicroBeat");

    static readonly string FilePath = Path.Combine(AppDataDir, "settings.json");

    static readonly string LegacyFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TaskbarPlayer",
        "settings.json");

    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    static readonly object SaveLock = new();
    static string? _pendingJson;
    static int _saveSeq;

    public void ResetToDefaults()
    {
        PositionMode = BarPositionMode.Left;
        MonitorIndex = -1;
        CustomOffsetX = 12;
        BarWidth = 360;
        VerticalMargin = 5;
        Theme = ThemeOverride.System;
        Backdrop = BackdropMode.Acrylic;
        Language = AppLanguage.System;
        HideWhenIdle = false;
        ShowVisualizer = true;
        VisualizerStyle = VisualizerStyle.Bars;
        BlurredCoverBackdrop = true;
        CompactFlyout = false;
        EnableMarquee = true;
        DynamicAccent = true;
        TaskbarLyrics = false;
        TrackChangeToast = true;
        GlobalHotkeys = true;
        HotkeyFlyout = new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.M);
        HotkeyLyrics = new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.L);
        HotkeyVolUp = new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.Up);
        HotkeyVolDown = new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.Down);
        VolumeStepPercent = 5;
    }

    public static AppSettings Load()
    {
        try
        {
            string? source = File.Exists(FilePath) ? FilePath : (File.Exists(LegacyFilePath) ? LegacyFilePath : null);
            if (source != null)
            {
                string json = File.ReadAllText(source);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    loaded.MonitorIndex = Math.Max(-1, loaded.MonitorIndex);
                    loaded.CustomOffsetX = Math.Max(0, loaded.CustomOffsetX);
                    loaded.BarWidth = Math.Clamp(loaded.BarWidth, 220, 560);
                    loaded.VerticalMargin = Math.Clamp(loaded.VerticalMargin, 0, 14);
                    loaded.VolumeStepPercent = Math.Clamp(loaded.VolumeStepPercent, 1, 20);
                    if (!Enum.IsDefined(loaded.PositionMode)) loaded.PositionMode = BarPositionMode.Left;
                    if (!Enum.IsDefined(loaded.Theme)) loaded.Theme = ThemeOverride.System;
                    if (!Enum.IsDefined(loaded.Backdrop)) loaded.Backdrop = BackdropMode.Acrylic;
                    if (!Enum.IsDefined(loaded.Language)) loaded.Language = AppLanguage.System;
                    if (!Enum.IsDefined(loaded.VisualizerStyle)) loaded.VisualizerStyle = VisualizerStyle.Bars;
                    loaded.HotkeyFlyout ??= new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.M);
                    loaded.HotkeyLyrics ??= new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.L);
                    loaded.HotkeyVolUp ??= new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.Up);
                    loaded.HotkeyVolDown ??= new(NativeMethods.MOD_WIN | NativeMethods.MOD_ALT, (uint)Keys.Down);
                    return loaded;
                }
            }
        }
        catch { }
        return new AppSettings();
    }

    /// <summary>
    /// Captures a JSON snapshot immediately and writes it atomically to disk on a background thread
    /// with a 250ms debounce so settings clicks never perform synchronous file I/O on the UI thread.
    /// </summary>
    public void Save()
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(this, JsonOpts);
        }
        catch
        {
            return;
        }

        int seq;
        lock (SaveLock)
        {
            _pendingJson = json;
            seq = ++_saveSeq;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            FlushCore(expectedSeq: seq);
        });
    }

    /// <summary>
    /// Synchronously flushes any pending debounced settings write (used on application exit).
    /// </summary>
    public static void FlushPendingSave() => FlushCore(expectedSeq: null);

    static void FlushCore(int? expectedSeq)
    {
        string? json;
        lock (SaveLock)
        {
            if (expectedSeq.HasValue && expectedSeq.Value != _saveSeq)
                return;
            json = _pendingJson;
            _pendingJson = null;
        }
        if (json == null) return;

        try
        {
            Directory.CreateDirectory(AppDataDir);
            string tmpPath = FilePath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, FilePath, overwrite: true);
        }
        catch { }
    }
}
