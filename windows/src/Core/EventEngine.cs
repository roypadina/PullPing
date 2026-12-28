using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>What changed between what is stored and what GitHub says now. Pure.</summary>
internal static class EventEngine
{
    internal const int SeenCap = 300;
    internal const int EventCap = 50;

    internal static (TrackedPR Pr, ValueList<PREvent> Events) Diff(TrackedPR? old, PRSnapshot snapshot, string me, Guid accountID, bool inRequestedSearch, bool inReviewedSearch, DateTimeOffset now,
        DateTimeOffset? watchedSince = null, IReadOnlySet<string>? ownLogins = null, bool ignoreBots = false, bool foundByList = false)
    {
        var s = snapshot;
        var isNew = old is null;
        var meLower = me.ToLowerInvariant();
        bool Mine(string? login) => login?.ToLowerInvariant() == meLower;
        ownLogins ??= ValueSet<string>.Empty;
        var pr = old ?? new TrackedPR(s.Id, accountID, now);
        var seenIDs = pr.SeenEventIDs.ToList();
        var seen = seenIDs.ToHashSet(StringComparer.Ordinal);
        var events = new List<PREvent>();
        var roles = pr.Roles;

        void Add(string id, EventKind kind, string actor, DateTimeOffset at, string summary, Url? url, bool silent,
            bool bot = false, bool app = false, string? text = null, string? path = null, bool first = false)
        {
            if (!seen.Add(id)) return;
            seenIDs.Add(id);
            var quiet = ignoreBots && bot;
            var e = new PREvent(id, s.Id, kind, actor, at, Text.Prefix(summary, 120), url, silent || quiet)
            {
                Seeded = silent && isNew ? true : null,
                Bot = bot ? true : null,
                App = app ? true : null,
                Excerpt = text is null ? null : PopupText.Excerpt(text, meLower),
                Path = path,
            };
            if (first) events.Insert(0, e);
            else events.Add(e);
            if (kind == EventKind.Mentioned && !Mine(actor) && !quiet) roles = roles.Add(Role.Mentioned);
        }

        var opened = isNew && !Mine(s.AuthorLogin) && !ownLogins.Contains(s.AuthorLogin.ToLowerInvariant())
            && watchedSince is { } since && s.CreatedAt >= since ? s.CreatedAt : null;
        if ((s.IsIssue || s.IsDiscussion) && opened is { } created)
            Add($"opened:{s.Id}", s.IsDiscussion ? EventKind.DiscussionOpened : EventKind.IssueOpened,
                s.AuthorLogin, created, FirstLine(s.Body), s.Url, silent: false, bot: s.AuthorIsBot, text: s.Body);

        // Stable order matters when several timeline nodes arrive in the same second.
        var nodes = s.Timeline.OrderBy(node => node.At).ToArray();
        var mergedMinutes = nodes.Where(node => node.Type == "MergedEvent").Select(node => Minute(node.At))
            .Concat(pr.Events.Where(e => e.Kind == EventKind.Merged).Select(e => Minute(e.At))).ToHashSet();
        var recent = now.Plus(-86_400);
        var forcePushed = false;
        // A batch can bring back nodes older than the capped set of seen ids.
        var floor = old?.LastSeenAt.Plus(-60) ?? (s.IsDiscussion ? recent : Dates.DistantPast);
        foreach (var node in nodes)
        {
            if (seen.Contains(node.Id) || node.At < floor) continue;
            var own = Mine(node.Actor);
            var mentionsMe = !own && Mentions(node.Body + "\n" + (node.CommentBody ?? ""), meLower);
            var silent = own || (isNew && !(mentionsMe && node.At > recent));
            switch (node.Type)
            {
                case "IssueComment":
                    Add(node.Id, mentionsMe ? EventKind.Mentioned : EventKind.Comment, node.Actor, node.At, FirstLine(node.Body), node.Url,
                        silent, bot: node.ActorIsBot, text: node.Body);
                    break;
                case "PullRequestReview":
                    EventKind? review = node.ReviewState switch
                    {
                        "APPROVED" => EventKind.ReviewApproved,
                        "CHANGES_REQUESTED" => EventKind.ReviewChangesRequested,
                        "COMMENTED" => EventKind.ReviewCommented,
                        _ => null,
                    };
                    if (review is not { } reviewKind) continue;
                    var (body, path) = ReviewText(node);
                    var summary = ReviewSummary(node);
                    Add(node.Id, reviewKind, node.Actor, node.At, summary, node.Url, silent: own || isNew, bot: node.ActorIsBot, text: body, path: path);
                    if (mentionsMe)
                        Add("mention:" + node.Id, EventKind.Mentioned, node.Actor, node.At, summary, node.Url, silent, bot: node.ActorIsBot, text: body, path: path);
                    break;
                case "ClosedEvent":
                    if (mergedMinutes.Contains(Minute(node.At)))
                    {
                        // The merge already says it closed.
                        seen.Add(node.Id);
                        seenIDs.Add(node.Id);
                    }
                    else Add(node.Id, EventKind.Closed, node.Actor, node.At, node.Detail is { } reason ? $"as {reason}" : "", s.Url, silent, app: node.DoneByBot);
                    break;
                case "HeadRefForcePushedEvent":
                    forcePushed = true;
                    Add(node.Id, EventKind.NewCommits, node.Actor, node.At, node.Detail is { } detail ? $"force-pushed {detail}" : "force-pushed",
                        s.Url, silent, app: node.DoneByBot);
                    break;
                case "RenamedTitleEvent":
                    Add(node.Id, EventKind.Retitled, node.Actor, node.At, node.Detail ?? "", s.Url, silent, app: node.DoneByBot);
                    break;
                case "LabeledEvent" or "UnlabeledEvent":
                    Add(node.Id, EventKind.Labeled, node.Actor, node.At, (node.Type == "LabeledEvent" ? "added " : "removed ") + (node.Detail ?? ""),
                        s.Url, silent, app: node.DoneByBot);
                    break;
                default:
                    EventKind? simple = node.Type switch
                    {
                        "ReadyForReviewEvent" => EventKind.ReadyForReview,
                        "ConvertToDraftEvent" => EventKind.ConvertedToDraft,
                        "MergedEvent" => EventKind.Merged,
                        "ReopenedEvent" => EventKind.Reopened,
                        "ReviewDismissedEvent" => EventKind.ReviewDismissed,
                        "Answered" => EventKind.Answered,
                        _ => null,
                    };
                    if (simple is { } kind)
                        Add(node.Id, kind, node.Actor, node.At, "", node.Url ?? s.Url, silent, bot: node.ActorIsBot, app: node.DoneByBot);
                    break;
            }
        }

        // Synthetic ids carry a commit, login or date so they dedupe like timeline ids.
        var stamp = now.Iso();
        if (old is not null)
        {
            var headChanged = old.HeadOID.Length > 0 && old.HeadOID != s.HeadOID;
            if (headChanged && !forcePushed)
            {
                var actor = s.HeadAuthorLogin ?? "someone";
                Add($"head:{s.HeadOID}", EventKind.NewCommits, actor, now, $"pushed {Text.Prefix(s.HeadOID, 7)}", s.Url, silent: Mine(actor),
                    app: actor.EndsWith("[bot]", StringComparison.Ordinal));
            }

            // Report CI once it settles. GitHub still computes CI and mergeability on closed items.
            var open = s.State == PRState.Open;
            if (open && s.Ci is CIState.Success or CIState.Failure && (headChanged || s.Ci != old.Ci))
            {
                var failed = s.Checks.Where(check => check.State == CIState.Failure).ToArray();
                Add($"ci:{s.HeadOID}:{s.Ci.Raw()}", s.Ci == CIState.Success ? EventKind.CiPassed : EventKind.CiFailed, "CI", now,
                    string.Join(", ", failed.Select(check => check.Name)), failed.FirstOrDefault()?.Url ?? s.Url, silent: false, bot: true);
            }
            if (open && s.MergeState == "DIRTY" && (old.MergeState != "DIRTY" || headChanged || old.State != PRState.Open))
                Add($"conflict:{s.HeadOID}", EventKind.Conflicts, "CI", now, "conflicts with the base branch", s.Url, silent: false);

            // Discussions have no timeline for state changes. GitHub doesn't say who did it.
            if (s.IsDiscussion && s.State != old.State)
            {
                var closed = s.State == PRState.Closed;
                var at = (closed ? s.ClosedAt : null) ?? s.UpdatedAt;
                var reason = closed && s.StateReason is { } stateReason ? "as " + stateReason.ToLowerInvariant().Replace('_', ' ') : "";
                Add($"{(closed ? "closed" : "reopened")}:{at.Iso()}", closed ? EventKind.Closed : EventKind.Reopened, "someone", at,
                    reason, s.Url, silent: s.ViewerMayClose || Mine(s.AuthorLogin));
            }
        }
        var wasRequested = old?.Reviewers.Any(r => r.Requested && Mine(r.Login)) == true;
        var isRequested = s.Reviewers.Any(r => r.Requested && Mine(r.Login));
        var wasTeam = old?.Roles.Contains(Role.TeamReviewRequested) == true;
        var lastTeam = old?.Events.LastOrDefault(e => e.Kind == EventKind.ReviewRequested && e.Summary.StartsWith("via team", StringComparison.Ordinal))?.Summary;
        var nameless = wasTeam && old?.RequestedTeams.Count == 0 && lastTeam == PREvent.UnknownTeam;
        var teams = s.RequestedTeams;
        if (isRequested && !wasRequested)
            Add($"rr:{me}:{stamp}", EventKind.ReviewRequested, s.AuthorLogin, now, "", s.Url, silent: Mine(s.AuthorLogin));
        else if (!isRequested && inRequestedSearch)
        {
            // Tell a nameless request once. A lagging search can confirm a team already on the item.
            var team = s.TeamsUnknown || nameless ? (wasTeam ? null : "")
                : s.RequestedTeams.FirstOrDefault(t => old?.RequestedTeams.Contains(t) != true)
                    ?? (old?.Roles.Contains(Role.TeamReviewRequested) == false ? s.RequestedTeams.FirstOrDefault() : null);
            if (team is not null)
            {
                Add($"rr:team/{team}:{stamp}", EventKind.ReviewRequested, s.AuthorLogin, now,
                    team.Length == 0 ? PREvent.UnknownTeam : $"via team {team}", s.Url, silent: Mine(s.AuthorLogin));
                if (team.Length == 0) teams = [];
            }
        }
        var assigned = s.Assignees.Any(Mine);
        if (assigned && old?.Assignees.Any(Mine) != true)
            Add($"assign:{me}:{stamp}", EventKind.Assigned, s.AuthorLogin, now, "", s.Url, silent: Mine(s.AuthorLogin));

        // Older discussion mentions still give a role, even when they are too old to alert.
        if (isNew && !Mine(s.AuthorLogin) && Mentions(s.Body, meLower) && (!s.IsDiscussion || (s.CreatedAt ?? now) > recent))
            Add($"body:{s.Id}", EventKind.Mentioned, s.AuthorLogin, now, FirstLine(s.Body), s.Url, silent: false, bot: s.AuthorIsBot, text: s.Body);

        // Requests and assignments follow the snapshot. Other roles accumulate.
        roles = roles.Except([Role.ReviewRequested, Role.TeamReviewRequested, Role.Assigned]);
        if (Mine(s.AuthorLogin)) roles = roles.Add(Role.Author);
        if (isRequested) roles = roles.Add(Role.ReviewRequested);
        else if (inRequestedSearch) roles = roles.Add(Role.TeamReviewRequested);
        if (assigned) roles = roles.Add(Role.Assigned);
        if (inReviewedSearch || s.Reviewers.Any(r => Mine(r.Login) && r.State.Length > 0)) roles = roles.Add(Role.Reviewer);
        if (s.Timeline.Any(node => node.Type == "IssueComment" && Mine(node.Actor))) roles = roles.Add(Role.Commenter);
        if (s.IsDiscussion)
        {
            bool MentionsMe(string actor, bool bot, string body) => !Mine(actor) && !(ignoreBots && bot) && Mentions(body, meLower);
            if (MentionsMe(s.AuthorLogin, s.AuthorIsBot, s.Body) || s.Timeline.Any(node => MentionsMe(node.Actor, node.ActorIsBot, node.Body)))
                roles = roles.Add(Role.Mentioned);
        }

        var listed = foundByList && !s.IsIssue && !s.IsDiscussion;
        if (listed && roles.Count == 0 && s.MyReview is null && opened is { } pullCreated)
            Add($"opened:{s.Id}", EventKind.PullOpened, s.AuthorLogin, pullCreated, FirstLine(s.Body), s.Url,
                silent: false, bot: s.AuthorIsBot, text: s.Body, first: true);

        pr = pr with
        {
            AccountID = accountID,
            IsIssue = s.IsIssue,
            IsDiscussion = s.IsDiscussion,
            Category = s.Category,
            Answered = s.Answered,
            StateReason = s.StateReason,
            Repo = s.Repo,
            Number = s.Number,
            Title = s.Title,
            Url = s.Url,
            AuthorLogin = s.AuthorLogin,
            IsDraft = s.IsDraft,
            State = s.State,
            ReviewDecision = s.ReviewDecision,
            MergeState = s.MergeState,
            Ci = s.Ci,
            Checks = s.Checks,
            HeadOID = s.HeadOID,
            HeadRef = s.HeadRef,
            BaseRef = s.BaseRef,
            DefaultBranch = s.DefaultBranch,
            Reviewers = s.Reviewers,
            RequestedTeams = teams,
            Assignees = s.Assignees,
            MyReview = s.MyReview,
            AutoMerge = s.AutoMerge,
            UpdatedAt = s.UpdatedAt,
            ClosedAt = s.ClosedAt,
            CreatedAt = s.CreatedAt ?? pr.CreatedAt,
            FoundByList = listed,
            Roles = roles,
        };

        // Mergeability can settle after CI or approval told its story. The synthetic event is once per head.
        if (old is not null && Attention.BucketOf(old) != Bucket.Merge && Attention.BucketOf(pr) == Bucket.Merge
            && !events.Any(e => e.Kind is EventKind.CiPassed or EventKind.ReviewApproved && !e.IsOwn))
            Add($"ready:{s.HeadOID}", EventKind.ReadyToMerge, "CI", now, "", s.Url, silent: false);

        pr = pr with
        {
            LastSeenAt = nodes.Select(node => node.At).Append(pr.LastSeenAt).Append(s.UpdatedAt).Max(),
            SeenEventIDs = seenIDs.TakeLast(SeenCap).ToValueList(),
            Events = pr.Events.Concat(events).TakeLast(EventCap).ToValueList(),
        };
        Attention.EndDismissal(ref pr, events, ownLogins);
        return (pr, events.ToValueList());
    }

    /// <summary>`@login` as a whole word, case-insensitive (logins are letters, digits and hyphens).</summary>
    internal static bool Mentions(string text, string login)
    {
        // ICU, which the Mac uses, also takes the long s and the Kelvin sign for s and k.
        const string word = "[A-Za-z0-9_\u017F\u212A-]";
        var name = Regex.Escape(login).Replace("s", "[s\u017F]", StringComparison.OrdinalIgnoreCase).Replace("k", "[k\u212A]", StringComparison.OrdinalIgnoreCase);
        try
        {
            return Regex.IsMatch(text, $"(?<!{word})@{name}(?!{word})",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>First non-empty line, trimmed, at most 120 characters, markdown kept raw.</summary>
    internal static string FirstLine(string text) => Text.Prefix(Text.Lines(text).Select(Text.TrimSpaces).FirstOrDefault(x => x.Length > 0) ?? "", 120);

    internal static string ReviewSummary(TimelineNode node)
    {
        var body = FirstLine(node.Body);
        if (body.Length > 0 || node.CommentPath is not { } path) return body;
        var more = node.CommentCount > 1 ? $" (+{node.CommentCount - 1} more)" : "";
        return Text.Prefix($"{path}: {FirstLine(node.CommentBody ?? "")}", 120 - Text.Count(more)) + more;
    }
    internal static (string Text, string? Path) ReviewText(TimelineNode node)
    {
        if (FirstLine(node.Body).Length > 0 || node.CommentPath is not { } path) return (node.Body, null);
        return ((node.CommentBody ?? "") + (node.CommentCount > 1 ? $"\n(+{node.CommentCount - 1} more)" : ""), path);
    }

    internal static long Minute(DateTimeOffset date) => (long)(date.Unix() / 60);
}
