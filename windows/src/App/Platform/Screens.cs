using System.Runtime.InteropServices;
using System.Windows;

namespace PullPing.App;

/// <param name="Work">The screen without the taskbar, in WPF units of that screen.</param>
/// <param name="Scale">1.5 at 150%: pixels are units times this.</param>
internal readonly record struct ScreenPlace(Rect Work, double Scale);

internal static class Screens
{
    /// <summary>Where the user looks: for notifications.</summary>
    internal static ScreenPlace OfPointer() => Place(PointerMonitor());

    /// <summary>
    /// For the panel. Windows shows tray icons on one taskbar only, so it is that one's screen, also when the icon was opened
    /// from the keyboard and the pointer is elsewhere.
    /// </summary>
    internal static ScreenPlace OfTray() => Place(TrayMonitor());

    /// <summary>The size in pixels Windows draws tray icons at.</summary>
    internal static int TrayIconSize()
    {
        const int smallIcon = 49;  // SM_CXSMICON
        return Math.Max(16, GetSystemMetricsForDpi(smallIcon, Dpi(TrayMonitor())));
    }

    private static nint PointerMonitor()
    {
        const uint nearest = 2;
        GetCursorPos(out var at);  // fails on a locked screen: then the corner of the first screen
        return MonitorFromPoint(at, nearest);
    }

    private static nint TrayMonitor()
    {
        const uint nearest = 2;
        var taskbar = FindWindow("Shell_TrayWnd", null);
        return taskbar == 0 ? PointerMonitor() : MonitorFromWindow(taskbar, nearest);
    }

    private static uint Dpi(nint monitor) => GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi : 96;

    private static ScreenPlace Place(nint monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        // Gone between the two calls: the first screen, which WPF knows.
        if (!GetMonitorInfo(monitor, ref info)) return new(SystemParameters.WorkArea, 1);
        var scale = Dpi(monitor) / 96.0;
        var w = info.Work;
        return new(new Rect(w.Left / scale, w.Top / scale, (w.Right - w.Left) / scale, (w.Bottom - w.Top) / scale), scale);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public PixelRect Screen, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PixelPoint at);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(PixelPoint at, uint otherwise);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint otherwise);

    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string kind, string? title);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int what, uint dpi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int kind, out uint x, out uint y);
}
