using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace PullPing.App;

/// <summary>The pop-ups on screen. What shows, and for how long, is decided in <see cref="NotificationPanels"/>; this opens, fills and closes the windows.</summary>
internal sealed class Notices : NotificationPanels
{
    private readonly Func<ScreenPlace> screen;
    private readonly Func<bool> busy;
    /// <summary>The one on screen, and the one a preview set aside.</summary>
    private readonly Dictionary<PanelModel, (NoticeWindow Window, NoticeView View)> windows = [];
    /// <summary>Runs while one waits for the end of a full screen.</summary>
    private readonly DispatcherTimer waiting = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private DateTimeOffset nextWords = DateTimeOffset.MinValue;

    /// <param name="screen">Where it stands; tests give their own.</param>
    /// <param name="busy">A full screen program or a presentation runs.</param>
    internal Notices(Func<ScreenPlace>? screen = null, Func<bool>? busy = null)
    {
        (this.screen, this.busy) = (screen ?? Screens.OfPointer, busy ?? IsFullScreen);
        waiting.Tick += (_, _) => LookAgain();
    }

    /// <summary>Of what is on screen now, or waits to be.</summary>
    internal NoticeWindow? Window => Current is { } model && windows.TryGetValue(model, out var one) ? one.Window : null;

    protected override void Open(PanelModel model)
    {
        var view = new NoticeView(Content(model), model.Style, model.Pinned, model.RowsAlwaysOpen,
            // The ✕ of the last row closed the group already; what came after it is not this button's.
            closeAll: () => { if (ReferenceEquals(Current, model)) CloseCurrent(); }, pin: () => Pin(model), copy: text => Store?.Windows.Copy(text));
        var window = new NoticeWindow(view, screen);
        window.Hovered += inside =>
        {
            if (inside) Update(model);  // the menus and "4 min" as they are now, before a click
            Hover(model, inside);
        };
        windows[model] = (window, view);
        Reveal(news: true);
    }

    protected override void Update(PanelModel model)
    {
        if (windows.TryGetValue(model, out var one)) one.View.Set(Content(model), model.Pinned);
    }

    protected override void Shut(PanelModel model)
    {
        if (windows.Remove(model, out var one)) one.Window.Leave();
    }

    protected override void Park(PanelModel model)
    {
        if (windows.TryGetValue(model, out var one)) one.Window.Hide();
    }

    protected override void Return(PanelModel model)
    {
        Update(model);
        Reveal(news: true);
        // The pointer may have left while it was away, and nobody was told.
        if (Window is { Hovering: false }) Hover(model, false);
    }

    /// <summary>Comes with every piece of news, so it also shows a pop-up that waited behind a full screen.</summary>
    protected override void Announce(string text)
    {
        Reveal(news: true);
        _ = Say(text);
    }

    /// <summary>
    /// Shows the current one, unless a full screen program or a presentation runs. After that, one that stays until it is answered comes; a banner does not
    /// come late: its time runs out unseen, and the item is in the lists.
    /// </summary>
    private void Reveal(bool news)
    {
        if (Window is not { IsVisible: false } window) return;
        if (!IsPreviewShowing && busy()) { waiting.Start(); return; }
        if (!news && !StaysUp(Current!)) return;
        waiting.Stop();
        window.Appear();
    }

    internal void LookAgain()
    {
        Reveal(news: false);
        if (Window is null) waiting.Stop();
        else if (Window.IsVisible) _ = Say(NotificationText.Announcement(Current!));
    }

    private async Task Say(string text)
    {
        var now = DateTimeOffset.UtcNow;
        var at = now > nextWords ? now : nextWords;
        nextWords = at.AddSeconds(0.5);
        if (at > now) await Wait((at - now).TotalSeconds);
        if (Current is { } model && windows.TryGetValue(model, out var one) && one.Window.IsVisible) one.View.Say(text);
    }

    private static bool IsFullScreen()
    {
        const int busy = 2, fullScreen = 3, presentation = 4, app = 7;
        return SHQueryUserNotificationState(out var state) >= 0 && state is busy or fullScreen or presentation or app;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
