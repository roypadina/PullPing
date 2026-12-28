using System.Globalization;

namespace PullPing;

/// <summary>A line with a pill at its end: a reviewer, a team, a check.</summary>
/// <param name="Link">A check's page; only http and https.</param>
internal sealed record DetailLine(string Name, Chip Chip, Url? Link = null);

/// <summary>A line about an agent with its buttons.</summary>
internal sealed record AgentLine(string Text, string Tip, ValueList<(string Title, string Tip, Act Run)> Buttons);

/// <summary>One event in an item's history.</summary>
/// <param name="Own">My own: grey.</param>
internal sealed record EventLine(string Id, string Line, string Summary, string Age, string Glyph, LookRole Role, bool Own, Url? Link);

/// <summary>The detail column for one item. (Swift's `PRDetailView`.)</summary>
internal sealed record ItemDetail(string Id, LookKind Kind, string Repo, Url RepoPage, int Number, string Title, string Author, string? LastWord, string? Turn, ValueList<Chip> Chips)
{
    /// <summary>null: not a pull request, so there are no such sections.</summary>
    internal ValueList<DetailLine>? Reviewers { get; init; }
    internal ValueList<DetailLine>? Checks { get; init; }
    /// <summary>Agent Hooks, Agent Session, Waiting to Start, Agent Draft: only the ones with lines.</summary>
    internal ValueList<(string Title, ValueList<AgentLine> Lines)> Agent { get; init; } = [];
    /// <summary>Newest first; empty: "No activity yet".</summary>
    internal ValueList<EventLine> Events { get; init; } = [];
    internal required string ReadTitle { get; init; }
    internal required string ReadTip { get; init; }
    internal required DismissStep Dismiss { get; init; }

    internal static ItemDetail Of(Store store, TrackedPR pr)
    {
        var now = store.Now;
        var unread = Attention.Unread(pr) > 0;
        var chips = pr.ChipsAt(now);
        // My pull requests' status chip already says conflicts, behind or ready.
        if (pr.State == PRState.Open && !pr.Roles.Contains(Role.Author) && DetailText.MergeChip(pr.MergeState) is { } merge) chips = chips.Add(merge);
        return new(pr.Id, pr.Kind, pr.Repo, new($"https://github.com/{pr.Repo}"), pr.Number, pr.Title, $"by @{pr.AuthorLogin}",
            pr.State == PRState.Open && pr.LastWord is { Login.Length: > 0 } word ? $"@{word.Login} wrote last, {Ages.RelativeAge(word.At, now)}" : null,
            Attention.NeedReasonOf(pr, store.Settings.BadgeReasons) is { } reason ? $"Your turn: {reason.PanelTitle}" : null, chips)
        {
            Reviewers = !pr.IsPullRequest ? null : [.. pr.Reviewers.Select(x => new DetailLine($"@{x.Login}", DetailText.ReviewChip(x, pr.HeadOID))), .. pr.RequestedTeams.Select(x => new DetailLine($"team/{x}", new("Requested", Glyphs.Clock, LookRole.Turn)))],
            Checks = !pr.IsPullRequest ? null : pr.Checks.Select(x => new DetailLine(x.Name, DetailText.CheckChip(x.State), x.Url is { Scheme: "http" or "https" } ? x.Url : null)).ToValueList(),
            Agent = DetailText.AgentSections(store, pr),
            Events = pr.Events.Reverse().Select(x => new EventLine(x.Id, x.Line, x.Summary, Ages.ShortAge(x.At, now), x.Kind.Glyph, x.IsOwn ? LookRole.Quiet : x.Kind.Role, x.IsOwn, x.Url)).ToValueList(),
            ReadTitle = store.ReadTitle([pr.Id]), ReadTip = Shortcuts.Tip(unread ? "Mark as read" : "Mark as unread", Command.ToggleRead),
            Dismiss = store.DismissStepOf(pr) with { Tip = store.DismissHelp([pr.Id], Shortcuts.Keys(Command.Dismiss)) },
        };
    }
}

/// <summary>The detail column with two or more selected: what they need, and actions for all of them.</summary>
internal sealed record SelectionDetail(string Title, string Breakdown, string ReadTitle, string ReadTip, string DismissTitle, string DismissTip)
{
    internal static SelectionDetail Of(Store store)
    {
        var ids = store.SelectedIDs;
        return new($"{ids.Count} Items Selected", Attention.Breakdown([.. ids.Select(x => store.Tracked.Prs.Find(x)).OfType<TrackedPR>()], store.Settings.BadgeReasons), store.ReadTitle(ids),
            Shortcuts.Tip(store.AnyUnread(ids) ? "Mark them as read" : "Mark them as unread", Command.ToggleRead), store.DismissTitle(ids), store.DismissHelp(ids, Shortcuts.Keys(Command.Dismiss)));
    }
}

/// <summary>The Remind Me dialog.</summary>
internal static class RemindText
{
    internal static string Title(Store store, ValueSet<string> ids)
    {
        var prs = ids.Select(x => store.Tracked.Prs.Find(x)).OfType<TrackedPR>().ToList();
        return prs.Count == 1 ? $"Remind me about \u201C{prs[0].Title}\u201D" : $"Remind me about {prs.Count} items";
    }
    internal static bool HasReminder(Store store, ValueSet<string> ids) => ids.Any(x => store.Tracked.Prs.Find(x)?.RemindAt is not null);
    /// <summary>The item's own reminder, else tomorrow at nine; never in the past. So R, then Enter = tomorrow 9:00.</summary>
    internal static DateTimeOffset Proposed(Store store, ValueSet<string> ids)
    {
        var now = store.Clock.Now;
        var at = (ids.Count == 1 ? store.Tracked.Prs.Find(ids.First())?.RemindAt : null) ?? Ages.TomorrowAtNine(now);
        return at > now ? at : now;
    }
}

internal static class DetailText
{
    internal const string OpenTip = "Open it on GitHub (Ctrl+Shift+O)", OpenSeveralTip = "Open them on GitHub (Ctrl+Shift+O)", MoreTip = "More: Remind Me, Mute, Snooze, Stop Tracking", RepoTip = "Open the repository on GitHub", NoReviewers = "No reviewers", NoChecks = "No checks", NoEvents = "No activity yet";

    internal static Chip ReviewChip(ReviewSummary r, string head)
    {
        // An older commit than the head: the review predates the latest push.
        var on = r.CommitOID is { } commit && commit != head && !r.Requested ? $" on {Text.Prefix(commit, 7)}" : "";
        var chip = r.Requested ? new Chip("Requested", Glyphs.Clock, LookRole.Turn) : r.State switch
        {
            "APPROVED" => new("Approved", Glyphs.Check, LookRole.Ready),
            "CHANGES_REQUESTED" => new("Changes requested", Glyphs.Important, LookRole.Fix),
            "DISMISSED" => new("Dismissed", Glyphs.Remove),
            _ => new("Commented", Glyphs.Chat),
        };
        return chip with { Text = chip.Text + on };
    }

    internal static Chip CheckChip(CIState state) => state switch
    {
        CIState.Success => new("Passed", Glyphs.Check, LookRole.Ready),
        CIState.Failure => new("Failed", Glyphs.Failed, LookRole.Fix),
        CIState.Pending => new("Running", Glyphs.Refresh, LookRole.Turn),
        _ => new("No status", Glyphs.Remove),
    };

    /// <summary>GitHub's `mergeStateStatus`; UNKNOWN, HAS_HOOKS and DRAFT stay hidden.</summary>
    internal static Chip? MergeChip(string state) => state switch
    {
        "CLEAN" => new("Ready to merge", Glyphs.Check, LookRole.Ready),
        "BLOCKED" => new("Blocked", Glyphs.Shield),
        "BEHIND" => new("Behind base", Glyphs.Download),
        "DIRTY" => new("Conflicts", Glyphs.Warning, LookRole.Fix),
        "UNSTABLE" => new("Unstable", Glyphs.Important, LookRole.Turn),
        _ => null,
    };

    /// <summary>A found session's tooltip: its title, where it started, whether it may be open.</summary>
    internal static string FoundTip(SessionCandidate found) => string.Join(" · ", new[]
    {
        found.Title.Length == 0 ? null : $"\u201C{found.Title}\u201D", $"Launched in {AutomationsText.Shortened(found.LaunchDir)}", found.IsWeak ? "It only mentions this one" : $"Found by {found.Tier}",
        found.MayBeOpen ? "May be open in another terminal" : null,
    }.OfType<string>());

    internal static ValueList<(string Title, ValueList<AgentLine> Lines)> AgentSections(Store store, TrackedPR pr)
    {
        var sections = new List<(string, ValueList<AgentLine>)>();
        void Add(string title, params ValueList<AgentLine> lines) { if (lines.Count > 0) sections.Add((title, lines)); }
        Add("Agent Hooks", store.AutomationsFor(pr).Where(x => x.IsHook).Select(x => new AgentLine(AutomationsText.Line(x), "",
            [("Remove", "Remove this hook: it no longer prompts the agent", new($"unhook|{x.Id}", () => store.RemoveAutomation(x.Id)))])).ToValueList());
        if (store.LinkFor(pr) is { } link)
            Add("Agent Session", new AgentLine(AutomationsText.Line(link, store.Now, pr: false), "", [("Remove", "Forget this link: the session itself stays", new($"unlink|{link.SessionID}", () => store.RemoveLink(link)))]));
        else if (store.HandlerShownFor(pr) && store.AutomationFile.FindSessions && store.FoundSession(pr) is { } found)
            Add("Agent Session", new AgentLine($"{(found.IsWeak ? "Mentioned in" : "Earlier session:")} {found.Agent.Raw()} {found.ShownName}, {Ages.RelativeAge(found.ModifiedAt, store.Now)}", FoundTip(found),
                [("Resume", $"Resume this {found.Agent.Title} session, in {store.AutomationFile.DefaultTarget.Name}", new($"resume|{found.SessionID}|{pr.Id}", () => store.ResumeFound(found, pr.Id, null)))]));
        Add("Waiting to Start", store.DelayedOn(pr.Id).Select(x => new AgentLine(x.Text, "",
            [("Run Now", "Start it now instead of waiting", new($"now|{x.Id}", () => store.RunDelayed(x.Id))), ("Cancel", AgentStep.CancelTip, new($"cancel|{x.Id}", () => store.CancelDelayed(x.Id)))])).ToValueList());
        // A pop-up can be dismissed: the latest background run and its draft stay reachable here (7 days).
        if (store.BackgroundRunOf(pr) is { } run && store.Now.Since(run.At) < 7 * 86_400) Add("Agent Draft", DraftText.Line(store, run));
        return sections.ToValueList();
    }
}

internal enum ActivityFilter { All, NeedsMe, Mine, Reviews, Runs }

/// <summary>One line of the activity log.</summary>
/// <param name="Index">Into `Store.Activity`, which is oldest first; it shifts when the log is compacted.</param>
/// <param name="Tip">The error or the summary, whole.</param>
/// <param name="Quiet">"Not shown: muted"; null = nothing to say.</param>
internal sealed record ActivityRow(int Index, string Title, string Time, string Detail, string Tip, string Glyph, LookRole Role, ValueList<Chip> Chips, string? Quiet);

internal sealed record ActivityDay(string Title, ValueList<ActivityRow> Rows);

/// <summary>Main window, Activity: what PullPing saw and did, newest first, entries since the last visit under New, the rest by day.</summary>
internal static class ActivityList
{
    internal const string SearchHint = "Search activity";

    extension(ActivityFilter filter)
    {
        internal string Title => filter switch { ActivityFilter.All => "All", ActivityFilter.NeedsMe => "Needs Me", ActivityFilter.Mine => "My PRs", ActivityFilter.Reviews => "Reviews", _ => "Runs" };
    }

    /// <param name="seenAt">`Store.ActivitySeenAt` when the feed opened: what counts as new while it stays open.</param>
    internal static ValueList<ActivityDay> Days(Store store, ActivityFilter filter, string query, DateTimeOffset seenAt)
    {
        var scope = store.ListSelection.Scope;
        var repo = store.ActiveRepo(store.RepoChoice, scope);
        var q = Text.TrimSpaces(query).ToLowerInvariant();
        bool Fits(ActivityEntry e)
        {
            var pr = e.PrID is { } id ? store.Tracked.Prs.Find(id) : null;
            return filter switch
            {
                ActivityFilter.All => true,
                ActivityFilter.NeedsMe => e.Need is not null,
                ActivityFilter.Mine => pr?.Roles.Contains(Role.Author) == true,
                ActivityFilter.Reviews => e.Need is NeedReason.ToReview or NeedReason.ReReview or NeedReason.TeamToReview || (pr is not null && Filter.Home(pr) == Filter.Reviews),
                _ => e.Kind != ActivityEntry.Kinds.Event,
            };
        }
        var rows = store.Activity.Index().Reverse().Where(x => scope.Matches(x.Item) && RepoFilter.Matches(x.Item.Repo, repo) && Fits(x.Item)
            && (q.Length == 0 || $"{x.Item.Repo} #{x.Item.Number} {x.Item.Title} {x.Item.Actor} {x.Item.Automation}".ToLowerInvariant().Contains(q, StringComparison.Ordinal))).ToList();
        ValueList<ActivityRow> Lines(IEnumerable<(int Index, ActivityEntry Item)> some) => some.Select(x => Row(store, x.Index, x.Item)).ToValueList();
        var fresh = rows.Where(x => x.Item.At > seenAt).ToList();
        return
        [
            .. fresh.Count > 0 ? new[] { new ActivityDay("New", Lines(fresh)) } : [],
            .. rows.Where(x => x.Item.At <= seenAt).GroupBy(x => x.Item.At.ToLocalTime().Date).OrderByDescending(x => x.Key).Select(x => new ActivityDay(DayTitle(x.Key, store.Clock.Now), Lines(x))),
        ];
    }

    /// <summary>"Today", "Yesterday", "Friday, October 30".</summary>
    internal static string DayTitle(DateTime day, DateTimeOffset now)
    {
        var today = now.ToLocalTime().Date;
        return day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : day.ToString("dddd, MMMM d", CultureInfo.InvariantCulture);
    }

    private static ActivityRow Row(Store store, int index, ActivityEntry e)
    {
        var chips = new List<Chip>();
        if (e.Kind != ActivityEntry.Kinds.Event)
            chips.Add(e.Ok switch { false => new(e.What, Glyphs.Failed, LookRole.Fix), null => new(e.What, Glyphs.Info, LookRole.Turn), _ => new(e.What, Glyphs.Run, LookRole.Ready) });
        else
        {
            if (e.Quiet is null && e.Panel != ActivityEntry.Panels.NotShown) chips.Add(new("Notified", Glyphs.Bell, LookRole.Turn));
            if (e.Phone == true) chips.Add(new("Phone", Glyphs.Send));
        }
        if (store.MultiAccount) chips.Add(new(e.AccountID is { } id && store.AccountOf(id) is { } account ? account.DisplayName : $"@{e.Account}", Glyphs.Person));
        // Why an event that asked something of me stayed quiet; nothing for what never notifies.
        var quiet = e.Quiet is null or ActivityEntry.Quiets.Own or ActivityEntry.Quiets.ActivityOnly or ActivityEntry.Quiets.StyleOff ? null : $"Not shown: {e.Quiet.Value.Label}";
        var (glyph, role) = e.Kind == ActivityEntry.Kinds.Event ? (e.Event?.Glyph ?? Glyphs.Bell, e.Quiet is null ? e.Event?.Role ?? LookRole.Quiet : LookRole.Quiet)
            : (e.Kind == ActivityEntry.Kinds.Handler ? Glyphs.Keyboard : Glyphs.Run, e.Ok switch { false => LookRole.Fix, null => LookRole.Turn, _ => LookRole.Ready });
        return new(index, e.Title, Ages.Time(e.At), Detail(e), e.Error ?? e.Summary ?? "", glyph, role, chips.ToValueList(), quiet);
    }

    /// <summary>Events: "octo-org/widgets #12 · alice approved · Looks good". Runs: the error, else the event that started it.</summary>
    internal static string Detail(ActivityEntry e)
    {
        if (e.PrID is null) return e.Summary ?? "";  // a setting the command line changed
        var item = e.Ref.InWords;
        if (e.Kind != ActivityEntry.Kinds.Event) return (e.Error ?? e.Event?.Label) is { } text ? $"{item} · {text}" : item;
        var line = e.Event is { } kind ? e.Actor is null or "" or "CI" ? kind.Verb : $"{e.Actor} {kind.Verb}" : e.What;
        return string.Join(" · ", new[] { item, line, e.Summary }.OfType<string>());
    }

    /// <summary>A tracked item as the lists open it (it is read then); one no longer tracked by its address.</summary>
    internal static void Open(Store store, int index)
    {
        if (index < 0 || index >= store.Activity.Count) return;
        var e = store.Activity[index];
        if (e.PrID is { } id && store.Tracked.Prs.ContainsKey(id)) store.Open(id);
        else if (e.Url is { } url) store.Windows.Open(url);
    }

    /// <summary>A row's right-click menu, on the selected rows.</summary>
    internal static ValueList<MenuEntry> Menu(Store store, IReadOnlyList<int> rows)
    {
        var entries = rows.Order().Where(x => x >= 0 && x < store.Activity.Count).Select(x => (Index: x, Entry: store.Activity[x])).ToList();
        if (entries.Count == 0) return [];
        var key = string.Join(",", entries.Select(x => x.Index));
        return
        [
            new("Open in Browser", new($"open|{key}", () => { foreach (var x in entries) Open(store, x.Index); })),
            .. entries.Count == 1 && entries[0].Entry.RunID is { } run && store.DraftOf(run) is not null ? new MenuEntry[] { new("Review Draft…", new($"draft|{run}", () => store.Windows.ShowDraft(run))) } : [],
            new("Copy Link", new($"copy|{key}", () => store.Windows.Copy(string.Join("\n", entries.Select(x => x.Entry.Url?.Text).OfType<string>())))),
        ];
    }
}

/// <summary>The draft window's words, and the detail column's line about a background run. (Swift: `DraftView`, `AgentDraftRow`.)</summary>
internal static class DraftText
{
    internal const string DiscardTip = "Delete this draft: nothing was posted", SessionTip = "Resume the agent's session in a terminal, without a prompt", OpenTip = "Open it in the browser", CopyTip = "Copy the summary (Enter)";
    internal const string Changed = "The pull request changed since this draft.", RunAgain = "Run Again", RunAgainTip = "A new background review at the current commit";
    internal const string DiscardTitle = "Discard this draft?", Gone = "The draft is gone: discarded, posted, or older than 7 days.", GoneTitle = "No draft";

    extension(BackgroundDraft draft)
    {
        private bool Triage => draft.Action == BackgroundAction.Triage;
        /// <summary>Of a triage draft.</summary>
        private string ItemNoun => draft.IsDiscussion ? "discussion" : "issue";

        internal string WindowTitle => draft.Action switch { BackgroundAction.Review => "Review Draft", BackgroundAction.Triage => draft.IsDiscussion ? "Reply Draft" : "Triage Draft", _ => "Summary" };
        internal string Heading => $"{draft.Repo} #{draft.Number} · {draft.Title}";
        internal string Byline(DateTimeOffset now) => $"Drafted by {draft.Agent.Title}{(draft.Triage ? "" : $" · at commit {Text.Prefix(draft.Head, 7)}")} · {Ages.RelativeAge(draft.CreatedAt, now)}";
        /// <summary>Not cloned, diff cut (a warning), discussion cut.</summary>
        internal ValueList<(string Text, bool Warning)> Notes
        {
            get
            {
                var notes = new List<(string, bool)>();
                if (draft.NotCloned) notes.Add((draft.Triage ? $"Not cloned on this PC: drafted from the {draft.ItemNoun} only." : "Not cloned on this PC: drafted from the diff and the discussion only.", false));
                if (draft.DiffCut is { } diff) notes.Add(((Size(diff.Kept) == Size(diff.Total) ? "Part of the diff is missing: a file too large for GitHub's list."
                    : $"The diff was cut: the agent saw {Size(diff.Kept)} of {Size(diff.Total)}.") + " Read the rest on GitHub before you approve.", true));
                if (draft.DiscussionCut is { } talk) notes.Add(($"The discussion was cut: the agent saw {Size(talk.Kept)} of {Size(talk.Total)}.", false));
                return notes.ToValueList();
            }
        }
        /// <summary>The kind of issue and the suggested labels, or what the discussion asks; not posted. "" on the others.</summary>
        internal string TriageSummary => draft.Triage ? draft.Summary : "";
        internal string TextName => draft.Triage ? "Reply text" : "Review text";
        /// <summary>A summary: what is shown and copied.</summary>
        internal string SummaryText => draft.Body.Length == 0 ? draft.Summary : draft.Body;

        internal string PostTip(string? refusal) => refusal ?? (draft.Triage ? $"Posts a comment {(draft.IsDiscussion ? "in" : "on")} the {draft.ItemNoun} as @{draft.Login}" : $"Posts on GitHub as @{draft.Login}, at commit {Text.Prefix(draft.Head, 7)}");
        internal string FirstPostTitle => $"Post as @{draft.Login}?";
        internal string FirstPostText => $"PullPing will post this as @{draft.Login}. Until now PullPing only read from GitHub.";
        internal string DiscardText => $"The agent's {draft.Result} is deleted. Its session stays and Open Session in Recent Runs still finds it.";
    }

    internal static string PostTitle(DraftPost.Event e) => e switch { DraftPost.Event.Comment => "Post Comment", DraftPost.Event.RequestChanges => "Request Changes", _ => "Approve Pull Request" };
    /// <summary>Enter posts a comment only: it never approves or requests changes.</summary>
    internal static bool EnterPosts(DraftPost.Event e) => e == DraftPost.Event.Comment;

    /// <summary>The item's head commit now; the draft's while it is not known.</summary>
    internal static string Head(Store store, BackgroundDraft draft) => store.Tracked.Prs.Find(draft.PrID) is { HeadOID.Length: > 0 } pr ? pr.HeadOID : draft.Head;

    /// <summary>Why it can't be posted as it stands in the window; null = it can. `Store.PostDraft` asks again.</summary>
    internal static string? Refusal(Store store, BackgroundDraft draft, string text, DraftPost.Event e)
    {
        if (draft.Action == BackgroundAction.Summarize) return null;
        if (DraftPost.AccountFor(draft.AccountID, store.Accounts) is { IsReadOnly: true } account) return DraftPost.ReadOnlyRefusal(account.Login);
        return DraftPost.Refusal(e, text, draft.Head, Head(store, draft), (store.Tracked.Prs.Find(draft.PrID)?.State ?? PRState.Open) == PRState.Open, draft.Action == BackgroundAction.Triage);
    }

    /// <summary>"12 KB", "1.4 MB", in thousands, as the Mac says it.</summary>
    internal static string Size(int bytes) => bytes < 1000 ? $"{bytes} bytes" : bytes < 1_000_000 ? $"{Math.Round(bytes / 1e3).ToString(CultureInfo.CurrentCulture)} KB" : $"{Math.Round(bytes / 1e6, 1).ToString(CultureInfo.CurrentCulture)} MB";

    /// <summary>"Review draft by Claude · suggests request changes · 4 min ago", "Review in Background · running · 1 min ago", or the run's detail.</summary>
    internal static AgentLine Line(Store store, RunRecord run)
    {
        var draft = run.RunID is { } id ? store.DraftOf(id) : null;
        var age = Ages.RelativeAge(run.At, store.Now);
        var active = run.Status?.IsActive == true;
        var title = run.Background?.TitleFor(store.Tracked.Prs.Find(run.PrID)?.IsDiscussion == true) ?? "";
        var text = draft?.Action switch
        {
            BackgroundAction.Review => $"Review draft by {draft.Agent.Title} · suggests {draft.Verdict.Phrase} · {age}",
            BackgroundAction.Triage => $"{(draft.IsDiscussion ? "Reply" : "Triage")} draft by {draft.Agent.Title} · {age}",
            BackgroundAction.Summarize => $"Summary · {draft.Summary}",
            _ => $"{title} · {(active ? run.Status!.Value.Word : run.Detail)} · {age}",
        };
        ValueList<(string, string, Act)> buttons = run.RunID is not { } runID ? []
            : active ? [("Cancel", "Stop this background run", new($"cancel|{runID}", () => store.CancelBackground(runID)))]
            : draft is not null ? [(draft.Action == BackgroundAction.Summarize ? "Show Summary…" : "Review Draft…", draft.Action == BackgroundAction.Summarize ? "Read the agent's summary" : "Read, edit and post the agent's draft: nothing is posted yet",
                new($"draft|{runID}", () => store.Windows.ShowDraft(runID)))]
            : run.SessionID is not null ? [("Open Session", SessionTip, new($"session|{runID}", () => store.OpenBackgroundSession(runID)))] : [];
        return new(text, run.Detail, buttons);
    }
}
