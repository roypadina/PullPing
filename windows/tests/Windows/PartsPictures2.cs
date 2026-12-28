using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PadinaDesign;
using PullPing.App.Parts;
using static PadinaDesign.PD;

namespace PullPing.Tests;

public sealed class PartsPictures2
{
    [Fact]
    public async Task WindowAndPanelSheets()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            WpfHost.Save("parts-2-window", WindowSheet, 1190, 738);
            WpfHost.Save("parts-2-panel", PanelSheet, 1190, 684);
        });
    }

    [Fact]
    public async Task ARefreshKeepsEqualCardsAndLeavesProgrammaticChangesSilent()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var calls = 0;
            var built = 0;
            var list = new CardList<Note>("Notes", note => note.Id, note => note.Title,
                (note, selected, open) => { built++; return Card(note, selected, open); },
                _ => calls++, _ => calls++, (_, _) => calls++, (_, _) => calls++) { Width = 340, Height = 220 };
            list.Set([new("drafts", "Drafts", Notes(500), CanFold: true)]);
            list.SetSelection(["1"]);
            list.SetOpen("1", true);
            using var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("cards")
            {
                Width = 340, Height = 220, PositionX = -32000, PositionY = -32000, WindowStyle = unchecked((int)0x80000000)
            }) { RootVisual = list };
            await list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var scroller = Assert.IsType<ScrollViewer>(list.Scroller);
            Assert.True(scroller.CanContentScroll);
            Assert.InRange(built, 1, 499);
            scroller.ScrollToVerticalOffset(120);
            await list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var offset = scroller.VerticalOffset;
            Assert.True(offset > 0);
            var before = built;
            list.Set([new("drafts", "Drafts", Notes(500), CanFold: true)]);
            await list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(before, built);
            Assert.Equal(offset, scroller.VerticalOffset);
            Assert.Equal(new[] { "1" }, list.Selection);
            Assert.True(list.IsOpen("1"));
            list.SetSectionOpen("drafts", false);
            Assert.Empty(list.Selection);
            list.SetSectionOpen("drafts", true);
            Assert.True(list.IsOpen("1"));
            Assert.Equal(0, calls);
        });
    }

    [Fact]
    public void SelectionUsesVisibleOrderAndKeepsItsAnchor()
    {
        string[] rows = ["a", "b", "c", "d", "e"];
        var selection = new CardSelection();
        selection.Click("c", false, false, rows);
        selection.Move("e", false, true, rows);
        Assert.Equal(new[] { "c", "d", "e" }, selection.Ordered(rows));
        selection.Move("b", false, true, rows);
        Assert.Equal(new[] { "b", "c" }, selection.Ordered(rows));
        selection.Move("a", true, false, rows);
        Assert.Equal(new[] { "b", "c" }, selection.Ordered(rows));
        selection.Click("a", true, false, rows);
        Assert.Equal(new[] { "a", "b", "c" }, selection.Ordered(rows));
        selection.Click("c", true, false, rows);
        Assert.Equal(new[] { "a", "b" }, selection.Ordered(rows));
        selection.Click("e", true, true, rows);
        Assert.Equal(rows, selection.Ordered(rows));
        selection.Keep(["a", "e"]);
        Assert.Equal(new[] { "a", "e" }, selection.Ordered(rows));
        Assert.Null(selection.Anchor);
        selection.Move("e", false, true, ["a", "e"]);
        Assert.Equal(new[] { "e" }, selection.Ordered(rows));
        selection.All(["a", "e"]);
        Assert.Equal(new[] { "a", "e" }, selection.Ordered(rows));
    }

    private sealed record Note(string Id, string Title, string Summary, bool Fresh);

    private static void Nothing() { }
    private static void Nothing<T>(T _) { }
    private static IEnumerable<PDMenuEntry?> NoteMenu(IReadOnlyList<string> ids) =>
        [new(ids.Count == 1 ? "Open note" : $"Open {ids.Count} notes", Nothing), new("Mark as read", Nothing), null, new("Archive", Nothing)];

    private static Note[] Notes(int count)
    {
        string[] names = ["Check the mooring ropes", "New sails for the training boat", "A longer note about the tide and the best time to leave",
            "עדכון על מזג האוויר בנמל", "Send the final invoice", "Count the life jackets"];
        return Enumerable.Range(0, count).Select(i => new Note($"{i}", names[i % names.Length],
            i % 3 == 0 ? "Workshop · Read the latest measurements and confirm the delivery date." : "Workshop · 5 min ago", i % 4 == 1)).ToArray();
    }

    private static UIElement Card(Note note, bool selected, bool open) =>
        new PDRow(new PDSign(note.Fresh ? PDRole.News : PDRole.Quiet, PDGlyph.File, isNew: note.Fresh),
            note.Title, line: Said(note.Summary, PDFont.Meta, PDColor.SecondaryInk, lines: 2), titleLines: 2,
            details: open ? new PDStepBox("Confirm the delivery date", new PDButton("Open note", Nothing, "Read the full note", small: true)) : null)
        { Selected = selected };

    private static CardList<Note> Cards(int count)
    {
        var list = new CardList<Note>("Notes", note => note.Id, note => note.Title, Card, Nothing, menu: NoteMenu);
        var notes = Notes(count);
        list.Set([
            new("current", "Current", notes.Take(3).ToArray()),
            new("drafts", "Drafts", notes.Skip(3).Take(2).ToArray(), CanFold: true, InitiallyOpen: false),
            new("archive", "Archive", notes.Skip(5).ToArray(), CanFold: true)
        ]);
        list.SetSelection(["0", "1"]);
        list.SetOpen("0", true);
        return list;
    }

    private static SideBar Sidebar(bool rtl = false, bool disabled = false)
    {
        var bar = new SideBar("Folders", Nothing, menu: _ => [new("Open folder", Nothing), new("Mark all as read", Nothing)])
        {
            FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            IsEnabled = !disabled
        };
        var ink = (Brush)Application.Current.FindResource(PDColor.Window);
        var tile = (Brush)Application.Current.FindResource(PDColor.RoleInk(PDRole.News));
        var image = new DrawingImage(new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing(tile, null, new EllipseGeometry(new Point(8, 8), 8, 8)),
                new GeometryDrawing(ink, null, new EllipseGeometry(new Point(8, 5.5), 2.3, 2.3)),
                new GeometryDrawing(ink, null, new EllipseGeometry(new Point(8, 11.5), 4.2, 2.5))
            }
        });
        bar.Set([
            new("all", rtl ? "כל התיקיות" : "All folders", [
                new("inbox", rtl ? "דואר נכנס" : "Inbox", PDGlyph.Inbox, 12, IsNew: true),
                new("sent", rtl ? "נשלח" : "Sent", PDGlyph.Send, 3),
                new("muted", rtl ? "מושתק" : "Muted", PDGlyph.BellOff, Enabled: false)
            ], CanFold: false),
            new("workshop", rtl ? "סדנה" : "Workshop", [
                new("drafts", rtl ? "טיוטות" : "Drafts", PDGlyph.Edit),
                new("archive", rtl ? "ארכיון" : "Archive", PDGlyph.Folder)
            ], image),
            new("club", rtl ? "מועדון" : "Sailing club", [
                new("notes", rtl ? "הערות" : "Notes", PDGlyph.Text, 4)
            ], image, Warning: "Connection lost", IsNew: true, InitiallyOpen: false)
        ]);
        bar.Selected = "inbox";
        return bar;
    }

    private static FrameworkElement WindowSheet()
    {
        var details = V(6, Text("Check the mooring ropes", PDFont.Page).Heading(1),
            Text("Workshop · Boat maintenance", PDFont.Meta, PDColor.SecondaryInk), Hairline(),
            Text("Confirm the list before the boats leave on Friday.", PDFont.Body, wrap: true)).Margin(16, 12, 16, 0);
        var main = new Columns([
            new(Sidebar(), 168, 208, 260),
            new(Cards(500), 268, 390, 540),
            new(details, 260, 400, double.PositiveInfinity)
        ]) { Height = 392 };
        main.SetWidths([202, 438]);
        var disabled = Cards(6);
        disabled.IsEnabled = false;
        var split = new Columns([
            new(Sidebar(rtl: true, disabled: true), 164, 208, 244),
            new(disabled, 190, 320, double.PositiveInfinity)
        ]) { FlowDirection = FlowDirection.RightToLeft };
        split.LayoutTransform = new ScaleTransform(1.25, 1.25);
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var emptyList = new CardList<Note>("Empty notes", note => note.Id, note => note.Title, Card, Nothing);
        emptyList.Set([]);
        var empty = Box(Fill(emptyList, top: Text("No notes", PDFont.Body, PDColor.SecondaryInk).Margin(12, 8)),
            PDColor.Window, PDRadius.Window, stroke: PDColor.Stroke);
        var menu = MenuPreview(NoteMenu(["0", "1"]));
        var extras = Fill(empty, right: menu);
        Grid.SetColumn(extras, 1);
        row.Children.Add(split);
        row.Children.Add(extras);
        // A finite row lets the virtualizing list keep its viewport in the offscreen sheet.
        row.Height = 284;
        return V(12, Box(main, PDColor.Window, PDRadius.Window, stroke: PDColor.Stroke), row).Margin(14, 12, 14, 12);
    }

    private static Border MenuPreview(IEnumerable<PDMenuEntry?> entries)
    {
        // A real context menu has its own window. Show its styled rows in the offscreen sheet.
        var menu = PDMenu.Make(entries);
        var rows = menu.Items.Cast<UIElement>().ToArray();
        menu.Items.Clear();
        var preview = Box(V(0, rows), PDColor.Surface, PDRadius.Quote, 0, 5, PDColor.Stroke).Margin(8, 0, 0);
        preview.Width = 210;
        preview.VerticalAlignment = VerticalAlignment.Top;
        return preview;
    }

    private static ChipRow Chips(string selected, bool extra = false)
    {
        Func<IEnumerable<PDMenuEntry?>>? menu = extra ? () => [new("All folders", Nothing, On: true)] : null;
        var row = new ChipRow("Lists", Nothing, menu);
        row.Set([
            new("all", "All", 12), new("mine", "Mine", 3), new("drafts", "Drafts", 0, Enabled: false),
            new("archive", "Archive", 4, IsNew: true), new("shared", "Shared with me", 1, IsNew: true)
        ]);
        row.Selected = selected;
        return row;
    }

    private static FrameworkElement Header(double offset, bool rtl = false)
    {
        PDCount[] counts = [new(PDRole.Turn, 2, "your turn"), new(PDRole.Waiting, 3, "waiting")];
        var tall = new PDHeader("2 of 5 need you", counts, "2 min ago · 3 new", refresh: Nothing, refreshTip: "Refresh now")
            { Height = 118 };
        var slim = Fill(Text("2 of 5 need you", PDFont.Headline).Heading(1), left: new PDRing(counts, 32).Margin(0, 0, 8),
            right: PDButton.OnlyIcon(PDGlyph.Refresh, "Refresh", Nothing)).Margin(14, 0, 14, 0);
        slim.Height = 48;
        var header = new CollapsingHeader("Notes summary", tall, slim, Cards(32))
        {
            Height = 510, FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
        };
        if (offset > 0) header.Loaded += ScrollOnLoad;
        return header;

        void ScrollOnLoad(object sender, RoutedEventArgs args)
        {
            header.Loaded -= ScrollOnLoad;
            _ = header.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => header.Scroller?.ScrollToVerticalOffset(offset));
        }
    }

    private static FrameworkElement PanelSheet()
    {
        var panes = new Grid();
        var states = new[] { Header(0), Header(35), Header(106, rtl: true) };
        for (var i = 0; i < states.Length; i++)
        {
            panes.ColumnDefinitions.Add(new ColumnDefinition());
            var state = states[i].Margin(i == 0 ? 0 : 8, 0, i == states.Length - 1 ? 0 : 8);
            Grid.SetColumn(state, i);
            panes.Children.Add(state);
        }
        var narrow = Chips("shared", extra: true);
        narrow.Width = 244;
        narrow.HorizontalAlignment = HorizontalAlignment.Left;
        var disabled = Chips("archive");
        disabled.IsEnabled = false;
        disabled.FlowDirection = FlowDirection.RightToLeft;
        disabled.LayoutTransform = new ScaleTransform(1.25, 1.25);
        var menu = MenuPreview([new("0 Drafts", Nothing, Enabled: false), new("4 Archive · New", Nothing), null, new("All folders", Nothing, On: true)]);
        return V(10, panes, Fill(V(8, Chips("all"), narrow, disabled), right: menu)).Margin(14, 12, 14, 12);
    }
}
