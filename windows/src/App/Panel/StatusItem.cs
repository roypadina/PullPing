using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using PadinaDesign;

namespace PullPing.App;

/// <summary>The panel and the tray commands. The tray icon calls TogglePanel and uses MakeMenu on a context click.</summary>
internal sealed class StatusItem(Store store)
{
    private PDPanelWindow? panel;
    internal event Action? PanelClosed;

    internal void TrayClick(Action openMenu)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) TogglePanel();
        else openMenu();
    }

    internal IReadOnlyList<PDMenuEntry?> MakeMenu()
    {
        ClosePanel();
        return PanelMenu.Entries(PanelMenu.Tray(store));
    }

    internal void TogglePanel()
    {
        if (panel is not null)
        {
            ClosePanel();
            return;
        }

        var screen = Screens.OfTray();
        var work = screen.Work;
        const double margin = 12;
        var width = Math.Min(StatusPanelView.PanelWidth, work.Width - 2 * margin);
        var height = Math.Min(StatusPanelView.PanelHeight, work.Height - 40);
        var left = work.Right - width - margin;
        var top = work.Bottom - height - margin;
        var window = new PDPanelWindow(width, height) { Left = left, Top = top };
        window.Content = new StatusPanelView(store, ClosePanel);
        window.SourceInitialized += (_, _) =>
        {
            // WPF starts the HWND on the application's DPI. Set its position in the target monitor's pixels.
            var handle = new WindowInteropHelper(window).Handle;
            int Pixel(double units) => (int)Math.Round(units * screen.Scale);
            const uint noZOrderOrActivation = 0x0004 | 0x0010;
            SetWindowPos(handle, 0, Pixel(left), Pixel(top), Pixel(width), Pixel(height), noZOrderOrActivation);
        };
        window.Closed += (_, _) =>
        {
            panel = null;
            window.Content = null;
            PanelClosed?.Invoke();
        };
        panel = window;
        window.Show();
        if (!window.Activate()) SetForegroundWindow(new WindowInteropHelper(window).Handle);
    }

    internal void ClosePanel() => panel?.Close();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
}
