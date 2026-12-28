using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace PullPing.App;

internal sealed class MainDetail : Grid
{
    private readonly Store store;
    private readonly MainLists lists;
    private readonly ContentControl empty = new() { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly DetailRows rows;
    private string? itemId;

    private sealed record DetailSnapshot(string? Id, Rows<Part> Parts, EmptyState? Empty, Summary? Summary);
    private sealed record Summary(ValueSet<string> Ids, SelectionDetail Words);
    private sealed record Toolbar(string? Id, string Read, string ReadTip, bool CanRun, ValueSet<string> IDs);
    private sealed record Heading(LookKind Kind, string Repo, Url Address, int Number);
    private sealed record Introduction(string Author, string? LastWord, string? Turn, ValueList<Chip> Chips);
    private sealed record Actions(string Read, string Tip, DismissStep Dismiss);
    private sealed record Part(string Key, object Value);

    internal MainDetail(Store store, MainLists lists, IChanges changes)
    {
        (this.store, this.lists) = (store, lists);
        rows = new DetailRows(Build) { Padding = new Thickness(12, 0, 12, 0) };
        var toolbar = new Live<Toolbar>(changes, ToolbarState, BuildToolbar);
        var body = new Grid { Children = { rows, empty } };
        Children.Add(PD.Fill(body, top: toolbar));
        Children.Add(MainLook.Watch(changes, Snapshot, Show));
        Loaded += (_, _) => FindSession();
    }

    private DetailSnapshot Snapshot()
    {
        if (!store.ListSelection.Activity && store.SelectedIDs.Count > 1)
            return new(null, new([]), null, new(store.SelectedIDs, SelectionDetail.Of(store)));
        var pr = store.ListSelection.Activity
            ? lists.SelectedEntry?.PrID is { } selected ? store.Tracked.Prs.Find(selected) : null
            : store.SelectedPR;
        if (pr is null)
        {
            var entry = store.ListSelection.Activity ? lists.SelectedEntry : null;
            var state = entry is null ? EmptyState.NoSelection : EmptyState.NotTracked(store, entry);
            if (entry is not null && !MainLook.IsWeb(entry.Url)) state = state with { Run = null };
            return new(null, new([]), state, null);
        }

        var detail = ItemDetail.Of(store, pr);
        var parts = new List<Part>
        {
            new("reference", new Heading(detail.Kind, detail.Repo, detail.RepoPage, detail.Number)),
            new("title", detail.Title),
            new("intro", new Introduction(detail.Author, detail.LastWord, detail.Turn, detail.Chips)),
            new("actions", new Actions(detail.ReadTitle, detail.ReadTip, detail.Dismiss)),
        };
        void Section<T>(string title, IEnumerable<T> content)
        {
            parts.Add(new(title, title));
            parts.AddRange(content.Select((line, index) => new Part($"{title}|{index}", line!)));
        }
        if (detail.Reviewers is { } reviewers)
            Section<object>("Reviewers", reviewers.Count == 0 ? [DetailText.NoReviewers] : reviewers);
        if (detail.Checks is { } checks)
            Section<object>("Checks", checks.Count == 0 ? [DetailText.NoChecks] : checks);
        foreach (var (title, lines) in detail.Agent) Section(title, lines);

        parts.Add(new("Activity", "Activity"));
        parts.AddRange(detail.Events.Select(line => new Part($"event|{line.Id}", line)));
        if (detail.Events.Count == 0) parts.Add(new("no-events", DetailText.NoEvents));
        return new(pr.Id, new(parts), null, null);
    }

    private void Show(DetailSnapshot state)
    {
        var itemChanged = itemId != state.Id;
        itemId = state.Id;
        rows.Set(state.Parts, itemChanged);
        rows.Visibility = state.Id is null ? Visibility.Collapsed : Visibility.Visible;
        if (itemChanged) FindSession();

        object? next = (object?)state.Summary ?? state.Empty;
        if (!Equals(empty.Tag, next))
        {
            var focus = LiveFocus.Capture(empty);
            empty.Tag = next;
            empty.Content = state.Summary is { } summary ? Selection(summary) :
                state.Empty is { } words ? MainLook.Empty(words) : null;
            focus?.Restore(empty);
        }
    }

    private void FindSession()
    {
        if (itemId is not null && Window.GetWindow(this) is MainWindow &&
            store.Tracked.Prs.Find(itemId) is { } pr && store.HandlerShownFor(pr))
            store.FindSession(itemId);
    }

    private Toolbar ToolbarState()
    {
        var ids = store.SelectedIDs;
        if (ids.Count == 0) return new(null, "", "", false, []);
        var unread = store.AnyUnread(ids);
        var pr = store.SelectedPR;
        return new(pr?.Id, store.ReadTitle(ids), Shortcuts.Tip(unread ? "Mark as read" : "Mark as unread", Command.ToggleRead),
            pr is not null && Menus.RunAutomation(store, pr, handler: true).Enabled, ids);
    }

    private UIElement BuildToolbar(Toolbar bar)
    {
        if (bar.IDs.Count == 0) return new Border();
        PDButton? run = null;
        if (bar.Id is { } id)
        {
            run = MainLook.MenuButton("", "Run Automation", "Handle with Agent, or run one of your rules on this now", () =>
                store.Tracked.Prs.Find(id) is { } pr ? Menus.RunAutomation(store, pr, handler: true).Items ?? [] : [], AppIcons.Of(Glyphs.Play));
            run.IsEnabled = bar.CanRun;
        }
        return new PDFlow(6, new PDButton("Open in Browser", () => _ = store.Open(bar.IDs), bar.IDs.Count == 1 ? DetailText.OpenTip : DetailText.OpenSeveralTip, small: true),
            new PDButton(bar.Read, () => store.ToggleRead(bar.IDs), bar.ReadTip, small: true), run).Margin(12, 8, 12, 4);
    }

    private FrameworkElement Selection(Summary summary)
    {
        var (ids, words) = (summary.Ids, summary.Words);
        var actions = new PDFlow(6,
            new PDButton(words.ReadTitle, () => store.ToggleRead(ids), words.ReadTip, small: true),
            new PDButton(words.DismissTitle, () => store.ToggleDismissed(ids), words.DismissTip, small: true),
            new PDButton("Open in Browser", () => _ = store.Open(ids), DetailText.OpenSeveralTip, small: true),
            MainLook.MenuButton("", "More", DetailText.MoreTip, () => Menus.Row(store, ids), PDGlyph.More))
        { HorizontalAlignment = HorizontalAlignment.Center };
        var empty = new PDEmpty(words.Title, words.Breakdown, PDGlyph.File, PDRole.Quiet, actions) { VerticalAlignment = VerticalAlignment.Center }.Margin(12);
        if (empty.Content is FrameworkElement content) content.MaxWidth = 440;  // all four buttons on one line
        return empty;
    }

    private FrameworkElement Build(Part part)
    {
        var element = part.Value switch
        {
            Heading heading => Reference(heading),
            Introduction intro => Intro(intro),
            Actions commands => Buttons(commands),
            DetailLine line => Fact(line),
            AgentLine line => Agent(line),
            EventLine line => Event(line),
            string title when part.Key == "title" => Title(title),
            string heading when part.Key == heading => new PDHeading(heading).Margin(0, 8, 0, 0),
            string words => MainLook.Said(words, PDFont.Body, PDColor.SecondaryInk),
            _ => throw new InvalidOperationException("Unknown detail row."),
        };
        return element.Margin(0, 2, 0, 3);
    }

    private FrameworkElement Reference(Heading heading)
    {
        var line = PD.Fill((UIElement?)MainLook.Link(store, heading.Address, heading.Repo, DetailText.RepoTip) ?? MainLook.Said(heading.Repo, PDFont.Body),
        left: MainLook.Said(heading.Kind.Word, PDFont.SmallStrong, PDColor.MarkInk((PDMark)heading.Kind.Mark)).Margin(0, 0, 6),
        right: PD.Text($"#{heading.Number}", PDFont.Meta, PDColor.SecondaryInk).Margin(6, 0, 0));
        line.HorizontalAlignment = HorizontalAlignment.Left;
        return line;
    }

    private static FrameworkElement Title(string title) => new PDSelectable(title, PDFont.Headline)
    {
        FlowDirection = PD.Direction(title), TextWrapping = TextWrapping.Wrap, MaxLines = 3,
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
    }.Heading(1).Named(title).Tip(title);

    private static FrameworkElement Intro(Introduction intro) => PD.V(5,
        MainLook.Said(intro.Author, PDFont.Meta, PDColor.SecondaryInk),
        intro.LastWord is { } last ? MainLook.Said(last, PDFont.Meta, PDColor.SecondaryInk, 2) : null,
        intro.Turn is { } turn ? MainLook.Said(turn, PDFont.BodyStrong, PDColor.RoleInk(PDRole.Turn), 2) : null,
        new PDFlow(4, [.. intro.Chips.Select(MainLook.Pill)]));

    private FrameworkElement Buttons(Actions commands)
    {
        var id = itemId!;
        return new PDDetails(buttons:
        [
            new PDButton("Open in Browser", () => store.Open(id), DetailText.OpenTip, PDButtonKind.Filled, small: true),
            new PDButton(commands.Read, () => store.ToggleRead([id]), commands.Tip, small: true),
            new PDButton(commands.Dismiss.Title, commands.Dismiss.Run.Run, commands.Dismiss.Tip, small: true),
            MainLook.MenuButton("", "More", DetailText.MoreTip, () =>
                store.Tracked.Prs.Find(id) is { } pr ? Menus.Detail(store, pr) : [], PDGlyph.More),
        ]);
    }

    private FrameworkElement Fact(DetailLine line) => PD.Fill(MainLook.Said(line.Name, PDFont.Body, lines: 2),
        right: PD.H(4, MainLook.Pill(line.Chip), MainLook.Link(store, line.Link, "Details", "Open the check's details")));

    private static FrameworkElement Agent(AgentLine line) => PD.V(3,
        MainLook.Said(line.Text, PDFont.Body, lines: 2).Tip(line.Tip.Length == 0 ? line.Text : line.Text + "\n" + line.Tip),
        new PDFlow(6, [.. line.Buttons.Select(button => new PDButton(button.Title, button.Run.Run, button.Tip, small: true))]));

    private FrameworkElement Event(EventLine line) => PD.Fill(
        PD.V(2, MainLook.Said(line.Line, PDFont.Body, line.Own ? PDColor.SecondaryInk : PDColor.Ink, 2),
            line.Summary.Length > 0 ? MainLook.Said(line.Summary, PDFont.Meta, PDColor.SecondaryInk, 2) : null),
        left: AppIcons.Icon(MainLook.Glyph(line.Glyph), 14, PDColor.RoleInk((PDRole)line.Role)).Margin(0, 0, 8),
        right: PD.H(4, PD.Text(line.Age, PDFont.Caption, PDColor.SecondaryInk),
            MainLook.Link(store, line.Link, "View", "Open it on GitHub")).Margin(6, 0, 0));

    // Every line is its own item so long histories share the detail column's single virtualized viewport.
    private sealed class DetailRows : ItemsControl
    {
        private readonly ObservableCollection<Part> parts = [];
        private readonly Func<Part, FrameworkElement> build;

        internal DetailRows(Func<Part, FrameworkElement> build)
        {
            this.build = build;
            Focusable = false;
            ItemsSource = parts;
            ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
            VirtualizingPanel.SetIsVirtualizing(this, true);
            VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
            var scroll = new FrameworkElementFactory(typeof(ScrollViewer), "Scroller");
            scroll.SetValue(FocusableProperty, false);
            scroll.SetValue(PaddingProperty, new TemplateBindingExtension(PaddingProperty));
            scroll.SetValue(ScrollViewer.CanContentScrollProperty, true);
            scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
            scroll.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
            Template = new ControlTemplate(typeof(ItemsControl)) { VisualTree = scroll };
        }

        internal void Set(Rows<Part> next, bool reset)
        {
            var focus = LiveFocus.Capture(this);
            if (reset) parts.Clear();
            var keys = next.Select(part => part.Key).ToHashSet(StringComparer.Ordinal);
            for (var i = parts.Count - 1; i >= 0; i--)
                if (!keys.Contains(parts[i].Key)) parts.RemoveAt(i);
            for (var i = 0; i < next.Count; i++)
            {
                var part = next[i];
                if (i < parts.Count && parts[i] == part) continue;
                var from = i;
                while (from < parts.Count && parts[from].Key != part.Key) from++;
                if (from == parts.Count) parts.Insert(i, part);
                else
                {
                    if (from != i) parts.Move(from, i);
                    if (parts[i] != part) parts[i] = part;
                }
            }
            if (reset && GetTemplateChild("Scroller") is ScrollViewer scroll) scroll.ScrollToTop();
            if (!reset) focus?.Restore(this);
        }

        protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
        {
            base.PrepareContainerForItemOverride(element, item);
            if (element is ContentPresenter presenter && item is Part part)
                presenter.Content = build(part);
        }
    }
}
