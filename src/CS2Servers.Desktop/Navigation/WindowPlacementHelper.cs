using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CS2Servers.Desktop.Navigation;

internal static class WindowPlacementHelper
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int MdtEffectiveDpi = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref NativeRect lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    public static (IReadOnlyList<Rect> AllWorkAreas, Rect ActiveWorkArea) GetMonitorWorkAreas()
    {
        var fallback = SafeSystemWorkArea();
        try
        {
            var monitors = new List<Rect>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref NativeRect _, IntPtr _) =>
            {
                if (TryGetWorkAreaDip(hMon, out var rect))
                    monitors.Add(rect);
                return true;
            }, IntPtr.Zero);

            if (monitors.Count == 0)
                return ([fallback], fallback);

            Rect active = monitors[0];
            if (GetCursorPos(out var cursor))
            {
                IntPtr activeMon = MonitorFromPoint(cursor, MonitorDefaultToNearest);
                if (activeMon != IntPtr.Zero && TryGetWorkAreaDip(activeMon, out var activeRect))
                    active = activeRect;
            }

            return (monitors, active);
        }
        catch
        {
            return ([fallback], fallback);
        }
    }

    public static Rect GetCurrentMonitorWorkArea(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                IntPtr hMon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                if (hMon != IntPtr.Zero && TryGetWorkAreaDip(hMon, out var rect))
                    return rect;
            }
        }
        catch { }

        return GetMonitorWorkAreas().ActiveWorkArea;
    }

    private static bool TryGetWorkAreaDip(IntPtr hMonitor, out Rect rect)
    {
        rect = default;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(hMonitor, ref info))
            return false;

        double scaleX = 1.0;
        double scaleY = 1.0;
        try
        {
            if (GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out uint dpiX, out uint dpiY) == 0 && dpiX >= 48 && dpiY >= 48)
            {
                scaleX = dpiX / 96.0;
                scaleY = dpiY / 96.0;
            }
        }
        catch { }

        double left = info.Work.Left / scaleX;
        double top = info.Work.Top / scaleY;
        double width = (info.Work.Right - info.Work.Left) / scaleX;
        double height = (info.Work.Bottom - info.Work.Top) / scaleY;
        if (width <= 0 || height <= 0 || double.IsNaN(width) || double.IsNaN(height))
            return false;

        rect = new Rect(left, top, width, height);
        return true;
    }

    private static Rect SafeSystemWorkArea()
    {
        try
        {
            var wa = SystemParameters.WorkArea;
            if (wa.Width > 0 && wa.Height > 0 && double.IsFinite(wa.Width) && double.IsFinite(wa.Height))
                return wa;
        }
        catch { }

        return new Rect(0, 0, UiPreferences.DefaultWidth, UiPreferences.DefaultHeight);
    }
}
