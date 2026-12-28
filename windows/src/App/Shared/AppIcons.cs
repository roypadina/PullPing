using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using PadinaDesign;

namespace PullPing.App;

/// <summary>
/// Every icon of the app by the name that AppModel gives (`Glyphs`): the library's, some more of Windows' icon font, and three that no Windows font has and
/// that are drawn here: the pull request, the branch and the issue.
/// </summary>
internal static class AppIcons
{
    /// <summary>Stand for the drawn ones where a glyph is text. Only <see cref="Icon"/> and <see cref="Sign(PDMark, string, double, bool)"/> can show them.</summary>
    internal const string Pull = "\uF8FE", Branch = "\uF8FD", Issue = "\uF8FC";

    internal static string Of(string name) => name switch
    {
        "Gear" => PDGlyph.Gear, "Bell" => PDGlyph.Bell, "BellOff" => PDGlyph.BellOff, "Globe" => PDGlyph.Globe, "Info" => PDGlyph.Info, "Check" => PDGlyph.Check,
        "Close" => PDGlyph.Close, "Warning" => PDGlyph.Warning, "Copy" => PDGlyph.Copy, "Send" => PDGlyph.Send, "Search" => PDGlyph.Search, "More" => PDGlyph.More,
        "Refresh" => PDGlyph.Refresh, "Down" => PDGlyph.Down, "Up" => PDGlyph.Up, "Right" => PDGlyph.Right, "Add" => PDGlyph.Add, "Remove" => PDGlyph.Remove,
        "Folder" => PDGlyph.Folder, "Picture" => PDGlyph.Picture, "File" => PDGlyph.File, "Link" => PDGlyph.Link, "Open" => PDGlyph.Open, "Download" => PDGlyph.Download,
        "Clock" => PDGlyph.Clock, "Filter" => PDGlyph.Filter, "People" => PDGlyph.People, "Person" => PDGlyph.Person, "Chat" => PDGlyph.Chat,
        "Keyboard" => PDGlyph.Keyboard, "Shield" => PDGlyph.Shield, "Undo" => PDGlyph.Undo, "Power" => PDGlyph.Power, "Pause" => PDGlyph.Pause, "Edit" => PDGlyph.Edit,
        "Delete" => PDGlyph.Delete, "Offline" => PDGlyph.Offline, "Inbox" => PDGlyph.Inbox, "Text" => PDGlyph.Text, "Important" => PDGlyph.Important,
        "Play" => "\uE768", "Eye" => "\uE890", "Hide" => "\uED1A", "Moon" => "\uE708", "Terminal" => "\uE756", "Bolt" => "\uE945", "Phone" => "\uE8EA", "History" => "\uE81C", "At" => "\uE910",
        "Passed" => "\uE930", "Failed" => "\uEA39",
        "Window" => "\uE737", "Chats" => "\uE8F2", "Box" => "\uE7B8",
        "Pull" => Pull, "Branch" => Branch, "Issue" => Issue,
        _ => PDGlyph.Info,
    };

    /// <summary>`PD.Icon`, for a glyph that may be a drawn one.</summary>
    internal static FrameworkElement Icon(string glyph, double size, string color) => Drawn(glyph) is { } shape ? Picture(shape, size, 1.7, color) : PD.Icon(glyph, size, color);

    internal static PDSign Sign(PDMark mark, string glyph, double size = 32, bool isNew = false) =>
        Drawn(glyph) is { } shape ? With(new PDSign(mark, "", size, isNew), shape, size, PDColor.MarkIcon(mark)) : new(mark, glyph, size, isNew);

    internal static PDSign Sign(PDRole role, string glyph, double size = 32, bool isNew = false) =>
        Drawn(glyph) is { } shape ? With(new PDSign(role, "", size, isNew), shape, size, PDColor.CircleInk) : new(role, glyph, size, isNew);

    private static PDSign With(PDSign sign, string shape, double size, string color)
    {
        sign.Children.Insert(1, Picture(shape, size * 0.56, 2, color));  // under the "new" dot
        return sign;
    }

    /// <summary>On a field of 18 by 18, the tray picture's.</summary>
    private static string? Drawn(string glyph) => glyph switch
    {
        Pull => Ring(4, 4) + Ring(4, 14) + Ring(12.6, 14) + "M4,5.9 V12.1 M12.6,12.1 V8 Q12.6,4 8.4,4 M10.2,2 L8,4 L10.2,6",
        Branch => Ring(5, 3.9) + Ring(5, 14.1) + Ring(13, 5.6) + "M5,5.8 V12.2 M13,7.5 Q13,10.6 5,10.9",
        Issue => Ring(9, 9, 6.8) + Ring(9, 9, 1),
        _ => null,
    };

    private static string Ring(double x, double y, double r = 1.9) => FormattableString.Invariant($"M{x - r},{y} A{r},{r} 0 1 1 {x + r},{y} A{r},{r} 0 1 1 {x - r},{y} ");

    private static Viewbox Picture(string shape, double size, double line, string color)
    {
        var path = new Path { Data = Geometry.Parse(shape), StrokeThickness = line, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        return new Viewbox
        {
            Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            FlowDirection = FlowDirection.LeftToRight, Child = new Canvas { Width = 18, Height = 18, Children = { path.Color(Shape.StrokeProperty, color) } },
        };
    }
}
