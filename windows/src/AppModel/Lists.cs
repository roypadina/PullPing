namespace PullPing;

/// <summary>What stands where a list would be.</summary>
/// <param name="Loading">With a turning sign instead of `Glyph`.</param>
internal sealed record EmptyState(string Title, string Text, string Glyph, LookRole Role, string Button = "", string ButtonTip = "", Act? Run = null, bool Loading = false)
{
    /// <summary>The panel's: no accounts, first load (or it failed), nothing needs me, nothing in this list. (Swift's `LookEmptyState`.)</summary>
    internal static EmptyState Panel(Store store, Filter filter, Scope scope)
    {
        if (store.Accounts.Count == 0) return new("Add your GitHub account", "Your pull requests, reviews and issues show up here.", Glyphs.Person, LookRole.News, "Add Account…", "Sign in with GitHub or a token, in Settings", Accounts(store));
        if (store.FirstSync.FirstOrDefault(scope.Covers) is { } first)
            return store.Offline || store.HasError ? new("Nothing to show yet", "PullPing keeps trying. The reason is above.", Glyphs.Offline, LookRole.Fix)
                : new($"Loading your {first.DisplayName} account", "", "", LookRole.Quiet, Loading: true);
        if (filter == Filter.NeedsMe && (store.Offline || store.ErrorAccounts.Any(scope.Covers))) return new("Nothing so far", "What PullPing has may be out of date. The reason is above.", Glyphs.Clock, LookRole.Quiet);
        if (filter == Filter.NeedsMe)
        {
            var waiting = store.PrsIn(scope, Filter.MyPRs).Count(x => LookRole.Of(x) == LookRole.Waiting);
            return new("All clear", waiting == 0 ? "Reviews to do and pull requests to fix or merge appear here."
                : $"{waiting} of your pull requests {(waiting == 1 ? "is" : "are")} waiting on others. You hear when it is your turn again.", Glyphs.Check, LookRole.Ready);
        }
        return new("Nothing here. All good!", filter switch
        {
            Filter.Issues => "Open issues you are part of, and issues in repositories you track, appear here.", Filter.Discussions => "Open discussions in your watched repositories appear here.", _ => "",
        }, Glyphs.Check, LookRole.Ready);
    }

    /// <summary>The main window's list. (Swift's `EmptyState`.)</summary>
    internal static EmptyState Main(Store store, Filter filter, Scope scope)
    {
        if (store.Accounts.Count == 0) return new("No Accounts", "Add a GitHub account to start tracking pull requests.", Glyphs.Person, LookRole.News, "Add Account…", "Sign in with GitHub or a token, in Settings", Accounts(store));
        if (store.FirstSync.Count > 0) return new($"Syncing {store.FirstSync[0].DisplayName}…", "", "", LookRole.Quiet, Loading: true);
        if (filter == Filter.NeedsMe)
        {
            var waiting = store.PrsIn(scope, Filter.MyPRs).Count(x => Attention.BucketOf(x) is Bucket.WaitingReview or Bucket.WaitingCI or Bucket.WaitingMerge);
            return new("Nothing Needs You", waiting == 0 ? "Reviews to do and your pull requests to fix or merge appear here." : $"{waiting} of your pull requests {(waiting == 1 ? "is" : "are")} waiting on others.", Glyphs.Check, LookRole.Ready);
        }
        return new("Nothing Here", filter switch
        {
            Filter.Issues => "Open issues you are part of, and issues in repositories you track, appear here.", Filter.Discussions => "Open discussions in your watched repositories appear here.",
            _ => $"Nothing in {filter.Title} right now.",
        }, filter.Glyph, LookRole.Quiet);
    }

    /// <summary>A list empty only because of the Repository choice: how much the other repositories hold, and the way back.</summary>
    /// <param name="hidden">What the list holds without the choice.</param>
    internal static EmptyState Repository(string repo, string row, int hidden, Action clear) => new($"Nothing in {repo}", $"{row} has {hidden} {(hidden == 1 ? "item" : "items")} in other repositories.", Glyphs.Folder, LookRole.News,
        "Show All Repositories", "Show every repository again", new("all-repos", clear));

    internal static EmptyState Search(string query) => new($"No Results for \u201C{query}\u201D", "Check the spelling or try a new search.", Glyphs.Search, LookRole.Quiet);

    /// <summary>The detail column.</summary>
    internal static readonly EmptyState NoSelection = new("No Selection", "Select a pull request to see its reviewers, checks and activity.", Glyphs.Pull, LookRole.Quiet);
    /// <summary>An activity row whose item is gone.</summary>
    internal static EmptyState NotTracked(Store store, ActivityEntry entry) => new("Not Tracked", $"PullPing no longer tracks {entry.Ref.InWords}.", Glyphs.Check, LookRole.Quiet, entry.Url is null ? "" : "Open in Browser", "Open it on GitHub",
        entry.Url is { } url ? new($"open|{url}", () => store.Windows.Open(url)) : null);

    internal static EmptyState NoActivity(Store store, ActivityFilter filter, string query, string? repo, Action showAll) =>
        query.Length > 0 ? Search(query)
        : repo is not null ? new($"No Activity in {repo}", "", Glyphs.Folder, LookRole.Quiet, "Show All Repositories", "Show every repository again", new("all-repos", () => store.RepoChoice = ""))
        : filter != ActivityFilter.All ? new($"No {filter.Title} Activity", "", Glyphs.Filter, LookRole.Quiet, "Show All", "Show every kind of activity again", new("all-activity", showAll))
        : new("No Activity", $"Every event PullPing sees appears here, notified or not, with every automation run. Kept for {store.Settings.ActivityDays} days.", Glyphs.Clock, LookRole.Quiet);

    private static Act Accounts(Store store) => new("accounts", () => store.Windows.ShowSettings(SettingsPages.Accounts));
}

/// <summary>"Work: Token rejected" with Fix in Settings…, above the lists.</summary>
internal sealed record AccountBanner(Guid Id, string Text)
{
    internal const string Button = "Fix in Settings…", Tip = "Sign in again or change the token, in Settings › Accounts";
    internal static ValueList<AccountBanner> All(Store store) => store.ErrorAccounts.Select(x => new AccountBanner(x.Id, $"{x.DisplayName}: {(store.Statuses.Find(x.Id) ?? AccountStatus.Ok).Word}")).ToValueList();
}

/// <summary>One account in the panel's header: "Work 3" and a dot when something is new, or a warning.</summary>
/// <param name="Problem">Its status in words; "" = none.</param>
internal sealed record AccountSegment(string Name, int Needs, bool IsNew, string Problem, bool Chosen, string Tip, string Spoken, Act Choose)
{
    /// <summary>"Work 3".</summary>
    internal string Title => Needs > 0 ? $"{Name} {Needs}" : Name;
    /// <summary>With one account there is no choice: the header shows this.</summary>
    internal static string Lone(Store store) => store.Accounts.Count == 0 ? "PullPing" : $"PullPing · {store.Accounts[0].DisplayName}";

    internal static ValueList<AccountSegment> All(Store store)
    {
        var chosen = store.PanelScope;
        AccountSegment One(string name, Scope scope)
        {
            var signal = store.SignalOf(scope);
            var problem = scope.Account is { } id && store.ErrorAccounts.Any(x => x.Id == id) ? store.Statuses.Find(id)?.Word ?? "" : "";
            return new(name, signal.Needs, signal.New > 0, problem, scope == chosen, string.Join(". ", new[] { scope.IsAll ? "Show all accounts" : $"Show {name} only", problem, signal.Spoken }.Where(x => x.Length > 0)),
                string.Join(", ", new[] { name, problem, signal.Spoken }.Where(x => x.Length > 0)), new($"scope|{scope.Key}", () => store.PanelAccount = scope.Key));
        }
        return [.. store.Settings.InboxLayout == InboxLayout.Unified ? new[] { One("All", Scope.All) } : [], .. store.Accounts.Select(x => One(x.DisplayName, new(x.Id)))];
    }
}

/// <summary>A filter chip: "7 Need Me".</summary>
/// <param name="Count">null while the first load runs: "0" would read as "found nothing".</param>
internal sealed record FilterChip(Filter Filter, string Words, int? Count, bool Chosen, bool IsNew, string Tip, string Spoken)
{
    /// <summary>In order, only the ones that are tracked. The chosen one is always shown; the rest that do not fit the line go behind More (`Menus.Filters`). At most `Most` on the line.</summary>
    internal static ValueList<FilterChip> All(Store store)
    {
        var scope = store.PanelScope;
        var map = store.SignalsIn(scope);  // counts and dots never follow the Repository choice
        var loading = store.FirstSync.Any(scope.Covers);
        return Shown(store).Select(x =>
        {
            var (count, signal) = (store.PrsIn(scope, x).Count, x.SignalOf(map));
            return new FilterChip(x, LookText.ChipWords(x, count), count == 0 && loading ? null : count, x == store.PanelFilter, signal.New > 0, $"Show {x.Title}{(signal.Spoken.Length == 0 ? "" : $": {signal.Spoken}")}",
                string.Join(", ", new[] { x.Title, $"{count} {(count == 1 ? "item" : "items")}", signal.Spoken }.Where(y => y.Length > 0)));
        }).ToValueList();
    }
    internal const int Most = 5;
    internal static ValueList<Filter> Shown(Store store) => RawValue.All<Filter>().RemoveAll(x => (x == Filter.Issues && !store.Settings.TrackIssues) || (x == Filter.Discussions && !store.Settings.TrackDiscussions));
    internal static string MoreTip(IEnumerable<FilterChip> hidden) => "More lists: " + string.Join(", ", hidden.Select(x => x.Filter.Title).Append("Repository"));
}

/// <summary>A titled part of a list, ready to draw. (`ListSection` is the same with the items themselves.)</summary>
/// <param name="Folded">A group that opens with a click ("3 waiting on others"): its line, role and icon are the next three.</param>
internal sealed record RowSection(string Title, ValueList<RowContent> Rows, bool Folded = false, string FoldLine = "", LookRole FoldRole = LookRole.Waiting, string FoldGlyph = "", bool FoldIsNew = false)
{
    /// <summary>"To Review (3)" in the main window.</summary>
    internal string Heading => $"{Title} ({Rows.Count})";
}

/// <summary>The panel's list. Selection, open rows and folds are the screen's.</summary>
internal static class PanelList
{
    /// <summary>Up to this many items in all, the groups start open: there is room, and nothing to hide.</summary>
    internal const int FewItems = 5;
    internal static bool StartsOpen(IReadOnlyList<RowSection> sections) => sections.Sum(x => x.Rows.Count) <= FewItems;

    /// <summary>The filter's sections, of the chosen repository or all; Needs Me adds what waits on others and what I reviewed, folded.</summary>
    internal static ValueList<ListSection> Sections(Store store, Scope scope, Filter filter, string? repo)
    {
        var main = filter.Sections(store.PrsIn(scope, filter, repo));
        if (filter != Filter.NeedsMe) return main;
        var listed = main.SelectMany(x => x.Prs).Select(x => x.Id).ToHashSet();  // one that waits and has news for me is above already: never twice, the arrows walk by id
        ListSection Rest(Filter from, string title) => new(title, (from.Sections(store.PrsIn(scope, from, repo)).FirstOrDefault(x => x.Title == title)?.Prs ?? []).RemoveAll(x => listed.Contains(x.Id)), true);
        return [.. main, .. new[] { Rest(Filter.MyPRs, "Waiting on Others"), Rest(Filter.Reviews, "Reviewed") }.Where(x => x.Prs.Count > 0)];
    }

    internal static ValueList<RowSection> Rows(Store store)
    {
        var (scope, filter, now) = (store.PanelScope, store.PanelFilter, store.Now);
        var sections = Sections(store, scope, filter, store.ActiveRepo(store.PanelRepoChoice, scope));
        var counting = store.Settings.BadgeReasons;
        var count = sections.Where(x => !x.Collapsed).Sum(x => x.Prs.Count);
        var first = filter == Filter.NeedsMe ? sections.FirstOrDefault(x => !x.Collapsed)?.Prs[0].Id : null;
        return sections.Select(section => new RowSection(section.Title, section.Prs.Select(pr => LookRow.Content(pr, scope.IsAll ? store.NameFor(pr) : null, counting, now) with
        {
            Size = LookRow.Size(pr, section.Collapsed ? int.MaxValue : count, counting),
            Step = pr.Id == first ? LookText.Step(pr, counting) : null,
            Agent = store.AgentStepOf(pr),
            Dismiss = store.DismissStepOf(pr),
        }).ToValueList(), section.Collapsed, LookText.Fold(section.Title, section.Prs.Count), section.Title == "Drafts" ? LookRole.Quiet : LookRole.Waiting,
            section.Title == "Drafts" ? Glyphs.Edit : section.Title == "Reviewed" ? Glyphs.Check : Glyphs.Clock, section.Collapsed && section.Prs.Any(x => Attention.IsNew(x, now)))).ToValueList();
    }

    /// <summary>Also above the groups: Needs Me is empty. null = the list has rows.</summary>
    internal static EmptyState? Empty(Store store)
    {
        var (scope, filter) = (store.PanelScope, store.PanelFilter);
        var repo = store.ActiveRepo(store.PanelRepoChoice, scope);
        var sections = Sections(store, scope, filter, repo);
        if (sections.Count > 0 && (filter != Filter.NeedsMe || sections.Any(x => !x.Collapsed))) return null;
        return repo is not null && sections.Count == 0 && Sections(store, scope, filter, null).Sum(x => x.Prs.Count) is > 0 and var hidden
            ? EmptyState.Repository(repo, filter.Title, hidden, () => store.PanelRepoChoice = "") : EmptyState.Panel(store, filter, scope);
    }

    /// <summary>The selection after a click: Ctrl adds or removes the row, Shift selects up to it, a plain click selects only it (and opens or closes its details).</summary>
    /// <param name="anchor">The row the last plain click or arrow landed on.</param>
    internal static ValueSet<string> Clicked(string id, bool ctrl, bool shift, ValueSet<string> selection, string? anchor, IReadOnlyList<string> rows) =>
        ctrl ? selection.Contains(id) ? selection.Remove(id) : selection.Add(id) : shift ? Range(anchor, id, rows) : [id];

    /// <summary>The rows from `from` (else only `to`) to `to`, either way round.</summary>
    internal static ValueSet<string> Range(string? from, string to, IReadOnlyList<string> rows)
    {
        var all = rows.ToValueList();
        if (all.IndexOf(to) is not (>= 0 and var b)) return [];
        var a = from is null ? b : all.IndexOf(from) is >= 0 and var i ? i : b;
        return all.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1).ToValueSet();
    }

    internal const string MoreTip = "More: Open Window, Pause Notifications, Settings, Quit", ShowAllTip = "Show every repository again";
    internal const string WindowTip = "Open the main window (Ctrl+1): every list, with reviewers, checks and history", ActivityTip = "What happened lately, in the main window";
}

/// <summary>A row of the main window's sidebar.</summary>
internal sealed record SidebarRow(SidebarItem Item, string Title, string Glyph, int Needs, bool IsNew, string Spoken);

/// <summary>"All Accounts", or one account.</summary>
/// <param name="Problem">In the tooltip of its warning; "" = none.</param>
/// <param name="IsNew">Something new inside; shown while the group is closed (open rows show their own).</param>
/// <param name="StartsOpen">All accounts together: the accounts below start closed.</param>
internal sealed record SidebarGroup(Scope Scope, string Title, Url? Picture, string Problem, bool IsOff, bool IsNew, bool StartsOpen, ValueList<SidebarRow> Rows)
{
    internal static ValueList<SidebarGroup> All(Store store)
    {
        var unified = store.Settings.InboxLayout == InboxLayout.Unified;
        ValueList<SidebarRow> Rows(Scope scope, ValueMap<Bucket, Signal> map)
        {
            var fresh = store.HasNewActivity(scope);
            // Issues and Discussions only while tracked; Muted & Dismissed only when it holds something.
            return
            [
                .. FilterChip.Shown(store).Where(x => x != Filter.MutedHidden || store.PrsIn(scope, x).Count > 0).Select(x =>
                {
                    var signal = x.SignalOf(map);
                    return new SidebarRow(new(scope, x), x.Title, x.Glyph, signal.Needs, signal.New > 0, signal.Spoken.Length == 0 ? x.Title : $"{x.Title}, {signal.Spoken}");
                }),
                new(new(scope, Filter.NeedsMe, true), "Activity", Glyphs.History, 0, fresh, fresh ? "Activity, new activity" : "Activity"),
            ];
        }
        var all = new List<SidebarGroup>();
        if (unified) all.Add(new(Scope.All, "All Accounts", null, "", false, false, true, Rows(Scope.All, store.SignalsIn(Scope.All))));
        foreach (var account in store.Accounts)
        {
            var scope = new Scope(account.Id);
            var map = store.SignalsIn(scope);
            all.Add(new(scope, account.DisplayName, account.AvatarURL, store.Statuses.Find(account.Id) is { IsError: true } status ? status.Word : "", !account.Enabled, map.Values.Any(x => x.New > 0), !unified, Rows(scope, map)));
        }
        return all.ToValueList();
    }
}

/// <summary>The main window's list.</summary>
internal static class MainList
{
    internal const string SearchHint = "Search all pull requests";

    /// <summary>The chosen row's sections; while searching, every row's items under their row's name.</summary>
    /// <param name="shown">
    /// The ids last shown for the same sidebar row (null: another row, or a search). Reading an item (a mention, a comment, a reminder) can end its reason: the selected
    /// row stays, in place, until the selection moves on, so it doesn't vanish under the pointer. Only rows that would still need me if unread: one whose reason
    /// ended on GitHub (approved, merged) goes.
    /// </param>
    internal static ValueList<ListSection> Sections(Store store, string query, IReadOnlyList<string>? shown = null)
    {
        var item = store.ListSelection;
        var repo = store.ActiveRepo(store.RepoChoice, item.Scope);
        var q = Text.TrimSpaces(query).ToLowerInvariant();
        if (q.Length > 0)
        {
            var hits = store.Prs.Where(x => item.Scope.Matches(x) && RepoFilter.Matches(x.Repo, repo) && $"{x.Repo} #{x.Number} {x.Title} {x.AuthorLogin}".ToLowerInvariant().Contains(q, StringComparison.Ordinal)).ToLookup(Filter.Home);
            return RawValue.All<Filter>().Where(hits.Contains).Select(x => new ListSection(x.Title, hits[x].ToValueList())).ToValueList();
        }
        var sections = item.Filter.Sections(store.PrsIn(item.Scope, item.Filter, repo));
        if (item.Filter != Filter.NeedsMe || shown is null) return sections;
        var kept = store.SelectedIDs.Select(x => store.Tracked.Prs.Find(x)).OfType<TrackedPR>()
            .Where(x => shown.Contains(x.Id) && item.Scope.Matches(x) && RepoFilter.Matches(x.Repo, repo) && item.Filter.Matches(x with { LastReadAt = null }, store.Settings.BadgeReasons)).ToList();
        return item.Filter.Sections(Attention.Keeping([.. sections.SelectMany(x => x.Prs)], kept, shown));
    }

    internal static ValueList<RowSection> Rows(Store store, IReadOnlyList<ListSection> sections)
    {
        var all = store.ListSelection.Scope.IsAll;
        return sections.Select(section => new RowSection(section.Title, section.Prs.Select(pr => LookRow.Content(pr, all ? store.NameFor(pr) : null, store.Settings.BadgeReasons, store.Now) with
        {
            Size = RowSize.Dense, Dismiss = store.DismissStepOf(pr),
        }).ToValueList(), section.Collapsed, FoldIsNew: section.Collapsed && section.Prs.Any(x => Attention.IsNew(x, store.Now)))).ToValueList();
    }

    /// <summary>For a list without rows.</summary>
    internal static EmptyState Empty(Store store, string query)
    {
        var item = store.ListSelection;
        if (query.Length > 0) return EmptyState.Search(query);
        return store.ActiveRepo(store.RepoChoice, item.Scope) is { } repo && store.PrsIn(item.Scope, item.Filter).Count is > 0 and var hidden
            ? EmptyState.Repository(repo, item.Filter.Title, hidden, () => store.RepoChoice = "") : EmptyState.Main(store, item.Filter, item.Scope);
    }

    /// <summary>The bar above the list while a repository is chosen; null = all.</summary>
    internal static string? RepoBar(Store store) => store.ActiveRepo(store.RepoChoice, store.ListSelection.Scope) is { } repo ? $"Showing {repo} only" : null;
}
