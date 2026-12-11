namespace TaskbarPlayer;

static class Program
{
    const string SingleInstanceMutexName = "MicroBeat_SingleInstance";
    const string ActivateEventName = "MicroBeat_ActivateEvent";
    const string SettingsEventName = "MicroBeat_SettingsEvent";
    const string ExitEventName = "MicroBeat_ExitEvent";

    [STAThread]
    static void Main(string[] args)
    {
        bool argQuit = false;
        bool argSettings = false;
        foreach (string a in args)
        {
            if (string.Equals(a, "--quit", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/quit", StringComparison.OrdinalIgnoreCase))
                argQuit = true;
            else if (string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "/settings", StringComparison.OrdinalIgnoreCase))
                argSettings = true;
        }

        if (argQuit)
        {
            TrySignalEvent(ExitEventName);
            return;
        }

        using var mutex = new Mutex(true, SingleInstanceMutexName, out bool isNew);
        if (!isNew)
        {
            TrySignalEvent(argSettings ? SettingsEventName : ActivateEventName);
            return;
        }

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

        using var activateEv = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        using var settingsEv = new EventWaitHandle(false, EventResetMode.AutoReset, SettingsEventName);
        using var exitEv = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        using var stopEv = new ManualResetEvent(false);

        ApplicationConfiguration.Initialize();
        using var bar = new PlayerBar(openSettingsOnStart: argSettings);

        var ipcThread = new Thread(() =>
        {
            var handles = new WaitHandle[] { activateEv, settingsEv, exitEv, stopEv };
            while (true)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 3 || bar.IsDisposed) break;
                try
                {
                    if (!bar.IsHandleCreated) continue;
                    if (idx == 0)
                        bar.BeginInvoke(() => bar.ActivateFromExternalLaunch(openSettings: false));
                    else if (idx == 1)
                        bar.BeginInvoke(() => bar.ActivateFromExternalLaunch(openSettings: true));
                    else if (idx == 2)
                        bar.BeginInvoke(() => bar.ExitCleanly());
                }
                catch { }
            }
        })
        {
            IsBackground = true,
            Name = "MicroBeat_IPC"
        };
        ipcThread.Start();

        try
        {
            Application.Run(bar);
        }
        finally
        {
            stopEv.Set();
        }
    }

    static void TrySignalEvent(string name)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(name, out var ev))
            {
                using (ev) ev.Set();
            }
        }
        catch { }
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
