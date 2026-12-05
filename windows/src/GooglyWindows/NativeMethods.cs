using System.Runtime.InteropServices;

namespace GooglyWindows;

/// <summary>Win32 bits the tray app needs: notify icon, hotkeys, cursor position, foreground.</summary>
internal static class NativeMethods
{
    public const int WM_APP_TRAY = 0x8000 + 1; // WM_APP + 1
    public const int WM_HOTKEY = 0x0312;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_RBUTTONUP = 0x0205;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_NOREPEAT = 0x4000;
    public const int VK_SPACE = 0x20;
    public const int VK_D = 0x44;
    public const int VK_F = 0x46;
    public const int VK_H = 0x48;
    public const int VK_P = 0x50;
    public const int VK_S = 0x53;
    public const int VK_T = 0x54;

    public const int NIM_ADD = 0;
    public const int NIM_DELETE = 2;
    public const uint NIF_MESSAGE = 0x01;
    public const uint NIF_ICON = 0x02;
    public const uint NIF_TIP = 0x04;

    public const uint WdaExcludeFromCapture = 0x00000011;

    public const int SM_CXSCREEN = 0;
    public const int SM_CYSCREEN = 1;
    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    public const int SW_SHOW = 5;
    public const int SW_RESTORE = 9;
    public const uint GA_ROOT = 2;
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public static readonly IntPtr HwndTopMost = new(-1);
    public static readonly IntPtr HwndNoTopMost = new(-2);

    public const uint INPUT_MOUSE = 0;
    public const uint INPUT_KEYBOARD = 1;

    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const uint MOUSEEVENTF_HWHEEL = 0x1000;
    public const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint KEYEVENTF_UNICODE = 0x0004;

    private const int SourceCopyAndCaptureBlt = 0x00CC0020 | 0x40000000;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationInfoClass = 20;

    public readonly record struct VisibleWindowInfo(IntPtr Hwnd, int ProcessId, string ProcessName, string Title, string ClassName, bool Minimized);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public int mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, int rop);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    /// <summary>Marks a floating overlay/panel window as non-activating tool UI so it stays out of Alt+Tab and never steals focus.</summary>
    public static void ApplyNonActivatingToolStyle(IntPtr hwnd)
    {
        const int gwlExStyle = -20;
        const int wsExToolWindow = 0x00000080;
        const int wsExNoActivate = 0x08000000;
        _ = SetWindowLong(hwnd, gwlExStyle, GetWindowLong(hwnd, gwlExStyle) | wsExToolWindow | wsExNoActivate);
    }

    /// <summary>True for shell, desktop, or taskbar windows (not user desktop app windows or Bluey).</summary>
    public static bool IsShellOrDesktopWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || hwnd == GetShellWindow()) return false;
        var cls = ReadWindowClass(hwnd);
        return cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for shell, desktop, taskbar, or Bluey's own windows that shouldn't receive arbitrary keyboard shortcuts.</summary>
    public static bool IsSystemShellOrSelfWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || hwnd == GetShellWindow()) return true;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid <= 0 || pid == Environment.ProcessId) return true;
        return IsShellOrDesktopWindow(hwnd);
    }

    public static string ReadWindowTitle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        var sb = new System.Text.StringBuilder(256);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    public static string ReadWindowClass(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        var sb = new System.Text.StringBuilder(128);
        _ = GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    /// <summary>Enumerates visible desktop app windows in front-to-back Z-order, excluding cloaked UWP background windows, tool windows, shell chrome, and Bluey.</summary>
    public static IReadOnlyList<VisibleWindowInfo> EnumerateVisibleAppWindows(bool includeMinimized = false)
    {
        var list = new List<VisibleWindowInfo>();
        var shell = GetShellWindow();
        var myPid = Environment.ProcessId;
        var procNames = new Dictionary<int, string>();

        _ = EnumWindows((hwnd, lParam) =>
        {
            if (hwnd == IntPtr.Zero || hwnd == shell || !IsWindowVisible(hwnd))
                return true;

            var minimized = IsIconic(hwnd);
            if (minimized && !includeMinimized)
                return true;

            if ((GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0)
                return true;

            const int dwmaCloaked = 14;
            if (DwmGetWindowAttribute(hwnd, dwmaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (!minimized && (!GetWindowRect(hwnd, out var rect) || (rect.Right - rect.Left) < 80 || (rect.Bottom - rect.Top) < 60))
                return true;

            var title = ReadWindowTitle(hwnd);
            if (string.IsNullOrEmpty(title))
                return true;

            var cls = ReadWindowClass(hwnd);
            if (cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase))
                return true;

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid <= 0 || pid == myPid)
                return true;

            if (!procNames.TryGetValue(pid, out var pname))
            {
                pname = "";
                try
                {
                    using var proc = System.Diagnostics.Process.GetProcessById(pid);
                    pname = proc.ProcessName;
                }
                catch { /* transient process */ }
                procNames[pid] = pname;
            }

            list.Add(new VisibleWindowInfo(hwnd, pid, pname, title, cls, minimized));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    /// <summary>Reliably brings another app's window forward even when Bluey or another app holds the foreground lock.</summary>
    public static bool BringWindowForward(IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero) return false;
        if (IsIconic(targetHwnd))
            ShowWindow(targetHwnd, SW_RESTORE);
        else if (!IsWindowVisible(targetHwnd))
            ShowWindow(targetHwnd, SW_SHOW);

        _ = AllowSetForegroundWindow(-1);
        var fg = GetForegroundWindow();
        var fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        var targetThread = GetWindowThreadProcessId(targetHwnd, out _);
        var myThread = GetCurrentThreadId();
        var attachedFg = fgThread != 0 && fgThread != myThread && AttachThreadInput(myThread, fgThread, true);
        var attachedTarget = targetThread != 0 && targetThread != myThread && targetThread != fgThread && AttachThreadInput(myThread, targetThread, true);
        try
        {
            _ = BringWindowToTop(targetHwnd);
            _ = SetForegroundWindow(targetHwnd);
            if (GetForegroundWindow() != targetHwnd)
                SwitchToThisWindow(targetHwnd, fAltTab: true);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(myThread, targetThread, false);
            if (attachedFg) AttachThreadInput(myThread, fgThread, false);
        }

        if (GetForegroundWindow() != targetHwnd)
        {
            // Synthesize a harmless Alt key-up to release Windows foreground lock + briefly nudge TopMost off/on.
            var altUp = new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = 0x12, dwFlags = KEYEVENTF_KEYUP } },
            };
            _ = SendInput(1, [altUp], Marshal.SizeOf<INPUT>());
            _ = SetWindowPos(targetHwnd, HwndTopMost, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            _ = SetWindowPos(targetHwnd, HwndNoTopMost, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            _ = BringWindowToTop(targetHwnd);
            _ = SetForegroundWindow(targetHwnd);
        }

        return GetForegroundWindow() == targetHwnd;
    }

    /// <summary>Excludes a Bluey window from desktop captures cleanly on Win10 2004+ without flashing a border.</summary>
    public static bool TryExcludeFromCapture(IntPtr hwnd)
    {
        try
        {
            return hwnd != IntPtr.Zero && SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Returns true if process <paramref name="pid"/> runs elevated (Administrator UAC token).</summary>
    public static bool? IsProcessElevated(int pid)
    {
        var proc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (proc == IntPtr.Zero)
        {
            // ERROR_ACCESS_DENIED (5) to a privileged/protected process indicates higher integrity level than current process.
            return Marshal.GetLastWin32Error() == 5 ? true : null;
        }
        try
        {
            if (!OpenProcessToken(proc, TokenQuery, out var token)) return null;
            try
            {
                return GetTokenInformation(token, TokenElevationInfoClass, out var elevated, sizeof(int), out _)
                    ? elevated != 0
                    : null;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(proc);
        }
    }

    /// <summary>Captures the primary display into a top-down 32-bpp BGRA buffer (physical pixels).</summary>
    public static byte[]? CapturePrimaryScreenBgra(out int width, out int height)
    {
        width = GetSystemMetrics(SM_CXSCREEN);
        height = GetSystemMetrics(SM_CYSCREEN);
        if (width <= 0 || height <= 0) return null;

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;
        try
        {
            var memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;
            try
            {
                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = -height, // top-down
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0, // BI_RGB
                    },
                };
                var dib = CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero || bits == IntPtr.Zero) return null;
                try
                {
                    var old = SelectObject(memDc, dib);
                    try
                    {
                        if (!BitBlt(memDc, 0, 0, width, height, screenDc, 0, 0, SourceCopyAndCaptureBlt))
                            return null;
                    }
                    finally
                    {
                        SelectObject(memDc, old);
                    }

                    var buffer = new byte[width * height * 4];
                    Marshal.Copy(bits, buffer, 0, buffer.Length);
                    // Force opaque alpha so WPF BitmapSource & WinRT SoftwareBitmap treat desktop pixels cleanly.
                    for (var i = 3; i < buffer.Length; i += 4)
                        buffer[i] = 255;
                    return buffer;
                }
                finally
                {
                    DeleteObject(dib);
                }
            }
            finally
            {
                DeleteDC(memDc);
            }
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
