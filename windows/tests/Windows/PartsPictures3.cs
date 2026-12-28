using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using PadinaDesign;
using PullPing.App.Parts;
using static PadinaDesign.PD;

namespace PullPing.Tests;

public sealed class PartsPictures3
{
    private static readonly NoticeAction Open = new("Open", "Open the item", Nothing, PDGlyph.Open, Prominent: true, Short: "Open");
    private static readonly NoticeAction Close = new("Close", "Close this notification only", Nothing, PDGlyph.Close);
    private static readonly ImmutableList<PDMenuEntry?> Later =
        [new("In 15 Minutes", Nothing, Glyph: PDGlyph.Clock), new("Tomorrow at 9:00", Nothing), null, new("Mute", Nothing)];
    private static readonly NoticeAction Snooze = new("Snooze", "Show this notification again later", Glyph: PDGlyph.Clock, Menu: Later);
    private static readonly NoticeAction[] Choices =
    [
        new("Review Draft", "Review the draft", Nothing, PDGlyph.File, Prominent: true, Short: "Review"),
        new("Open Without Showing", "Open the draft in the background", Nothing, PDGlyph.Open, InMenu: true),
        new("Copy", "Copy the draft", Nothing, PDGlyph.Copy, Menu: Later),
        new("Dismiss", "Dismiss the update", Nothing, PDGlyph.Check, NoticeActionDisplay.Title, Disabled: true)
    ];

    [Fact]
    public async Task NoticeSheets()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            WpfHost.Save("parts-3-notices", Notices, 1404, 0);
            WpfHost.Save("parts-3-groups", GroupsAndActions, 1390, 0);
            WpfHost.Save("parts-3-long", LongTitles, 1404, 0);
        });
    }

    [Fact]
    public async Task CapsuleKeepsItsMainButtonAndProgrammaticChangesAreSilent()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var pins = 0;
            var runs = 0;
            var c = Alert() with { Primary = Open with { Run = () => runs++ }, Title = "Check the tide" };
            var card = new NoticeCard(c, NoticeStyle.Capsule, Nothing, onPin: pinned => { if (pinned) pins++; });
            Layout(card);
            Assert.Equal(82 + 2 * 24, card.ActualHeight);
            var primary = Find<Button>(card, "Open");
            var before = primary.TranslatePoint(new Point(), card);
            card.SetOpen(true);
            card.Set(c with { Who = "now" });
            Layout(card);
            Assert.Same(primary, Find<Button>(card, "Open"));
            Assert.Equal(before, primary.TranslatePoint(new Point(), card));
            // A long text grows the card downward: the button stays, closed and open.
            card.SetOpen(false);
            card.Set(c with { Headline = Long, Title = Long });
            Layout(card);
            Assert.True(card.ActualHeight > 82 + 2 * 24);
            Assert.Equal(before, primary.TranslatePoint(new Point(), card));
            card.SetOpen(true);
            Layout(card);
            Assert.Equal(before, primary.TranslatePoint(new Point(), card));
            Assert.Equal(0, pins);
            Assert.Equal(0, runs);
            var pin = Find<ToggleButton>(card, "Keep Open");
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(UIElementAutomationPeer.CreatePeerForElement(pin)!.GetPattern(PatternInterface.Toggle));
            toggle.Toggle();
            Assert.Equal(1, pins);
            Assert.Equal(ToggleState.Off, toggle.ToggleState);
        });
    }

    [Fact]
    public async Task AGroupKeepsItsBottomEdgeAndUsesAnAccordionForOrdinaryRows()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var rows = GroupRows(4);
            var c = Summary(rows.Count);
            var group = new NoticeGroup(c, rows, Nothing);
            var host = new Grid { Width = 468, Height = 940 };
            host.Children.Add(group);
            Layout(host, host.Height);
            var bottom = group.TranslatePoint(new Point(0, group.ActualHeight), host).Y;
            var first = ExpandableRows(group)[0];
            var urgent = ExpandableRows(group)[1];
            var third = ExpandableRows(group)[2];
            Assert.Equal(ExpandCollapseState.Expanded, urgent.ExpandCollapseState);
            first.Expand();
            Layout(host, host.Height);
            var top = group.TranslatePoint(new Point(), host).Y;
            Assert.Equal(bottom, group.TranslatePoint(new Point(0, group.ActualHeight), host).Y);
            third.Expand();
            Assert.Equal(ExpandCollapseState.Collapsed, first.ExpandCollapseState);
            Assert.Equal(ExpandCollapseState.Expanded, urgent.ExpandCollapseState);
            group.Set(c, rows.SetItem(2, rows[2] with { Content = rows[2].Content with { Who = "just now" } }));
            Assert.Equal(ExpandCollapseState.Expanded, ExpandableRows(group)[2].ExpandCollapseState);
            third.Collapse();
            Layout(host, host.Height);
            Assert.True(group.TranslatePoint(new Point(), host).Y > top);
            Assert.Equal(bottom, group.TranslatePoint(new Point(0, group.ActualHeight), host).Y);
        });
    }

    private const string Long = "Quarterly planning review with the design and platform teams: decide the release date, the migration order and who owns support during the holidays";
    private const string LongHebrew = "סקירת תכנון רבעונית עם צוותי העיצוב והפלטפורמה: קביעת תאריך השחרור, סדר ההעברה ומי אחראי על התמיכה בתקופת החגים הקרובה";

    [Fact]
    public async Task ARowHasAnArrowOnlyWhenOpeningAddsSomething()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var bare = new NoticeContent("Harbor", "Backed up", PDRole.Done, PDGlyph.Check)
            {
                Title = "Notes", Place = "Stores", Primary = Open, Close = Close
            };
            double Height(NoticeContent content) => Arrow(content).Group.ActualHeight;
            (NoticeGroup Group, Button[] Arrows) Arrow(NoticeContent content)
            {
                var group = new NoticeGroup(Summary(1), [new("row", content, Urgent: true)], Nothing);
                Layout(group);
                return (group, [.. Descendants(group).OfType<Button>().Where(b => AutomationProperties.GetName(b) is "Show Details" or "Hide Details" && b.Visibility == Visibility.Visible)]);
            }

            // Its one button is on the closed row already: urgent or not, there is nothing to open.
            Assert.Empty(Arrow(bare).Arrows);
            Assert.DoesNotContain(ExpandableRows(Arrow(bare).Group), r => r.ExpandCollapseState != ExpandCollapseState.LeafNode);
            foreach (var more in new[] { bare with { Quote = "One line" }, bare with { Title = Long }, bare with { Title = LongHebrew },
                bare with { Place = Long }, bare with { Primary = Open with { Short = null } } })
                Assert.Single(Arrow(more).Arrows);
            // A second line makes the row higher; open shows the rest.
            var two = bare with { Title = "A title that needs a second line beside the arrow and the close button" };
            Assert.True(Height(two) > Height(bare));
        });
    }

    private static FrameworkElement LongTitles()
    {
        var c = Alert() with { StateDetail = null, Others = [], Badge = null, Title = Long, Quote = string.Join(" ", Enumerable.Repeat("Please check the tide again before the sail.", 8)) };
        ImmutableList<NoticeGroupItem> rows =
        [
            new("one", c), new("two", c with { Title = LongHebrew, Who = "lark · 4 min" }),
            new("three", new NoticeContent("Harbor", "Backed up", PDRole.Done, PDGlyph.Check) { Title = "Notes", Place = "Stores", Primary = Open, Close = Close })
        ];
        var closed = new NoticeGroup(Summary(3), rows, Nothing);
        var open = new NoticeGroup(Summary(3), rows, Nothing, alwaysOpen: true);
        var header = new NoticeGroup(Summary(3) with { State = "3 updates that arrived while the laptop was closed for the weekend" }, rows, Nothing, compact: true);
        foreach (var group in new[] { closed, open, header }) group.VerticalAlignment = VerticalAlignment.Top;
        var one = c with { Headline = Long, Title = LongHebrew };
        return H(0, V(0, closed, header), open, V(0, Card(one, NoticeStyle.Island), Capsule(one), Capsule(one, open: true), new NoticeCard(one, NoticeStyle.Capsule, Nothing, onPin: Nothing, compact: true)));
    }

    private static void Nothing() { }
    private static void Nothing<T>(T _) { }

    private static ImageSource Picture()
    {
        var tint = (Brush)Application.Current.FindResource(PDColor.RoleInk(PDRole.News));
        var ink = (Brush)Application.Current.FindResource(PDColor.Window);
        return new DrawingImage(new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing(tint, null, new RectangleGeometry(new Rect(0, 0, 15, 15), 4, 4)),
                new GeometryDrawing(ink, null, new EllipseGeometry(new Point(7.5, 7.5), 4.2, 4.2)),
                new GeometryDrawing(tint, null, new EllipseGeometry(new Point(7.5, 7.5), 2.2, 2.2))
            }
        });
    }

    private static NoticeContent Alert() => new("Harbor", "Changes requested", PDRole.Fix, PDGlyph.Chat)
    {
        AppPicture = Picture(), Who = "wren · 4 min", StateDetail = "3 updates",
        Kind = new("Draft", PDGlyph.File, PDMark.Circle), Headline = "Wren requested changes in a review",
        Title = "Check the tide before the training sail", Place = "Workshop #128",
        Code = new("draft/tide-checks-for-the-evening-training-sail-before-the-race", PDGlyph.Link), CodeLabel = "Branch",
        Context = "Wren said in a review", Quote = "Please check the tide again, @finch. The west pier is closed this week.",
        Highlight = "@finch", Next = "Update the plan, then ask for a review",
        Others = ["Finch sent an update", "The schedule changed"],
        Pills = [new("1 of 2 checks failed", PDGlyph.Warning), new("1 approval", PDGlyph.Check)],
        Badge = new("@finch", PDGlyph.Person), Primary = Open, Actions = [Snooze, new("Dismiss", "Dismiss this update", Nothing)],
        Copy = Nothing, Close = Close
    };

    private static NoticeContent Note() => new("Harbor", "Draft ready", PDRole.Turn, PDGlyph.Edit)
    {
        AppPicture = Picture(), Headline = "Draft ready", Behavior = NoticeBehavior.AlwaysOpen,
        Quote = "Workshop #57 · Count the life jackets. The stores are open again, and the spare set is ready to collect.",
        Primary = Choices[0], Actions = [Choices[1], Choices[2], Choices[3]],
        Note = "This draft is saved. You can select these words and copy them.",
        Close = Close with { Disabled = true }
    };

    private static FrameworkElement Notices()
    {
        var c = Alert();
        var waiting = c with
        {
            QuoteLines = 2, Next = null, Progress = new(NoticePhase.Waiting, "Starts at 14:30 · Check the tide"),
            ProgressActions = [new("Run Now", "Start now", Nothing), new("Cancel", "Cancel this run", Nothing)]
        };
        var starting = c with { Progress = new(NoticePhase.Starting, "Starting the review…"), Next = null };
        var running = c with { Progress = new(NoticePhase.Running, "Review in progress", PDGlyph.Gear), Next = null };
        var failed = c with { Progress = new(NoticePhase.Failed, "The review could not start. The draft is still saved in the workshop."), Next = null };
        var rtl = c with
        {
            AppName = "הנמל", Who = "זמיר · עכשיו", State = "בקשת שינויים", Headline = "נוסף עדכון על מזג האוויר בנמל",
            Title = "ספירת חגורות הצלה", Place = "סדנה 128", Code = null, Subtitle = "הודעות · נפתח על ידי זמיר",
            Quote = "@finch יש לבדוק את שעות הגאות לפני ההפלגה", Next = null, Others = [], Pills = [], Badge = null
        };
        var compact = new NoticeCard(rtl, NoticeStyle.Capsule, Nothing, pinned: true, onPin: Nothing, compact: true)
        {
            FlowDirection = FlowDirection.RightToLeft
        };
        var compactClosed = new NoticeCard(rtl, NoticeStyle.Capsule, Nothing, onPin: Nothing, compact: true)
        {
            FlowDirection = FlowDirection.RightToLeft
        };
        return H(0,
            V(0, Card(c, NoticeStyle.Island), Card(waiting, NoticeStyle.Island), Card(starting, NoticeStyle.Island)),
            V(0, Card(c, NoticeStyle.Hairline), Card(running, NoticeStyle.Hairline), Card(failed, NoticeStyle.Hairline)),
            V(0, Capsule(c), Capsule(c, open: true), compactClosed, compact,
                Capsule(c with { Behavior = NoticeBehavior.NeverOpens, Title = "4 updates · newest first", Primary = null }),
                Capsule(Note())));
    }

    private static NoticeCard Card(NoticeContent content, NoticeStyle style) => new(content, style, Nothing);
    private static NoticeCard Capsule(NoticeContent content, bool open = false) =>
        new(content, NoticeStyle.Capsule, Nothing, open: open, onPin: Nothing);

    private static NoticeContent Summary(int count) => new("Harbor", $"{count} updates", PDRole.News, PDGlyph.Inbox)
    {
        AppPicture = Picture(), StateDetail = "newest first", Primary = Open with { Title = "Open Harbor" }
    };

    private static ImmutableList<NoticeGroupItem> GroupRows(int count)
    {
        var c = Alert() with { StateDetail = null, Others = [], Badge = null };
        NoticeGroupItem[] rows =
        [
            new("sails", c with { State = "Review requested", Role = PDRole.Turn, Title = "Try the new sails", Who = "finch · now",
                Primary = Open, Quote = "Test the new sails on the training route and write down the time.", Pills = [] }),
            new("tide", c with { Who = "wren · 1 min", Primary = Open with { Short = null } }, Urgent: true),
            new("storage", c with { State = "Mentioned", Role = PDRole.Turn, Title = "Count the life jackets", Who = "lark · 4 min",
                Code = null, Subtitle = "Stores · opened by lark", Close = Close with { Disabled = true } }),
            new("check", c with { State = "Checks passed", Role = PDRole.Ready, Title = "Check the mooring ropes", Who = "8 min",
                Primary = Choices[0], Actions = [.. Choices.Skip(1)], Quote = null, Context = null, Next = null, Pills = [] }),
            new("note", Note() with { Note = null, Primary = null, Actions = [], Close = Close }),
            new("pier", c with { State = "Waiting", Role = PDRole.Waiting, Title = "Check the west pier" }),
            new("boat", c with { State = "New draft", Title = "Update the training plan" })
        ];
        return [.. rows.Take(count)];
    }

    private static FrameworkElement GroupsAndActions()
    {
        var roomy = new NoticeGroup(Summary(7), GroupRows(7), Nothing);
        roomy.VerticalAlignment = VerticalAlignment.Top;
        var rtl = GroupRows(4).Select((row, i) => row with
        {
            Content = row.Content with
            {
                State = "יש עדכון", Who = "עכשיו", Title = i % 2 == 0 ? "הפלגת אימון ביום שישי" : "תזכורת על הסירות בנמל",
                Place = "סדנה 128", Code = null, Subtitle = "הודעות סדנה", Context = null,
                Quote = "יש לבדוק את הציוד לפני היציאה מהנמל",
                Progress = i == 1 ? new(NoticePhase.Waiting, "ייפתח בשעה 14:30") : null
            }
        }).ToImmutableList();
        var compact = new NoticeGroup(Summary(4) with { AppName = "הנמל", State = "4 עדכונים", StateDetail = "מהחדש לישן" },
            rtl, Nothing, compact: true, alwaysOpen: true)
        {
            FlowDirection = FlowDirection.RightToLeft,
            LayoutTransform = new ScaleTransform(1.25, 1.25)
        };
        var shortGroup = new NoticeGroup(Summary(4), GroupRows(4), Nothing, room: 260);
        var preview = PDMenu.Make(Later);
        var entries = preview.Items.Cast<UIElement>().ToArray();
        preview.Items.Clear();
        var actionFits = V(12,
            Fit(330, "Words"), Fit(270, "Icons"), Fit(185, "More"), Fit(128, "Wrap"),
            Box(V(0, entries), PDColor.Surface, PDRadius.Quote, 0, 5, PDColor.Stroke));
        return H(0, V(0, roomy, shortGroup), compact, actionFits.Margin(0, 24, 10));
    }

    private static FrameworkElement Fit(double width, string name) =>
        V(4, Text(name, PDFont.Small, PDColor.SecondaryInk), new ActionRow(
            [Choices[0] with { Title = "Review" }, Choices[1] with { Title = "Preview" }, Choices[2], Choices[3]])
            { Width = width, HorizontalAlignment = HorizontalAlignment.Left });

    private static void Layout(FrameworkElement element, double height = double.PositiveInfinity)
    {
        element.Measure(new Size(468, height));
        element.Arrange(new Rect(0, 0, 468, double.IsPositiveInfinity(height) ? element.DesiredSize.Height : height));
        element.UpdateLayout();
    }

    private static T Find<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Descendants(root).OfType<T>().Single(e => AutomationProperties.GetName(e) == name);

    private static IExpandCollapseProvider[] ExpandableRows(DependencyObject root) =>
        [.. Descendants(root).OfType<Border>().Select(UIElementAutomationPeer.CreatePeerForElement)
            .Select(p => p?.GetPattern(PatternInterface.ExpandCollapse)).OfType<IExpandCollapseProvider>()];

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
