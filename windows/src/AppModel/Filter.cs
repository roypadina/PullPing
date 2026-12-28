namespace PullPing;

/// <summary>
/// Sidebar rows and panel filters: whose turn it is. Needs Me gathers the items that need me from the other rows; every item lives in one of
/// the others (`Home`). Dismissed items show only under Muted &amp; Dismissed. The raw words are stored (panel filter); an unknown one falls
/// back to Needs Me.
/// </summary>
internal enum Filter { NeedsMe, MyPRs, Reviews, Issues, Discussions, Watching, Closed, MutedHidden }

internal static class FilterText
{
    extension(Filter filter)
    {
        internal string Title => filter switch
        {
            Filter.NeedsMe => "Needs Me",
            Filter.MyPRs => "My Pull Requests",
            Filter.Reviews => "Reviews",
            Filter.Issues => "Issues",
            Filter.Discussions => "Discussions",
            Filter.Watching => "Watching",
            Filter.Closed => "Closed",
            _ => "Muted & Dismissed",
        };

        internal string Glyph => filter switch
        {
            Filter.NeedsMe => Glyphs.Inbox,
            Filter.MyPRs => Glyphs.Person,
            Filter.Reviews => Glyphs.Eye,
            Filter.Issues => Glyphs.Issue,
            Filter.Discussions => Glyphs.Chat,
            Filter.Watching => Glyphs.Chats,
            Filter.Closed => Glyphs.Box,
            _ => Glyphs.BellOff,
        };

        /// <summary>The row an item lives in: its bucket's area, or Muted &amp; Dismissed while dismissed. Never Needs Me.</summary>
        internal static Filter Home(TrackedPR pr) => pr.Hidden ? Filter.MutedHidden : Attention.BucketOf(pr) switch
        {
            Bucket.Fix or Bucket.Merge or Bucket.WaitingReview or Bucket.WaitingCI or Bucket.WaitingMerge or Bucket.Draft => Filter.MyPRs,
            Bucket.Review or Bucket.ReReview or Bucket.TeamReview or Bucket.Reviewed => Filter.Reviews,
            Bucket.IssueAssigned or Bucket.IssueMine or Bucket.IssueWatched or Bucket.IssueMentioned => Filter.Issues,
            Bucket.DiscussionMine or Bucket.DiscussionPart or Bucket.DiscussionWatched => Filter.Discussions,
            Bucket.Watching => Filter.Watching,
            _ => Filter.Closed,
        };

        /// <param name="counting">The reasons that count (Settings, System Tray), for Needs Me.</param>
        internal bool Matches(TrackedPR pr, IReadOnlySet<NeedReason> counting) => filter switch
        {
            Filter.NeedsMe => Attention.NeedReasonOf(pr, counting) is not null,
            Filter.MutedHidden => pr.Muted || pr.Hidden,
            _ => Filter.Home(pr) == filter,
        };

        /// <summary>
        /// The row's number and dot from a scope's `Store.Signals` map. The number counts only the row's "your turn" sections (Waiting on Others,
        /// Reviewed and the rest never count); the dot covers every item the row lists, so Needs Me's is `NewNeeds`. Muted &amp; Dismissed has neither.
        /// (Swift's `signal(_:)`.)
        /// </summary>
        internal Signal SignalOf(IReadOnlyDictionary<Bucket, Signal> map)
        {
            Signal Sum(params ReadOnlySpan<Bucket> buckets)
            {
                var sum = new Signal();
                foreach (var bucket in buckets) if (map.TryGetValue(bucket, out var one)) sum += one;
                return sum;
            }
            switch (filter)
            {
                case Filter.NeedsMe:
                    var all = Sum([.. RawValue.All<Bucket>()]);
                    return new(all.Needs, all.NewNeeds);
                case Filter.MyPRs:
                    return new(Sum(Bucket.Fix, Bucket.Merge).Needs, Sum(Bucket.Fix, Bucket.Merge, Bucket.WaitingReview, Bucket.WaitingCI, Bucket.WaitingMerge, Bucket.Draft).New);
                case Filter.Reviews:
                    return new(Sum(Bucket.Review, Bucket.ReReview, Bucket.TeamReview).Needs, Sum(Bucket.Review, Bucket.ReReview, Bucket.TeamReview, Bucket.Reviewed).New);
                case Filter.Issues:
                    var issues = Sum(Bucket.IssueAssigned, Bucket.IssueMine, Bucket.IssueWatched, Bucket.IssueMentioned);
                    return new(issues.Needs, issues.New);
                case Filter.Discussions:
                    var talks = Sum(Bucket.DiscussionMine, Bucket.DiscussionPart, Bucket.DiscussionWatched);
                    return new(talks.Needs, talks.New);
                case Filter.Watching: return new(New: Sum(Bucket.Watching).New);
                case Filter.Closed: return new(New: Sum(Bucket.Closed).New);
                default: return new();
            }
        }

        /// <summary>
        /// The list's sections in order, empty ones dropped. `prs` come in `Attention.Sorted` order; sections that are not somebody's queue (Waiting on
        /// Others, Reviewed, Watching, Closed…) are sorted again by latest activity.
        /// </summary>
        internal ValueList<ListSection> Sections(IReadOnlyList<TrackedPR> prs)
        {
            string By(TrackedPR pr)
            {
                var bucket = Attention.BucketOf(pr);
                switch (filter)
                {
                    case Filter.NeedsMe:
                        if (bucket is Bucket.Review or Bucket.ReReview or Bucket.TeamReview) return "To Review";
                        if (Attention.NeedReasonOf(pr) == NeedReason.WaitingReply) return "Waiting for My Reply";  // no unread reason is left
                        if (bucket == Bucket.IssueWatched) return "Issues in Watched Repositories";  // by bucket: reading it doesn't move the row
                        return pr.IsPullRequest && pr.Roles.Contains(Role.Author) ? "Your Pull Requests" : "Mentions, Assigned & Reminders";
                    case Filter.MyPRs: return bucket is Bucket.Fix or Bucket.Merge ? "Your Turn" : bucket == Bucket.Draft ? "Drafts" : "Waiting on Others";
                    case Filter.Reviews: return bucket is Bucket.Review or Bucket.ReReview ? "Needs Your Review" : bucket == Bucket.TeamReview ? "Team Requests" : "Reviewed";
                    case Filter.Issues:
                        return bucket == Bucket.IssueAssigned ? "Assigned to Me" : bucket == Bucket.IssueMine ? "Opened by Me" : bucket == Bucket.IssueWatched ? "In Watched Repositories" : "Mentioned";
                    case Filter.Discussions: return bucket == Bucket.DiscussionMine ? "Started by Me" : bucket == Bucket.DiscussionPart ? "Taking Part" : "In Watched Repositories";
                    case Filter.Watching: return pr.IsListOnly ? "In Watched Repositories" : "";
                    case Filter.Closed: return "";
                    default: return pr.Hidden ? "Dismissed" : "Muted";
                }
            }
            string[] order = filter switch
            {
                Filter.NeedsMe => ["To Review", "Your Pull Requests", "Mentions, Assigned & Reminders", "Issues in Watched Repositories", "Waiting for My Reply"],
                Filter.MyPRs => ["Your Turn", "Waiting on Others", "Drafts"],
                Filter.Reviews => ["Needs Your Review", "Team Requests", "Reviewed"],
                Filter.Issues => ["Assigned to Me", "Opened by Me", "In Watched Repositories", "Mentioned"],
                Filter.Discussions => ["Started by Me", "Taking Part", "In Watched Repositories"],
                Filter.Watching => ["", "In Watched Repositories"],
                Filter.Closed => [""],
                _ => ["Muted", "Dismissed"],
            };
            bool Queue(string title) => title is "To Review" or "Your Pull Requests" or "Mentions, Assigned & Reminders" or "Your Turn" or "Needs Your Review" or "Team Requests"
                or "Assigned to Me" or "Opened by Me" or "Mentioned" or "Issues in Watched Repositories" or "Waiting for My Reply" or "Started by Me" or "Taking Part"
                || (filter == Filter.Issues && title == "In Watched Repositories");
            var grouped = prs.ToLookup(By);
            return order.Where(grouped.Contains)
                .Select(title => new ListSection(title, Queue(title) ? grouped[title].ToValueList() : Attention.Sorted([.. grouped[title]], ValueSet<NeedReason>.Empty), title == "Drafts")).ToValueList();
        }
    }
}

/// <summary>One titled part of a list ("" = untitled); `Collapsed` until opened (Drafts).</summary>
internal sealed record ListSection(string Title, ValueList<TrackedPR> Prs, bool Collapsed = false);

/// <summary>Items dismissed a moment ago, as they were before.</summary>
internal sealed record JustDismissed(ValueList<TrackedPR> Prs)
{
    internal const int Seconds = 10;
    internal Guid Id { get; } = Guid.NewGuid();
    internal string Text => Prs.Count == 1 ? $"Dismissed: {Prs[0].Title}" : $"Dismissed {Prs.Count} items";
    /// <summary>Of its Undo button.</summary>
    internal const string Tip = "Back when someone else does something new on it. Until then: Muted & Dismissed";
}

/// <summary>Which accounts a list shows.</summary>
/// <param name="Account">null = all.</param>
internal sealed record Scope(Guid? Account)
{
    internal static readonly Scope All = new((Guid?)null);
    internal bool IsAll => Account is null;

    internal bool Matches(TrackedPR pr) => Account is null || pr.AccountID == Account;
    internal bool Matches(ActivityEntry entry) => Account is null || entry.AccountID == Account;
    internal bool Covers(Account account) => Account is null || account.Id == Account;
    /// <summary>`DefaultsKey.PanelAccount` value: empty for All Accounts.</summary>
    internal string Key => Account?.Upper() ?? "";
}

/// <summary>A main-window sidebar row: All Accounts or one account, plus a filter or Activity.</summary>
/// <param name="Activity">The scope's activity log instead of a pull request list (`Filter` unused).</param>
internal sealed record SidebarItem(Scope Scope, Filter Filter, bool Activity = false)
{
    /// <summary>For a list that knows its rows by text.</summary>
    internal string Id => $"{Scope.Key}|{(Activity ? "activity" : Filter.Raw())}";
}

internal enum Snooze { Minutes15, Hour1, Hours3, Tomorrow }

internal static class SnoozeText
{
    extension(Snooze snooze)
    {
        internal string Title => snooze switch { Snooze.Minutes15 => "15 Minutes", Snooze.Hour1 => "1 Hour", Snooze.Hours3 => "3 Hours", _ => "Tomorrow at 9:00" };
        /// <summary>The pop-up's Snooze menu: "In 15 Minutes", "Tomorrow at 9:00".</summary>
        internal string MenuTitle => snooze == Snooze.Tomorrow ? snooze.Title : $"In {snooze.Title}";
        internal DateTimeOffset Until(DateTimeOffset now) => snooze switch
        {
            Snooze.Minutes15 => now.Plus(15 * 60),
            Snooze.Hour1 => now.Plus(3600),
            Snooze.Hours3 => now.Plus(3 * 3600),
            _ => Ages.TomorrowAtNine(now),
        };
        /// <summary>`StateRequest.SnoozeWords`; null for a word it does not know.</summary>
        internal static Snooze? Of(string? word) => word switch { "15m" => Snooze.Minutes15, "1h" => Snooze.Hour1, "3h" => Snooze.Hours3, "tomorrow" => Snooze.Tomorrow, _ => null };
    }
}

internal static class AccountStatusText
{
    extension(AccountStatus status)
    {
        internal string Word => status.Case switch
        {
            StatusCase.Ok => "Connected",
            StatusCase.Syncing => "Syncing",
            StatusCase.BadToken => "Token rejected",
            StatusCase.MissingScope => $"Missing {status.Text} scope",
            StatusCase.MissingPermission => status.Text.Length == 0 ? "Missing permission" : $"Missing {status.Text} permission",
            StatusCase.SsoRequired => "Needs SSO",
            StatusCase.RateLimited => $"Rate limited until {Ages.Time(status.ResetAt ?? Dates.DistantPast)}",
            StatusCase.Offline => "Offline",
            _ => $"Failed: {status.Text}",
        };

        internal bool IsError => status.Case is not (StatusCase.Ok or StatusCase.Syncing or StatusCase.Offline);
    }
}
