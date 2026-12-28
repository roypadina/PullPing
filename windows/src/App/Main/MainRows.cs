using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace PullPing.App;

internal static class MainRows
{
    internal static PDRow Item(Store store, RowContent item, bool selected, bool open, RowDetails? details)
    {
        var sign = AppIcons.Sign((PDMark)item.Kind.Mark, MainLook.Glyph(item.Kind.Glyph), 24, item.Unread).Tip(item.TileTip);
        var kind = MainLook.Said(item.Kind.Word, PDFont.SmallStrong, PDColor.MarkInk((PDMark)item.Kind.Mark));
        var place = MainLook.Said(item.ShortPlace, PDFont.Caption, PDColor.SecondaryInk).Tip(item.Place);
        var full = MainLook.Said(item.Place, PDFont.Caption);
        var tag = PD.Text(item.Tag, PDFont.Caption, PDColor.SecondaryInk);
        var name = PD.Fill(place, right: tag.Margin(4, 0, 0));
        name.HorizontalAlignment = HorizontalAlignment.Left;
        var repo = new Grid { Children = { name } };
        repo.SizeChanged += (_, _) =>
        {
            full.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            place.Text = full.DesiredSize.Width + tag.DesiredSize.Width <= repo.ActualWidth ? item.Place : item.ShortPlace;
        };
        var owner = item.Owner is { } account ? MainLook.Pill(new(account, Glyphs.Person)) : null;
        if (owner is not null) owner.MaxWidth = 88;
        var where = PD.Fill(repo, left: kind.Margin(0, 0, 6), right: owner?.Margin(4, 0, 0));

        PDButton? dismiss = null;
        if (item.Dismiss is { } step && (step.Back || item.Unread || item.Role.NeedsYou))
            dismiss = PDButton.OnlyIcon(MainLook.Glyph(step.Glyph), step.Title, step.Run.Run, PDButtonKind.Tinted)
                .Named(step.Title, step.Tip).Tip(step.Tip);

        var news = item.News is { Length: > 0 } text ? MainLook.Said(text, PDFont.Caption, PDColor.SecondaryInk) : null;
        var age = item.Age.Length > 0 ? PD.Text(item.Age, PDFont.Caption, PDColor.SecondaryInk).Margin(4, 0, 0) : null;
        if (age is not null) age.VerticalAlignment = VerticalAlignment.Bottom;
        var pills = new PDFlow(4, [.. item.Pills.Select(MainLook.Pill)]);
        var title = MainLook.Said(item.Title, item.Strong ? PDFont.Title : PDFont.TitleCalm,
            item.Dimmed ? PDColor.SecondaryInk : PDColor.Ink);
        var line = PD.V(3, PD.Fill(where, right: dismiss?.Margin(4, 0, 0)), title,
            item.Pills.Count == 0 ? null : news is null ? PD.Fill(pills, right: age) : pills,
            news is null && (age is null || item.Pills.Count > 0) ? null : PD.Fill((UIElement?)news ?? new Border(), right: age));
        var card = new PDRow(sign, "", line: line, details: open ? QuickDetails(store, item.Id, details) : null)
        { Selected = selected };
        return card.Named(item.Spoken);
    }

    private static FrameworkElement QuickDetails(Store store, string id, RowDetails? model)
    {
        if (store.Tracked.Prs.Find(id) is not { } pr) return new Border();
        var detail = model ?? RowDetails.Of(store, pr);
        return new PDDetails(detail.Step ?? "",
            buttons:
            [
                new PDButton("Open in Browser", () => store.Open(id), RowDetails.OpenTip, PDButtonKind.Filled, small: true),
                new PDButton(detail.ReadTitle, () => store.ToggleRead([id]), detail.ReadTip, small: true),
                new PDButton("Remind Me…", () => store.AskReminder([id]), detail.RemindTip, small: true),
            ],
            facts: detail.Facts.Select(fact => new PDFact(fact.Heading, [.. fact.Lines])));
    }

    internal static PDRow Activity(ActivityRow item, bool selected)
    {
        var title = PD.Fill(MainLook.Said(item.Title, PDFont.TitleCalm),
            right: PD.Text(item.Time, PDFont.Meta, PDColor.SecondaryInk).Margin(10, 0, 0));
        var body = PD.V(3, title, MainLook.Said(item.Detail, PDFont.Meta, PDColor.SecondaryInk),
            item.Chips.Count > 0 || item.Quiet is not null ? new PDFlow(4, [.. item.Chips.Select(MainLook.Pill),
                .. item.Quiet is { } words ? new[] { MainLook.Said(words, PDFont.Caption, PDColor.SecondaryInk) } : []]) : null);
        var sign = AppIcons.Sign((PDRole)item.Role, MainLook.Glyph(item.Glyph), 24);
        return new PDRow(sign, "", line: body) { Selected = selected }
            .Tip(item.Tip.Length == 0 ? item.Detail : item.Tip);
    }
}
