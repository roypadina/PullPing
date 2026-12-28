using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using PadinaDesign;
using PullPing.App;
using PullPing.App.Parts;

namespace PullPing.Tests;

/// <summary>The pop-up's real window, with made-up screens. What shows and when is tested in AppModel, without a window.</summary>
public sealed class NoticeTests
{
    private const int NoActivate = 0x08000000, ToolWindow = 0x80, Topmost = 0x8, Layered = 0x80000, Transparent = 0x20;
    /// <summary>Not higher than the smallest real one: Windows makes no window higher than all screens together.</summary>
    private static readonly ScreenPlace First = new(new Rect(0, 0, 1024, 720), 1);

    [Fact]
    public Task ItNeverTakesTheFocus() => OnWindows(async () =>
    {
        var notices = new Notices(() => First, () => false);
        notices.Show(Popup("PR_1"));
        var window = notices.Window!;
        await Settle();
        Assert.True(window.IsVisible);
        Assert.False(window.IsActive);
        Assert.False(window.ShowInTaskbar);
        var handle = Handle(window);
        const int wanted = NoActivate | ToolWindow | Topmost | Layered;
        Assert.Equal(wanted, Style(handle) & wanted);
        Assert.NotEqual(handle, GetForegroundWindow());
        Assert.Equal(3, SendMessageW(handle, 0x21, 0, 0));  // a click does not activate it, and is not eaten
        Assert.DoesNotContain(LiveFocus.Descendants(window).OfType<Button>(), x => x.Focusable);
        notices.DismissAll();
        await Settle();
        Assert.False(window.IsVisible);
        Assert.Null(notices.Window);
    });

    [Fact]
    public Task AClickBesideTheCardGoesThrough() => OnWindows(async () =>
    {
        var notices = new Notices(() => First, () => false);
        notices.Show(Popup("PR_1"));
        var window = notices.Window!;
        await Settle();
        var handle = Handle(window);
        var card = LiveFocus.Descendants(window).OfType<NoticeFrame>().Single();
        long Ask(Point at)
        {
            var pixel = card.PointToScreen(at);
            return SendMessageW(handle, 0x84, 0, (nint)(((int)pixel.Y & 0xFFFF) << 16 | (int)pixel.X & 0xFFFF));
        }
        Assert.Equal(1, Ask(new(card.ActualWidth / 2, card.ActualHeight / 2)));
        Assert.Equal(0, Style(handle) & Transparent);
        Assert.Equal(-1, Ask(new(card.ActualWidth / 2, card.ActualHeight - 14)));  // the shadow
        Assert.Equal(Transparent, Style(handle) & Transparent);
        await Task.Delay(300);  // the pointer is elsewhere: it takes clicks again
        Assert.Equal(0, Style(handle) & Transparent);
        Assert.Equal(-1, Ask(new(26, 26)));  // the round corner
        Assert.Equal(-1, Ask(new(card.ActualWidth / 2, -40)));  // the clear part above
        notices.DismissAll();
    });

    /// <summary>A second screen left of and above the first one, at 125%: the numbers are pixels.</summary>
    [Fact]
    public Task ItStandsInTheCornerOfAnotherScreen() => OnWindows(async () =>
    {
        var notices = new Notices(() => new(new Rect(-1536, -300, 1536, 584), 1.25), () => false);
        notices.Show(Popup("PR_1"));
        await Settle();
        Assert.True(GetWindowRect(Handle(notices.Window!), out var at));
        // Right and lower edge of the work area less 12, plus 24 for the shadow; as high as the work area less 12 above.
        Assert.Equal((-570, -360, 15, 370), (at.Left, at.Top, at.Right, at.Bottom));
        notices.DismissAll();
    });

    [Fact]
    public Task TheCardStandsOnTheLowerEdge() => OnWindows(async () =>
    {
        var notices = new Notices(() => First, () => false);
        notices.Show(Popup("PR_1"));
        await Settle();
        Assert.Equal(720 - 12, Surface(notices.Window!).Bottom, 1.0);
        Assert.Equal(1024 - 12, Surface(notices.Window!).Right, 1.0);
        var lone = notices.Window!;
        notices.Show(Popup("PR_2"));
        await Settle();
        Assert.NotSame(lone, notices.Window);
        Assert.False(lone.IsVisible);
        Assert.Equal(720 - 12, Surface(notices.Window!).Bottom, 1.0);
        var group = notices.Window;
        notices.Show(Popup("PR_3"));
        notices.Dismiss("PR_1");
        await Settle();
        Assert.Same(group, notices.Window);
        Assert.Equal(720 - 12, Surface(group!).Bottom, 1.0);
        Assert.Equal(["PR_3", "PR_2"], notices.Current!.Rows.Select(x => x.Pr.Id));
        notices.DismissAll();
    });

    /// <summary>Its top row stays under the pointer, and open it ends in the corner like every other card.</summary>
    [Fact]
    public Task ACapsuleOpensDownwards() => OnWindows(async () =>
    {
        await Task.Yield();
        var view = new NoticeView(NotificationText.Content(Fixtures.Sample(PopupCase.Review, TestSupport.T0), PanelCommands.None, TestSupport.T0), AlertStyle.Capsule, false, false, () => { }, () => { });
        view.SetRoom(700);
        Rect Card()
        {
            view.Measure(new Size(468, 700));
            view.Arrange(new Rect(0, 0, 468, 700));
            view.UpdateLayout();
            var card = LiveFocus.Descendants(view).OfType<NoticeFrame>().Single();
            return new(card.TranslatePoint(new Point(), view), new Size(card.ActualWidth, card.ActualHeight));
        }
        var closed = Card();
        view.SetOpen(true);
        var open = Card();
        Assert.Equal(closed.Top, open.Top);
        Assert.True(open.Height > closed.Height + 60);
        Assert.Equal(700, open.Bottom, 1.0);
    });

    [Fact]
    public Task DuringAFullScreenItWaits() => OnWindows(async () =>
    {
        var full = true;
        var notices = new Notices(() => First, () => full);
        notices.Show(Popup("PR_1", alert: false));
        Assert.False(notices.Window!.IsVisible);
        full = false;
        notices.LookAgain();
        Assert.False(notices.Window!.IsVisible);  // a banner is not shown late
        full = true;
        notices.Show(Popup("PR_2", alert: true));  // the two are a group now, with an alert in it
        Assert.False(notices.Window!.IsVisible);
        notices.PreviewGroup();  // asked for by hand, in Settings
        Assert.True(notices.Window!.IsVisible);
        notices.CloseCurrent();
        await Settle();
        Assert.False(notices.Window!.IsVisible);
        full = false;
        notices.LookAgain();
        Assert.True(notices.Window!.IsVisible);
        notices.DismissAll();
        notices.Show(Popup("PR_3", alert: false));
        Assert.True(notices.Window!.IsVisible);
        notices.DismissAll();
    });

    [Fact]
    public Task CloseAllClosesOnlyWhatWasThere() => OnWindows(async () =>
    {
        var notices = new Notices(() => First, () => false);
        notices.Show(Popup("PR_1"));
        notices.Show(Popup("PR_2"));
        await Settle();
        notices.Hover(notices.Current!, true);
        notices.Show(Popup("PR_3"));  // waits for the pointer
        Click(notices.Window!, "Close All");
        await Settle();
        Assert.Equal("PR_3", notices.Current?.Pr.Id);
        Assert.True(notices.Window!.IsVisible);
        notices.DismissAll();
    });

    /// <summary>Preview was opened with the keyboard while the pointer lay on the real one, and the pointer went meanwhile.</summary>
    [Fact]
    public Task ItDoesNotWaitForAPointerThatLeftDuringAPreview() => OnWindows(async () =>
    {
        var notices = new Notices(() => First, () => false);
        notices.Show(Popup("PR_1"));
        notices.Hover(notices.Current!, true);
        notices.Preview(PopupCase.Fix, AlertStyle.Capsule);
        notices.CloseCurrent();
        await Settle();
        Assert.Equal("PR_1", notices.Current?.Pr.Id);
        Assert.True(notices.Window!.IsVisible);
        notices.Show(Popup("PR_2"));
        Assert.Equal(2, notices.Current!.Rows.Count);
        notices.DismissAll();
    });

    [Fact]
    public Task AMenuHoldsItOpenAndLeavesTheFocusAlone() => OnWindows(async () =>
    {
        var notices = new Notices(() => First, () => false);
        notices.Show(Popup("PR_1"));
        await Settle();
        var window = notices.Window!;
        var before = GetForegroundWindow();
        var snooze = Find(window, "Snooze");
        ((IExpandCollapseProvider)snooze).Expand();
        Assert.True(window.Hovering);
        Assert.Equal(before, GetForegroundWindow());
        Assert.False(window.IsActive);
        ((IExpandCollapseProvider)snooze).Collapse();
        await Task.Delay(100);
        Assert.True(window.Hovering);
        await Task.Delay(500);
        Assert.False(window.Hovering);
        notices.DismissAll();
    });

    /// <summary>What did not change is the same object, so nothing of the card is drawn again.</summary>
    [Fact]
    public Task TheSameNewsDrawsNothing() => OnWindows(() =>
    {
        var look = new NoticeLook(null, null);
        NotificationContent Content(ValueList<PREvent>? events = null)
        {
            var model = Fixtures.Sample(PopupCase.Update, TestSupport.T0);
            model.Events = events ?? model.Events;
            return NotificationText.Content(model, PanelCommands.None, TestSupport.T0);
        }
        var first = look.Of(Content());
        Assert.Equal(first, look.Of(Content()));
        var later = look.Of(Content([.. Fixtures.Sample(PopupCase.Update, TestSupport.T0).Events, .. Fixtures.Sample(PopupCase.Comments, TestSupport.T0).Events]));
        Assert.NotEqual(first, later);
        Assert.Same(first.Actions, later.Actions);
        return Task.CompletedTask;
    });

    [Fact]
    public void BothSidesHaveTheSameNames()
    {
        Assert.All(Enum.GetValues<LookRole>(), x => Assert.Equal($"{x}", $"{NoticeLook.RoleOf(x)}"));
        Assert.All(Enum.GetValues<LookMark>(), x => Assert.Equal($"{x}", $"{NoticeLook.MarkOf(x)}"));
        Assert.All(Enum.GetValues<RunLine.Phases>(), x => Assert.Equal($"{x}", $"{NoticeLook.PhaseOf(x)}"));
        Assert.All(Enum.GetValues<ActionDisplay>(), x => Assert.Equal($"{x}", $"{NoticeLook.DisplayOf(x)}"));
    }

    private static PopupRequest Popup(string id, bool alert = true)
    {
        var model = Fixtures.Sample(PopupCase.Review, TestSupport.T0, id);
        return new(model.Pr, model.Events, alert, null, 20, []);
    }

    private static async Task OnWindows(Func<Task> test)
    {
        if (OperatingSystem.IsWindows()) await WpfHost.Run(async () =>
        {
            PDLook.Still = true;  // no fades: what is gone is gone at once
            await test();
        });
    }

    private static Task Settle() => Task.Delay(60);

    private static nint Handle(Window window) => new WindowInteropHelper(window).Handle;

    /// <summary>The card without the room for its shadow, on the screen.</summary>
    private static Rect Surface(Window window)
    {
        var card = LiveFocus.Descendants(window).OfType<NoticeFrame>().Single();
        return new(card.PointToScreen(new(24, 24)), card.PointToScreen(new(card.ActualWidth - 24, card.ActualHeight - 24)));
    }

    private static object Find(Window window, string name)
    {
        var button = LiveFocus.Descendants(window).OfType<Button>().First(x => AutomationProperties.GetName(x) == name && x.IsVisible);
        return UIElementAutomationPeer.CreatePeerForElement(button);
    }

    private static void Click(Window window, string name) => ((IInvokeProvider)Find(window, name)).Invoke();

    private static int Style(nint window) => GetWindowLongW(window, -20);

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out PixelRect place);
}
