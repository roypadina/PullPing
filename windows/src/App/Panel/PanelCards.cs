using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using static PadinaDesign.PD;

namespace PullPing.App;

internal sealed class PanelCards(Store store, Action close)
{
    internal static string Spoken(RowContent item) => string.Join(". ", new[]
    {
        item.Spoken, item.Agent?.Words, item.Step is { } step ? "First: " + step : null
    }.OfType<string>());

    internal PDRow Card(RowContent item, bool selected, bool open, FrameworkElement? firstStep)
    {
        var roomy = item.Size == RowSize.Roomy;
        var slim = item.Size == RowSize.Slim;
        var mark = (PDMark)item.Kind.Mark;
        var sign = AppIcons.Sign(mark, AppIcons.Of(item.Kind.Glyph), slim ? 26 : 32, item.Unread).Tip(item.TileTip);
        var line = Place(item, mark);
        var closedAgent = !open && firstStep is null ? item.Agent : null;
        var agentRun = AgentRun(closedAgent, full: false, filled: false);
        var agentStatus = AgentStatus(closedAgent, full: false);
        var dismiss = Dismiss(item.Dismiss, words: roomy || item.Dismiss?.Back == true);
        var openIcon = PDButton.OnlyIcon(PDGlyph.Open, RowDetails.OpenTip, () => store.Open(item.Id))
            .Named("Open in Browser", RowDetails.OpenTip);

        UIElement under;
        UIElement hover = openIcon;
        if (roomy)
        {
            var pills = new FirstThatFits(PillForms(item));
            var actions = H(6, agentStatus, agentRun, dismiss);
            under = V(5, line, Fill(pills, right: actions.Margin(8)));
        }
        else
        {
            var pills = item.Pills.Select((pill, i) => Pill(pill, item.Status == i, form: 1));
            var inline = H(5, [.. pills, agentStatus, agentRun, slim && item.Dismiss?.Back != true ? null : dismiss]);
            under = Fill(line, right: inline);
            if (slim && item.Dismiss?.Back != true && dismiss is not null) hover = H(6, dismiss, openIcon);
        }

        var row = new PDRow(sign, item.Title, strong: item.Strong, when: item.Age, line: under,
            details: firstStep, titleLines: roomy ? 2 : 1, hover: hover)
        {
            Key = item.Id,
            Selected = selected,
            Details = () => new Live<DetailsSnapshot>(store,
                () => new(store.Tracked.Prs.Find(item.Id) is { } pr ? RowDetails.Of(store, pr) : null),
                snapshot => snapshot.Details is { } details ? Details(details) : new Border())
        };
        row.Named(Spoken(item)).Tip(item.Title);
        if (LiveFocus.Descendants(row).OfType<TextBlock>().FirstOrDefault(block => block.Text == item.Title) is { } title)
        {
            if (item.Dimmed) title.SetResourceReference(TextBlock.ForegroundProperty, PDColor.SecondaryInk);
            // Only a title that is cut needs one: else it covers the line under it with what is read already.
            row.ToolTipOpening += (_, e) => e.Handled |= ReferenceEquals(e.OriginalSource, row) && !IsCut(title);
        }
        row.IsOpen = open;
        return row;
    }

    internal static bool IsCut(TextBlock shown)
    {
        var whole = new TextBlock { Text = shown.Text, FontFamily = shown.FontFamily, FontSize = shown.FontSize, FontWeight = shown.FontWeight, TextWrapping = shown.TextWrapping,
            LineHeight = shown.LineHeight, LineStackingStrategy = shown.LineStackingStrategy };
        whole.Measure(new Size(shown.TextWrapping == TextWrapping.NoWrap ? double.PositiveInfinity : shown.ActualWidth, double.PositiveInfinity));
        return whole.DesiredSize.Width > shown.ActualWidth + 1 || whole.DesiredSize.Height > shown.ActualHeight + 1;
    }

    private static TextBlock Place(RowContent item, PDMark mark)
    {
        var repo = item.Size == RowSize.Roomy ? item.Place : item.ShortPlace;
        var context = string.Join(" · ", new[] { $"{repo} {item.Tag}", item.Owner, item.News }.Where(x => !string.IsNullOrEmpty(x)));
        return Runs(PDFont.Meta, (item.Kind.Word, PDColor.MarkInk(mark), true), (" · " + context, PDColor.SecondaryInk, false)).Tip(item.PlaceLine);
    }

    private static PDButton? Dismiss(DismissStep? action, bool words)
    {
        if (action is null) return null;
        var glyph = AppIcons.Of(action.Glyph);
        return words
            ? new PDButton(action.Title, action.Run.Run, action.Tip, small: true, glyph: glyph)
            : PDButton.OnlyIcon(glyph, action.Tip, action.Run.Run).Named(action.Title, action.Tip);
    }

    internal FrameworkElement FirstStep(RowContent item, bool filled)
    {
        var run = AgentRun(item.Agent, full: true, filled);
        var open = OpenButton(item.Id, filled && run is null);
        var buttons = run is null ? new[] { open } : [run, open];
        var details = new PDDetails("First: " + item.Step, AgentStatus(item.Agent, full: false), buttons);
        if (details.Child is PDStack all)
        {
            var words = Runs(PDFont.Body, ("First: ", PDColor.SecondaryInk, false), (item.Step ?? "", PDColor.Ink, true));
            words.TextWrapping = TextWrapping.Wrap;
            all.Swap(0, words);
        }
        return details;
    }

    private PDDetails Details(RowDetails details)
    {
        var id = details.Id;
        var run = AgentRun(details.Agent, full: true, filled: true);
        var cancel = details.Agent?.Cancel is { } act ? new PDButton("Cancel", act.Run, AgentStep.CancelTip, small: true) : null;
        var menu = AgentMenu(details.Agent?.Menu);
        var buttons = new UIElement?[]
        {
            run, cancel, run is not null ? menu : null, OpenButton(id, filled: run is null), run is null ? menu : null,
            new PDButton(details.ReadTitle, () => store.ToggleRead([id]), details.ReadTip, small: true),
            new PDButton("Remind…", () => { close(); store.AskReminder([id]); }, details.RemindTip, small: true),
            PDButton.OnlyIcon(AppIcons.Of("Window"), RowDetails.WindowTip, () => { close(); store.ShowInWindow(id); })
                .Named("Show in Window", RowDetails.WindowTip)
        };
        var content = new PDDetails(details.Step ?? "", AgentStatus(details.Agent, full: true), buttons.OfType<UIElement>(),
            details.Facts.Select(fact => new PDFact(fact.Heading, [.. fact.Lines])));
        foreach (var words in LiveFocus.Descendants(content).OfType<PDSelectable>())
        {
            words.MaxLines = 3;
            words.Tip(words.Text);
        }
        return content;
    }

    private PDButton OpenButton(string id, bool filled) => new("Open", () => store.Open(id), RowDetails.OpenTip,
        filled ? PDButtonKind.Filled : PDButtonKind.Quiet, small: true, glyph: PDGlyph.Open);

    /// The Mac's order: all the words, only the status in words, then a shorter status.
    private static UIElement[] PillForms(RowContent item)
    {
        var shorter = item.Status is { } status ? item.Pills[status].Shorter.Count : 0;
        return [.. from form in Enumerable.Range(0, shorter + 1)
                   from iconOnly in new[] { false, true }
                   select H(5, [.. item.Pills.Select((pill, i) => i == item.Status ? Pill(pill, true, form) : Pill(pill, !iconOnly && !pill.IconOnly))])];
    }

    /// <param name="form">0 = all the words, 1 = the first shorter form.</param>
    private static PDPill Pill(Chip pill, bool words, int form = 0)
    {
        var (glyph, role) = (AppIcons.Of(pill.Glyph), (PDRole)pill.Role);
        var text = !words ? "" : form > 0 && pill.Shorter.Count > 0 ? pill.Shorter[Math.Min(form, pill.Shorter.Count) - 1] : pill.Text;
        var shown = new PDPill(text, glyph, role, pill.Filled);
        if (!words)
        {
            // Nothing beside the icon; the empty text keeps the height of the pills with words.
            shown.Child = new Grid { Children = { Text("", PDFont.SmallStrong), AppIcons.Icon(glyph, 11, pill.Filled ? PDColor.CircleInk : PDColor.RoleInk(role)) } };
            shown.Padding = new Thickness(9, 2, 9, 3);
        }
        return shown.Tip(pill.Text).Named(pill.Text);
    }

    /// <summary>Shows the first of several forms that has room; the last one when none has.</summary>
    private sealed class FirstThatFits : System.Windows.Controls.Panel
    {
        private UIElement? shown;

        internal FirstThatFits(IEnumerable<UIElement> forms) { foreach (var form in forms) Children.Add(form); }

        protected override Size MeasureOverride(Size room)
        {
            shown = null;
            foreach (UIElement form in Children)
            {
                form.Measure(new Size(double.PositiveInfinity, room.Height));
                if (shown is null && form.DesiredSize.Width <= room.Width) shown = form;
            }
            if (Children.Count == 0) return default;
            shown ??= Children[^1];
            foreach (UIElement form in Children) form.Visibility = form == shown ? Visibility.Visible : Visibility.Hidden;
            return new Size(Math.Min(room.Width, shown.DesiredSize.Width), shown.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size size)
        {
            shown?.Arrange(new Rect(0, 0, shown.DesiredSize.Width, size.Height));
            return size;
        }
    }

    private static PDPill? AgentStatus(AgentStep? step, bool full)
    {
        if (step is null) return null;
        var words = full ? step.Line ?? step.Words : step.Brief ?? step.Words;
        if (string.IsNullOrEmpty(words)) return null;
        var role = step.State == AgentStep.States.Offer ? PDRole.Quiet : PDRole.Waiting;
        return new PDPill(words, AppIcons.Of(step.Glyph), role).Tip(step.Line ?? step.Help).Named(words, step.Help);
    }

    private static PDButton? AgentRun(AgentStep? step, bool full, bool filled)
    {
        if (step?.Run is not { } run || !full && step.State != AgentStep.States.Offer) return null;
        var glyph = AppIcons.Of("Play");
        var kind = filled ? PDButtonKind.Filled : PDButtonKind.Tinted;
        if (!full && step.Words is not null) return PDButton.OnlyIcon(glyph, step.RunTip, run.Run, kind).Named(step.Title, step.RunTip);
        return new PDButton(full ? step.Title : step.Short, run.Run, step.RunTip, kind, small: true, glyph: glyph).Named(step.Title, step.RunTip);
    }

    private static PDButton? AgentMenu(MenuSource? menu)
    {
        if (menu is null) return null;
        PDButton button = null!;
        button = PDButton.OnlyIcon(PDGlyph.Down, AgentStep.MenuTip, () => PanelMenu.Below(button, menu.Make()))
            .Named("More agent choices", AgentStep.MenuTip);
        return button;
    }

    private sealed record DetailsSnapshot(RowDetails? Details);
}
