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

sealed class AppSettings
{
    public BarPositionMode PositionMode { get; set; } = BarPositionMode.Left;
    public int CustomOffsetX { get; set; } = 12;
    public int BarWidth { get; set; } = 360;
    public int VerticalMargin { get; set; } = 5;
    public ThemeOverride Theme { get; set; } = ThemeOverride.System;
    public bool HideWhenIdle { get; set; } = false;
    public bool ShowVisualizer { get; set; } = true;
    public bool EnableMarquee { get; set; } = true;
    public bool DynamicAccent { get; set; } = true;
    public int VolumeStepPercent { get; set; } = 5;

    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MicroBeat",
        "settings.json");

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
                    loaded.BarWidth = Math.Clamp(loaded.BarWidth, 220, 560);
                    loaded.VerticalMargin = Math.Clamp(loaded.VerticalMargin, 0, 14);
                    loaded.VolumeStepPercent = Math.Clamp(loaded.VolumeStepPercent, 1, 20);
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
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch { }
    }
}
