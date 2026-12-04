using System.Globalization;

namespace TaskbarPlayer;

static class Strings
{
    static readonly bool SystemIsRussian = DetectSystemRussian();
    static AppLanguage _override = AppLanguage.System;

    public static bool IsRussian => _override switch
    {
        AppLanguage.Russian => true,
        AppLanguage.English => false,
        _ => SystemIsRussian
    };

    public static void SetLanguage(AppLanguage language) => _override = language;

    static bool DetectSystemRussian()
    {
        try
        {
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
                .Equals("ru", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    static string T(string ru, string en) => IsRussian ? ru : en;

    // Playback & media status
    public static string NothingPlaying => T("Ничего не играет", "Nothing playing");
    public static string Untitled => T("Без названия", "Untitled");
    public static string WaitingForPlayback => T("v1.0 · Ожидание воспроизведения", "v1.0 · Waiting for playback");
    public static string DefaultPlayerName => T("Плеер", "Player");
    public static string YandexMusic => T("Яндекс Музыка", "Yandex Music");
    public static string YandexBrowser => T("Яндекс Браузер", "Yandex Browser");
    public static string SystemVolume => T("Система", "System");
    public static string VolumeTarget(string label) => T($"Громкость: {label}", $"Volume: {label}");

    // Context menu: quick actions
    public static string CollapseMiniPlayer => T("Свернуть мини-плеер", "Collapse mini-player");
    public static string OpenMiniPlayer => T("Открыть мини-плеер", "Open mini-player");
    public static string Pause => T("Пауза", "Pause");
    public static string Play => T("Воспроизвести", "Play");
    public static string SwitchToApp(string appName) => T($"Перейти в {appName}", $"Switch to {appName}");
    public static string AudioSource(int count) => T($"Источник звука ({count})", $"Audio source ({count})");
    public static string AutoSelectActive => T("Автовыбор активного", "Auto-select active");

    // Context menu: appearance & layout
    public static string AppearanceAndSettings => T("Внешний вид и настройки…", "Appearance & Settings…");
    public static string SettingsWindowTitle => T("Внешний вид и настройки", "Appearance & Settings");
    public static string Appearance => T("Внешний вид", "Appearance");
    public static string TaskbarPosition => T("Позиция на панели", "Taskbar position");
    public static string PositionLeft => T("Слева", "Left");
    public static string PositionAfterStart => T("Пуск / Виджеты", "Start / Widgets");
    public static string PositionBeforeTray => T("У трея", "Near tray");
    public static string PositionCustom => T("Своя (Ctrl)", "Custom (Ctrl)");

    public static string Monitor => T("Монитор", "Monitor");
    public static string MonitorPrimary => T("Основной", "Primary");
    public static string MonitorShort(int number) => T($"Мон. {number}", $"Mon {number}");

    public static string WidgetWidth => T("Ширина виджета", "Widget width");
    public static string VerticalMargin => T("Вертикальный отступ", "Vertical margin");

    public static string Theme => T("Тема оформления", "Theme");
    public static string ThemeSystem => T("Система", "System");
    public static string ThemeDark => T("Тёмная", "Dark");
    public static string ThemeLight => T("Светлая", "Light");

    public static string WindowBackdrop => T("Фон окна", "Window backdrop");
    public static string BackdropAcrylic => T("Acrylic", "Acrylic");
    public static string BackdropMica => T("Mica", "Mica");
    public static string BackdropSolid => T("Сплошной", "Solid");

    public static string DynamicAccent => T("Акцент из обложки", "Cover accent color");
    public static string SpectrumVisualizer => T("Спектр-визуализатор", "Spectrum visualizer");
    public static string MarqueeTitle => T("Бегущая строка", "Scrolling title");
    public static string HideWhenIdle => T("Скрывать при простое", "Hide when idle");

    // Context menu: settings
    public static string SettingsMenu => T("Настройки", "Settings");
    public static string VolumeStep => T("Шаг громкости", "Volume step");
    public static string Language => T("Язык", "Language");
    public static string LanguageSystem => T("Система", "System");
    public static string StartWithWindows => T("Запускать с Windows", "Start with Windows");
    public static string Exit => T("Выход", "Exit");
}
