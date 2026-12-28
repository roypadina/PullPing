using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

internal sealed class MainLists : Grid
{
    private readonly Store store;
    private readonly CardList<PrRow> prs;
    private readonly CardList<LogRow> activity;
    private readonly ContentControl rows = new() { Focusable = false };
    private readonly ContentControl empty = new() { Focusable = false };
    private readonly SearchField prSearch;
    private readonly SearchField activitySearch;
    private readonly Grid searches = new();
    private readonly Action invalidate;
    private SidebarItem? shownIn;
    private string[] shown = [];
    private string query;
    private bool inActivity;
    private ActivityFilter filter;
    private DateTimeOffset seenAt;
    private int nextActivityKey;
    private string? reveal;
    private Dictionary<string, ActivityEntry> entries = [];
    private Dictionary<string, int> indices = [];
    private ActivityEntry? selectedEntry;
    private readonly HashSet<string> openSections = new(StringComparer.Ordinal);
    private readonly HashSet<string> openCards = new(StringComparer.Ordinal);

    private sealed record PrRow(RowContent Row, RowDetails? Details);
    private sealed record PrSection(string Title, string Heading, bool Folded, Rows<PrRow> Rows);
    private sealed record LogRow(string Key, ActivityRow Row);
    private sealed record LogLine(ActivityEntry Entry, ActivityRow Row);
    private sealed record LogDay(string Title, Rows<LogLine> Rows);
    private sealed record PrSnapshot(SidebarItem Item, string Query, Rows<PrSection> Sections, ValueSet<string> Selection, EmptyState? Empty);
    private sealed record ActivitySnapshot(Rows<LogDay> Days, EmptyState? Empty);
    private sealed record Mode(bool Activity);
    private sealed record Top(bool Activity, ActivityFilter Filter, string? Repository);
    private sealed record Foot(JustDismissed? Notice, string? Offline);

    internal MainLists(Store store, IChanges changes, Action invalidate, string initialQuery = "", ActivityFilter initialFilter = ActivityFilter.All)
    {
        (this.store, this.invalidate, query, filter, seenAt) = (store, invalidate, initialQuery, initialFilter, store.ActivitySeenAt);
        prs = new("Pull Requests", item => item.Row.Id, item => item.Row.Spoken,
            (item, selected, open) => MainRows.Item(store, item.Row, selected, open, item.Details),
            ids => _ = store.Open(ids.ToValueSet()), ids => store.SelectedIDs = ids.ToValueSet(),
            opened: (id, open) => { if (open) openCards.Add(id); else openCards.Remove(id); invalidate(); },
            folded: (id, open) => { if (open) openSections.Add(id); else openSections.Remove(id); invalidate(); },
            menu: ids => MainLook.Menu(Menus.Row(store, ids.ToValueSet())));
        activity = new("Activity", item => item.Key, item => $"{item.Row.Title}, {item.Row.Time}, {item.Row.Detail}",
            (item, selected, _) => MainRows.Activity(item.Row, selected),
            OpenActivity, SelectActivity, menu: ActivityMenu);
        // Padding, not margin: the scroll bar then runs beside the cards.
        foreach (var list in new Control[] { prs, activity }) list.Padding = new Thickness(12, 0, 12, 0);
        foreach (var host in new[] { rows, empty })
        {
            host.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            host.VerticalContentAlignment = VerticalAlignment.Stretch;
        }

        prSearch = Search(MainList.SearchHint);
        activitySearch = Search(ActivityList.SearchHint);
        searches.Children.Add(prSearch);
        searches.Children.Add(activitySearch);
        searches.Margin = new Thickness(12, 8, 12, 6);

        var top = new Live<Top>(changes, () => new(store.ListSelection.Activity, filter, MainList.RepoBar(store)), Toolbar);
        var foot = new Live<Foot>(changes, () => store.ListSelection.Activity ? new(null, null) :
            new(store.JustDismissed, store.Offline ? store.Freshness : null), Bottom);
        var banners = new Live<BannerSnapshot>(changes, () => new(new Rows<AccountBanner>(
            store.ListSelection.Activity ? [] : AccountBanner.All(store))), RenderBanners);

        var page = PD.Fill(new Grid { Children = { rows, empty } }, top: PD.V(0, searches, top, banners), bottom: foot);
        Children.Add(page);
        Children.Add(MainLook.Watch(changes, () => new Mode(store.ListSelection.Activity), mode => SetMode(mode.Activity)));
        Children.Add(MainLook.Watch(changes, PullRequests, Apply));
        Children.Add(MainLook.Watch(changes, Activity, Apply));
    }

    private sealed record BannerSnapshot(Rows<AccountBanner> Items);

    internal bool ActivityVisible => inActivity;
    internal ActivityEntry? SelectedEntry => selectedEntry;
    internal bool ListFocused => prs.IsKeyboardFocusWithin || activity.IsKeyboardFocusWithin;
    internal ScrollViewer? Scroller => inActivity ? activity.Scroller : prs.Scroller;

    internal void MarkActivitySeen()
    {
        if (inActivity) store.ActivitySeenAt = store.Clock.Now;
    }

    internal void SelectActivityEntry(ActivityEntry entry)
    {
        var id = entries.FirstOrDefault(pair => pair.Value == entry).Key;
        if (id is null) return;
        activity.SetSelection([id]);
        SelectActivity([id]);
    }

    internal void RevealSelection()
    {
        if (!store.ListSelection.Activity && store.SelectedID is { } id &&
            (prs.Selection.Count != 1 || prs.Selection[0] != id))
        {
            reveal = id;
            invalidate();
        }
    }

    private SearchField Search(string hint) => new(hint, query, value =>
    {
        query = value;
        invalidate();
    }, hint);

    private void SetMode(bool mode)
    {
        var changed = rows.Content is not null && inActivity != mode;
        if (changed && inActivity && Window.GetWindow(this) is MainWindow) MarkActivitySeen();
        if (changed)
        {
            if (mode) store.SelectedIDs = [];
            selectedEntry = null;
            activity.SetSelection([]);
        }
        inActivity = mode;
        var previous = mode ? prSearch : activitySearch;
        var current = mode ? activitySearch : prSearch;
        // Keep keystrokes that arrived within the search field's debounce when switching lists.
        if (changed) query = previous.Value;
        current.Value = query;
        var focused = previous.IsKeyboardFocusWithin;
        previous.Visibility = Visibility.Collapsed;
        current.Visibility = Visibility.Visible;
        rows.Content = mode ? activity : prs;
        if (focused) current.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        if (mode)
        {
            seenAt = store.ActivitySeenAt;
            filter = changed ? ActivityFilter.All : filter;
            if (Window.GetWindow(this) is MainWindow) store.CompactActivity();
        }
        if (changed) invalidate();
    }

    private PrSnapshot PullRequests()
    {
        var item = store.ListSelection;
        if (item.Activity) return new(item, "", new([]), [], null);
        var sections = MainList.Sections(store, query, shownIn == item ? shown : null);
        PrRow Row(RowContent row) => new(row,
            openCards.Contains(row.Id) && store.Tracked.Prs.Find(row.Id) is { } pr ? RowDetails.Of(store, pr) : null);
        var rows = MainList.Rows(store, sections).Select(section => new PrSection(section.Title,
            section.Title.Length == 0 ? "" : section.Heading + (section.Folded && section.FoldIsNew && !openSections.Contains(section.Title) ? " · New" : ""),
            section.Folded, new(section.Rows.Select(Row).ToArray()))).ToArray();
        return new(item, query, new(rows), store.SelectedIDs,
            sections.Count == 0 ? MainList.Empty(store, query) : null);
    }

    private void Apply(PrSnapshot state)
    {
        if (state.Item.Activity) return;
        var sections = state.Sections.Select(x => new CardList<PrRow>.Section(x.Title, x.Heading,
            x.Rows, x.Folded, !x.Folded || openSections.Contains(x.Title))).ToArray();
        prs.Set(sections);
        shownIn = Text.TrimSpaces(state.Query).Length == 0 ? state.Item : null;
        shown = sections.SelectMany(x => x.Items).Select(x => x.Row.Id).ToArray();
        openCards.IntersectWith(shown);
        var target = reveal;
        reveal = null;
        if (target is not null && sections.FirstOrDefault(section => section.Items.Any(row => row.Row.Id == target)) is { CanFold: true } section)
        {
            openSections.Add(section.Id);
            prs.SetSectionOpen(section.Id, true);
            invalidate();
        }
        prs.SetSelection(state.Selection);
        if (target is not null && prs.SelectedItem is { } selected) prs.ScrollIntoView(selected);
        var visible = prs.Selection.ToValueSet();
        if (state.Selection != visible) store.SelectedIDs = visible;
        ShowEmpty(state.Empty);
    }

    private ActivitySnapshot Activity()
    {
        var item = store.ListSelection;
        if (!item.Activity) return new(new([]), null);
        var log = store.Activity;
        var days = ActivityList.Days(store, filter, query, seenAt).Select(day => new LogDay(day.Title, new(day.Rows
            .Select(row => new LogLine(log[row.Index], row)).ToArray()))).ToArray();
        var repo = store.ActiveRepo(store.RepoChoice, item.Scope);
        return new(new(days), days.Length > 0 ? null : EmptyState.NoActivity(store, filter, query, repo, () => ChooseFilter(ActivityFilter.All)));
    }

    private void Apply(ActivitySnapshot state)
    {
        if (!inActivity) return;
        // An index can change when compaction drops old entries. Match the entries themselves before reusing a card.
        var previous = entries.ToLookup(pair => pair.Value, pair => pair.Key)
            .ToDictionary(group => group.Key, group => new Queue<string>(group));
        var oldSelection = activity.Selection;
        entries = [];
        indices = [];
        LogRow Row(LogLine line)
        {
            var key = previous.TryGetValue(line.Entry, out var matches) && matches.TryDequeue(out var id)
                ? id : (++nextActivityKey).ToString(System.Globalization.CultureInfo.InvariantCulture);
            entries.Add(key, line.Entry);
            indices.Add(key, line.Row.Index);
            return new(key, line.Row with { Index = 0 });
        }

        activity.Set(state.Days.Select(day => new CardList<LogRow>.Section(day.Title, day.Title, day.Rows.Select(Row).ToArray())).ToArray());
        if (!oldSelection.SequenceEqual(activity.Selection)) SelectActivity(activity.Selection);
        else if (selectedEntry?.PrID is { } pr && !store.Tracked.Prs.ContainsKey(pr) && store.SelectedID == pr)
            store.SelectedID = null;
        ShowEmpty(state.Empty);
    }

    private int[] CurrentIndices(IReadOnlyList<string> keys)
    {
        var log = store.Activity;
        return keys.Where(indices.ContainsKey).Select(key =>
        {
            var index = indices[key];
            return index < log.Count && log[index] == entries[key] ? index : log.IndexOf(entries[key]);
        }).Where(index => index >= 0).ToArray();
    }

    private void OpenActivity(IReadOnlyList<string> ids)
    {
        var log = store.Activity;
        foreach (var index in CurrentIndices(ids))
        {
            // Opening a tracked item can raise a model change. Get its current index again before acting.
            var entry = log[index];
            var current = store.Activity;
            var at = index < current.Count && current[index] == entry ? index : current.IndexOf(entry);
            ActivityList.Open(store, at);
        }
    }

    private IEnumerable<PDMenuEntry?> ActivityMenu(IReadOnlyList<string> ids)
    {
        ValueList<MenuEntry> Current() => ActivityList.Menu(store, CurrentIndices(ids));
        // A menu can stay open while compaction changes indices without changing any visible card.
        return MainLook.Menu(Current().Select(item => item.Run is { } run
            ? item with { Run = new(run.Key, () => Current().FirstOrDefault(entry => entry.Title == item.Title)?.Run?.Run()) }
            : item));
    }

    private void SelectActivity(IReadOnlyList<string> keys)
    {
        selectedEntry = keys.Count == 1 ? entries.GetValueOrDefault(keys[0]) : null;
        store.SelectedID = selectedEntry?.PrID is { } id && store.Tracked.Prs.ContainsKey(id) ? id : null;
        invalidate();
    }

    private void ShowEmpty(EmptyState? state)
    {
        if (Equals(empty.Tag, state)) return;
        empty.Tag = state;
        empty.Content = state is null ? null : MainLook.Empty(state);
    }

    private FrameworkElement Toolbar(Top state)
    {
        var buttons = new PDFlow(6,
            MainLook.MenuButton("Repository", "Repository", state.Repository is { } only ? $"Showing only {only}" : "Show one repository", Repositories),
            state.Activity ? MainLook.MenuButton($"Show: {state.Filter.Title}", "Filter activity",
                state.Filter == ActivityFilter.All ? "Filter activity" : $"Showing {state.Filter.Title}", ActivityFilters,
                PDGlyph.Filter, state.Filter == ActivityFilter.All ? PDButtonKind.Quiet : PDButtonKind.Tinted)
                : new PDButton("Refresh", store.Refresh, Shortcuts.Tip("Refresh now", Command.Refresh), small: true, glyph: PDGlyph.Refresh));
        var repo = state.Repository is null ? null : MainLook.Banner(state.Repository, PDGlyph.Folder, PDRole.Quiet,
            new PDButton("Show All", () => store.RepoChoice = "", PanelList.ShowAllTip, PDButtonKind.Plain, small: true));
        return PD.V(6, buttons, repo).Margin(12, 0, 12, 8);
    }

    private IEnumerable<MenuEntry> Repositories()
    {
        var scope = store.ListSelection.Scope;
        return Menus.Repositories(store.ReposIn(scope), store.ActiveRepo(store.RepoChoice, scope), repo => store.RepoChoice = repo);
    }

    private IEnumerable<MenuEntry> ActivityFilters() => Enum.GetValues<ActivityFilter>().Select(option =>
        new MenuEntry(option.Title, new(option.ToString(), () => ChooseFilter(option))) { Checked = option == filter });

    private void ChooseFilter(ActivityFilter option)
    {
        filter = option;
        invalidate();
    }

    private UIElement RenderBanners(BannerSnapshot state)
    {
        if (state.Items.Count == 0) return new Border();
        return PD.V(6, [.. state.Items.Select(banner => MainLook.Banner(banner.Text, PDGlyph.Warning, PDRole.Fix,
            new PDButton(AccountBanner.Button, () => store.Windows.ShowSettings(SettingsPages.Accounts), AccountBanner.Tip, small: true)))])
            .Margin(12, 0, 12, 8);
    }

    private UIElement Bottom(Foot state) => state.Notice is { } notice
        ? UndoBar(store, notice)
        : state.Offline is { } offline ? new PDBanner(offline, PDGlyph.Offline, PDRole.Quiet).Margin(12, 0, 12, 8) : new Border();

    internal static PDUndo UndoBar(Store store, JustDismissed notice)
    {
        var undo = new PDUndo(notice.Text, JustDismissed.Tip, () => store.Undismiss(notice.Prs)).Margin(12, 0, 12, 8);
        var words = MainLook.Said(notice.Text, PDFont.Body).Margin(4, 0, 12);
        AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Polite);
        undo.Swap(undo.Children.Count - 1, words);
        return undo;
    }
}
