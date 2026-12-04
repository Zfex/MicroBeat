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
    Acrylic = 2
}

enum AppLanguage
{
    System = 0,
    English = 1,
    Russian = 2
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
    public bool EnableMarquee { get; set; } = true;
    public bool DynamicAccent { get; set; } = true;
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
                    return loaded;
                }
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            string tmpPath = FilePath + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmpPath, FilePath, overwrite: true);
        }
        catch { }
    }
}
