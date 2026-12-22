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
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, char[] lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("shell32.dll")]
    public static extern int SHQueryUserNotificationState(out int state);

    [DllImport("shell32.dll")]
    static extern IntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public int bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DTTOPTS
    {
        public int dwSize;
        public int dwFlags;
        public int crText;
        public int crBorder;
        public int crShadow;
        public int iTextShadowType;
        public Point ptShadowOffset;
        public int iBorderSize;
        public int iFontPropId;
        public int iColorPropId;
        public int iStateId;
        public bool fApplyOverlay;
        public int iGlowSize;
        public IntPtr pfnDrawTextCallback;
        public IntPtr lParam;
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenThemeData(IntPtr hwnd, string pszClassList);

    [DllImport("uxtheme.dll")]
    public static extern int CloseThemeData(IntPtr hTheme);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    public static extern int DrawThemeTextEx(
        IntPtr hTheme, IntPtr hdc, int iPartId, int iStateId,
        string pszText, int cchText, int dwTextFlags, ref RECT pRect, ref DTTOPTS pOptions);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public class LOGFONT
    {
        public int lfHeight;
        public int lfWidth;
        public int lfEscapement;
        public int lfOrientation;
        public int lfWeight;
        public byte lfItalic;
        public byte lfUnderline;
        public byte lfStrikeOut;
        public byte lfCharSet;
        public byte lfOutPrecision;
        public byte lfClipPrecision;
        public byte lfQuality;
        public byte lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string lfFaceName = "";
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE { public int cx, cy; }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateFontIndirectW([In] LOGFONT lplf);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetTextExtentPoint32W(IntPtr hdc, string lpString, int c, out SIZE psizl);

    [DllImport("gdi32.dll")]
    public static extern bool PatBlt(IntPtr hdc, int x, int y, int w, int h, uint rop);

    [DllImport("msimg32.dll")]
    public static extern bool AlphaBlend(
        IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, BLENDFUNCTION ftn);

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint uPeriod);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    const int ENUM_CURRENT_SETTINGS = -1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    static int _hiResTimerRefs;
    static long _refreshRateTick;
    static int _cachedRefreshHz = 60;

    public static void AcquireHighResTimer()
    {
        if (Interlocked.Increment(ref _hiResTimerRefs) == 1)
        {
            try { timeBeginPeriod(1); } catch { }
        }
    }

    public static void ReleaseHighResTimer()
    {
        int next = Interlocked.Decrement(ref _hiResTimerRefs);
        if (next == 0)
        {
            try { timeEndPeriod(1); } catch { }
        }
        else if (next < 0)
        {
            Interlocked.Exchange(ref _hiResTimerRefs, 0);
        }
    }

    public static int GetMonitorRefreshRateHz(Screen? screen = null)
    {
        long now = Environment.TickCount64;
        if (_refreshRateTick != 0 && now - _refreshRateTick < 10_000)
            return _cachedRefreshHz;

        _refreshRateTick = now;
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            string? dev = screen?.DeviceName;
            if (EnumDisplaySettingsW(dev, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 360)
            {
                _cachedRefreshHz = (int)dm.dmDisplayFrequency;
                return _cachedRefreshHz;
            }
        }
        catch { }
        _cachedRefreshHz = 60;
        return 60;
    }

    public static int GetFrameIntervalMs(Screen? screen = null)
    {
        int hz = Math.Clamp(GetMonitorRefreshRateHz(screen), 60, 144);
        return Math.Clamp((int)Math.Floor(1000.0 / hz), 7, 16);
    }

    public const int DTT_TEXTCOLOR = 1 << 0;
    public const int DTT_GLOWSIZE = 1 << 11;
    public const int DTT_COMPOSITED = 1 << 13;
    public const byte AC_SRC_OVER = 0;
    public const byte AC_SRC_ALPHA = 1;
    public const uint BLACKNESS = 0x00000042;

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
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TRANSPARENT = 0x20;
    public const int WS_EX_TOOLWINDOW = 0x80;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_RESTORE = 9;
    public const uint GW_HWNDPREV = 3;
    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;
    public const int VK_LWIN = 0x5B;
    public const int VK_RWIN = 0x5C;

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

    // Cached shell prefs & auto-hide state
    static long _shellPrefsReadTick;
    static bool _cachedCentered;
    static bool _cachedWidgets;
    static long _autoHideReadTick;
    static bool _cachedAutoHide;
    static IntPtr _cachedTrayOwner;
    static IntPtr _cachedTrayChild;

    public static void InvalidateShellPrefsCache()
    {
        _shellPrefsReadTick = 0;
        _autoHideReadTick = 0;
        _refreshRateTick = 0;
        _cachedTrayOwner = IntPtr.Zero;
        _cachedTrayChild = IntPtr.Zero;
    }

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

    public static bool IsTopMost(IntPtr handle) =>
        handle != IntPtr.Zero && (GetWindowLong(handle, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

    public static bool IsWindowBehind(IntPtr handle, IntPtr other)
    {
        if (handle == IntPtr.Zero || other == IntPtr.Zero) return false;
        IntPtr cur = GetWindow(handle, GW_HWNDPREV);
        for (int i = 0; i < 2048 && cur != IntPtr.Zero; i++)
        {
            if (cur == other) return true;
            cur = GetWindow(cur, GW_HWNDPREV);
        }
        return false;
    }

    public static bool IsFullscreenAppCoveringMonitor(TaskbarInfo tb)
    {
        SHQueryUserNotificationState(out int st);
        if (st != 2 && st != 3 && st != 4)
            return false;

        if (st == 4)
            return true;

        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == tb.Hwnd)
            return false;

        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId)
            return false;

        var sb = new StringBuilder(64);
        if (GetClassName(fg, sb, sb.Capacity) > 0)
        {
            string cls = sb.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "NotifyIconOverflowWindow" or "TaskListThumbnailWnd"
                or "Shell_InputSwitchTopLevelWindow" or "Windows.UI.Core.CoreWindow")
                return false;
        }

        if (!IsWindowVisible(fg) || IsIconic(fg) || !GetWindowRect(fg, out var r))
            return false;

        const int Tol = 2;
        var mon = tb.Screen.Bounds;
        return r.Left <= mon.Left + Tol && r.Top <= mon.Top + Tol
            && r.Right >= mon.Right - Tol && r.Bottom >= mon.Bottom - Tol;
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

    public static bool ApplySystemBackdrop(IntPtr handle, BackdropMode mode, bool light)
    {
        if (handle == IntPtr.Zero) return false;

        // Clear DWMWA_SYSTEMBACKDROP_TYPE so it doesn't fight SetWindowCompositionAttribute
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

        // 0xAABBGGRR
        byte alpha, r, g, b;
        if (mode == BackdropMode.Glass)
        {
            if (light) { alpha = 0x72; r = 248; g = 250; b = 255; }
            else       { alpha = 0x54; r = 14;  g = 16;  b = 22;  }
        }
        else if (mode == BackdropMode.Acrylic)
        {
            if (light) { alpha = 0xC2; r = 244; g = 245; b = 250; }
            else       { alpha = 0xA8; r = 18;  g = 18;  b = 22;  }
        }
        else
        {
            if (light) { alpha = 0xE8; r = 246; g = 246; b = 250; }
            else       { alpha = 0xE2; r = 30;  g = 30;  b = 34;  }
        }

        uint abgr = ((uint)alpha << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
        // ACCENT_ENABLE_ACRYLICBLURBEHIND = 4, AccentFlags = 2 (draw gradient on borderless)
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

    public static bool IsTaskbarAutoHideEnabled(IntPtr primaryTaskbarHwnd = default)
    {
        long now = Environment.TickCount64;
        if (_autoHideReadTick != 0 && now - _autoHideReadTick < 2000)
            return _cachedAutoHide;

        _autoHideReadTick = now;
        try
        {
            var abd = new APPBARDATA
            {
                cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
                hWnd = primaryTaskbarHwnd != IntPtr.Zero ? primaryTaskbarHwnd : FindWindow("Shell_TrayWnd", null)
            };
            int state = SHAppBarMessage(ABM_GETSTATE, ref abd).ToInt32();
            _cachedAutoHide = (state & ABS_AUTOHIDE) == ABS_AUTOHIDE;
            return _cachedAutoHide;
        }
        catch
        {
            _cachedAutoHide = false;
            return false;
        }
    }

    public static IntPtr FindCachedTrayChild(IntPtr taskbarHwnd)
    {
        if (taskbarHwnd == IntPtr.Zero) return IntPtr.Zero;
        if (_cachedTrayOwner == taskbarHwnd && _cachedTrayChild != IntPtr.Zero && IsWindow(_cachedTrayChild))
            return _cachedTrayChild;

        IntPtr tray = FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray == IntPtr.Zero)
            tray = FindWindowEx(taskbarHwnd, IntPtr.Zero, "ClockButton", null);

        _cachedTrayOwner = taskbarHwnd;
        _cachedTrayChild = tray;
        return tray;
    }

    public static IntPtr FindVisibleWindowByProcessKey(string normalizedKey)
    {
        if (string.IsNullOrEmpty(normalizedKey)) return IntPtr.Zero;

        IntPtr found = IntPtr.Zero;
        var pathBuf = new char[260];
        var pidCache = new Dictionary<uint, string>();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0) return true;

            if (!pidCache.TryGetValue(pid, out string? procName))
            {
                procName = TryGetProcessBaseName(pid, pathBuf);
                pidCache[pid] = procName;
            }

            if (procName.Length >= 2 && (procName.Contains(normalizedKey, StringComparison.Ordinal) || normalizedKey.Contains(procName, StringComparison.Ordinal)))
            {
                found = hWnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return found;
    }

    public static string TryGetProcessExecutablePath(uint pid)
    {
        if (pid == 0) return "";
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return "";
        try
        {
            var buf = new char[512];
            int len = buf.Length;
            if (!QueryFullProcessImageName(hProc, 0, buf, ref len) || len <= 0)
                return "";
            return new string(buf, 0, len);
        }
        catch
        {
            return "";
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    static string TryGetProcessBaseName(uint pid, char[] buf)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return "";
        try
        {
            int len = buf.Length;
            if (!QueryFullProcessImageName(hProc, 0, buf, ref len) || len <= 0)
                return "";

            ReadOnlySpan<char> span = buf.AsSpan(0, len);
            int slash = span.LastIndexOf('\\');
            if (slash >= 0) span = span[(slash + 1)..];
            if (span.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                span = span[..^4];

            return span.Length > 0 ? new string(span).ToLowerInvariant() : "";
        }
        catch
        {
            return "";
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    public static bool IsTaskbarCollapsed(Rectangle tbRect, Screen screen)
    {
        var visible = Rectangle.Intersect(tbRect, screen.Bounds);
        return visible.Height <= 8 || visible.Width <= 8;
    }

    public static bool IsTaskbarCentered()
    {
        EnsureShellPrefsFresh();
        return _cachedCentered;
    }

    public static bool IsWidgetsButtonEnabled()
    {
        EnsureShellPrefsFresh();
        return _cachedWidgets;
    }

    public static TaskbarInfo? FindTaskbarForMonitor(int monitorIndex, TaskbarInfo? cached = null)
    {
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
