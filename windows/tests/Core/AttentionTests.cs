using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class AttentionTests
{
    private TrackedPR Pr(string id = "PR_1", Guid? account = null, ValueSet<Role>? roles = null, ValueList<(DateTimeOffset, bool)>? events = null)
    {
        var accountValue = (account ?? Guid.NewGuid());
        roles ??= [];
        events ??= [];
        var pr = new TrackedPR(Id: id, AccountID: accountValue, FirstTrackedAt: T0);
        pr = pr with { Roles = roles };
        pr = pr with { Events = events.Select((value, index) => (index, value)).Select(pair => new PREvent(Id: $"e{pair.index}", PrID: id, Kind: EventKind.Comment, Actor: "alice", At: pair.value.Item1, Summary: "", Url: null, IsOwn: pair.value.Item2)).ToValueList() };
        return pr;
    }

    [Fact]
    public void TestUnread()
    {
        var p = Pr(events: [(T0, false), (T0.Plus(10), true), (T0.Plus(20), false)]);
        Assert.Equal(2, Attention.Unread(p));
        p = p with { LastReadAt = T0.Plus(10) };
        Assert.Equal(1, Attention.Unread(p));
        Assert.True(Attention.IsAttention(p));
        p = p with { LastReadAt = T0.Plus(20) };
        Assert.False(Attention.IsAttention(p));
    }

    [Fact]
    public void TestAwaitingReview()
    {
        var p = Pr(roles: [Role.TeamReviewRequested]);
        Assert.True(Attention.AwaitingMyReview(p));
        Assert.True(Attention.IsAttention(p));
        p = p with { IsDraft = true };
        Assert.False(Attention.AwaitingMyReview(p));
        p = p with { IsDraft = false };
        p = p with { State = PRState.Merged };
        Assert.False(Attention.AwaitingMyReview(p));
    }

    [Fact]
    public void TestMutedExcluded()
    {
        var p = Pr(roles: [Role.ReviewRequested], events: [(T0, false)]);
        p = p with { Muted = true };
        Assert.False(Attention.IsAttention(p));
    }

    [Fact]
    public void TestBadgeCountAcrossAccounts()
    {
        var work = Guid.NewGuid();
        var home = Guid.NewGuid();
        var off = Guid.NewGuid();
        ValueList<TrackedPR> prs = [Pr("A", account: work, roles: [Role.ReviewRequested]), Pr("B", account: home, events: [(T0, false)]), Pr("C", account: home), Pr("D", account: off, roles: [Role.ReviewRequested])];
        Assert.Equal(2, Attention.BadgeCount(prs, enabledAccounts: (ValueSet<Guid>)[work, home]));
    }

    [Fact]
    public void TestNeedsMeAndBreakdown()
    {
        var review = Pr("R", roles: [Role.ReviewRequested]);
        Assert.Equal(NeedReason.ToReview, Attention.NeedReasonOf(review));
        Assert.Null(Attention.NeedReasonOf(review, counting: (ValueSet<NeedReason>)[NeedReason.CiFailed]));  // reason switched off in Settings
        Assert.Equal(NeedReason.TeamToReview, Attention.NeedReasonOf(Pr("T", roles: [Role.TeamReviewRequested])));
        review = review with { IsDraft = true };
        Assert.Null(Attention.NeedReasonOf(review));
        var changes = Pr("C", roles: [Role.Author]);
        changes = changes with { ReviewDecision = "CHANGES_REQUESTED" };
        Assert.Equal(NeedReason.ChangesRequested, Attention.NeedReasonOf(changes));
        var ci = Pr("F", roles: [Role.Author]);
        ci = ci with { Ci = CIState.Failure };
        Assert.Equal(NeedReason.CiFailed, Attention.NeedReasonOf(ci));
        var ready = Pr("M", roles: [Role.Author]);
        ready = ready with { ReviewDecision = "APPROVED" };
        ready = ready with { Ci = CIState.Success };
        ready = ready with { MergeState = "CLEAN" };
        Assert.Equal(NeedReason.ReadyToMerge, Attention.NeedReasonOf(ready));
        ready = ready with { MergeState = "BLOCKED" };
        Assert.Null(Attention.NeedReasonOf(ready));
        var comments = Pr("N", roles: [Role.Author], events: [(T0, false)]);
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(comments));
        Assert.Null(Attention.NeedReasonOf(Pr("O", roles: [Role.Author], events: [(T0, true)])));  // own comment
        Assert.Null(Attention.NeedReasonOf(Pr("I", roles: [Role.Commenter], events: [(T0, false)])));  // others' chatter isn't "needs me"
        var mention = Pr("X", roles: [Role.Commenter]);
        mention = mention with { Events = [new PREvent(Id: "m", PrID: "X", Kind: EventKind.Mentioned, Actor: "alice", At: T0, Summary: "", Url: null, IsOwn: false)] };
        Assert.Equal(NeedReason.Mentioned, Attention.NeedReasonOf(mention));
        mention = mention with { LastReadAt = T0 };
        Assert.Null(Attention.NeedReasonOf(mention));
        var hidden = changes;
        var muted = changes;
        var merged = changes;
        hidden = hidden with { Hidden = true };
        muted = muted with { Muted = true };
        merged = merged with { State = PRState.Merged };
        Assert.DoesNotContain(new[] { hidden, muted, merged }, x => Attention.NeedsMe(x));
        var review2 = Pr("R2", roles: [Role.TeamReviewRequested]);
        Assert.Equal("1 to review · 1 changes requested · 1 team review", Attention.Breakdown([Pr("R", roles: [Role.ReviewRequested]), review2, changes, ready, hidden]));
        Assert.Equal("", Attention.Breakdown([]));
    }

    [Fact]
    public void TestAssignedAndIssueReasons()
    {
        PREvent MakeEvent(EventKind kind) => new PREvent(Id: kind.Raw(), PrID: "X", Kind: kind, Actor: "alice", At: T0, Summary: "", Url: null, IsOwn: false);
        TrackedPR Issue(ValueSet<Role> roles, ValueList<EventKind> kinds)
        {
            var p = Pr("X", roles: roles);
            p = p with { IsIssue = true };
            p = p with { Events = kinds.Select(MakeEvent).ToValueList() };
            return p;
        }
        // An unread assignment needs me, on an issue or a pull request; once read it doesn't, but it isn't Done either.
        var assigned = Issue([Role.Assigned], [EventKind.Assigned]);
        Assert.Equal(NeedReason.Assigned, Attention.NeedReasonOf(assigned));
        Assert.Null(Attention.NeedReasonOf(assigned, counting: (ValueSet<NeedReason>)[NeedReason.Mentioned]));
        var assignedPR = Pr("P", roles: [Role.Assigned]);
        assignedPR = assignedPR with { Events = [MakeEvent(EventKind.Assigned)] };
        Assert.Equal(NeedReason.Assigned, Attention.NeedReasonOf(assignedPR));
        assigned = assigned with { LastReadAt = T0 };
        Assert.Null(Attention.NeedReasonOf(assigned));
        Assert.Equal(Bucket.IssueAssigned, Attention.BucketOf(assigned));
        // New comments by others: my issue, or an issue assigned to me; not a pull request I'm only assigned to.
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(Issue([Role.Author], [EventKind.Comment])));
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(Issue([Role.Assigned], [EventKind.Comment])));
        Assert.Null(Attention.NeedReasonOf(Pr("Q", roles: [Role.Assigned], events: [(T0, false)])));
        Assert.Equal(NeedReason.Mentioned, Attention.NeedReasonOf(Issue([Role.Commenter], [EventKind.Mentioned])));
        Assert.Null(Attention.NeedReasonOf(Issue([Role.Commenter], [EventKind.Comment, EventKind.Labeled])));
        var involved = Issue([Role.Commenter], [EventKind.Comment]);
        involved = involved with { LastReadAt = T0 };
        Assert.Null(Attention.NeedReasonOf(involved));
        Assert.Equal("1 to review · 1 assigned", Attention.Breakdown([Pr("R", roles: [Role.ReviewRequested]), Issue([Role.Assigned], [EventKind.Assigned])]));
    }

    [Fact]
    public void TestSortedOrder()
    {
        TrackedPR At(TrackedPR p, double seconds, int number)
        {

            p = p with { UpdatedAt = T0.Plus(seconds) };
            p = p with { Number = number };
            return p;
        }
        var review = At(Pr("review", roles: [Role.ReviewRequested]), 0, number: 1);  // needs me, oldest
        var unread = At(Pr("unread", roles: [Role.Commenter], events: [(T0, false)]), 10, number: 2);
        var recent = At(Pr("recent", roles: [Role.Commenter]), 30, number: 3);
        var older = At(Pr("older", roles: [Role.Commenter]), 20, number: 4);
        var tieLow = At(Pr("tieLow", roles: [Role.Commenter]), 5, number: 5);
        var tieHigh = At(Pr("tieHigh", roles: [Role.Commenter]), 5, number: 6);
        var ids = Attention.Sorted([tieLow, older, recent, unread, tieHigh, review]).Select(x => x.Id);
        Assert.Equal(["review", "recent", "older", "unread", "tieHigh", "tieLow"], ids);  // unread is no rank of its own
        // A reason switched off in Settings no longer ranks first.
        Assert.Equal(["unread", "review"], Attention.Sorted([unread, review], counting: (ValueSet<NeedReason>)[NeedReason.CiFailed]).Select(x => x.Id));
        // Done: latest activity (closed or updated) first, unread or not.
        var mergedOld = At(Pr("mergedOld", roles: [Role.Author], events: [(T0.Plus(100), false)]), 0, number: 7);
        mergedOld = mergedOld with { State = PRState.Merged };
        var closedNew = At(Pr("closedNew", roles: [Role.Author]), 0, number: 8);
        closedNew = closedNew with { State = PRState.Closed };
        closedNew = closedNew with { ClosedAt = T0.Plus(200) };
        Assert.Equal(["closedNew", "mergedOld"], Attention.Sorted([mergedOld, closedNew]).Select(x => x.Id));
    }

    // 0.7.0 buckets (design §3.3), reasons (§3.4), edge cases (§3.5)
    // My open pull request: approved, CI green, clean, on head h2, no auto-merge. Each test bends one field.
    private TrackedPR MinePR(string id = "M", Func<TrackedPR, TrackedPR>? change = null)
    {
        var p = Pr(id, roles: [Role.Author]);
        p = p with { HeadOID = "h2" };
        p = p with { ReviewDecision = "APPROVED" };
        p = p with { Ci = CIState.Success };
        p = p with { MergeState = "CLEAN" };
        p = p with { AutoMerge = false };
        p = change?.Invoke(p) ?? p;
        return p;
    }

    // Someone else's open pull request on head h2.
    private TrackedPR Theirs(ValueSet<Role> roles, string id = "T", string? review = null, string? commit = "h1", Func<TrackedPR, TrackedPR>? change = null)
    {
        var p = Pr(id, roles: roles);
        p = p with { AuthorLogin = "bob" };
        p = p with { HeadOID = "h2" };
        p = p with { AutoMerge = false };
        p = p with { MyReview = review is null ? null : new MyReview(review, commit, T0) };
        p = change?.Invoke(p) ?? p;
        return p;
    }

    private TrackedPR Issue(ValueSet<Role> roles)
    {
        var p = Pr("I", roles: roles);
        p = p with { IsIssue = true };
        return p;
    }

    [Fact]
    public void TestBucketsOfMyPullRequests()
    {
        Assert.Equal(Bucket.Merge, Attention.BucketOf(MinePR()));  // rule 6
        Assert.Equal(Bucket.Merge, Attention.BucketOf(MinePR(change: x => x with { Ci = CIState.None })));  // no CI at all: ready to merge (was never ready)
        Assert.Equal(Bucket.Merge, Attention.BucketOf(MinePR(change: x => x with { MergeState = "HAS_HOOKS" })));
        Assert.Equal(Bucket.Closed, Attention.BucketOf(MinePR(change: x => x with { State = PRState.Merged })));  // rule 1
        Assert.Equal(Bucket.Draft, Attention.BucketOf(MinePR(change: x => x with { IsDraft = true, Ci = CIState.Failure })));  // rule 3 before 4
        // Rule 4: changes requested, CI failed, conflicts, approved and green but behind under strict protection.
        Assert.Equal(Bucket.Fix, Attention.BucketOf(MinePR(change: x => x with { ReviewDecision = "CHANGES_REQUESTED" })));
        Assert.Equal(Bucket.Fix, Attention.BucketOf(MinePR(change: x => x with { Ci = CIState.Failure })));
        Assert.Equal(Bucket.Fix, Attention.BucketOf(MinePR(change: x => x with { ReviewDecision = "REVIEW_REQUIRED", MergeState = "DIRTY" })));
        Assert.Equal(Bucket.Fix, Attention.BucketOf(MinePR(change: x => x with { MergeState = "BEHIND" })));
        Assert.Equal(Bucket.WaitingReview, Attention.BucketOf(MinePR(change: x => x with { MergeState = "BEHIND", ReviewDecision = "REVIEW_REQUIRED" })));  // unapproved behind waits
        Assert.Equal(Bucket.Fix, Attention.BucketOf(MinePR(change: x => x with { AutoMerge = true, Ci = CIState.Failure })));  // rule 4 before 5
        Assert.Equal(Bucket.WaitingMerge, Attention.BucketOf(MinePR(change: x => x with { AutoMerge = true, MergeState = "BEHIND" })));  // the queue updates the branch itself
        Assert.Equal(Bucket.Fix, Attention.BucketOf(MinePR(change: x => x with { AutoMerge = true, MergeState = "DIRTY" })));  // a conflict is still mine
        Assert.Equal(Bucket.WaitingMerge, Attention.BucketOf(MinePR(change: x => x with { AutoMerge = true, Ci = CIState.Pending })));  // rule 5
        Assert.Equal(Bucket.WaitingMerge, Attention.BucketOf(MinePR(change: x => x with { AutoMerge = true })));  // auto-merge on: nothing for me to do
        // Rule 7: CI running, approved or no review asked.
        Assert.Equal(Bucket.WaitingCI, Attention.BucketOf(MinePR(change: x => x with { Ci = CIState.Pending })));
        Assert.Equal(Bucket.WaitingCI, Attention.BucketOf(MinePR(change: x => x with { Ci = CIState.Pending, ReviewDecision = null })));
        Assert.Equal(Bucket.WaitingReview, Attention.BucketOf(MinePR(change: x => x with { Ci = CIState.Pending, ReviewDecision = null, Reviewers = [new ReviewSummary(Login: "alice", State: "", SubmittedAt: null, Requested: true)] })));
        Assert.Equal(Bucket.WaitingReview, Attention.BucketOf(MinePR(change: x => x with { Ci = CIState.Pending, ReviewDecision = null, RequestedTeams = ["core"] })));
        Assert.Equal(Bucket.WaitingReview, Attention.BucketOf(MinePR(change: x => x with { Ci = CIState.Pending, ReviewDecision = "REVIEW_REQUIRED" })));
        // Rule 8: no deciding review yet, or approved but still blocked; merge state not computed yet.
        Assert.Equal(Bucket.WaitingReview, Attention.BucketOf(MinePR(change: x => x with { ReviewDecision = "REVIEW_REQUIRED" })));
        Assert.Equal(Bucket.WaitingReview, Attention.BucketOf(MinePR(change: x => x with { MergeState = "BLOCKED" })));
        Assert.Equal(Bucket.WaitingReview, Attention.BucketOf(MinePR(change: x => x with { MergeState = "UNKNOWN" })));  // UNKNOWN: neither conflict nor mergeable
        Assert.Equal(Bucket.Merge, Attention.BucketOf(MinePR(change: x => x with { AutoMerge = null })));  // not yet backfilled reads as no auto-merge
        // My own (comment) review on my pull request is ignored.
        Assert.Equal(Bucket.Merge, Attention.BucketOf(MinePR(change: x => x with { MyReview = new MyReview(State: "COMMENTED", CommitOID: "h1", SubmittedAt: T0) })));
    }

    // No required reviews (`reviewDecision` nil): the reviewers' latest deciding reviews decide.
    [Fact]
    public void TestDecisionFallsBackToReviewers()
    {
        TrackedPR Reviewed(ValueList<string> states) => MinePR(change: p => p with { ReviewDecision = null, Reviewers = states.Select((value, index) => (index, value)).Select(pair => new ReviewSummary(Login: $"r{pair.index}", State: pair.value, SubmittedAt: T0, Requested: false)).ToValueList() });
        Assert.Equal(Bucket.Merge, Attention.BucketOf(Reviewed(["APPROVED"])));
        Assert.Equal(Bucket.Fix, Attention.BucketOf(Reviewed(["APPROVED", "CHANGES_REQUESTED"])));
        Assert.Equal(Bucket.WaitingReview, Attention.BucketOf(Reviewed(["COMMENTED"])));
        Assert.Null(Attention.Decision(Reviewed([])));
        Assert.Equal("REVIEW_REQUIRED", Attention.Decision(MinePR(change: x => x with { ReviewDecision = "REVIEW_REQUIRED" })));  // GitHub's own wins
    }

    [Fact]
    public void TestBucketsOfOthersPullRequests()
    {
        Assert.Equal(Bucket.Review, Attention.BucketOf(Theirs([Role.ReviewRequested])));  // rule 9
        Assert.Equal(Bucket.ReReview, Attention.BucketOf(Theirs([Role.ReviewRequested], review: "APPROVED", commit: "h2")));  // rule 10: re-requested after I approved
        Assert.Equal(Bucket.Review, Attention.BucketOf(Theirs([Role.ReviewRequested, Role.TeamReviewRequested])));  // direct beats team
        // Rule 11: I requested changes, or my review was dismissed, and the head moved; no re-request needed.
        Assert.Equal(Bucket.ReReview, Attention.BucketOf(Theirs([Role.Reviewer], review: "CHANGES_REQUESTED")));
        Assert.Equal(Bucket.ReReview, Attention.BucketOf(Theirs([Role.Reviewer], review: "DISMISSED")));
        Assert.Equal(Bucket.ReReview, Attention.BucketOf(Theirs([Role.Reviewer], review: "CHANGES_REQUESTED", commit: null)));  // force-push removed my commit
        Assert.Equal(Bucket.Reviewed, Attention.BucketOf(Theirs([Role.Reviewer], review: "CHANGES_REQUESTED", commit: "h2")));  // not moved: their turn
        Assert.Equal(Bucket.Reviewed, Attention.BucketOf(Theirs([Role.Reviewer], review: "DISMISSED", commit: "h2")));  // dismissed, head not moved yet
        Assert.Equal(Bucket.Reviewed, Attention.BucketOf(Theirs([Role.Reviewer], review: "APPROVED")));  // approved, they pushed: a chip, not a to-do
        Assert.Equal(Bucket.Reviewed, Attention.BucketOf(Theirs([Role.Reviewer], review: "COMMENTED")));  // commented only, they pushed
        Assert.Equal(Bucket.TeamReview, Attention.BucketOf(Theirs([Role.TeamReviewRequested])));  // rule 12
        Assert.Equal(Bucket.ReReview, Attention.BucketOf(Theirs([Role.TeamReviewRequested], review: "CHANGES_REQUESTED")));  // rule 11 before 12
        Assert.Equal(Bucket.Reviewed, Attention.BucketOf(Theirs([Role.Reviewer])));  // rule 13: reviewed before 0.7.0 (no myReview yet)
        Assert.Equal(Bucket.Reviewed, Attention.BucketOf(Theirs([], review: "COMMENTED", commit: "h2")));
        Assert.Equal(Bucket.Watching, Attention.BucketOf(Theirs([Role.Commenter, Role.Mentioned])));  // rule 14
        Assert.Equal(Bucket.Watching, Attention.BucketOf(Theirs([Role.Assigned])));  // someone else's pull request assigned to me
        // Team request satisfied by a teammate: GitHub drops it.
        Assert.Equal(Bucket.Watching, Attention.BucketOf(Theirs([Role.Commenter])));
        // Drafts can't be reviewed: requests wait for Ready for review.
        Assert.Equal(Bucket.Watching, Attention.BucketOf(Theirs([Role.ReviewRequested], change: x => x with { IsDraft = true })));
        Assert.Equal(Bucket.Reviewed, Attention.BucketOf(Theirs([Role.ReviewRequested], review: "CHANGES_REQUESTED", change: x => x with { IsDraft = true })));
        Assert.Equal(Bucket.Watching, Attention.BucketOf(Theirs([Role.TeamReviewRequested], change: x => x with { IsDraft = true })));
        Assert.Equal(Bucket.Closed, Attention.BucketOf(Theirs([Role.ReviewRequested], change: x => x with { State = PRState.Closed })));
    }

    [Fact]
    public void TestBucketsOfIssues()
    {
        Assert.Equal(Bucket.IssueAssigned, Attention.BucketOf(Issue([Role.Assigned, Role.Author])));
        Assert.Equal(Bucket.IssueMine, Attention.BucketOf(Issue([Role.Author])));
        Assert.Equal(Bucket.IssueMentioned, Attention.BucketOf(Issue([Role.Mentioned])));
        var closed = Issue([Role.Assigned]);
        closed = closed with { State = PRState.Closed };
        Assert.Equal(Bucket.Closed, Attention.BucketOf(closed));
    }

    [Fact]
    public void TestNeedReasonsFollowTheBucket()
    {
        TrackedPR Unread(TrackedPR p, params EventKind[] kinds)
        {

            p = p with { Events = kinds.Select((value, index) => (index, value)).Select(pair => new PREvent(Id: $"u{pair.index}", PrID: p.Id, Kind: pair.value, Actor: "alice", At: T0, Summary: "", Url: null, IsOwn: false)).ToValueList() };
            return p;
        }
        Assert.Equal(NeedReason.ToReview, Attention.NeedReasonOf(Theirs([Role.ReviewRequested])));  // 1
        Assert.Equal(NeedReason.ReReview, Attention.NeedReasonOf(Theirs([Role.Reviewer], review: "CHANGES_REQUESTED")));  // 2
        Assert.Equal(NeedReason.ChangesRequested, Attention.NeedReasonOf(MinePR(change: x => x with { ReviewDecision = "CHANGES_REQUESTED", Ci = CIState.Failure })));  // 3
        Assert.Equal(NeedReason.CiFailed, Attention.NeedReasonOf(MinePR(change: x => x with { Ci = CIState.Failure, MergeState = "DIRTY" })));  // 4
        Assert.Equal(NeedReason.Conflicts, Attention.NeedReasonOf(MinePR(change: x => x with { MergeState = "DIRTY" })));  // 5
        Assert.Equal(NeedReason.Conflicts, Attention.NeedReasonOf(MinePR(change: x => x with { MergeState = "BEHIND" })));  // approved and behind: update branch
        Assert.Equal(NeedReason.Mentioned, Attention.NeedReasonOf(Unread(Theirs([Role.Commenter]), EventKind.Comment, EventKind.Mentioned)));  // 6
        Assert.Equal(NeedReason.Assigned, Attention.NeedReasonOf(Unread(Theirs([Role.Assigned]), EventKind.Assigned)));  // 7
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(Unread(MinePR(change: x => x with { ReviewDecision = "REVIEW_REQUIRED" }), EventKind.Comment)));  // 8: waiting, unread
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(Unread(MinePR(change: x => x with { AutoMerge = true }), EventKind.ReviewCommented)));
        Assert.True(Attention.NeedReasonOf(Unread(Theirs([Role.Commenter]), EventKind.Comment)) is null, "others' chatter");
        Assert.Equal(NeedReason.ReadyToMerge, Attention.NeedReasonOf(MinePR()));  // 9
        Assert.Equal(NeedReason.TeamToReview, Attention.NeedReasonOf(Theirs([Role.TeamReviewRequested])));  // 10
        // Waiting on others, Reviewed, Watching and drafts need nothing until something unread arrives.
        foreach (var p in new[] { MinePR(change: x => x with { ReviewDecision = "REVIEW_REQUIRED" }), MinePR(change: x => x with { Ci = CIState.Pending }), MinePR(change: x => x with { AutoMerge = true }), MinePR(change: x => x with { IsDraft = true, ReviewDecision = "CHANGES_REQUESTED" }), Theirs([Role.Reviewer], review: "APPROVED"), Theirs([Role.Commenter]) })
        {
            Assert.True(Attention.NeedReasonOf(p) is null, $"{Attention.BucketOf(p)}");
        }
        // Precedence: direct review beats a mention; a new comment beats ready to merge; switched-off reasons fall through.
        Assert.Equal(NeedReason.ToReview, Attention.NeedReasonOf(Unread(Theirs([Role.ReviewRequested]), EventKind.Mentioned)));
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(Unread(MinePR(), EventKind.Comment)));
        var both = MinePR(change: x => x with { ReviewDecision = "CHANGES_REQUESTED", Ci = CIState.Failure });
        Assert.Equal(NeedReason.CiFailed, Attention.NeedReasonOf(both, counting: (ValueSet<NeedReason>)[NeedReason.CiFailed, NeedReason.Conflicts]));
        Assert.True(Attention.NeedReasonOf(both, counting: (ValueSet<NeedReason>)[NeedReason.Conflicts]) is null, "conflicts only when the branch really conflicts");
        Assert.Null(Attention.NeedReasonOf(Theirs([Role.TeamReviewRequested]), counting: (ValueSet<NeedReason>)[NeedReason.ToReview]));
        // Muted, hidden and closed never need me.
        Assert.Null(Attention.NeedReasonOf(MinePR(change: x => x with { Muted = true })));
        Assert.Null(Attention.NeedReasonOf(MinePR(change: x => x with { Hidden = true })));
        Assert.Null(Attention.NeedReasonOf(Theirs([Role.ReviewRequested], change: x => x with { State = PRState.Merged })));
    }

    [Fact]
    public void TestNeedsMeQueuesOldestFirstByReason()
    {
        TrackedPR At(TrackedPR p, int number, EventKind? kind = null, double seconds = 0)
        {

            p = p with { Number = number };
            p = p with { UpdatedAt = T0.Plus(1000) };  // fresher than every event: the event decides when it started waiting
            p = p with { Events = kind is { } value ? [new PREvent("e", p.Id, value, "alice", T0.Plus(seconds), "", null, true)] : [] };
            return p;
        }
        var newReview = At(Theirs([Role.ReviewRequested], id: "newReview"), number: 1, kind: EventKind.ReviewRequested, 300);
        var oldReview = At(Theirs([Role.ReviewRequested], id: "oldReview"), number: 2, kind: EventKind.ReviewRequested, 100);
        var reReview = At(Theirs([Role.Reviewer], id: "reReview", review: "CHANGES_REQUESTED"), number: 3, kind: EventKind.NewCommits, 50);
        var ready = At(MinePR("ready"), number: 4, kind: EventKind.CiPassed, 0);
        var ciFailed = At(MinePR("ciFailed", x => x with { Ci = CIState.Failure }), number: 5, kind: EventKind.CiFailed, 200);
        var waiting = At(MinePR("waiting", x => x with { ReviewDecision = "REVIEW_REQUIRED" }), number: 6, seconds: 0);
        var ids = Attention.Sorted([ready, waiting, reReview, ciFailed, newReview, oldReview]).Select(x => x.Id);
        Assert.Equal(["oldReview", "newReview", "reReview", "ciFailed", "ready", "waiting"], ids);
        Assert.Equal(T0.Plus(200), Attention.WaitingSince(ciFailed, NeedReason.CiFailed));
        Assert.Equal(T0.Plus(1000), Attention.WaitingSince(waiting, NeedReason.CiFailed));  // no causing event: updatedAt
        Assert.Equal("2 to review · 1 to re-review · 1 CI failed · 1 ready to merge", Attention.Breakdown([ready, waiting, reReview, ciFailed, newReview, oldReview]));
    }

    [Fact]
    public void TestBadgeCountsTheNewReasons()
    {
        var id = Guid.NewGuid();
        TrackedPR On(TrackedPR p)
        {

            p = p with { AccountID = id };
            return p;
        }
        ValueList<TrackedPR> prs = [On(Theirs([Role.Reviewer], review: "CHANGES_REQUESTED")), On(MinePR(change: x => x with { MergeState = "DIRTY" })), On(MinePR(change: x => x with { Ci = CIState.Pending })), On(Theirs([Role.Reviewer], review: "APPROVED"))];
        Assert.Equal(2, Attention.BadgeCount(prs, enabledAccounts: (ValueSet<Guid>)[id], mode: BadgeMode.NeedsMe));
        Assert.Equal(1, Attention.BadgeCount(prs, enabledAccounts: (ValueSet<Guid>)[id], mode: BadgeMode.NeedsMe, counting: (ValueSet<NeedReason>)[NeedReason.ReReview]));
        Assert.Equal("1 to re-review · 1 with conflicts", Attention.Breakdown(prs));
    }

    [Fact]
    public void TestBadgeModesAndHidden()
    {
        var id = Guid.NewGuid();
        var hidden = Pr("H", account: id, roles: [Role.ReviewRequested]);
        hidden = hidden with { Hidden = true };
        ValueList<TrackedPR> prs = [Pr("A", account: id, roles: [Role.ReviewRequested]), Pr("B", account: id, roles: [Role.Commenter], events: [(T0, false)]), hidden];
        Assert.False(Attention.IsAttention(hidden));
        Assert.Equal(2, Attention.BadgeCount(prs, enabledAccounts: (ValueSet<Guid>)[id], mode: BadgeMode.AllUnread));
        Assert.Equal(1, Attention.BadgeCount(prs, enabledAccounts: (ValueSet<Guid>)[id], mode: BadgeMode.NeedsMe));
        Assert.Equal(0, Attention.BadgeCount(prs, enabledAccounts: (ValueSet<Guid>)[id], mode: BadgeMode.Off));
    }

    private PREvent MakeEvent(EventKind kind, bool own = false, DateTimeOffset? at = null)
    {
        var atValue = (at ?? T0);
        return new PREvent(Id: $"{kind}", PrID: "X", Kind: kind, Actor: own ? "dana" : "alice", At: atValue, Summary: "", Url: null, IsOwn: own);
    }

    [Fact]
    public void TestIsNew()
    {
        Assert.True(Attention.IsNew(Pr(events: [(T0, false)]), now: T0));
        Assert.False(Attention.IsNew(Pr(events: [(T0, true)]), now: T0), "my own actions are never new");
        var seeded = Pr(events: [(T0, false)]);
        seeded = seeded with { LastReadAt = T0 };  // seeded history and the account baseline: read
        Assert.False(Attention.IsNew(seeded, now: T0));
        var p = Pr(events: [(T0, false)]);
        p = p with { Muted = true };
        Assert.False(Attention.IsNew(p, now: T0));
        p = p with { Muted = false };
        p = p with { Hidden = true };
        Assert.False(Attention.IsNew(p, now: T0));
        p = p with { Hidden = false };
        p = p with { SnoozedUntil = T0.Plus(60) };
        Assert.False(Attention.IsNew(p, now: T0), "snoozed: no group dot");
        Assert.True(Attention.IsNew(p, now: T0.Plus(60)), "the snooze ended: back without a new event");
        Assert.True(Attention.Unread(p) > 0, "the row's own dot ignores the snooze");
        var merged = MinePR(change: x => x with { State = PRState.Merged });
        merged = merged with { Events = [MakeEvent(EventKind.Merged)] };
        Assert.True(Attention.IsNew(merged, now: T0), "merged by someone else is news");
    }

    // Every bucket keys its own items; a neutral unread event adds `new` without changing `needs`.
    [Fact]
    public void TestSignalsPerBucket()
    {
        ValueList<(Bucket, TrackedPR, bool Needs)> fixtures = [(Bucket.Fix, MinePR("1", x => x with { Ci = CIState.Failure }), true), (Bucket.Merge, MinePR("2"), true), (Bucket.WaitingReview, MinePR("3", x => x with { ReviewDecision = "REVIEW_REQUIRED" }), false), (Bucket.WaitingCI, MinePR("4", x => x with { Ci = CIState.Pending }), false), (Bucket.WaitingMerge, MinePR("5", x => x with { AutoMerge = true }), false), (Bucket.Draft, MinePR("6", x => x with { IsDraft = true }), false), (Bucket.Review, Theirs([Role.ReviewRequested], id: "7"), true), (Bucket.ReReview, Theirs([Role.Reviewer], id: "8", review: "CHANGES_REQUESTED"), true), (Bucket.TeamReview, Theirs([Role.TeamReviewRequested], id: "9"), true), (Bucket.Reviewed, Theirs([Role.Reviewer], id: "10", review: "APPROVED"), false), (Bucket.IssueAssigned, Issue([Role.Assigned]), false), (Bucket.IssueMine, Issue([Role.Author]), false), (Bucket.IssueMentioned, Issue([Role.Mentioned]), false), (Bucket.IssueWatched, WatchedIssue([]), false), (Bucket.DiscussionMine, Discussion([Role.Author]), false), (Bucket.DiscussionPart, Discussion([Role.Commenter]), false), (Bucket.DiscussionWatched, Discussion([]), false), (Bucket.Watching, Theirs([Role.Commenter], id: "14"), false), (Bucket.Closed, Theirs([Role.Commenter], id: "15", change: x => x with { State = PRState.Closed }), false)];
        Assert.Equal(RawValue.All<Bucket>().ToValueSet(), fixtures.Select(x => x.Item1).ToValueSet());
        foreach (var (bucket, read, needs) in fixtures)
        {
            Assert.Equal(bucket, Attention.BucketOf(read));
            Assert.Equal(needs ? ValueMap.Of<Bucket, Signal>((bucket, new Signal(Needs: 1))) : [], Attention.Signals([read], now: T0));
            var labeled = read;
            labeled = labeled with { Events = [MakeEvent(EventKind.Labeled)] };
            Assert.Equal(ValueMap.Of<Bucket, Signal>((bucket, new Signal(Needs: needs ? 1 : 0, New: 1, NewNeeds: needs ? 1 : 0))), Attention.Signals([labeled], now: T0));
        }
    }

    [Fact]
    public void TestSignalsNeedAndNewAreIndependent()
    {
        var newReview = Theirs([Role.ReviewRequested], id: "R2");
        newReview = newReview with { Events = [MakeEvent(EventKind.ReviewRequested)] };
        var watching = Theirs([Role.Commenter], id: "W");
        watching = watching with { Events = [MakeEvent(EventKind.Comment)] };
        var waiting = MinePR("C", x => x with { ReviewDecision = "REVIEW_REQUIRED" });
        waiting = waiting with { Events = [MakeEvent(EventKind.Comment)] };  // my pull request, someone commented: counts (new comments) and is new
        var muted = newReview;
        muted = muted with { Muted = true };
        var snoozed = watching;
        snoozed = snoozed with { SnoozedUntil = T0.Plus(60) };
        ValueList<TrackedPR> all = [Theirs([Role.ReviewRequested], id: "R"), newReview, watching, waiting, muted, snoozed, MinePR("F", x => x with { Ci = CIState.Failure })];
        Assert.Equal(ValueMap.Of<Bucket, Signal>((Bucket.Review, new Signal(Needs: 2, New: 1, NewNeeds: 1)), (Bucket.Watching, new Signal(New: 1)), (Bucket.WaitingReview, new Signal(Needs: 1, New: 1, NewNeeds: 1)), (Bucket.Fix, new Signal(Needs: 1))), Attention.Signals(all, now: T0));
        Assert.Equal(ValueMap.Of<Bucket, Signal>((Bucket.Review, new Signal(New: 1)), (Bucket.Watching, new Signal(New: 1)), (Bucket.WaitingReview, new Signal(New: 1)), (Bucket.Fix, new Signal(Needs: 1))), Attention.Signals(all, counting: (ValueSet<NeedReason>)[NeedReason.CiFailed], now: T0));  // a reason switched off lowers needs only
        Assert.Equal(new Signal(New: 2), Attention.Signals(all, now: T0.Plus(60)).Find(Bucket.Watching));  // the snooze ended
    }

    [Fact]
    public void TestSignalBadgeSpokenAndSum()
    {
        Assert.Equal(["3 •", "3", "•", null], new[] { new Signal(Needs: 3, New: 2), new Signal(Needs: 3), new Signal(New: 2), new Signal() }.Select(x => x.Badge));
        Assert.Equal(["3 need you, 2 new", "3 need you", "2 new", ""], new[] { new Signal(Needs: 3, New: 2), new Signal(Needs: 3), new Signal(New: 2), new Signal() }.Select(x => x.Spoken));
        Assert.Equal(new Signal(Needs: 3, New: 2, NewNeeds: 1), new Signal(Needs: 1, New: 2, NewNeeds: 1) + new Signal(Needs: 2, New: 0));
    }

    // Issues in my repositories
    // alice's issue in a repository I watch; `kinds` by alice, one second apart from t0.
    private TrackedPR Discussion(ValueSet<Role> roles)
    {
        var p = Issue(roles);
        p = p with { IsIssue = false };
        p = p with { IsDiscussion = true };
        p = p with { Watched = true };
        return p;
    }

    private TrackedPR WatchedIssue(ValueList<EventKind>? kinds = null, ValueSet<Role>? roles = null)
    {
        kinds ??= [EventKind.IssueOpened];
        roles ??= [];
        var p = Issue(roles);
        p = p with { Watched = true };
        p = p with { AuthorLogin = "alice" };
        p = p with { Events = kinds.Select((value, index) => (index, value)).Select(pair => new PREvent(Id: $"e{pair.index}", PrID: "I", Kind: pair.value, Actor: "alice", At: T0.Plus((double)pair.index), Summary: "", Url: null, IsOwn: false)).ToValueList() };
        return p;
    }

    [Fact]
    public void TestIssuesInMyRepositories()
    {
        Assert.Equal(Bucket.IssueAssigned, Attention.BucketOf(WatchedIssue(roles: [Role.Assigned, Role.Author, Role.Mentioned])));
        Assert.Equal(Bucket.IssueMine, Attention.BucketOf(WatchedIssue(roles: [Role.Author, Role.Mentioned])));
        Assert.Equal(Bucket.IssueWatched, Attention.BucketOf(WatchedIssue(roles: [Role.Mentioned])));
        Assert.Equal(Bucket.IssueMentioned, Attention.BucketOf(Issue([Role.Mentioned])));
        // A new issue needs triage until read, and outranks a mention in it.
        var fresh = WatchedIssue();
        Assert.Equal(NeedReason.ToTriage, Attention.NeedReasonOf(fresh));
        Assert.Equal(T0, Attention.WaitingSince(fresh, NeedReason.ToTriage));
        Assert.Equal(NeedReason.ToTriage, Attention.NeedReasonOf(WatchedIssue([EventKind.IssueOpened, EventKind.Mentioned])));
        Assert.Null(Attention.NeedReasonOf(fresh, counting: (ValueSet<NeedReason>)[NeedReason.Mentioned]));
        Assert.Equal(new Attention.Lead(Text: "New issue by @alice", Symbol: "plus.circle", Tone: Attention.Tone.NeedsYou), Attention.LeadOf(fresh));
        Assert.Equal("1 to triage", Attention.Breakdown([fresh]));
        Assert.Equal(ValueMap.Of<Bucket, Signal>((Bucket.IssueWatched, new Signal(Needs: 1, New: 1, NewNeeds: 1))), Attention.Signals([fresh], now: T0));
        Attention.MarkRead(ref fresh, now: T0.Plus(10));
        Assert.Null(Attention.NeedReasonOf(fresh));
        Assert.Null(Attention.LeadOf(fresh));
        Assert.Equal(Bucket.IssueWatched, Attention.BucketOf(fresh));  // listed while open, read or not
        // Mark as Unread and Remind Me bring it back.
        var unread = fresh;
        Attention.MarkUnread(ref unread);
        Assert.Equal(NeedReason.ToTriage, Attention.NeedReasonOf(unread));
        var reminded = fresh;
        reminded = reminded with { RemindAt = T0.Plus(60) };
        Assert.NotNull(Remind.Fire(ref reminded, now: T0.Plus(60)));
        Assert.Equal(NeedReason.Reminder, Attention.NeedReasonOf(reminded));
        // Comments by others: mine to answer on a watched issue, not on one I'm only mentioned in.
        var commented = WatchedIssue([EventKind.IssueOpened, EventKind.Comment]);
        commented = commented with { LastReadAt = T0 };  // read the new issue, not the comment after it
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(commented));
        var mentioned = Issue([Role.Mentioned]);
        mentioned = mentioned with { Events = commented.Events };
        mentioned = mentioned with { LastReadAt = T0 };
        Assert.Null(Attention.NeedReasonOf(mentioned));
    }

    // Mark as Unread, Remind Me, sticky rows
    private PREvent MakeEvent(EventKind kind, DateTimeOffset at, bool own = false, string? id = null)
    {
        var idValue = (id ?? Guid.NewGuid().Upper());
        return new PREvent(Id: idValue, PrID: "PR_1", Kind: kind, Actor: own ? Me : "alice", At: at, Summary: "", Url: null, IsOwn: own);
    }

    [Fact]
    public void TestMarkedUnreadLightsTheItem()
    {
        var p = Pr();
        p = p with { MarkedUnread = true };
        Assert.Equal(1, Attention.Unread(p));
        Assert.True(Attention.IsNew(p, now: T0));
        Assert.Equal(1, Attention.BadgeCount([p], enabledAccounts: (ValueSet<Guid>)[p.AccountID], mode: BadgeMode.AllUnread));
        Assert.True(Attention.NeedReasonOf(p) is null, "the flag alone adds no reason");
        Attention.MarkRead(ref p, now: T0);
        Assert.False(p.MarkedUnread);
        Assert.Equal(T0, p.LastReadAt);
        Assert.Equal(0, Attention.Unread(p));
    }

    [Fact]
    public void TestMarkUnreadBringsBackAReadMention()
    {
        var p = Pr();
        p = p with { Events = [MakeEvent(EventKind.Mentioned, at: T0), MakeEvent(EventKind.Comment, at: T0.Plus(60), own: true)] };
        Attention.MarkRead(ref p, now: T0.Plus(120));
        Assert.Null(Attention.NeedReasonOf(p));
        Attention.MarkUnread(ref p);
        Assert.True(p.MarkedUnread);
        Assert.Equal(T0.Plus(-1), p.LastReadAt);  // just before the newest event by someone else
        Assert.Equal(NeedReason.Mentioned, Attention.NeedReasonOf(p));
        Assert.Equal(1, Attention.Unread(p));
    }

    [Fact]
    public void TestMarkUnreadBringsBackAMentionFollowedByACommentAndCI()
    {
        var p = Pr(roles: [Role.Commenter]);
        var ci = MakeEvent(EventKind.CiFailed, at: T0.Plus(120));
        ci = ci with { Actor = "CI" };
        p = p with { Events = [MakeEvent(EventKind.Mentioned, at: T0), MakeEvent(EventKind.Comment, at: T0.Plus(60)), ci] };
        Attention.MarkRead(ref p, now: T0.Plus(180));
        Assert.Null(Attention.NeedReasonOf(p));
        Attention.MarkUnread(ref p);
        Assert.Equal(T0.Plus(-1), p.LastReadAt);  // just before the mention, not the later comment or CI
        Assert.Equal(NeedReason.Mentioned, Attention.NeedReasonOf(p));
        Assert.Equal(3, Attention.Unread(p));
    }

    [Fact]
    public void TestMarkUnreadOnMineRewindsToTheCommentNotTheLaterPush()
    {
        var p = Pr(roles: [Role.Author]);
        p = p with { Events = [MakeEvent(EventKind.Comment, at: T0), MakeEvent(EventKind.NewCommits, at: T0.Plus(60))] };
        Attention.MarkRead(ref p, now: T0.Plus(120));
        Attention.MarkUnread(ref p);
        Assert.Equal(T0.Plus(-1), p.LastReadAt);
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(p));
    }

    [Fact]
    public void TestMarkUnreadWithoutAReasonEventRewindsToTheNewestByOthers()
    {
        var p = Pr(roles: [Role.Commenter]);
        p = p with { Events = [MakeEvent(EventKind.Comment, at: T0), MakeEvent(EventKind.NewCommits, at: T0.Plus(60))] };
        Attention.MarkRead(ref p, now: T0.Plus(120));
        Attention.MarkUnread(ref p);
        Assert.Equal(T0.Plus(59), p.LastReadAt);  // a comment on someone else's item gives no reason
        Assert.Null(Attention.NeedReasonOf(p));
        Assert.Equal(1, Attention.Unread(p));
    }

    [Fact]
    public void TestMarkUnreadLeavesAnUnreadItemsReadMarkAlone()
    {
        var p = Pr();
        p = p with { Events = [MakeEvent(EventKind.Comment, at: T0), MakeEvent(EventKind.Mentioned, at: T0.Plus(60))] };
        p = p with { LastReadAt = T0.Plus(30) };
        Attention.MarkUnread(ref p);
        Assert.Equal(T0.Plus(30), p.LastReadAt);
        Assert.True(p.MarkedUnread);
    }

    [Fact]
    public void TestMarkUnreadOnOwnEventsOnlySetsTheFlag()
    {
        var p = Pr(roles: [Role.Author]);
        p = p with { Events = [MakeEvent(EventKind.Comment, at: T0, own: true)] };
        p = p with { LastReadAt = T0.Plus(10) };
        Attention.MarkUnread(ref p);
        Assert.Equal(T0.Plus(10), p.LastReadAt);
        Assert.True(p.MarkedUnread);
        Assert.Equal(1, Attention.Unread(p));
    }

    [Fact]
    public void TestReminderReason()
    {
        var p = Pr(roles: [Role.Commenter]);
        p = p with { Events = [MakeEvent(EventKind.Reminder, at: T0)] };
        Assert.True(Attention.ReminderDue(p));
        Assert.Equal(NeedReason.Reminder, Attention.NeedReasonOf(p));
        Assert.Equal("1 reminder due", Attention.Breakdown([p]));
        Assert.Equal(T0, Attention.WaitingSince(p, NeedReason.Reminder));
        var muted = p;
        muted = muted with { Muted = true };
        Assert.Null(Attention.NeedReasonOf(muted));
        var review = p;
        review = review with { Roles = [Role.ReviewRequested] };
        Assert.Equal(NeedReason.ToReview, Attention.NeedReasonOf(review));  // a higher reason wins
        Attention.MarkRead(ref p, now: T0.Plus(1));
        Assert.False(Attention.ReminderDue(p));
        Assert.Null(Attention.NeedReasonOf(p));
        Attention.MarkUnread(ref p);
        Assert.Equal(NeedReason.Reminder, Attention.NeedReasonOf(p));  // Mark as Unread brings it back
    }

    [Fact]
    public void TestKeeping()
    {
        var a = Pr("A");
        var b = Pr("B");
        var c = Pr("C");
        var d = Pr("D");
        ValueList<string> order = ["A", "B", "C"];
        Assert.Equal(["A", "B", "C"], Attention.Keeping([a, c], [b], order: order).Select(x => x.Id));  // middle row stays in place
        Assert.Equal(["A", "B", "C"], Attention.Keeping([b, c], [a], order: order).Select(x => x.Id));  // first row stays first
        Assert.Equal(["A", "B", "C"], Attention.Keeping([a, b, c], [b], order: order).Select(x => x.Id));  // no duplicate
        Assert.Equal(["D", "A", "C"], Attention.Keeping([a, c], [d], order: order).Select(x => x.Id));  // unknown id goes first
        Assert.Equal(["A", "B", "C"], Attention.Keeping([a], [c, b], order: order).Select(x => x.Id));  // two kept, any order
    }
}
