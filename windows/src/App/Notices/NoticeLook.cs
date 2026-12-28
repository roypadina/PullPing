using System.Collections.Immutable;
using System.Windows.Media;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

/// <summary>
/// What AppModel says a pop-up shows, in the words of the drawn cards. One per window: a part that did not change comes back as the same object, so
/// the card does not draw it again (its buttons keep their place, an open menu stays).
/// </summary>
internal sealed class NoticeLook(ImageSource? picture, Action<string>? copy)
{
    private readonly Dictionary<object, object> made = [];

    internal NoticeContent Of(NotificationContent c) => new("PullPing", c.State, RoleOf(c.Role), AppIcons.Of(c.Glyph))
    {
        AppPicture = picture,
        StateDetail = c.StateDetail,
        Who = c.Who,
        Kind = c.Kind is { } kind ? new(kind.Word, AppIcons.Of(kind.Glyph), MarkOf(kind.Mark)) : null,
        Headline = c.Headline,
        Title = c.Title,
        Place = c.Place,
        Code = c.Code is { } code ? Mark(code) : null,
        CodeLabel = c.CodeLabel,
        Subtitle = c.Subtitle,
        Context = c.Context,
        Quote = c.Quote,
        QuoteLines = c.QuoteLines,
        Highlight = c.Highlight,
        Next = c.Next,
        Others = Keep(c.Others, () => c.Others.ToImmutableList()),
        Pills = Keep(c.Pills, () => c.Pills.Select(Mark).ToImmutableList()),
        Badge = c.Badge is { } badge ? Mark(badge) : null,
        Progress = c.Progress is { } line ? new(PhaseOf(line.Phase), line.Text) : null,
        ProgressActions = Actions(c.ProgressActions),
        Primary = c.Primary is { } primary ? Action(primary) : null,
        Actions = Actions(c.Actions),
        Close = c.Close is { } close ? Action(close) : null,
        Behavior = c.AlwaysOpen ? NoticeBehavior.AlwaysOpen : NoticeBehavior.Collapsible,
        Copy = copy,
    };

    internal ImmutableList<NoticeGroupItem> Rows(NotificationContent c) => [.. c.Rows.Select(x => new NoticeGroupItem(x.Id, Of(x), x.Urgent))];

    private static NoticeMark Mark(NotificationMark x) => new(x.Text, AppIcons.Of(x.Glyph));

    private ImmutableList<NoticeAction> Actions(ValueList<NotificationAction> all)
    {
        var actions = all.Select(Action).ToValueList();
        return Keep(actions, () => actions.ToImmutableList());
    }

    /// <summary>The card wants a finished menu, so it is made here; `Notices` draws again when the pointer comes, and it is then as new as the click.</summary>
    private NoticeAction Action(NotificationAction x)
    {
        var menu = x.Menu?.Make();
        // The button of a menu has an arrow of its own; the Mac's bare chevron beside it would be a second one.
        var glyph = menu is not null && x.Glyph == Glyphs.Down ? PDGlyph.More : GlyphOf(x.Glyph);
        return Keep((x, menu), () => new NoticeAction(x.Title, x.Tip, x.Run is { } act ? act.Run : null, glyph, DisplayOf(x.Display), x.Prominent, x.Short, x.InMenu,
            Menu: menu is null ? null : Entries(menu)));
    }

    private static ImmutableList<PDMenuEntry?> Entries(ValueList<MenuEntry> menu) => [.. menu.Select(x => x.IsLine ? null
        : new PDMenuEntry(x.Title, x.Run is { } act ? act.Run : null, x.Key, GlyphOf(x.Glyph), x.Checked, x.Enabled, x.Items is { } items ? Entries(items) : null))];

    private T Keep<T>(object of, Func<T> make) where T : class
    {
        if (made.TryGetValue(of, out var before)) return (T)before;
        var now = make();
        made[of] = now;
        return now;
    }

    // The two sides have the same names in the same order; NoticeTests checks it.
    internal static PDRole RoleOf(LookRole x) => (PDRole)x;
    internal static PDMark MarkOf(LookMark x) => (PDMark)x;
    internal static NoticePhase PhaseOf(RunLine.Phases x) => (NoticePhase)x;
    internal static NoticeActionDisplay DisplayOf(ActionDisplay x) => (NoticeActionDisplay)x;
    internal static NoticeStyle StyleOf(AlertStyle x) => x switch { AlertStyle.Hairline => NoticeStyle.Hairline, AlertStyle.Capsule => NoticeStyle.Capsule, _ => NoticeStyle.Island };

    private static string? GlyphOf(string? name) => string.IsNullOrEmpty(name) ? null : AppIcons.Of(name);
}
