using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PadinaDesign;
using PullPing.App.Parts;
using Calendar = System.Windows.Controls.Calendar;

namespace PullPing.Tests;

public sealed class PartsPictures1
{
    [Fact]
    public async Task Pictures()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            WpfHost.Save("parts-1-choices", Choices, 880, 0);
            WpfHost.Save("parts-1-fields", Fields, 880, 0);
        });
    }

    [Fact]
    public async Task CodeCanSetValuesSilentlyAndAutomationCanTurnMixedOn()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var toggles = new List<bool>();
            var tri = new TriState("Include archived", null, toggles.Add);
            var grid = new CheckGrid("Topics", [new("Timetables", true)], (_, _) => Assert.Fail("Code set a check box"));
            var selections = new List<int>();
            var radio = new RadioGroup<int>("Scope", [new(0, "Nearby"), new(1, "Everywhere")], 0, selections.Add);
            var number = new NumberField("Copies", 2, 1, 9, "", Ignore, noLimitFallback: 3);
            var search = new SearchField("Search", "", Ignore);
            var code = new CodeEditor("Template", "", 80, Ignore, () => { });
            var date = new DateTimePicker("Start", Earliest, Earliest, Ignore);
            var order = new OrderList("Priority", OrderRows(), Ignore);
            var root = PD.V(6, tri, grid, radio, number, search, code, date, order);
            using var source = new HwndSource(new HwndSourceParameters("Parts")
            {
                Width = 880, Height = 880, WindowStyle = unchecked((int)0x80000000),
                PositionX = -32000, PositionY = -32000
            }) { RootVisual = root };
            await root.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

            tri.Value = false;
            tri.Value = null;
            grid[0] = false;
            radio.Value = 1;
            number.Value = null;
            search.Value = "evening";
            code.Value = "depart at {time}";
            date.Value = Earliest.AddMinutes(-10);
            order.SetRows(order.Rows.Reverse());
            Assert.Empty(toggles);
            Assert.False(grid[0]);
            Assert.Equal(1, radio.Value);
            Assert.Empty(selections);
            var first = (RadioButton)((PDStack)radio.Children[0]).Children[0];
            var radioPeer = UIElementAutomationPeer.CreatePeerForElement(first);
            var selection = Assert.IsAssignableFrom<ISelectionItemProvider>(radioPeer.GetPattern(PatternInterface.SelectionItem));
            var groupPeer = UIElementAutomationPeer.CreatePeerForElement(radio);
            Assert.IsAssignableFrom<ISelectionProvider>(groupPeer.GetPattern(PatternInterface.Selection));
            selection.Select();
            Assert.Equal(0, radio.Value);
            Assert.Equal([0], selections);
            Assert.Null(number.Value);
            Assert.Equal("evening", search.Value);
            Assert.Equal("depart at {time}", code.Value);
            Assert.Equal(Earliest.AddSeconds(30), date.Value);
            Assert.Equal("Harbor", order.Rows[0].Name);

            var peer = UIElementAutomationPeer.CreatePeerForElement(tri);
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle));
            toggle.Toggle();
            Assert.True(tri.Value);
            Assert.Equal([true], toggles);
            toggle.Toggle();
            Assert.False(tri.Value);
            Assert.Equal([true, false], toggles);

            static void Ignore<T>(T _) => Assert.Fail("Code set a value");
        });
    }

    private static void Nothing<T>(T _) { }
    private static void Nothing() { }

    private static readonly DateTimeOffset Earliest = new(2031, 4, 12, 9, 30, 30, TimeSpan.Zero);

    private static FrameworkElement Choices()
    {
        var grid = new CheckGrid("Topics", Topics(), (_, _) => { });
        var two = new CheckGrid("Topics", Topics(), (_, _) => { }) { Width = 370, HorizontalAlignment = HorizontalAlignment.Left };
        var one = new CheckGrid("נושאים", [new("לוחות זמנים", true), new("הודעות לנוסעים", null), new("מזג אוויר", false)],
            (_, _) => { })
        {
            Width = 220, HorizontalAlignment = HorizontalAlignment.Left, FlowDirection = FlowDirection.RightToLeft
        };
        Larger(one);
        var radio = new RadioGroup<int>("Delivery",
            [new(0, "Immediately", "Send each notice as it arrives."), new(1, "Daily summary", "Send at the end of the day."), new(2, "Off")], 1, Nothing);
        var disabledRadio = Larger(new RadioGroup<int>("Delivery", [new(0, "Immediately"), new(1, "Daily summary")], 0, Nothing) { IsEnabled = false });
        var order = new OrderList("Priority", OrderRows(), Nothing);
        var list = (ListBox)order.Children[0];
        list.SelectedIndex = 1;
        // The picture host can draw the insertion line without starting an interactive drag.
        order.Loaded += (_, _) =>
        {
            if (list.Items[1] is not ListBoxItem row) return;
            var line = (Border)order.Children[1];
            line.Margin = new Thickness(5, Math.Max(0, row.TranslatePoint(new Point(), order).Y - 1), 5, 0);
            line.Visibility = Visibility.Visible;
        };

        return PD.V(16,
            new PDGroup("Check boxes", new PDBlock(CheckStates())),
            new PDGroup("Check grid", new PDBlock(grid), new PDBlock(PD.H(16, two, one))),
            PD.H(16, new PDGroup("Radio group", new PDBlock(radio), new PDBlock(disabledRadio)) { Width = 340 },
                new PDGroup("Order list", order,
                    Larger(new OrderList("Disabled order", OrderRows().Take(1), Nothing) { IsEnabled = false }),
                    new OrderList("Empty order", [], Nothing)) { Width = 460 })).Margin(20, 20, 20, 20);
    }

    private static FrameworkElement CheckStates() => new PDFlow(12,
        new TriState("On", true, Nothing), new TriState("Off", false, Nothing), new TriState("Mixed", null, Nothing),
        Larger(new TriState("Unavailable", null, Nothing) { IsEnabled = false }));

    private static CheckGrid.Option[] Topics() =>
        [new("Timetables", true), new("Service announcements", null), new("Weather", false),
         new("Weekend closures", true, Enabled: false), new("Special routes", false), new("Late departures", true)];

    private static OrderList.Row[] OrderRows() =>
    [
        new("Uptown", PD.Said("Uptown", PDFont.Body), () => [new PDMenuEntry("Details", Nothing)]),
        new("Riverside", PD.Said("Riverside", PDFont.Body)),
        new("Harbor", PD.Said("Harbor", PDFont.Body))
    ];

    private static FrameworkElement Fields()
    {
        var selections = new PDGroup("Number and search",
            new NumberField("At the minimum", 1, 1, 12, "copies", Nothing),
            new NumberField("At the maximum", 12, 1, 12, "copies", Nothing, noLimitFallback: 6),
            new NumberField("Unlimited", null, 1, 12, "copies", Nothing, noLimitFallback: 6),
            Larger(new NumberField("Unavailable", 4, 1, 12, "copies", Nothing) { IsEnabled = false }),
            new PDBlock(PD.V(8, new SearchField("Search routes", "", Nothing, "Search routes"),
                Larger(new SearchField("Search routes", "مسار", Nothing) { FlowDirection = FlowDirection.RightToLeft }),
                new SearchField("Search routes", "Harbor", Nothing) { IsEnabled = false })));

        var day = TimeZoneInfo.ConvertTime(Earliest, TimeZoneInfo.Local).Date;
        var calendar = new Calendar { Style = DateTimePicker.CalendarStyle(), DisplayDateStart = day, DisplayDate = day, SelectedDate = day.AddDays(2) };
        var dates = new PDGroup("Date and time",
            InCulture("en-US", () => new DateTimePicker("Twelve-hour clock", Earliest, Earliest, Nothing)),
            InCulture("en-GB", () => new DateTimePicker("Twenty-four-hour clock", Earliest.AddHours(9), Earliest, Nothing)),
            Larger(new DateTimePicker("Unavailable", Earliest, Earliest, Nothing) { IsEnabled = false }),
            new PDBlock(calendar) { HorizontalAlignment = HorizontalAlignment.Center });

        var editors = new PDGroup("Code editor",
            new PDBlock(new CodeEditor("Template", "Depart at {time}.", 120, Nothing, Nothing)),
            new PDBlock(new CodeEditor("Template", "Depart at {time}.", 18, Nothing, Nothing, s => s.Replace("{time}", "09:30", StringComparison.Ordinal))),
            new PDBlock(new CodeEditor("Template", "Depart at {time}.\nBoard at {gate}.", 24, Nothing, Nothing)),
            new PDBlock(Larger(new CodeEditor("Template", "Depart at {time}.", 120, Nothing, Nothing) { IsEnabled = false })));

        var left = PD.V(16, selections, dates).Margin(0, 0, 16);
        left.Width = 400;
        return PD.Fill(editors, left: left).Margin(20, 20, 20, 20);
    }

    private static T Larger<T>(T element) where T : FrameworkElement
    {
        element.LayoutTransform = new ScaleTransform(1.25, 1.25);
        return element;
    }

    private static T InCulture<T>(string name, Func<T> make)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            return make();
        }
        finally { CultureInfo.CurrentCulture = original; }
    }
}
