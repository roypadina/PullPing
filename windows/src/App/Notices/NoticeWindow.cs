using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PadinaDesign;

namespace PullPing.App;

/// <summary>
/// The window of one pop-up. It never takes the focus and is not in Alt+Tab; typing in another program goes on, also while one of its menus is open.
/// Its size is fixed and it is clear around the card, and there every click goes to what is behind it.
/// </summary>
internal sealed class NoticeWindow : Window
{
    private const int MouseActivate = 0x21, HitTest = 0x84, DisplayChange = 0x7E, SettingChange = 0x1A, WorkArea = 0x2F;
    private const int ExtendedStyle = -20, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;

    private readonly NoticeView view;
    private readonly Func<ScreenPlace> screen;
    /// <summary>Leaving for a moment, on the way to a menu or over a corner, is not leaving.</summary>
    private readonly DispatcherTimer leaving = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(300) };
    /// <summary>Only while the pointer is beside the card or a menu is open.</summary>
    private readonly DispatcherTimer watch = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
    private nint handle;
    private bool beside, gone;

    internal NoticeWindow(NoticeView view, Func<ScreenPlace> screen)
    {
        (this.view, this.screen) = (view, screen);
        (Title, Content) = (PDLook.AppName, view);
        (WindowStyle, ResizeMode, AllowsTransparency, Background) = (WindowStyle.None, ResizeMode.NoResize, true, Brushes.Transparent);
        (ShowActivated, ShowInTaskbar, Topmost, Focusable) = (false, false, true, false);
        (UseLayoutRounding, FontFamily, FontSize) = (true, PDFont.TextFamily, PDFont.Body.Size);
        Opacity = 0;
        SourceInitialized += (_, _) =>
        {
            handle = new WindowInteropHelper(this).Handle;
            SetStyle(NoActivate | ToolWindow, true);
            HwndSource.FromHwnd(handle)?.AddHook(OnMessage);
        };
        view.MouseEnter += (_, _) => LookAtPointer();
        view.MouseLeave += (_, _) => LookAtPointer();
        view.MenuChanged += () =>
        {
            if (view.MenuIsOpen) { Pressed(); watch.Start(); }  // the click that opened it does not count
            LookAtPointer();
        };
        leaving.Tick += (_, _) =>
        {
            leaving.Stop();
            if (view.IsMouseOver || view.MenuIsOpen) return;
            Tell(false);
        };
        watch.Tick += (_, _) => Watch();
    }

    /// <summary>The pointer is on the card or one of its menus, or was 0.3 s ago.</summary>
    internal bool Hovering { get; private set; }
    internal event Action<bool>? Hovered;

    internal void Appear()
    {
        if (gone) return;
        new WindowInteropHelper(this).EnsureHandle();
        // Before it shows, so that it is drawn at the scale of its screen; and after, because Windows moves a window whose scale changes.
        Place();
        Show();
        Place();
        Fade(1, 0.25);
    }

    /// <summary>For good. From now on every click goes through.</summary>
    internal void Leave()
    {
        if (gone) return;
        gone = true;
        leaving.Stop();
        watch.Stop();
        view.CloseMenus();
        view.IsHitTestVisible = false;
        if (!IsVisible) { Close(); return; }
        SetStyle(Transparent, true);
        Fade(0, 0.15, Close);
    }

    private void Fade(double to, double seconds, Action? then = null)
    {
        if (!PDLook.Motion)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = to;
            then?.Invoke();
            return;
        }
        var fade = new DoubleAnimation(to, TimeSpan.FromSeconds(seconds));
        if (then is not null) fade.Completed += (_, _) => then();
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>In pixels: WPF's own `Left` and `Top` mean something else on a screen with another scale.</summary>
    private void Place()
    {
        const int topmost = -1;
        const uint noActivate = 0x10;
        var (work, scale) = screen();
        // The group's height for every style: the window is clear where nothing is drawn, and Windows' larger letters can need more than a Mac card has.
        var at = NotificationPanels.Frame(AlertStyle.Digest, (work.X, work.Y, work.Width, work.Height));
        int Pixels(double units) => (int)Math.Round(units * scale);
        view.SetRoom(at.Height);
        // Twice: the first one brings it to that screen, where Windows changes its size to the other scale.
        for (var i = 0; i < 2; i++) SetWindowPos(handle, topmost, Pixels(at.X), Pixels(at.Y), Pixels(at.Width), Pixels(at.Height), noActivate);
    }

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int dontActivate = 3, through = -1;
        switch (message)
        {
            case MouseActivate:
                handled = true;
                return dontActivate;  // the click still goes to the button
            case HitTest when !view.Has(new((short)(lParam & 0xFFFF), (short)(lParam >> 16 & 0xFFFF))):
                // The answer alone reaches only windows of this program. The style reaches all, but then no message comes here any more: hence the watch.
                beside = true;
                SetStyle(Transparent, true);
                if (!gone) watch.Start();
                handled = true;
                return through;
            case DisplayChange:
            case SettingChange when wParam == WorkArea:
                Dispatcher.BeginInvoke(() => { if (IsVisible && !gone) Place(); });
                break;
        }
        return 0;
    }

    private void Watch()
    {
        GetCursorPos(out var at);
        if (beside && (!GetWindowRect(handle, out var mine) || !mine.Has(at) || view.Has(new(at.X, at.Y))))
        {
            beside = false;
            SetStyle(Transparent, false);
        }
        // A program that is not in front hears nothing of a click elsewhere, so its menu would stay open.
        if (view.MenuIsOpen && Pressed() && !IsOurs(WindowFromPoint(at))) view.CloseMenus();
        LookAtPointer();
        if (!beside && !view.MenuIsOpen) watch.Stop();
    }

    private void LookAtPointer()
    {
        if (gone) return;
        if (view.IsMouseOver || view.MenuIsOpen)
        {
            leaving.Stop();
            Tell(true);
        }
        else if (Hovering && !leaving.IsEnabled) leaving.Start();
    }

    private void Tell(bool inside)
    {
        if (Hovering == inside) return;
        Hovering = inside;
        view.SetOpen(inside);
        Hovered?.Invoke(inside);
    }

    /// <summary>A mouse button is down, or was since the last question.</summary>
    private static bool Pressed()
    {
        var any = false;
        foreach (var button in new[] { 1, 2, 4 }) any |= GetAsyncKeyState(button) != 0;
        return any;
    }

    private static bool IsOurs(nint window)
    {
        _ = GetWindowThreadProcessId(window, out var process);
        return process == Environment.ProcessId;
    }

    private void SetStyle(int bits, bool on)
    {
        var now = GetWindowLongW(handle, ExtendedStyle);
        _ = SetWindowLongW(handle, ExtendedStyle, on ? now | bits : now & ~bits);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect
    {
        public int Left, Top, Right, Bottom;
        public readonly bool Has(PixelPoint at) => at.X >= Left && at.X < Right && at.Y >= Top && at.Y < Bottom;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLongW(nint window, int index, int value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out PixelRect place);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PixelPoint at);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(PixelPoint at);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out int process);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
