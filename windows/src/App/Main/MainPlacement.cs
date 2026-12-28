using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using PadinaDesign;

namespace PullPing.App;

internal sealed class MainPlacement
{
    private const string Key = "mainWindowFrame";
    private const uint Nearest = 2;
    private const uint NoActivateOrReorder = 0x14;
    private readonly Window window;
    private readonly Prefs? prefs;
    private readonly PDLater saveLater;
    private Frame? lastNormal;
    private Frame? saved;
    private bool shown;

    private sealed record Frame(int Left, int Top, double Width, double Height);

    internal MainPlacement(Window window, Prefs? prefs)
    {
        (this.window, this.prefs) = (window, prefs);
        saveLater = new(TimeSpan.FromMilliseconds(300), Save);
        if (prefs?.Get(Key) is JsonObject frame &&
            Json.AsDouble(frame["left"]) is >= int.MinValue and <= int.MaxValue and var left &&
            Json.AsDouble(frame["top"]) is >= int.MinValue and <= int.MaxValue and var top &&
            Json.AsDouble(frame["width"]) is >= MainWindow.LeastWidth and <= int.MaxValue and var width &&
            Json.AsDouble(frame["height"]) is >= MainWindow.LeastHeight and <= int.MaxValue and var height)
            lastNormal = saved = new((int)left, (int)top, width, height);
        window.SizeChanged += (_, _) => Remember();
        window.LocationChanged += (_, _) => Remember();
    }

    internal void EnsureVisible()
    {
        if (!shown)
        {
            shown = true;
            if (lastNormal is { } saved) Place(saved);
        }
        var handle = new WindowInteropHelper(window).Handle;
        if (window.WindowState != WindowState.Normal || !GetWindowRect(handle, out var rect)) return;
        var info = WorkArea(MonitorFromRect(ref rect, Nearest));
        if (info is { } work && (rect.Left < work.Left || rect.Top < work.Top || rect.Right > work.Right || rect.Bottom > work.Bottom))
            Place(new(rect.Left, rect.Top, window.ActualWidth, window.ActualHeight));
        Remember();
    }

    private void Remember()
    {
        if (!shown || !window.IsVisible || window.WindowState != WindowState.Normal ||
            window.ActualWidth < MainWindow.LeastWidth || window.ActualHeight < MainWindow.LeastHeight) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (!GetWindowRect(handle, out var rect)) return;
        var next = new Frame(rect.Left, rect.Top, window.ActualWidth, window.ActualHeight);
        if (next == lastNormal) return;
        lastNormal = next;
        if (prefs is not null) saveLater.Start();
    }

    internal void Save()
    {
        Remember();
        saveLater.Stop();
        if (prefs is null || lastNormal is not { } frame || frame == saved) return;
        prefs.Set(Key, Json.Object(("left", frame.Left), ("top", frame.Top), ("width", frame.Width), ("height", frame.Height)));
        saved = frame;
    }

    private void Place(Frame frame)
    {
        // Use physical coordinates to find the old monitor and the target monitor's scale for the WPF size.
        var point = new PointPixels(frame.Left, frame.Top);
        var monitor = MonitorFromPoint(point, Nearest);
        if (WorkArea(monitor) is not { } work) return;
        var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1;
        var width = (int)Math.Min(work.Right - work.Left, Math.Round(frame.Width * scale));
        var height = (int)Math.Min(work.Bottom - work.Top, Math.Round(frame.Height * scale));
        var x = Math.Clamp(frame.Left, work.Left, work.Right - width);
        var y = Math.Clamp(frame.Top, work.Top, work.Bottom - height);
        SetWindowPos(new WindowInteropHelper(window).Handle, 0, x, y, width, height, NoActivateOrReorder);
    }

    private static PixelRect? WorkArea(nint monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(monitor, ref info) ? info.Work : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PointPixels(int x, int y)
    {
        public readonly int X = x, Y = y;
    }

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
    private static extern bool GetWindowRect(nint window, out PixelRect rect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromRect(ref PixelRect rect, uint flags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(PointPixels point, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int kind, out uint x, out uint y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
