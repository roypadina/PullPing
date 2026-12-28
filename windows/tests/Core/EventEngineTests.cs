using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class EventEngineTests
{
    private readonly Guid account = Guid.NewGuid();
    private (TrackedPR Pr, ValueList<PREvent> Events) Diff(TrackedPR? old, PRSnapshot s, bool requestedSearch = false, bool reviewedSearch = false, DateTimeOffset? now = null)
    {
        var nowValue = (now ?? T0);
        return EventEngine.Diff(old: old, snapshot: s, me: Me, accountID: account, inRequestedSearch: requestedSearch, inReviewedSearch: reviewedSearch, now: nowValue);
    }

    // A PR tracked before `t0`.
    private TrackedPR Tracked(PRSnapshot? s = null) => Diff(null, s ?? Snap(), now: T0.Plus(-3600)).Pr;

    private ValueList<PREvent> Loud(ValueList<PREvent> events) => events.Where(x => !x.IsOwn).ToValueList();

    [Fact]
    public void TestNewPRSeededTimelineIsSilent()
    {
        var s = Snap(timeline: [Node("IC_1", by: "alice", at: T0.Plus(-600), body: "Nice"), Node("PRR_1", type: "PullRequestReview", by: "carol", at: T0.Plus(-300), review: "APPROVED")]);
        var (pr, events) = Diff(null, s);
        Assert.Equal([EventKind.Comment, EventKind.ReviewApproved], events.Select(x => x.Kind));
        Assert.True(Loud(events).Count == 0);
        Assert.Equal(T0, pr.FirstTrackedAt);
        Assert.Equal([], pr.Roles);
    }

    // Session discovery needs it; a refresh that does not say keeps it.
    [Fact]
    public void TestKeepsWhenTheItemWasOpened()
    {
        var s = Snap();
        s = s with { CreatedAt = T0.Plus(-7200) };
        var pr = Tracked(s);
        Assert.Equal(s.CreatedAt, pr.CreatedAt);
        s = s with { CreatedAt = null };
        Assert.Equal(T0.Plus(-7200), Diff(pr, s).Pr.CreatedAt);
    }

    [Fact]
    public void TestNewPRWithMeRequestedEmitsOneReviewRequested()
    {
        var (pr, events) = Diff(null, Snap(requested: [Me]), requestedSearch: true);
        Assert.Equal([EventKind.ReviewRequested], Loud(events).Select(x => x.Kind));
        Assert.Equal("bob", events.FirstOrDefault()?.Actor);
        Assert.Equal($"rr:dana:{Iso(T0)}", events.FirstOrDefault()?.Id);
        Assert.True(pr.Roles.Contains(Role.ReviewRequested));
    }

    [Fact]
    public void TestNewPRAssignedAndMentioned()
    {
        var s = Snap(assignees: [Me], timeline: [Node("IC_1", by: "alice", at: T0.Plus(-600), body: "@dana can you look?"), Node("IC_2", by: "carol", at: T0.Plus(-90_000), body: "old ping @dana")], body: "Fixes it. cc @DANA");
        var (pr, events) = Diff(null, s);
        Assert.Equal(["IC_1", $"assign:dana:{Iso(T0)}", "body:PR_1"], Loud(events).Select(x => x.Id));
        Assert.Equal([EventKind.Mentioned, EventKind.Assigned, EventKind.Mentioned], Loud(events).Select(x => x.Kind));
        Assert.True(events.FirstOrDefault(x => x.Id == "IC_2")!.IsOwn);  // older than 24 h: seeded, silent
        Assert.True(pr.Roles.IsSupersetOf([Role.Assigned, Role.Mentioned]));
    }

    [Fact]
    public void TestMyNewPRNeverNotifiesMe()
    {
        var (pr, events) = Diff(null, Snap(author: Me, assignees: [Me], body: "@dana self note"));
        Assert.True(Loud(events).Count == 0);
        Assert.True(pr.Roles.Contains(Role.Author));
    }

    [Fact]
    public void TestOwnCommentIsOwn()
    {
        var (pr, events) = Diff(Tracked(), Snap(timeline: [Node("IC_1", by: "Dana", at: T0, body: "Fixed")]));
        Assert.Equal([true], events.Select(x => x.IsOwn));
        Assert.True(pr.Roles.Contains(Role.Commenter));
    }

    // A dismissed item stays away until someone else does something new on it, and then asks only for that.
    [Fact]
    public void TestDismissedComesBackOnSomethingNewByOthers()
    {
        var old = Tracked(Snap(requested: [Me]));
        old = old with { Roles = old.Roles.Add(Role.ReviewRequested) };
        Attention.Dismiss(ref old, now: T0);
        Assert.Null(Attention.NeedReasonOf(old));
        Assert.Equal(0, Attention.Unread(old));
        bool Hidden(PRSnapshot s) => Diff(old, s).Pr.Hidden;
        Assert.True(Hidden(Snap(requested: [Me])), "nothing new");
        Assert.True(Hidden(Snap(requested: [Me], timeline: [Node("IC_1", by: "Dana", at: T0, body: "Mine")])), "my own comment");
        Assert.True(Hidden(Snap(ci: CIState.Failure, requested: [Me])), "checks on someone else's pull request");
        Assert.False(Hidden(Snap(requested: [Me], timeline: [Node("IC_1", by: "alice", at: T0, body: "Ping")])), "a comment");
        Assert.False(Hidden(Snap(head: "bbb2222", requested: [Me])), "a push");
        old = old with { Roles = [Role.Author] };
        bool Back(EventKind kind, bool own = false) => Attention.BringsBack(new PREvent(Id: "E", PrID: old.Id, Kind: kind, Actor: "CI", At: T0, Summary: "", Url: null, IsOwn: own), old);
        Assert.True(Back(EventKind.CiFailed) && Back(EventKind.Conflicts) && Back(EventKind.ReadyToMerge) && Back(EventKind.Merged), "my own pull request");
        Assert.False(Back(EventKind.CiPassed) || Back(EventKind.Labeled) || Back(EventKind.Retitled) || Back(EventKind.ConvertedToDraft) || Back(EventKind.Comment, own: true));
        old = old with { ReviewDecision = "APPROVED" };
        old = old with { Ci = CIState.Success }; old = old with { MergeState = "CLEAN" };
        Assert.True(Back(EventKind.CiPassed), "it can be merged now");
        old = old with { RemindAt = T0 };
        Assert.NotNull(Remind.Fire(ref old, now: T0));
        Assert.False(old.Hidden, "a reminder I set comes back too");
    }

    [Fact]
    public void TestCommentAndMention()
    {
        var (pr, events) = Diff(Tracked(), Snap(timeline: [Node("IC_1", by: "alice", at: T0, body: "Looks good\nmore"), Node("IC_2", by: "bob", at: T0.Plus(1), body: "ping @Dana!")]));
        Assert.Equal([EventKind.Comment, EventKind.Mentioned], events.Select(x => x.Kind));
        Assert.Equal("Looks good", events.FirstOrDefault()?.Summary);
        Assert.True(Loud(events).Count == 2);
        Assert.True(pr.Roles.Contains(Role.Mentioned));
    }

    [Fact]
    public void TestMentionIsWholeWord()
    {
        Assert.True(EventEngine.Mentions("hi @dana.", "dana"));
        Assert.True(EventEngine.Mentions("(@DANA)", "dana"));
        Assert.False(EventEngine.Mentions("hi @danax", "dana"));
        Assert.False(EventEngine.Mentions("hi @dana-bot", "dana"));
        Assert.False(EventEngine.Mentions("mail@dana", "dana"));
    }

    [Fact]
    public void TestReviews()
    {
        var commented = Node("PRR_3", type: "PullRequestReview", by: "carol", at: T0.Plus(2), review: "COMMENTED");
        commented = commented with { CommentCount = 3 };
        commented = commented with { CommentPath = "Sources/Cache.swift" };
        commented = commented with { CommentBody = "Rename this\nplease" };
        var reply = Node("PRR_4", type: "PullRequestReview", by: "alice", at: T0.Plus(3), review: "COMMENTED");
        reply = reply with { CommentCount = 1 };
        reply = reply with { CommentPath = "README.md" };
        reply = reply with { CommentBody = "Agreed" };
        var (_, events) = Diff(Tracked(), Snap(timeline: [Node("PRR_1", type: "PullRequestReview", by: "alice", at: T0, body: "LGTM", review: "APPROVED"), Node("PRR_2", type: "PullRequestReview", by: "bob", at: T0.Plus(1), review: "CHANGES_REQUESTED"), commented, reply, Node("PRR_5", type: "PullRequestReview", by: "bob", at: T0.Plus(4), review: "DISMISSED"), Node("PRR_6", type: "PullRequestReview", by: "bob", at: T0.Plus(5), body: "@dana see inline", review: "COMMENTED")]));
        Assert.Equal([EventKind.ReviewApproved, EventKind.ReviewChangesRequested, EventKind.ReviewCommented, EventKind.ReviewCommented, EventKind.ReviewCommented, EventKind.Mentioned], events.Select(x => x.Kind));
        Assert.Equal(["LGTM", "", "Sources/Cache.swift: Rename this (+2 more)", "README.md: Agreed", "@dana see inline", "@dana see inline"], events.Select(x => x.Summary));
        Assert.Equal("mention:PRR_6", events.LastOrDefault()?.Id);
    }

    [Fact]
    public void TestNewCommitsByOthersNotifyMineAreSilent()
    {
        var old = Tracked();
        var bob = Diff(old, Snap(head: "bbb2222")).Events;
        Assert.Equal([EventKind.NewCommits], bob.Select(x => x.Kind));
        Assert.Equal("head:bbb2222", bob.FirstOrDefault()?.Id);
        Assert.False(bob[0].IsOwn);
        var mine = Snap(head: "ccc3333");
        mine = mine with { HeadAuthorLogin = Me };
        Assert.Equal([true], Diff(old, mine).Events.Select(x => x.IsOwn));
    }

    [Fact]
    public void TestForcePushReplacesHeadEvent()
    {
        var push = Node("HFP_1", type: "HeadRefForcePushedEvent", by: "bob", at: T0);
        push = push with { Detail = "bbb2222" };
        var events = Diff(Tracked(), Snap(head: "bbb2222", timeline: [push])).Events;
        Assert.Equal(["HFP_1"], events.Select(x => x.Id));
        Assert.Equal("force-pushed bbb2222", events.FirstOrDefault()?.Summary);
    }

    [Fact]
    public void TestCITransitionsAndHeadReset()
    {
        var pr = Tracked(Snap(ci: CIState.Pending));
        ValueList<PREvent> events = null!;
        (pr, events) = Diff(pr, Snap(ci: CIState.Success));
        Assert.Equal([EventKind.CiPassed], events.Select(x => x.Kind));
        Assert.Equal("CI", events.FirstOrDefault()?.Actor);
        var failing = Snap(ci: CIState.Failure);
        failing = failing with { Checks = [new CheckSummary(Name: "build", State: CIState.Success, Url: null), new CheckSummary(Name: "lint", State: CIState.Failure, Url: new Url("https://ci.example.com/lint"))] };
        (pr, events) = Diff(pr, failing);
        Assert.Equal([EventKind.CiFailed], events.Select(x => x.Kind));
        Assert.Equal("lint", events.FirstOrDefault()?.Summary);
        Assert.Equal(new Url("https://ci.example.com/lint"), events.FirstOrDefault()?.Url);
        (pr, events) = Diff(pr, failing);
        Assert.True(events.Count == 0);  // no transition
        (pr, events) = Diff(pr, Snap(head: "bbb2222", ci: CIState.Pending));
        Assert.Equal([EventKind.NewCommits], events.Select(x => x.Kind));  // head change resets CI silently
        Assert.Equal(CIState.Pending, pr.Ci);
        (pr, events) = Diff(pr, Snap(head: "bbb2222", ci: CIState.Success));
        Assert.Equal(["ci:bbb2222:success"], events.Select(x => x.Id));
    }

    [Fact]
    public void TestDuplicateNodeAcrossDiffsIsOneEvent()
    {
        var s = Snap(timeline: [Node("IC_1", by: "alice", at: T0, body: "Hi")]);
        var first = Diff(Tracked(), s);
        Assert.Single(first.Events);
        Assert.True(Diff(first.Pr, s).Events.Count == 0);
    }

    [Fact]
    public void TestMergedAndClosedSameMinuteIsOnlyMerged()
    {
        var (pr, events) = Diff(Tracked(), Snap(timeline: [Node("ME_1", type: "MergedEvent", by: "carol", at: T0), Node("CE_1", type: "ClosedEvent", by: "carol", at: T0.Plus(5))], state: PRState.Merged));
        Assert.Equal([EventKind.Merged], events.Select(x => x.Kind));
        Assert.Contains("CE_1", pr.SeenEventIDs);
        Assert.Equal(PRState.Merged, pr.State);
    }

    [Fact]
    public void TestOtherTimelineKinds()
    {
        var rename = Node("RT_1", type: "RenamedTitleEvent", by: "bob", at: T0.Plus(5));
        rename = rename with { Detail = "New title" };
        var kinds = Diff(Tracked(), Snap(timeline: [Node("RFR_1", type: "ReadyForReviewEvent", by: "bob", at: T0), Node("CTD_1", type: "ConvertToDraftEvent", by: "bob", at: T0.Plus(1)), Node("CE_1", type: "ClosedEvent", by: "bob", at: T0.Plus(2)), Node("RE_1", type: "ReopenedEvent", by: "bob", at: T0.Plus(3)), Node("RD_1", type: "ReviewDismissedEvent", by: "bob", at: T0.Plus(4)), rename])).Events.Select(x => x.Kind);
        Assert.Equal([EventKind.ReadyForReview, EventKind.ConvertedToDraft, EventKind.Closed, EventKind.Reopened, EventKind.ReviewDismissed, EventKind.Retitled], kinds);
    }

    [Fact]
    public void TestLabelEventsOnPullRequests()
    {
        var added = Node("LE_1", type: "LabeledEvent", by: "alice", at: T0);
        added = added with { Detail = "bug" };
        var removed = Node("UNLE_1", type: "UnlabeledEvent", by: "alice", at: T0.Plus(1));
        removed = removed with { Detail = "needs-triage" };
        var events = Diff(Tracked(), Snap(timeline: [added, removed])).Events;
        Assert.Equal([EventKind.Labeled, EventKind.Labeled], events.Select(x => x.Kind));
        Assert.Equal(["added bug", "removed needs-triage"], events.Select(x => x.Summary));
        Assert.DoesNotContain(events, x => x.IsOwn);
    }

    [Fact]
    public void TestIssueClosedReasonLabelsAndAssignment()
    {
        var s = Snap(author: Me);
        s = s with { IsIssue = true };
        var old = Tracked(s);
        Assert.True(old.IsIssue);
        var closed = Node("CE_1", type: "ClosedEvent", by: "alice", at: T0);
        closed = closed with { Detail = "not planned" };
        var label = Node("LE_1", type: "LabeledEvent", by: "alice", at: T0.Plus(1));
        label = label with { Detail = "wontfix" };
        s = s with { Timeline = [closed, label] };
        s = s with { State = PRState.Closed };
        s = s with { StateReason = "NOT_PLANNED" };
        s = s with { Assignees = [Me] };
        var (pr, events) = Diff(old, s);
        Assert.Equal([EventKind.Closed, EventKind.Labeled, EventKind.Assigned], events.Select(x => x.Kind));
        Assert.Equal(["as not planned", "added wontfix", ""], events.Select(x => x.Summary));
        Assert.True(pr.IsIssue);
        Assert.Equal("NOT_PLANNED", pr.StateReason);
        Assert.True(pr.Roles.IsSupersetOf([Role.Author, Role.Assigned]));
        // A pull request's ClosedEvent carries no reason.
        var prClosed = Diff(Tracked(), Snap(timeline: [Node("CE_2", type: "ClosedEvent", by: "bob", at: T0)])).Events;
        Assert.Equal([""], prClosed.Select(x => x.Summary));
    }

    // A new issue in a repository I watch, opened by someone else after watching began: one `issueOpened`, its first event.
    [Fact]
    public void TestIssueOpenedInAWatchedRepository()
    {
        var since = T0.Plus(-3600);
        PRSnapshot Issue(string author = "alice", DateTimeOffset? created = default, bool isIssue = true)
        {
            var s = Snap("I_1", author: author, timeline: [Node("IC_1", by: "carol", at: T0.Plus(-30), body: "@dana fyi")], body: "\n  The list crashes when empty.\nSteps: …");
            s = s with { IsIssue = isIssue };
            s = s with { CreatedAt = created };
            return s;
        }
        ValueList<PREvent> Opened(PRSnapshot s, TrackedPR? old = null, DateTimeOffset? watchedSince = default) => EventEngine.Diff(old: old, snapshot: s, me: Me, accountID: account, inRequestedSearch: false, inReviewedSearch: false, watchedSince: watchedSince, now: T0).Events.Where(x => x.Kind == EventKind.IssueOpened).ToValueList();
        var (pr, events) = EventEngine.Diff(old: null, snapshot: Issue(created: T0.Plus(-60)), me: Me, accountID: account, inRequestedSearch: false, inReviewedSearch: false, watchedSince: since, now: T0);
        Assert.Equal([EventKind.IssueOpened, EventKind.Mentioned], events.Select(x => x.Kind));
        var e = Assert.IsType<PREvent>(events.FirstOrDefault());
        Assert.Equal(["opened:I_1", "alice", "The list crashes when empty."], [e.Id, e.Actor, e.Summary]);
        Assert.Equal(T0.Plus(-60), e.At);
        Assert.False(e.IsOwn);
        Assert.Null(e.Seeded);
        Assert.Equal(e, pr.Events.FirstOrDefault());
        Assert.Single(Opened(Issue(created: since), watchedSince: since));  // at the moment watching began
        Assert.True(Opened(Issue(created: since.Plus(-1)), watchedSince: since).Count == 0, "already open when watching began");
        Assert.True(Opened(Issue(author: "Dana", created: T0.Plus(-60)), watchedSince: since).Count == 0, "mine");
        Assert.True(!EventEngine.Diff(old: null, snapshot: Issue(author: "Dana-Work", created: T0.Plus(-60)), me: Me, accountID: account, inRequestedSearch: false, inReviewedSearch: false, watchedSince: since, ownLogins: (ValueSet<string>)["dana-work"], now: T0).Events.Where(x => x.Kind == EventKind.IssueOpened).Any(), "opened from my other account");
        Assert.True(Opened(Issue(created: T0.Plus(-60)), old: pr, watchedSince: since).Count == 0, "not new");
        Assert.True(Opened(Issue(created: T0.Plus(-60)), watchedSince: null).Count == 0, "not watched");
        Assert.True(Opened(Issue(created: null), watchedSince: since).Count == 0, "no creation date");
        Assert.True(Opened(Issue(created: T0.Plus(-60), isIssue: false), watchedSince: since).Count == 0, "a pull request");
    }

    [Fact]
    public void TestRequestRemovedDropsRoleWithoutEvent()
    {
        var old = Diff(Tracked(), Snap(requested: [Me]), requestedSearch: true).Pr;
        Assert.True(old.Roles.Contains(Role.ReviewRequested));
        var (pr, events) = Diff(old, Snap());
        Assert.True(!events.Any());
        Assert.False(pr.Roles.Contains(Role.ReviewRequested));
    }

    [Fact]
    public void TestTeamRequestNeedsRequestedSearch()
    {
        var old = Tracked();
        var silent = Diff(old, Snap(teams: ["core"]), requestedSearch: false);
        Assert.True(silent.Events.Count == 0);
        Assert.False(silent.Pr.Roles.Contains(Role.TeamReviewRequested));
        var (pr, events) = Diff(old, Snap(teams: ["core"]), requestedSearch: true);
        Assert.Equal([EventKind.ReviewRequested], events.Select(x => x.Kind));
        Assert.Equal("via team core", events.FirstOrDefault()?.Summary);
        Assert.True(pr.Roles.Contains(Role.TeamReviewRequested));
    }

    [Fact]
    public void TestReviewerRoleAndWatermark()
    {
        var (pr, _) = Diff(Tracked(), Snap(timeline: [Node("IC_1", by: "alice", at: T0.Plus(500))], updatedAt: T0), reviewedSearch: true);
        Assert.True(pr.Roles.Contains(Role.Reviewer));
        Assert.Equal(T0.Plus(500), pr.LastSeenAt);
    }

    [Fact]
    public void TestNodesOlderThanTheWatermarkStaySilentAfterSeenEviction()
    {
        var old = Tracked();  // watermark t0
        old = old with { SeenEventIDs = (Enumerable.Range(0, 300)).Select(x => $"newer-{x}").ToValueList() };  // IC_old was evicted from the 300 cap
        var s = Snap(timeline: [Node("IC_old", by: "alice", at: T0.Plus(-7200)), Node("IC_new", by: "alice", at: T0.Plus(-30))]);
        Assert.Equal(["IC_new"], Diff(old, s).Events.Select(x => x.Id));
    }

    [Fact]
    public void TestCaps()
    {
        var old = Tracked();
        old = old with { SeenEventIDs = (Enumerable.Range(0, 300)).Select(x => $"old-{x}").ToValueList() };
        old = old with { Events = (Enumerable.Range(0, 50)).Select(x => new PREvent(Id: $"old-{x}", PrID: "PR_1", Kind: EventKind.Comment, Actor: "alice", At: T0, Summary: "", Url: null, IsOwn: false)).ToValueList() };
        var timeline = (Enumerable.Range(0, 5)).Select(x => Node($"IC_new_{x}", by: "bob", at: T0.Plus((double)x)));
        var pr = Diff(old, Snap(timeline: timeline.ToArray())).Pr;
        Assert.Equal(300, pr.SeenEventIDs.Count);
        Assert.Equal("IC_new_4", pr.SeenEventIDs.LastOrDefault());
        Assert.Equal(50, pr.Events.Count);
        Assert.Equal("IC_new_4", pr.Events.LastOrDefault()?.Id);
        Assert.Equal("old-5", pr.Events.FirstOrDefault()?.Id);
    }

    [Fact]
    public void TestConflictsOncePerHead()
    {
        PRSnapshot Conflicted(string head, string mergeState = "DIRTY")
        {
            var s = Snap(author: Me, head: head);
            s = s with { MergeState = mergeState };
            return s;
        }
        var pr = Tracked(Conflicted("aaa1111", "CLEAN"));
        var (updated, events) = Diff(pr, Conflicted("aaa1111"));
        pr = updated;
        Assert.Equal(["conflict:aaa1111"], Loud(events).Select(x => x.Id));
        Assert.Equal(["Conflicts", "CI"], new[] { events.FirstOrDefault()?.Kind.Label, events.FirstOrDefault()?.Actor });
        (pr, events) = Diff(pr, Conflicted("aaa1111", "UNKNOWN"));
        (pr, events) = Diff(pr, Conflicted("aaa1111"));
        Assert.Equal([], events.Where(x => x.Kind == EventKind.Conflicts));  // same head: once
        (pr, events) = Diff(pr, Conflicted("bbb2222"));
        Assert.Equal(["conflict:bbb2222"], events.Where(x => x.Kind == EventKind.Conflicts).Select(x => x.Id));  // a push that still conflicts
        // Already conflicted when last refreshed (e.g. before 0.7.0): no event.
        Assert.Equal([], Diff(Tracked(Conflicted("ccc3333")), Conflicted("ccc3333")).Events.Where(x => x.Kind == EventKind.Conflicts));
    }

    // GitHub reports a closed or merged pull request as DIRTY once the base moves on: no conflict (or CI) event then, and one
    // again when it is reopened still conflicted.
    [Fact]
    public void TestNoConflictOrCIEventOnceClosedOrMerged()
    {
        PRSnapshot Mine(PRState state, string mergeState, CIState ci = CIState.Pending)
        {
            var s = Snap(author: Me, ci: ci, state: state);
            s = s with { MergeState = mergeState };
            return s;
        }
        foreach (var state in new[] { PRState.Closed, PRState.Merged })
        {
            var (_, events) = Diff(Tracked(Mine(PRState.Open, "CLEAN")), Mine(state, "DIRTY", ci: CIState.Failure));
            Assert.Equal([], events.Where(x => new EventKind[] { EventKind.Conflicts, EventKind.CiFailed, EventKind.CiPassed }.Contains(x.Kind)));
        }
        var open = Diff(Tracked(Mine(PRState.Open, "CLEAN")), Mine(PRState.Open, "DIRTY")).Events;
        Assert.Equal([EventKind.Conflicts], Loud(open).Select(x => x.Kind));  // open and conflicted still fires
        var closed = Diff(Tracked(Mine(PRState.Open, "CLEAN")), Mine(PRState.Closed, "DIRTY")).Pr;
        var reopened = Diff(closed, Mine(PRState.Open, "DIRTY"), now: T0.Plus(60)).Events;
        Assert.Equal(["conflict:aaa1111"], reopened.Where(x => x.Kind == EventKind.Conflicts).Select(x => x.Id));  // reopened still conflicted
    }

    // CI passed (or the approval came) while mergeStateStatus was still UNKNOWN: Ready to merge fires once it resolves.
    [Fact]
    public void TestReadyToMergeWhenMergeStateResolves()
    {
        PRSnapshot Mine(CIState ci, string mergeState, string head = "aaa1111")
        {
            var s = Snap(author: Me, head: head, ci: ci);
            s = s with { ReviewDecision = "APPROVED" };
            s = s with { MergeState = mergeState };
            s = s with { AutoMerge = false };
            return s;
        }
        var pr = Tracked(Mine(CIState.Pending, "UNKNOWN"));
        ValueList<PREvent> events = null!;
        (pr, events) = Diff(pr, Mine(CIState.Success, "UNKNOWN"));
        Assert.Equal([EventKind.CiPassed], events.Select(x => x.Kind));
        Assert.True(Notify.Reason(events[0], pr: pr, updates: new UpdateRules()) is null, "not mergeable yet: Activity only");
        (pr, events) = Diff(pr, Mine(CIState.Success, "CLEAN"));
        Assert.Equal(["ready:aaa1111"], events.Select(x => x.Id));
        Assert.Equal(["Ready to merge", "CI"], new[] { events.FirstOrDefault()?.Kind.Label, events.FirstOrDefault()?.Actor });
        Assert.Equal(NeedReason.ReadyToMerge, Notify.Reason(events[0], pr: pr, updates: UpdateRules.Everything));
        Assert.Equal([], Diff(pr, Mine(CIState.Success, "CLEAN")).Events);  // once
        // CI passing straight into a clean state says it itself: no second event.
        (pr, events) = Diff(pr, Mine(CIState.Pending, "UNKNOWN", head: "bbb2222"));
        (pr, events) = Diff(pr, Mine(CIState.Success, "CLEAN", head: "bbb2222"));
        Assert.Equal([EventKind.CiPassed], events.Select(x => x.Kind));
        Assert.Equal(NeedReason.ReadyToMerge, Notify.Reason(events[0], pr: pr, updates: UpdateRules.Everything));
    }

    // ignoreBots
    private (TrackedPR Pr, ValueList<PREvent> Events) BotDiff(TrackedPR? old, PRSnapshot s, bool ignoreBots) => EventEngine.Diff(old: old, snapshot: s, me: Me, accountID: account, inRequestedSearch: false, inReviewedSearch: false, ignoreBots: ignoreBots, now: T0);

    private TimelineNode BotNode(string id, string type = "IssueComment", string body = "", string? review = null)
    {
        var n = Node(id, type: type, by: "claude", at: T0, body: body, review: review);
        n = n with { ActorIsBot = true };
        return n;
    }

    [Fact]
    public void TestBotMentionSilentWithIgnoreBots()
    {
        var s = Snap(author: Me, timeline: [BotNode("IC_1", body: "@dana done"), BotNode("PRR_1", "PullRequestReview", body: "LGTM", review: "COMMENTED")]);
        var (pr, events) = BotDiff(Tracked(Snap(author: Me)), s, ignoreBots: true);
        Assert.Equal([EventKind.Mentioned, EventKind.ReviewCommented], events.Select(x => x.Kind));
        Assert.Equal([true, true], events.Select(x => x.IsOwn));
        Assert.Equal([true, true], events.Select(x => x.Bot));
        Assert.Null(events[0].Seeded);
        Assert.False(pr.Roles.Contains(Role.Mentioned), "a bot's mention doesn't make me mentioned");
        Assert.True(events.All(x => Notify.Reason(x, pr: pr, updates: UpdateRules.Everything) == null));
        Assert.Equal(0, Attention.Unread(pr));
        Assert.Equal(ActivityEntry.Quiets.Bot, ActivityEntry.Quiets.Reason(events[0], pr: pr, settings: new AppSettings(), offered: false, now: T0));
        Assert.Null(ActivityEntry.OfEvent(e: events[0], pr: pr, account: Me, panel: ActivityEntry.Panels.NotShown, quiet: ActivityEntry.Quiets.Bot, phone: false, updates: UpdateRules.Everything, at: T0).Own);
    }

    [Fact]
    public void TestBotMentionNotifiesWithoutIgnoreBots()
    {
        var (pr, events) = BotDiff(Tracked(Snap(author: Me)), Snap(author: Me, timeline: [BotNode("IC_1", body: "@dana done")]), ignoreBots: false);
        Assert.Equal([false], events.Select(x => x.IsOwn));
        Assert.Equal(true, events.FirstOrDefault()?.Bot);
        Assert.True(pr.Roles.Contains(Role.Mentioned));
        Assert.Equal(NeedReason.Mentioned, Notify.Reason(events[0], pr: pr, updates: UpdateRules.Everything));
    }

    [Fact]
    public void TestPeopleStayLoudWithIgnoreBots()
    {
        var events = BotDiff(Tracked(), Snap(timeline: [Node("IC_1", by: "alice", at: T0, body: "@dana look")]), ignoreBots: true).Events;
        Assert.Equal([false], events.Select(x => x.IsOwn));
        Assert.Null(events.FirstOrDefault()?.Bot);
    }

    [Fact]
    public void TestBotOpenedPRBodyMentionSilent()
    {
        var s = Snap(author: "dependabot", body: "cc @dana");
        s = s with { AuthorIsBot = true };
        Assert.Equal([], Loud(BotDiff(null, s, ignoreBots: true).Events));
        Assert.Equal([EventKind.Mentioned], Loud(BotDiff(null, s, ignoreBots: false).Events).Select(x => x.Kind));
    }

    // CI results go quiet; Ready to merge still comes, since a silenced CI pass doesn't say it.
    [Fact]
    public void TestCIQuietWithIgnoreBotsButReadyToMergeStays()
    {
        PRSnapshot Mine(CIState ci, string mergeState)
        {
            var s = Snap(author: Me, ci: ci);
            s = s with { ReviewDecision = "APPROVED" };
            s = s with { MergeState = mergeState };
            s = s with { AutoMerge = false };
            return s;
        }
        var pr = BotDiff(null, Mine(CIState.Pending, "BLOCKED"), ignoreBots: true).Pr;
        ValueList<PREvent> events = null!;
        (pr, events) = BotDiff(pr, Mine(CIState.Failure, "BLOCKED"), ignoreBots: true);
        Assert.Equal([EventKind.CiFailed], events.Select(x => x.Kind));
        Assert.Equal([true], events.Select(x => x.IsOwn));
        Assert.Null(Notify.Reason(events[0], pr: pr, updates: UpdateRules.Everything));
        (pr, events) = BotDiff(pr, Mine(CIState.Success, "CLEAN"), ignoreBots: true);
        Assert.Equal([EventKind.CiPassed, EventKind.ReadyToMerge], events.Select(x => x.Kind));
        Assert.Equal([true, false], events.Select(x => x.IsOwn));
        Assert.Equal(NeedReason.ReadyToMerge, Notify.Reason(events[1], pr: pr, updates: UpdateRules.Everything));
        // Off: CI failed notifies as before.
        var loudFail = BotDiff(BotDiff(null, Mine(CIState.Pending, "BLOCKED"), ignoreBots: false).Pr, Mine(CIState.Failure, "BLOCKED"), ignoreBots: false);
        Assert.Equal([false], loudFail.Events.Select(x => x.IsOwn));
        Assert.Equal(NeedReason.CiFailed, Notify.Reason(loudFail.Events[0], pr: loudFail.Pr, updates: UpdateRules.Everything));
    }

    [Fact]
    public void TestReviewTurnFieldsAreCopied()
    {
        var s = Snap();
        s = s with { MyReview = new MyReview(State: "APPROVED", CommitOID: "aaa1111", SubmittedAt: T0) };
        s = s with { AutoMerge = true };
        var pr = Diff(Tracked(), s).Pr;
        Assert.Equal(s.MyReview, pr.MyReview);
        Assert.Equal(true, pr.AutoMerge);
    }
}
