using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace TaskbarPlayer;

readonly record struct TaskbarInfo(IntPtr Hwnd, Rectangle Rect, Screen Screen, bool IsPrimary, int MonitorIndex);

static class NativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MARGINS
    {
        public int Left, Right, Top, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct APPBARDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AccentPolicy
    {
        public int AccentState;
        public uint AccentFlags;
        public uint GradientColor; // 0xAABBGGRR
        public uint AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string cls, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? cls, string? title);

    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr h, out RECT r);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int h2, uint flags);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr h);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr h, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr h);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("shell32.dll")]
    public static extern int SHQueryUserNotificationState(out int state);

    [DllImport("shell32.dll")]
    static extern IntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref MARGINS margins);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetColorizationColor(out uint color, out bool opaque);

    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_NOSIZE = 1;
    public const uint SWP_NOMOVE = 2;
    public const uint SWP_NOACTIVATE = 0x10;
    public const int WS_EX_TOOLWINDOW = 0x80;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int SW_RESTORE = 9;
    public const uint GW_HWNDPREV = 3;

    const uint ABM_GETSTATE = 0x00000004;
    const int ABS_AUTOHIDE = 0x00000001;

    // DWM attributes (Windows 11)
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    public const int DWMWCP_ROUND = 2;
    public const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
    public const int DWMSBT_NONE = 1;
    public const int DWMSBT_MAINWINDOW = 2;      // Mica
    public const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic

    public static bool IsWindows11 => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    public static bool IsBackdropSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);

    // Cached shell prefs (avoids opening HKCU Registry every 250-500ms)
    static long _shellPrefsReadTick;
    static bool _cachedCentered;
    static bool _cachedWidgets;

    public static void InvalidateShellPrefsCache() => _shellPrefsReadTick = 0;

    static void EnsureShellPrefsFresh()
    {
        long now = Environment.TickCount64;
        if (_shellPrefsReadTick != 0 && now - _shellPrefsReadTick < 5000) return;
        _shellPrefsReadTick = now;

        if (!IsWindows11)
        {
            _cachedCentered = false;
            _cachedWidgets = false;
            return;
        }

        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            _cachedCentered = k?.GetValue("TaskbarAl") is int al ? al == 1 : true;
            _cachedWidgets = k?.GetValue("TaskbarDa") is int da ? da != 0 : true;
        }
        catch
        {
            _cachedCentered = false;
            _cachedWidgets = false;
        }
    }

    /// <summary>
    /// Returns true if <paramref name="other"/> currently sits higher in z-order than <paramref name="handle"/>.
    /// </summary>
    public static bool IsWindowBehind(IntPtr handle, IntPtr other)
    {
        if (handle == IntPtr.Zero || other == IntPtr.Zero) return false;
        IntPtr cur = GetWindow(handle, GW_HWNDPREV);
        for (int i = 0; i < 128 && cur != IntPtr.Zero; i++)
        {
            if (cur == other) return true;
            cur = GetWindow(cur, GW_HWNDPREV);
        }
        return false;
    }

    public static void ApplyWindowCorners(IntPtr handle, bool hideBorder = false)
    {
        int round = DWMWCP_ROUND;
        DwmSetWindowAttribute(handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
        if (hideBorder)
        {
            int none = DWMWA_COLOR_NONE;
            DwmSetWindowAttribute(handle, DWMWA_BORDER_COLOR, ref none, 4);
        }
    }

    public static void ApplyDarkModeAttribute(IntPtr handle, bool dark)
    {
        int val = dark ? 1 : 0;
        DwmSetWindowAttribute(handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, 4);
    }

    public static void ApplyBorderColor(IntPtr handle, Color color)
    {
        // COLORREF is 0x00BBGGRR
        int colorRef = color.R | (color.G << 8) | (color.B << 16);
        DwmSetWindowAttribute(handle, DWMWA_BORDER_COLOR, ref colorRef, 4);
    }

    /// <summary>
    /// Applies borderless-compatible translucent Acrylic or soft Mica-style blur via SetWindowCompositionAttribute,
    /// properly tinted for Light/Dark theme. Works on FormBorderStyle.None windows on Windows 10 (1809+) and Windows 11.
    /// Returns true when a translucent backdrop is active.
    /// </summary>
    public static bool ApplySystemBackdrop(IntPtr handle, BackdropMode mode, bool light)
    {
        if (handle == IntPtr.Zero) return false;

        // Ensure DWMWA_SYSTEMBACKDROP_TYPE / extended frame never conflict with SetWindowCompositionAttribute
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
        {
            int none = DWMSBT_NONE;
            DwmSetWindowAttribute(handle, DWMWA_SYSTEMBACKDROP_TYPE, ref none, 4);
        }
        var zero = new MARGINS();
        DwmExtendFrameIntoClientArea(handle, ref zero);

        if (!IsBackdropSupported || mode == BackdropMode.Solid)
        {
            SetAccentPolicy(handle, accentState: 0, accentFlags: 0, gradientColor: 0);
            return false;
        }

        // 0xAABBGGRR tint: Acrylic = clear frosted glass, Mica = softer high-opacity matte glass
        byte alpha, r, g, b;
        if (mode == BackdropMode.Acrylic)
        {
            if (light) { alpha = 0xBE; r = 245; g = 245; b = 249; }
            else       { alpha = 0xA4; r = 24;  g = 24;  b = 28;  }
        }
        else // BackdropMode.Mica
        {
            if (light) { alpha = 0xE6; r = 246; g = 246; b = 250; }
            else       { alpha = 0xE0; r = 32;  g = 32;  b = 36;  }
        }

        uint abgr = ((uint)alpha << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
        // ACCENT_ENABLE_ACRYLICBLURBEHIND = 4, AccentFlags = 2 (draw gradient on borderless window)
        return SetAccentPolicy(handle, accentState: 4, accentFlags: 2, gradientColor: abgr);
    }

    static bool SetAccentPolicy(IntPtr handle, int accentState, uint accentFlags, uint gradientColor)
    {
        try
        {
            var policy = new AccentPolicy
            {
                AccentState = accentState,
                AccentFlags = accentFlags,
                GradientColor = gradientColor,
                AnimationId = 0
            };
            int size = Marshal.SizeOf<AccentPolicy>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = 19, // WCA_ACCENT_POLICY
                    Data = ptr,
                    SizeOfData = size
                };
                return SetWindowCompositionAttribute(handle, ref data) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch
        {
            return false;
        }
    }

    // ---------- Multi-monitor & Windows 11 Taskbar Inspection ----------
    public static bool IsTaskbarAutoHideEnabled(IntPtr primaryTaskbarHwnd = default)
    {
        try
        {
            var abd = new APPBARDATA
            {
                cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
                hWnd = primaryTaskbarHwnd != IntPtr.Zero ? primaryTaskbarHwnd : FindWindow("Shell_TrayWnd", null)
            };
            int state = SHAppBarMessage(ABM_GETSTATE, ref abd).ToInt32();
            return (state & ABS_AUTOHIDE) == ABS_AUTOHIDE;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Detects whether an auto-hiding horizontal taskbar is currently slid off-screen.
    /// </summary>
    public static bool IsTaskbarCollapsed(Rectangle tbRect, Screen screen)
    {
        var visible = Rectangle.Intersect(tbRect, screen.Bounds);
        return visible.Height <= 8 || visible.Width <= 8;
    }

    /// <summary>
    /// True when Windows 11 taskbar alignment is Centered (TaskbarAl == 1, default on Win 11).
    /// </summary>
    public static bool IsTaskbarCentered()
    {
        EnsureShellPrefsFresh();
        return _cachedCentered;
    }

    /// <summary>
    /// True when the Windows 11 Widgets button is shown on the left side of the centered primary taskbar.
    /// </summary>
    public static bool IsWidgetsButtonEnabled()
    {
        EnsureShellPrefsFresh();
        return _cachedWidgets;
    }

    /// <summary>
    /// Resolves the taskbar for the requested monitor index (-1 = Primary).
    /// Uses fast direct HWND lookup and avoids EnumWindows on every timer tick.
    /// </summary>
    public static TaskbarInfo? FindTaskbarForMonitor(int monitorIndex, TaskbarInfo? cached = null)
    {
        // Fast path: primary taskbar (-1) never needs EnumWindows
        if (monitorIndex < 0)
        {
            IntPtr primary = (cached is { IsPrimary: true } c && IsWindow(c.Hwnd))
                ? c.Hwnd
                : FindWindow("Shell_TrayWnd", null);
            if (primary == IntPtr.Zero || !GetWindowRect(primary, out var pr)) return null;
            var rect = pr.ToRectangle();
            var scr = Screen.PrimaryScreen ?? Screen.FromRectangle(rect);
            return new TaskbarInfo(primary, rect, scr, IsPrimary: true, MonitorIndex: -1);
        }

        // Fast path: reuse validated cached secondary/specific monitor taskbar handle
        if (cached is { } existing && existing.MonitorIndex == monitorIndex && IsWindow(existing.Hwnd)
            && GetWindowRect(existing.Hwnd, out var cr))
        {
            return existing with { Rect = cr.ToRectangle() };
        }

        var screens = Screen.AllScreens;
        var all = GetAllTaskbars(screens);
        if (all.Count == 0) return null;

        if (monitorIndex < screens.Length)
        {
            foreach (var tb in all)
                if (tb.MonitorIndex == monitorIndex) return tb;
        }

        // Fallback to primary taskbar, or first available
        foreach (var tb in all)
            if (tb.IsPrimary) return tb;
        return all[0];
    }

    public static List<TaskbarInfo> GetAllTaskbars(Screen[]? screens = null)
    {
        screens ??= Screen.AllScreens;
        var list = new List<TaskbarInfo>();

        IntPtr primary = FindWindow("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero && GetWindowRect(primary, out var pr))
        {
            var rect = pr.ToRectangle();
            int idx = MatchScreenIndex(rect, screens, out var scr);
            list.Add(new TaskbarInfo(primary, rect, scr, IsPrimary: true, idx));
        }

        var sb = new StringBuilder(64);
        EnumWindows((hWnd, _) =>
        {
            sb.Clear();
            if (GetClassName(hWnd, sb, sb.Capacity) > 0 && sb.ToString() == "Shell_SecondaryTrayWnd")
            {
                if (GetWindowRect(hWnd, out var sr))
                {
                    var rect = sr.ToRectangle();
                    int idx = MatchScreenIndex(rect, screens, out var scr);
                    list.Add(new TaskbarInfo(hWnd, rect, scr, IsPrimary: false, idx));
                }
            }
            return true;
        }, IntPtr.Zero);

        return list;
    }

    static int MatchScreenIndex(Rectangle rect, Screen[] screens, out Screen matched)
    {
        var center = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
        for (int i = 0; i < screens.Length; i++)
        {
            if (screens[i].Bounds.Contains(center))
            {
                matched = screens[i];
                return i;
            }
        }

        // Handle auto-hidden taskbar slightly outside screen bounds by choosing closest screen
        int bestIdx = 0;
        long bestDist = long.MaxValue;
        for (int i = 0; i < screens.Length; i++)
        {
            var b = screens[i].Bounds;
            int dx = Math.Max(0, Math.Max(b.Left - center.X, center.X - b.Right));
            int dy = Math.Max(0, Math.Max(b.Top - center.Y, center.Y - b.Bottom));
            long d = (long)dx * dx + (long)dy * dy;
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        matched = screens.Length > 0 ? screens[bestIdx] : Screen.PrimaryScreen!;
        return bestIdx;
    }
}
