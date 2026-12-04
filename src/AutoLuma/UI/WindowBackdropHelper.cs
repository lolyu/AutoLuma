using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace AutoLuma.UI;

/// <summary>
/// Provides native Windows 11 DWM styling (immersive dark titlebar, hardware rounded corners,
/// Mica/Acrylic system backdrops) and per-monitor-DPI accurate positioning for 4K / multi-DPI displays.
/// </summary>
internal static class WindowBackdropHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_MAINWINDOW = 2;      // Mica
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const int SM_CXSMICON = 49;

    public static bool IsWindows11OrGreater => Environment.OSVersion.Version.Build >= 22000;
    public static bool SupportsSystemBackdrop => Environment.OSVersion.Version.Build >= 22621;

    public static void ApplyFluentChrome(Window window, bool isDark, bool useAcrylic, Color? borderColor = null)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            int dark = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            if (IsWindows11OrGreater)
            {
                int corner = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

                if (borderColor.HasValue)
                {
                    // COLORREF is 0x00BBGGRR
                    var c = borderColor.Value;
                    uint colorRef = (uint)(c.R | (c.G << 8) | (c.B << 16));
                    DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(uint));
                }
            }

            if (SupportsSystemBackdrop)
            {
                int backdrop = useAcrylic ? DWMSBT_TRANSIENTWINDOW : DWMSBT_MAINWINDOW;
                DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            }
        }
        catch
        {
            // Gracefully degrade to solid surfaces on older Windows builds.
        }
    }

    /// <summary>
    /// Positions a flyout window cleanly above the taskbar corner on whichever monitor currently
    /// contains the mouse cursor (converting physical monitor work-area coordinates using that
    /// monitor's exact DPI so 4K / mixed-DPI setups never misplace or clip the flyout).
    /// </summary>
    public static void PositionFlyoutNearCursorMonitor(Window window, double marginDips = 12.0)
    {
        window.UpdateLayout();

        double widthDips = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        double heightDips = window.ActualHeight > 0 ? window.ActualHeight : 360.0;

        if (GetCursorPos(out POINT cursorPt))
        {
            IntPtr hMonitor = MonitorFromPoint(cursorPt, MONITOR_DEFAULTTONEAREST);
            if (hMonitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMonitor, ref mi))
                {
                    double scaleX = 1.0;
                    double scaleY = 1.0;

                    if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0 && dpiX > 0 && dpiY > 0)
                    {
                        scaleX = dpiX / 96.0;
                        scaleY = dpiY / 96.0;
                    }
                    else
                    {
                        var dpi = VisualTreeHelper.GetDpi(window);
                        scaleX = dpi.DpiScaleX;
                        scaleY = dpi.DpiScaleY;
                    }

                    // Set WPF DIP position relative to the window's effective DPI scale.
                    // In PerMonitorV2, WPF Left/Top map via the monitor's DPI scale once the window lands on it,
                    // OR we can move precisely in physical pixels using SetWindowPos so there is zero DPI jump!
                    int physWidth = (int)Math.Round(widthDips * scaleX);
                    int physHeight = (int)Math.Round(heightDips * scaleY);
                    int physMarginX = (int)Math.Round(marginDips * scaleX);
                    int physMarginY = (int)Math.Round(marginDips * scaleY);

                    int workLeft = mi.rcWork.Left;
                    int workTop = mi.rcWork.Top;
                    int workRight = mi.rcWork.Right;
                    int workBottom = mi.rcWork.Bottom;

                    // Clamp height to work area on compact displays.
                    int maxPhysHeight = Math.Max(240, (workBottom - workTop) - 2 * physMarginY);
                    if (physHeight > maxPhysHeight)
                    {
                        physHeight = maxPhysHeight;
                    }

                    // Anchor horizontally near cursor if cursor is inside the work area right side,
                    // otherwise default cleanly to bottom-right notification corner.
                    int targetX = workRight - physWidth - physMarginX;
                    int targetY = workBottom - physHeight - physMarginY;

                    // Handle top-docked taskbar gracefully.
                    if (mi.rcWork.Top > mi.rcMonitor.Top && cursorPt.Y < mi.rcWork.Top + (int)(80 * scaleY))
                    {
                        targetY = workTop + physMarginY;
                    }

                    targetX = Math.Clamp(targetX, workLeft + physMarginX, Math.Max(workLeft + physMarginX, workRight - physWidth - physMarginX));
                    targetY = Math.Clamp(targetY, workTop + physMarginY, Math.Max(workTop + physMarginY, workBottom - physHeight - physMarginY));

                    var hwnd = new WindowInteropHelper(window).Handle;
                    if (hwnd != IntPtr.Zero)
                    {
                        SetWindowPos(hwnd, IntPtr.Zero, targetX, targetY, physWidth, physHeight, SWP_NOZORDER | SWP_NOACTIVATE);
                        return;
                    }

                    window.Left = targetX / scaleX;
                    window.Top = targetY / scaleY;
                    return;
                }
            }
        }

        // Fallback to primary work area.
        Rect work = SystemParameters.WorkArea;
        window.Left = Math.Max(work.Left + marginDips, work.Right - widthDips - marginDips);
        window.Top = Math.Max(work.Top + marginDips, work.Bottom - heightDips - marginDips);
    }

    public static int GetTrayIconPixelSize()
    {
        try
        {
            int sm = GetSystemMetrics(SM_CXSMICON);
            if (sm >= 16)
            {
                // Render at 2x small-icon size (clamped 32..64) so high-DPI 4K taskbars look razor-sharp.
                return Math.Clamp(sm * 2, 32, 64);
            }
        }
        catch
        {
        }

        return 32;
    }

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
