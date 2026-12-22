using System.Globalization;
using System.Reflection;

namespace TaskbarPlayer;

static class Strings
{
    public static readonly Version AppVersion = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(2, 0, 0);
    public static readonly string AppVersionDisplay = $"v{AppVersion.Major}.{AppVersion.Minor}.{Math.Max(0, AppVersion.Build)}";
    public static readonly string AppVersionShort = $"v{AppVersion.Major}.{AppVersion.Minor}";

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
    public static string WaitingForPlayback => T($"{AppVersionShort} · Ожидание воспроизведения", $"{AppVersionShort} · Waiting for playback");
    public static string DefaultPlayerName => T("Плеер", "Player");
    public static string YandexMusic => T("Яндекс Музыка", "Yandex Music");
    public static string YandexBrowser => T("Яндекс Браузер", "Yandex Browser");
    public static string SystemVolume => T("Система", "System");
    public static string VolumeTarget(string label) => T($"Громкость: {label}", $"Volume: {label}");

    // Flyout: lyrics, copy toast, audio output switcher, pin
    public static string LyricsTitle => T("Текст песни", "Lyrics");
    public static string LyricsLoading => T("Поиск текста…", "Finding lyrics…");
    public static string LyricsNotFound => T("Текст не найден", "Lyrics not found");
    public static string LyricsSyncedHint => T("Синхронизированный текст", "Synced lyrics");
    public static string CopiedToast => T("Скопировано", "Copied");
    public static string OutputDevicesHeader => T("Устройство вывода", "Output device");
    public static string NoOutputDevices => T("Устройства не найдены", "No output devices");
    public static string PinFlyout => T("Закрепить поверх окон (P)", "Pin on top (P)");
    public static string UnpinFlyout => T("Открепить окно (P)", "Unpin window (P)");
    public static string CompactModeTip => T("Компактный вид (C)", "Compact view (C)");
    public static string ExpandModeTip => T("Полный вид (C)", "Full view (C)");
    public static string OpenSettingsTip => T("Настройки", "Settings");
    public static string LyricsBtnTip => T("Текст песни (T)", "Lyrics (T)");
    public static string CopyTrackTip => T("ЛКМ — копировать · ПКМ — найти", "Left-click to copy · Right-click to search");
    public static string SwitchDeviceTip => T("Сменить устройство вывода", "Switch audio output device");
    public static string AudioMixerTip => T("Микшер приложений (V)", "App volume mixer (V)");
    public static string AudioMixerTitle => T("Микшер громкости", "Volume mixer");
    public static string AudioMixerLoading => T("Загрузка приложений…", "Loading apps…");
    public static string AudioMixerEmpty => T("Нет активных приложений", "No active audio apps");
    public static string SwitchSourceTip => T("Источники звука / открыть приложение", "Audio sources / focus app");
    public static string LyricsOffsetMinusTip => T("Сдвиг текста −0.5 сек", "Shift lyrics −0.5s");
    public static string LyricsOffsetPlusTip => T("Сдвиг текста +0.5 сек", "Shift lyrics +0.5s");
    public static string LyricsOffsetResetTip => T("Сбросить сдвиг текста", "Reset lyrics offset");
    public static string ShuffleTip => T("Перемешать (S)", "Shuffle (S)");
    public static string RepeatTip => T("Повтор (R)", "Repeat (R)");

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
    public static string BackdropGlass => T("Стекло", "Glass");
    public static string BackdropMica => T("Mica", "Mica");
    public static string BackdropSolid => T("Сплошной", "Solid");

    public static string DynamicAccent => T("Акцент из обложки", "Cover accent color");
    public static string BlurredCoverBackdrop => T("Размытая обложка в фоне", "Blurred cover backdrop");
    public static string VinylCover => T("Виниловая пластинка", "Vinyl disc cover");
    public static string TaskbarVisualizer => T("Мини-визуализатор на панели", "Taskbar mini-visualizer");
    public static string HardwareAcceleration(string backend) => T($"Ускорение Direct2D ({backend})", $"Direct2D acceleration ({backend})");
    public static string CompactMiniPlayer => T("Компактный мини-плеер", "Compact mini-player");
    public static string SpectrumVisualizer => T("Спектр-визуализатор", "Spectrum visualizer");
    public static string VisualizerStyleTitle => T("Стиль визуализатора", "Visualizer style");
    public static string VisualizerBars => T("Столбики", "Bars");
    public static string VisualizerWave => T("Волна", "Wave");
    public static string MarqueeTitle => T("Бегущая строка", "Scrolling title");
    public static string TaskbarLyrics => T("Караоке-строка на панели", "Taskbar karaoke lyrics");
    public static string TrackChangeToast => T("Мини-тост при смене трека", "Now Playing toast on track change");
    public static string GlobalHotkeys => T("Глобальные горячие клавиши", "Global hotkeys");
    public static string HotkeysSectionTitle => T("Горячие клавиши (клик — изменить, Del — очистить)", "Hotkeys (click to rebind, Del to clear)");
    public static string HotkeyFlyoutLabel => T("Мини-плеер", "Mini-player");
    public static string HotkeyLyricsLabel => T("Текст песни", "Lyrics");
    public static string HotkeyVolUpLabel => T("Громкость плеера +", "Player volume +");
    public static string HotkeyVolDownLabel => T("Громкость плеера −", "Player volume −");
    public static string HotkeyPressKeys => T("Нажмите клавиши…", "Press keys…");
    public static string HotkeyNone => T("Не задано", "Unbound");
    public static string HotkeyConflict => T("Занято", "In use");
    public static string HideWhenIdle => T("Скрывать при простое", "Hide when idle");

    // Settings window tabs, presets, updater & reset
    public static string TabWidget => T("Виджет", "Widget");
    public static string TabAppearance => T("Оформление", "Appearance");
    public static string TabControls => T("Управление", "Controls");
    public static string PresetsTitle => T("Пресеты оформления", "Appearance presets");
    public static string PresetCrystalGlass => T("Хрусталь", "Crystal Glass");
    public static string PresetMinimal280 => T("Минимал 280", "Minimal 280");
    public static string PresetKaraoke => T("Караоке", "Karaoke");
    public static string CheckUpdates(string ver) => T($"Проверить обновления ({ver})", $"Check for updates ({ver})");
    public static string CheckingUpdates => T("Проверка обновлений…", "Checking for updates…");
    public static string UpToDate(string ver) => T($"✓ Актуальная версия ({ver})", $"✓ Up to date ({ver})");
    public static string NoReleasesYet(string ver) => T($"Релизов пока нет ({ver})", $"No releases yet ({ver})");
    public static string InstallUpdate(string tag) => T($"↓ Установить {tag}", $"↓ Install {tag}");
    public static string DownloadingUpdate(string tag, int pct) => T($"Загрузка {tag}… {pct}%", $"Downloading {tag}… {pct}%");
    public static string LaunchingInstaller => T("Запуск установщика…", "Launching installer…");
    public static string UpdateErrorRetry => T("Ошибка сети · Повторить", "Network error · Retry");
    public static string ResetDefaults => T("Сбросить настройки по умолчанию", "Reset to default settings");

    // Context menu: settings
    public static string SettingsMenu => T("Настройки", "Settings");
    public static string VolumeStep => T("Шаг громкости", "Volume step");
    public static string Language => T("Язык", "Language");
    public static string LanguageSystem => T("Система", "System");
    public static string StartWithWindows => T("Запускать с Windows", "Start with Windows");
    public static string Exit => T("Выход", "Exit");
}
