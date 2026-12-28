using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

/// <summary>The card or the group of one pop-up, standing in its window; also what the pictures show.</summary>
internal sealed class NoticeView : Grid
{
    private readonly NoticeLook look;
    private readonly NoticeCard? card;
    private readonly NoticeGroup? group;
    private readonly HashSet<ActionRow.NoticeButton> menus = [];
    /// <summary>What a screen reader is told; never seen.</summary>
    private readonly TextBlock said = new() { MaxWidth = 1, MaxHeight = 1, Opacity = 0, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private NotificationContent now;
    private bool open, pinned;
    private double room = double.PositiveInfinity;

    /// <param name="closeAll">The group's own ✕, after those of its rows.</param>
    /// <param name="pin">A Capsule's pin was clicked.</param>
    internal NoticeView(NotificationContent content, AlertStyle style, bool pinned, bool rowsOpen, Action closeAll, Action pin, Action<string>? copy = null)
    {
        (now, this.pinned, look) = (content, pinned, new(PDLook.AppIcon, copy));
        if (content.Rows.Count > 0) Children.Add(group = new(look.Of(content), look.Rows(content), closeAll, alwaysOpen: rowsOpen));
        else
        {
            // The buttons act on what is shown at the click, not on what was there first.
            card = new(look.Of(content), NoticeLook.StyleOf(style), () => now.Close?.Run?.Run(), pinned: pinned, onPin: _ => pin(), onTap: content.Tap is null ? null : () => now.Tap?.Run());
            IsCapsule = style == AlertStyle.Capsule;
            if (!IsCapsule) card.VerticalAlignment = VerticalAlignment.Bottom;
            Children.Add(card);
        }
        AutomationProperties.SetLiveSetting(said, AutomationLiveSetting.Polite);
        Children.Add(said);
        AddHandler(ActionRow.NoticeButton.MenuStateChangedEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is ActionRow.NoticeButton button) menus.Add(button);
            MenuChanged?.Invoke();
        }));
    }

    internal bool IsCapsule { get; }
    internal event Action? MenuChanged;

    /// <summary>A button whose row went takes its menu with it and tells nobody, so this asks.</summary>
    internal bool MenuIsOpen
    {
        get
        {
            menus.RemoveWhere(x => !x.MenuIsOpen);
            return menus.Count > 0;
        }
    }

    internal void CloseMenus()
    {
        foreach (var button in menus.Where(x => x.MenuIsOpen).ToList())
            (UIElementAutomationPeer.CreatePeerForElement(button)?.GetPattern(PatternInterface.ExpandCollapse) as IExpandCollapseProvider)?.Collapse();
    }

    internal void Set(NotificationContent content, bool pinned)
    {
        (now, this.pinned) = (content, pinned);
        group?.Set(look.Of(content), look.Rows(content));
        card?.Set(look.Of(content));
        Stand();
    }

    /// <summary>The pointer came or left: a Capsule opens and closes.</summary>
    internal void SetOpen(bool open)
    {
        this.open = open;
        card?.SetOpen(open, pinned);
    }

    /// <param name="height">Of the window, with the room for the shadow.</param>
    internal void SetRoom(double height)
    {
        room = height;
        group?.SetRoom(height - NotificationPanels.Inset);
        Stand();
    }

    /// <summary>
    /// A card stands on the lower edge and grows upwards. A Capsule must not: it opens under the pointer, and its top row (Open, pin, ✕) would jump away
    /// from it. So its top stands where the open one needs it, and it opens downwards, to the lower edge.
    /// </summary>
    private void Stand()
    {
        if (!IsCapsule || double.IsInfinity(room)) { SetOpen(open); return; }
        var before = card!.Margin.Top;
        card.Margin = default;
        card.SetOpen(true, pinned);
        card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var top = room - card.DesiredSize.Height;
        card.SetOpen(open, pinned);
        // Under the pointer it only moves when it would not fit.
        card.Margin = new Thickness(0, open ? Math.Min(before, top) : top, 0, 0);
    }

    /// <summary>Whether this place on the screen (pixels) is on the card. Its shadow is not.</summary>
    internal bool Has(Point screen) => PresentationSource.FromVisual(this) is not null && InputHitTest(PointFromScreen(screen)) is not null;

    internal void Say(string text)
    {
        said.Text = text;
        // After the window has been laid out: a new one has nobody to tell it before.
        Dispatcher.InvokeAsync(() => UIElementAutomationPeer.CreatePeerForElement(said)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged), DispatcherPriority.Loaded);
    }
}
