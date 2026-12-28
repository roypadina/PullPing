namespace PullPing;

/// <summary>
/// Why a pull request or issue needs me, in priority order (`NeedReason`, `Sorted`, `Breakdown`); the raw value is the
/// breakdown wording and the stored key, so it never changes (`RawValue`).
/// </summary>
internal enum NeedReason
{
    ToReview, ReReview, ChangesRequested, CiFailed, Conflicts, ToTriage, Mentioned, Assigned, Reminder, NewComments, ReadyToMerge, TeamToReview,
    /// <summary>
    /// An open issue or discussion in a repository I own where someone else had the last word (`LastWord`). A state, never an
    /// alert: only lists and counts have it.
    /// </summary>
    WaitingReply,
    /// <summary>
    /// Worth an alert, but nobody waits for me (merged, closed, a new discussion): `Notify.Reason` only, never a reason to be in
    /// Needs Me.
    /// </summary>
    Update,
}

/// <summary>Where a tracked item lives: whose turn it is. Exactly one per item (`Attention.BucketOf`); hidden and muted are flags, not buckets.</summary>
internal enum Bucket
{
    /// <summary>My pull requests. Your turn: `Fix`, `Merge`. Waiting on others: `WaitingReview`, `WaitingCI`, `WaitingMerge`. And `Draft`.</summary>
    Fix, Merge, WaitingReview, WaitingCI, WaitingMerge, Draft,
    /// <summary>Others' pull requests. Needs your review: `Review`, `ReReview`. Then `TeamReview`, `Reviewed`.</summary>
    Review, ReReview, TeamReview, Reviewed,
    IssueAssigned, IssueMine, IssueWatched, IssueMentioned,
    /// <summary>Discussions I started, take part in (commented, mentioned), or only watch.</summary>
    DiscussionMine, DiscussionPart, DiscussionWatched,
    /// <summary>Open, not mine, no review role (commented, mentioned, assigned); merged or closed.</summary>
    Watching, Closed,
}

/// <summary>A group's two indicators: how many items need me (a number), how many have activity I have not read (a dot).</summary>
/// <param name="NewNeeds">Of `New`, the items that also need me: Needs Me's dot (its list shows only those).</param>
internal sealed record Signal(int Needs = 0, int New = 0, int NewNeeds = 0)
{
    public static Signal operator +(Signal a, Signal b) => new(a.Needs + b.Needs, a.New + b.New, a.NewNeeds + b.NewNeeds);

    /// <summary>"3 •", "3", "•"; null when both are zero. One badge string for menus, segments and tooltips.</summary>
    internal string? Badge => (Needs > 0, New > 0) switch
    {
        (true, true) => $"{Needs} •",
        (true, false) => $"{Needs}",
        (false, true) => "•",
        (false, false) => null,
    };

    /// <summary>"3 need you, 2 new"; "" when both are zero. Accessibility text.</summary>
    internal string Spoken => string.Join(", ", new[] { Needs > 0 ? $"{Needs} need you" : null, New > 0 ? $"{New} new" : null }.OfType<string>());
}

internal static class Attention
{
    /// <summary>The reasons that can put an item in Needs Me and its count (Settings, System tray): Swift's `NeedReason.counted`.</summary>
    internal static readonly ValueSet<NeedReason> Counted = RawValue.All<NeedReason>().Where(x => x != NeedReason.Update).ToValueSet();

    /// <summary>Comments and reviews: `NewComments` on my pull requests and issues.</summary>
    internal static readonly ValueSet<EventKind> Talk = [EventKind.Comment, EventKind.ReviewApproved, EventKind.ReviewChangesRequested, EventKind.ReviewCommented];

    /// <summary>
    /// The head moved since my review (a null commit, gone after a force-push, counts as moved; one GitHub did not tell does not). False
    /// when I never reviewed.
    /// </summary>
    internal static bool MovedSinceMyReview(TrackedPR pr) =>
        pr.MyReview is { } mine && (mine.CommitOID is null ? mine.CommitUnknown == false : mine.CommitOID != pr.HeadOID);

    /// <summary>A row's status chip: what the item waits on, in words. `Symbol` is the Mac's SF Symbol name; the app maps it to its own glyph.</summary>
    internal enum Tone { NeedsYou, Good, Bad, Merged, Neutral }
    internal sealed record Lead(string Text, string Symbol, Tone Tone);

    internal static bool IsNew(TrackedPR pr, DateTimeOffset now) =>
        !pr.Muted && !pr.Hidden && (pr.SnoozedUntil ?? Dates.DistantPast) <= now && Unread(pr) > 0;

    internal static bool LightsDot(TrackedPR pr, UpdateRules updates, DateTimeOffset now)
    {
        if (!IsNew(pr, now)) return false;
        if (!pr.IsWatchedOnly || ReminderDue(pr)) return true;
        if (!pr.Everything) return !pr.IsListOnly;
        return UnreadEvents(pr).Any(e => Notify.Reason(e, pr, updates) is not null);
    }

    /// <param name="counting">null = `Counted`, here and below.</param>
    internal static ValueMap<Bucket, Signal> Signals(IEnumerable<TrackedPR> prs, DateTimeOffset now, IReadOnlySet<NeedReason>? counting = null)
    {
        ValueMap<Bucket, Signal> signals = [];
        foreach (var pr in prs)
        {
            var needs = NeedsMe(pr, counting);
            var unread = IsNew(pr, now);
            if (!needs && !unread) continue;
            var bucket = BucketOf(pr);
            signals = signals.SetItem(bucket, (signals.Find(bucket) ?? new()) + new Signal(needs ? 1 : 0, unread ? 1 : 0, needs && unread ? 1 : 0));
        }
        return signals;
    }

    internal static void Dismiss(ref TrackedPR pr, DateTimeOffset now)
    {
        pr = pr with { Hidden = true };
        MarkRead(ref pr, now);
    }

    internal static bool BringsBack(PREvent e, TrackedPR pr) => !e.IsOwn && e.Kind switch
    {
        EventKind.Labeled or EventKind.Retitled or EventKind.ConvertedToDraft or EventKind.ReviewReminder => false,
        EventKind.CiFailed or EventKind.Conflicts => pr.Roles.Contains(Role.Author),
        EventKind.CiPassed => BucketOf(pr) == Bucket.Merge,
        _ => true,
    };

    internal static void EndDismissal(ref TrackedPR pr, IReadOnlyList<PREvent> by, IReadOnlySet<string> ownLogins)
    {
        if (!pr.Hidden) return;
        var item = pr;
        var first = by.Where(e => BringsBack(e, item) && !ownLogins.Contains(e.Actor.ToLowerInvariant())).Min(e => (DateTimeOffset?)e.At);
        if (first is not { } at) return;
        pr = pr with
        {
            Hidden = false,
            LastReadAt = pr.LastReadAt >= at ? at.WholeSecond().Plus(-1) : pr.LastReadAt,
        };
    }

    internal static int Unread(TrackedPR pr) => Math.Max(UnreadEvents(pr).Count(), pr.MarkedUnread ? 1 : 0);

    internal static void MarkRead(ref TrackedPR pr, DateTimeOffset now) => pr = pr with { LastReadAt = now, MarkedUnread = false };

    internal static void MarkUnread(ref TrackedPR pr)
    {
        var others = pr.Events.Where(e => !e.IsOwn);
        var mine = Mine(pr);
        var newest = others.Where(e => e.Kind is EventKind.Mentioned or EventKind.Assigned or EventKind.Reminder
                or EventKind.IssueOpened or EventKind.DiscussionOpened or EventKind.PullOpened || (mine && Talk.Contains(e.Kind)))
            .Max(e => (DateTimeOffset?)e.At) ?? others.Max(e => (DateTimeOffset?)e.At);
        // The state file stores whole seconds.
        pr = pr with
        {
            MarkedUnread = true,
            LastReadAt = newest is { } at && pr.LastReadAt >= at ? at.WholeSecond().Plus(-1) : pr.LastReadAt,
        };
    }

    internal static bool ReminderDue(TrackedPR pr) => UnreadEvent(pr, EventKind.Reminder);

    internal static bool UnreadEvent(TrackedPR pr, EventKind kind) => UnreadEvents(pr).Any(e => e.Kind == kind);

    private static IEnumerable<PREvent> UnreadEvents(TrackedPR pr) =>
        pr.Events.Where(e => !e.IsOwn && e.At > (pr.LastReadAt ?? Dates.DistantPast));

    internal static bool Mine(TrackedPR pr) =>
        pr.Roles.Contains(Role.Author) || (pr.IsIssue && (pr.Roles.Contains(Role.Assigned) || pr.Watched))
        || (pr.IsDiscussion && pr.Roles.Contains(Role.Commenter));

    internal static bool Own(TrackedPR pr) => Mine(pr) && !(pr.IsIssue && !pr.Roles.Overlaps([Role.Author, Role.Assigned]));

    internal static bool AwaitingMyReview(TrackedPR pr) =>
        pr.State == PRState.Open && !pr.IsDraft && pr.Roles.Overlaps([Role.ReviewRequested, Role.TeamReviewRequested]);

    internal static bool IsAttention(TrackedPR pr) => !pr.Muted && !pr.Hidden && (Unread(pr) > 0 || AwaitingMyReview(pr));

    internal static string? Decision(TrackedPR pr) =>
        pr.ReviewDecision ?? (pr.Reviewers.Any(r => r.State == "CHANGES_REQUESTED") ? "CHANGES_REQUESTED"
            : pr.Reviewers.Any(r => r.State == "APPROVED") ? "APPROVED" : null);

    internal static bool CiOK(TrackedPR pr) => pr.Ci is CIState.Success or CIState.None;

    internal static bool Conflicted(TrackedPR pr) =>
        pr.MergeState == "DIRTY" || (pr.MergeState == "BEHIND" && pr.AutoMerge != true && Decision(pr) == "APPROVED" && CiOK(pr));

    /// <summary>Swift's `Attention.bucket`.</summary>
    internal static Bucket BucketOf(TrackedPR pr)
    {
        if (pr.State != PRState.Open) return Bucket.Closed;
        var roles = pr.Roles;
        if (pr.IsIssue)
            return roles.Contains(Role.Assigned) ? Bucket.IssueAssigned : roles.Contains(Role.Author) ? Bucket.IssueMine
                : pr.Watched ? Bucket.IssueWatched : Bucket.IssueMentioned;
        if (pr.IsDiscussion)
            return roles.Contains(Role.Author) ? Bucket.DiscussionMine : roles.Count == 0 ? Bucket.DiscussionWatched : Bucket.DiscussionPart;
        if (roles.Contains(Role.Author))
        {
            if (pr.IsDraft) return Bucket.Draft;
            var decision = Decision(pr);
            if (decision == "CHANGES_REQUESTED" || pr.Ci == CIState.Failure || Conflicted(pr)) return Bucket.Fix;
            if (pr.AutoMerge == true) return Bucket.WaitingMerge;
            if (decision == "APPROVED" && CiOK(pr) && pr.MergeState is "CLEAN" or "HAS_HOOKS") return Bucket.Merge;
            var noRequests = !pr.Reviewers.Any(r => r.Requested) && pr.RequestedTeams.Count == 0;
            if (pr.Ci == CIState.Pending && (decision == "APPROVED" || (decision is null && noRequests))) return Bucket.WaitingCI;
            return Bucket.WaitingReview;
        }
        if (!pr.IsDraft)
        {
            if (roles.Contains(Role.ReviewRequested)) return pr.MyReview is null ? Bucket.Review : Bucket.ReReview;
            if (pr.MyReview?.State is "CHANGES_REQUESTED" or "DISMISSED" && MovedSinceMyReview(pr)) return Bucket.ReReview;
            if (roles.Contains(Role.TeamReviewRequested)) return Bucket.TeamReview;
        }
        return pr.MyReview is not null || roles.Contains(Role.Reviewer) ? Bucket.Reviewed : Bucket.Watching;
    }

    /// <summary>Swift's `Attention.lead`.</summary>
    internal static Lead? LeadOf(TrackedPR pr)
    {
        var requester = pr.Events.LastOrDefault(e => e.Kind == EventKind.ReviewRequested && !e.Summary.StartsWith("via team", StringComparison.Ordinal))?.Actor
            ?? pr.AuthorLogin;
        switch (BucketOf(pr))
        {
            case Bucket.Review:
                return new($"Review requested by @{requester}", "eye", Tone.NeedsYou);
            case Bucket.ReReview when pr.Roles.Contains(Role.ReviewRequested):
                return new($"Re-review requested by @{requester}", "arrow.triangle.2.circlepath", Tone.NeedsYou);
            case Bucket.ReReview:
                var pushes = pr.Events.Count(e => e.Kind == EventKind.NewCommits && e.At > (pr.MyReview?.SubmittedAt ?? Dates.DistantPast));
                return new(pushes == 0 ? "Re-review · updated since your review" : $"Re-review · {pushes} push{(pushes == 1 ? "" : "es")} since your review",
                    "arrow.triangle.2.circlepath", Tone.NeedsYou);
            case Bucket.TeamReview:
                var team = pr.RequestedTeams.FirstOrDefault();
                return new(team is null ? "Requested from your team" : $"Requested from team {team}", "person.3", Tone.Neutral);
            case Bucket.Reviewed:
                var since = MovedSinceMyReview(pr) ? " · updated since" : "";
                return pr.MyReview?.State switch
                {
                    "APPROVED" => new("You approved" + since, "checkmark.circle", Tone.Good),
                    "CHANGES_REQUESTED" => new($"You requested changes · waiting on @{pr.AuthorLogin}" + since, "exclamationmark.bubble", Tone.Neutral),
                    "DISMISSED" => new("Your review was dismissed" + since, "hand.raised.slash", Tone.Neutral),
                    "COMMENTED" => new("You commented" + since, "text.bubble", Tone.Neutral),
                    _ => new("You reviewed", "text.bubble", Tone.Neutral),
                };
            case Bucket.Fix:
                if (Decision(pr) == "CHANGES_REQUESTED")
                {
                    var reviewer = pr.Reviewers.FirstOrDefault(r => r.State == "CHANGES_REQUESTED");
                    return new("Changes requested" + (reviewer is null ? "" : $" by @{reviewer.Login}"), "exclamationmark.bubble", Tone.Bad);
                }
                if (pr.Ci == CIState.Failure)
                {
                    var check = pr.Checks.FirstOrDefault(c => c.State == CIState.Failure);
                    return new("CI failed" + (check is null ? "" : $": {check.Name}"), "xmark.circle", Tone.Bad);
                }
                return pr.MergeState == "DIRTY" ? new("Conflicts with base", "exclamationmark.triangle", Tone.Bad)
                    : new("Behind base: update branch", "arrow.down.circle", Tone.Bad);
            case Bucket.Merge:
                return new("Approved · Ready to merge", "checkmark.circle", Tone.Good);
            case Bucket.WaitingReview:
                if (Decision(pr) == "APPROVED") return new("Approved · not mergeable yet", "clock", Tone.Neutral);
                var waiting = pr.Reviewers.Where(r => r.Requested).Select(r => "@" + r.Login).Concat(pr.RequestedTeams.Select(t => "@" + t)).ToArray();
                return new(waiting.Length == 0 ? "Waiting for review" : "Waiting on " + string.Join(", ", waiting), "clock", Tone.Neutral);
            case Bucket.WaitingCI:
                return new("CI running", "circle.dotted", Tone.Neutral);
            case Bucket.WaitingMerge:
                return new("Auto-merge on", "arrow.triangle.merge", Tone.Neutral);
            case Bucket.Draft:
                return new("Draft", "circle.dashed", Tone.Neutral);
            case Bucket.Closed:
                if (pr.State == PRState.Merged) return new("Merged", "arrow.triangle.merge", Tone.Merged);
                if (pr.IsIssue && pr.StateReason == "COMPLETED") return new("Completed", "checkmark.circle", Tone.Merged);
                if (pr.IsIssue && pr.StateReason == "NOT_PLANNED") return new("Not planned", "slash.circle", Tone.Neutral);
                return new("Closed", "xmark.circle", Tone.Neutral);
            case Bucket.IssueWatched when UnreadEvent(pr, EventKind.IssueOpened):
                return new($"New issue by @{pr.AuthorLogin}", "plus.circle", Tone.NeedsYou);
            case Bucket.DiscussionWatched when UnreadEvent(pr, EventKind.DiscussionOpened):
                return new($"New discussion by @{pr.AuthorLogin}", "plus.circle", Tone.Neutral);
            case Bucket.Watching when UnreadEvent(pr, EventKind.PullOpened):
                return new($"New pull request by @{pr.AuthorLogin}", "plus.circle", Tone.Neutral);
            default:
                return null;
        }
    }

    /// <summary>Swift's `Attention.needReason`.</summary>
    internal static NeedReason? NeedReasonOf(TrackedPR pr, IReadOnlySet<NeedReason>? counting = null)
    {
        if (pr.State != PRState.Open || pr.Muted || pr.Hidden) return null;
        counting ??= Counted;
        var bucket = BucketOf(pr);
        var unread = UnreadEvents(pr).Select(e => e.Kind).ToHashSet();
        (NeedReason Reason, bool Applies)[] checks =
        [
            (NeedReason.ToReview, bucket == Bucket.Review),
            (NeedReason.ReReview, bucket == Bucket.ReReview),
            (NeedReason.ChangesRequested, bucket == Bucket.Fix && Decision(pr) == "CHANGES_REQUESTED"),
            (NeedReason.CiFailed, bucket == Bucket.Fix && pr.Ci == CIState.Failure),
            (NeedReason.Conflicts, bucket == Bucket.Fix && Conflicted(pr)),
            (NeedReason.ToTriage, unread.Contains(EventKind.IssueOpened)),
            (NeedReason.Mentioned, unread.Contains(EventKind.Mentioned)),
            (NeedReason.Assigned, unread.Contains(EventKind.Assigned)),
            (NeedReason.Reminder, unread.Contains(EventKind.Reminder)),
            (NeedReason.NewComments, Mine(pr) && unread.Overlaps(Talk)),
            (NeedReason.ReadyToMerge, bucket == Bucket.Merge),
            (NeedReason.TeamToReview, bucket == Bucket.TeamReview),
            (NeedReason.WaitingReply, pr.LastWord?.Waits == true),
        ];
        foreach (var (reason, applies) in checks)
            if (applies && counting.Contains(reason)) return reason;
        return null;
    }

    internal static DateTimeOffset WaitingSince(TrackedPR pr, NeedReason reason) =>
        (reason == NeedReason.WaitingReply ? pr.LastWord?.At : CausedAt(pr, reason)) ?? pr.UpdatedAt;

    internal static DateTimeOffset? CausedAt(TrackedPR pr, NeedReason reason)
    {
        ValueSet<EventKind> kinds = reason switch
        {
            NeedReason.ToReview or NeedReason.TeamToReview => [EventKind.ReviewRequested, EventKind.ReadyForReview],
            NeedReason.ReReview => [EventKind.ReviewRequested, EventKind.ReadyForReview, EventKind.NewCommits, EventKind.ReviewDismissed],
            NeedReason.ChangesRequested => [EventKind.ReviewChangesRequested],
            NeedReason.CiFailed => [EventKind.CiFailed],
            NeedReason.Conflicts => [EventKind.Conflicts],
            NeedReason.ToTriage => [EventKind.IssueOpened],
            NeedReason.Mentioned => [EventKind.Mentioned],
            NeedReason.Assigned => [EventKind.Assigned],
            NeedReason.Reminder => [EventKind.Reminder],
            NeedReason.NewComments => Talk,
            NeedReason.ReadyToMerge => [EventKind.ReviewApproved, EventKind.CiPassed, EventKind.ReadyToMerge],
            _ => [],
        };
        return pr.Events.Where(e => kinds.Contains(e.Kind)).Max(e => (DateTimeOffset?)e.At);
    }

    internal static ValueList<TrackedPR> Keeping(IReadOnlyList<TrackedPR> list, IReadOnlyList<TrackedPR> kept, IReadOnlyList<string> order)
    {
        var result = list.ToValueList();
        foreach (var pr in kept)
        {
            if (result.Any(item => item.Id == pr.Id)) continue;
            var before = order.Contains(pr.Id) ? order.TakeWhile(id => id != pr.Id) : [];
            var after = before.Reverse().Select(id => result.FindIndex(item => item.Id == id)).FirstOrDefault(i => i >= 0, -1);
            result = result.Insert(after + 1, pr);
        }
        return result;
    }

    internal static bool NeedsMe(TrackedPR pr, IReadOnlySet<NeedReason>? counting = null) => NeedReasonOf(pr, counting) is not null;

    internal static string Breakdown(IReadOnlyList<TrackedPR> prs, IReadOnlySet<NeedReason>? counting = null)
    {
        var counts = prs.Select(pr => NeedReasonOf(pr, counting)).OfType<NeedReason>().CountBy(reason => reason).ToDictionary();
        return string.Join(" · ", RawValue.All<NeedReason>().Where(counts.ContainsKey).Select(reason => $"{counts[reason]} {reason.Raw()}"));
    }

    internal static int BadgeCount(IReadOnlyList<TrackedPR> prs, IReadOnlySet<Guid> enabledAccounts, BadgeMode mode = BadgeMode.AllUnread, IReadOnlySet<NeedReason>? counting = null)
    {
        var enabled = prs.Where(pr => enabledAccounts.Contains(pr.AccountID));
        return mode switch
        {
            BadgeMode.NeedsMe => enabled.Count(pr => NeedsMe(pr, counting)),
            BadgeMode.AllUnread => enabled.Count(pr => IsAttention(pr) && (!pr.IsListOnly || pr.Everything || ReminderDue(pr))),
            _ => 0,
        };
    }

    internal static DateTimeOffset LastActivity(TrackedPR pr) =>
        new[] { pr.UpdatedAt, pr.ClosedAt ?? Dates.DistantPast, pr.Events.Max(e => (DateTimeOffset?)e.At) ?? Dates.DistantPast }.Max();

    internal static ValueList<TrackedPR> Sorted(IReadOnlyList<TrackedPR> prs, IReadOnlySet<NeedReason>? counting = null) =>
        prs.Select(pr => (Pr: pr, Reason: NeedReasonOf(pr, counting)))
            .OrderBy(item => (int?)item.Reason ?? int.MaxValue)
            .ThenBy(item => item.Reason is { } reason ? WaitingSince(item.Pr, reason).UtcTicks : -LastActivity(item.Pr).UtcTicks)
            .ThenByDescending(item => item.Pr.Number)
            .ThenByDescending(item => item.Pr.Id, StringComparer.Ordinal)
            .Select(item => item.Pr).ToValueList();
}
