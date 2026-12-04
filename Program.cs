namespace TaskbarPlayer;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "MicroBeat_SingleInstance", out bool isNew);
        if (!isNew) return;

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => LogException("UI", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) LogException("Domain", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogException("Task", e.Exception);
            e.SetObserved();
        };

        ApplicationConfiguration.Initialize();
        using var bar = new PlayerBar();
        Application.Run(bar);
    }

    internal static void LogException(string source, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.AppDataDir);
            string logPath = Path.Combine(AppSettings.AppDataDir, "error.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}{Environment.NewLine}{Environment.NewLine}";
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 512 * 1024)
                File.WriteAllText(logPath, entry);
            else
                File.AppendAllText(logPath, entry);
        }
        catch { }
    }
}
