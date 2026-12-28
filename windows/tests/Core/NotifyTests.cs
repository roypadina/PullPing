using static PullPing.TestSupport;

namespace PullPing.Tests;

// The 0.7.0 rule: an event pops a panel only when it puts (or keeps) the item in Needs Me.
public sealed class NotifyTests
{
    private PREvent MakeEvent(EventKind kind, string summary = "", bool own = false) => new PREvent(Id: "E", PrID: "P", Kind: kind, Actor: own ? Me : "alice", At: T0, Summary: summary, Url: null, IsOwn: own);

    // My open pull request on head h2: approved, CI green, clean.
    private TrackedPR Mine(Func<TrackedPR, TrackedPR>? change = null)
    {
        var p = new TrackedPR(Id: "P", AccountID: Guid.NewGuid(), FirstTrackedAt: T0);
        p = p with { Roles = [Role.Author] };
        p = p with { HeadOID = "h2" };
        p = p with { ReviewDecision = "APPROVED" };
        p = p with { Ci = CIState.Success };
        p = p with { MergeState = "CLEAN" };
        p = p with { AutoMerge = false };
        p = change?.Invoke(p) ?? p;
        return p;
    }

    private TrackedPR Theirs(ValueSet<Role> roles, string? review = null, string commit = "h1")
    {
        var p = new TrackedPR(Id: "P", AccountID: Guid.NewGuid(), FirstTrackedAt: T0);
        p = p with { Roles = roles };
        p = p with { AuthorLogin = "bob" };
        p = p with { HeadOID = "h2" };
        p = p with { MyReview = review is null ? null : new MyReview(review, commit, T0) };
        return p;
    }

    // As an untouched installation decides it.
    private NeedReason? Reason(PREvent e, TrackedPR pr) => Notify.Reason(e, pr: pr, updates: new AppSettings().Updates);

    // A merged or closed pull request asks for no review, fix or merge; what people say on it still counts.
    [Fact]
    public void TestClosedOrMergedAsksNothingButTalk()
    {
        foreach (var state in new[] { PRState.Closed, PRState.Merged })
        {
            var pr = Mine(x => x with { State = state, MergeState = "DIRTY", Ci = CIState.Failure });
            foreach (var kind in new[] { EventKind.Conflicts, EventKind.CiFailed, EventKind.ReviewChangesRequested, EventKind.ReadyToMerge, EventKind.ReviewRequested, EventKind.ReviewReminder, EventKind.NewCommits })
            {
                Assert.True(Reason(MakeEvent(kind), pr) is null, $"{kind} on {state}");
            }
            Assert.Equal(NeedReason.NewComments, Reason(MakeEvent(EventKind.Comment), pr));
            Assert.Equal(NeedReason.Mentioned, Reason(MakeEvent(EventKind.Mentioned), pr));
            Assert.Equal(NeedReason.Update, Reason(MakeEvent(EventKind.Closed), pr));  // someone else closed or merged mine: an update, no turn
            Assert.Equal(NeedReason.Update, Reason(MakeEvent(EventKind.Merged), pr));
        }
        Assert.Equal(NeedReason.Conflicts, Reason(MakeEvent(EventKind.Conflicts), Mine(x => x with { MergeState = "DIRTY" })));  // open: still a fix
    }

    // The lead (most asking) event picks the case, not the latest one.
    [Fact]
    public void TestPopupCaseUsesTheLead()
    {
        var ci = new PREvent(Id: "E2", PrID: "P", Kind: EventKind.CiFailed, Actor: "CI", At: T0, Summary: "", Url: null, IsOwn: false);
        Assert.Equal(PopupCase.Fix, Notify.CaseOf([MakeEvent(EventKind.Comment), ci], pr: Mine()));
        Assert.Equal(PopupCase.Update, Notify.CaseOf([MakeEvent(EventKind.Merged)], pr: Mine()));
    }

    [Fact]
    public void TestReviewRequests()
    {
        Assert.Equal(NeedReason.ToReview, Reason(MakeEvent(EventKind.ReviewRequested), Theirs([Role.ReviewRequested])));
        Assert.Equal(NeedReason.ReReview, Reason(MakeEvent(EventKind.ReviewRequested), Theirs([Role.ReviewRequested], review: "APPROVED", commit: "h2")));
        Assert.Equal(NeedReason.TeamToReview, Reason(MakeEvent(EventKind.ReviewRequested, summary: "via team core"), Theirs([Role.TeamReviewRequested])));
        Assert.Equal(NeedReason.ToReview, Reason(MakeEvent(EventKind.ReviewReminder), Theirs([Role.ReviewRequested])));
        Assert.Equal(NeedReason.ReReview, Reason(MakeEvent(EventKind.ReviewReminder), Theirs([Role.Reviewer], review: "CHANGES_REQUESTED")));
        Assert.Equal(NeedReason.TeamToReview, Reason(MakeEvent(EventKind.ReviewReminder), Theirs([Role.TeamReviewRequested])));
        Assert.Equal(NeedReason.ToReview, Reason(MakeEvent(EventKind.ReadyForReview), Theirs([Role.ReviewRequested])));
        Assert.Null(Reason(MakeEvent(EventKind.ReadyForReview), Theirs([Role.Commenter])));
    }

    // A new issue in a repository I watch is to triage; comments on it are mine to answer, as on my own issues.
    [Fact]
    public void TestIssuesInMyRepositories()
    {
        var watched = Theirs([]);
        watched = watched with { IsIssue = true };
        watched = watched with { Watched = true };
        Assert.Equal(NeedReason.ToTriage, Reason(MakeEvent(EventKind.IssueOpened), watched));
        Assert.Equal(NeedReason.NewComments, Reason(MakeEvent(EventKind.Comment), watched));
        Assert.Null(Reason(MakeEvent(EventKind.IssueOpened, own: true), watched));
        watched = watched with { Watched = false };
        Assert.True(Reason(MakeEvent(EventKind.Comment), watched) is null, "an issue I only follow: Activity only");
    }

    [Fact]
    public void TestPushesAndDismissalsOnlyForReReview()
    {
        Assert.Equal(NeedReason.ReReview, Reason(MakeEvent(EventKind.NewCommits), Theirs([Role.Reviewer], review: "CHANGES_REQUESTED")));  // pushed since my review
        Assert.Equal(NeedReason.ReReview, Reason(MakeEvent(EventKind.ReviewDismissed), Theirs([Role.Reviewer], review: "DISMISSED")));
        Assert.True(Reason(MakeEvent(EventKind.NewCommits), Theirs([Role.Reviewer], review: "APPROVED")) is null, "approved, they pushed");
        Assert.True(Reason(MakeEvent(EventKind.NewCommits), Theirs([Role.Reviewer], review: "COMMENTED")) is null, "commented only, they pushed");
        Assert.Null(Reason(MakeEvent(EventKind.NewCommits), Mine(x => x with { ReviewDecision = "REVIEW_REQUIRED" })));
        Assert.True(Reason(MakeEvent(EventKind.ReviewDismissed), Theirs([Role.Commenter])) is null, "a review dismissed elsewhere");
    }

    [Fact]
    public void TestMyPullRequest()
    {
        Assert.Equal(NeedReason.ChangesRequested, Reason(MakeEvent(EventKind.ReviewChangesRequested), Mine(x => x with { ReviewDecision = "CHANGES_REQUESTED" })));
        Assert.Equal(NeedReason.CiFailed, Reason(MakeEvent(EventKind.CiFailed), Mine(x => x with { Ci = CIState.Failure })));
        Assert.Equal(NeedReason.Conflicts, Reason(MakeEvent(EventKind.Conflicts), Mine(x => x with { MergeState = "DIRTY" })));
        Assert.Equal(NeedReason.NewComments, Reason(MakeEvent(EventKind.Comment), Mine()));
        Assert.Equal(NeedReason.NewComments, Reason(MakeEvent(EventKind.ReviewCommented), Mine()));
        Assert.Equal(NeedReason.ReadyToMerge, Reason(MakeEvent(EventKind.CiPassed), Mine()));
        Assert.Equal(NeedReason.ReadyToMerge, Reason(MakeEvent(EventKind.ReviewApproved), Mine()));
        Assert.True(Reason(MakeEvent(EventKind.ReviewApproved), Mine(x => x with { Ci = CIState.Pending })) is null, "approved while CI is still running");
        Assert.True(Reason(MakeEvent(EventKind.CiPassed), Mine(x => x with { ReviewDecision = "REVIEW_REQUIRED" })) is null, "CI passed, not mergeable yet");
        Assert.True(Reason(MakeEvent(EventKind.CiPassed), Mine(x => x with { AutoMerge = true })) is null, "auto-merge on");
        foreach (var kind in new[] { EventKind.Labeled, EventKind.Retitled, EventKind.ConvertedToDraft, EventKind.NewCommits })
        {
            Assert.True(Reason(MakeEvent(kind), Mine()) is null, kind.Raw());
        }
    }

    // Every kind, on every item an existing user has: the update adds merged, closed and reopened by someone else on what is
    // mine, and nothing else. (`UpdateRules(kinds: [])` is 0.14.1.)
    [Fact]
    public void TestOnlyOutcomesOnMineAreNew()
    {
        var watched = Theirs([]);
        var assigned = Theirs([Role.Assigned]);
        var opened = Theirs([Role.Author]);
        watched = watched with { IsIssue = true };
        watched = watched with { Watched = true };
        assigned = assigned with { IsIssue = true };
        opened = opened with { IsIssue = true };
        ValueList<(string, TrackedPR, bool Mine)> items = [("my pull request", Mine(), true), ("my draft", Mine(x => x with { IsDraft = true }), true), ("my issue", opened, true), ("assigned issue", assigned, true), ("watched issue", watched, false), ("to review", Theirs([Role.ReviewRequested]), false), ("reviewed", Theirs([Role.Reviewer], review: "APPROVED", commit: "h2"), false), ("followed", Theirs([Role.Commenter]), false), ("no role", Theirs([]), false)];
        foreach (var (name, original, isMine) in items)
        {
            foreach (var state in new[] { PRState.Open, PRState.Closed, PRState.Merged })
            {

                var item = original with { State = state };
                foreach (var kind in RawValue.All<EventKind>().Where(kind => !new EventKind[] { EventKind.DiscussionOpened, EventKind.PullOpened }.Contains(kind)))
                {
                    var before = Notify.Reason(MakeEvent(kind), pr: item, updates: new UpdateRules(kinds: []));
                    var added = before == null && isMine && new EventKind[] { EventKind.Merged, EventKind.Closed, EventKind.Reopened, EventKind.Answered }.Contains(kind);
                    Assert.Equal(added ? NeedReason.Update : before, Reason(MakeEvent(kind), item));
                    Assert.Null(Reason(MakeEvent(kind, own: true), item));
                }
            }
        }
    }

    // The checklist: off means off, a ticked kind alerts on mine, a repository's own list replaces the default one there.
    [Fact]
    public void TestUpdateRules()
    {
        var pr = Mine(x => x with { Repo = "Octo-Org/widgets", ReviewDecision = "REVIEW_REQUIRED" });
        Assert.Null(Notify.Reason(MakeEvent(EventKind.Merged), pr: pr, updates: new UpdateRules(kinds: [EventKind.Closed])));
        Assert.Equal(NeedReason.Update, Notify.Reason(MakeEvent(EventKind.NewCommits), pr: pr, updates: new UpdateRules(kinds: [EventKind.NewCommits])));
        Assert.Equal(NeedReason.NewComments, Notify.Reason(MakeEvent(EventKind.Comment), pr: pr, updates: new UpdateRules(kinds: [])));  // my turn whatever the checklist says
        Assert.True(Notify.Reason(MakeEvent(EventKind.ReviewApproved), pr: pr, updates: UpdateRules.Everything) is null, "not mergeable yet: quiet as before");
        var rules = new UpdateRules(kinds: [EventKind.Merged], byRepo: ValueMap.Of<string, ValueSet<EventKind>>(("octo-org/*", [EventKind.Closed]), ("octo-org/widgets", [EventKind.Labeled])));
        Assert.Equal([EventKind.Labeled], rules.KindsFor(repo: "octo-org/Widgets"));  // the repository over its owner
        Assert.Equal([EventKind.Closed], rules.KindsFor(repo: "octo-org/docs"));
        Assert.Equal([EventKind.Merged], rules.KindsFor(repo: "octo-org-evil/docs"));
        Assert.Null(Notify.Reason(MakeEvent(EventKind.Merged), pr: pr, updates: rules));
        Assert.Equal(NeedReason.Update, Notify.Reason(MakeEvent(EventKind.Labeled), pr: pr, updates: rules));
    }

    // A discussion: new ones by a person are an update, talk counts where I wrote, the rest of a watched one is quiet.
    [Fact]
    public void TestDiscussions()
    {
        var item = Theirs([]);
        item = item with { IsDiscussion = true };
        item = item with { Watched = true };
        Assert.Equal(NeedReason.Update, Reason(MakeEvent(EventKind.DiscussionOpened), item));
        var bot = MakeEvent(EventKind.DiscussionOpened);
        bot = bot with { Bot = true };
        Assert.True(Reason(bot, item) is null, "a bot's is quiet, whatever Ignore Bots says");
        foreach (var kind in new[] { EventKind.Comment, EventKind.Closed, EventKind.Reopened, EventKind.Answered })
        {
            Assert.True(Reason(MakeEvent(kind), item) is null, $"{kind}, only watched");
        }
        Assert.Equal(NeedReason.Mentioned, Reason(MakeEvent(EventKind.Mentioned), item));
        foreach (var role in new[] { Role.Author, Role.Commenter })
        {
            item = item with { Roles = [role] };
            Assert.Equal(NeedReason.NewComments, Reason(MakeEvent(EventKind.Comment), item));
            foreach (var kind in new[] { EventKind.Closed, EventKind.Reopened, EventKind.Answered })
            {
                Assert.Equal(NeedReason.Update, Reason(MakeEvent(kind), item));
            }
        }
    }

    [Fact]
    public void TestOthersPullRequestsAndMentions()
    {
        foreach (var kind in new[] { EventKind.Comment, EventKind.ReviewCommented, EventKind.ReviewChangesRequested, EventKind.CiFailed, EventKind.Conflicts, EventKind.CiPassed, EventKind.Merged })
        {
            Assert.True(Reason(MakeEvent(kind), Theirs([Role.Reviewer], review: "APPROVED", commit: "h2")) is null, kind.Raw());
        }
        Assert.Equal(NeedReason.Mentioned, Reason(MakeEvent(EventKind.Mentioned), Theirs([Role.Commenter])));
        Assert.Equal(NeedReason.Assigned, Reason(MakeEvent(EventKind.Assigned), Theirs([Role.Assigned])));
        var issue = Theirs([Role.Assigned]);
        issue = issue with { IsIssue = true };
        Assert.Equal(NeedReason.NewComments, Reason(MakeEvent(EventKind.Comment), issue));  // an issue assigned to me
    }

    [Fact]
    public void TestOwnEventsNeverAsk()
    {
        Assert.Null(Reason(MakeEvent(EventKind.Comment, own: true), Mine()));
        Assert.Null(Reason(MakeEvent(EventKind.ReviewRequested, own: true), Theirs([Role.ReviewRequested])));
    }

    // A Remind Me reminder asks for me on any item; it never chooses an agent task of its own.
    [Fact]
    public void TestReminder()
    {
        Assert.Equal(NeedReason.Reminder, Reason(MakeEvent(EventKind.Reminder), Mine()));
        Assert.Equal(NeedReason.Reminder, Reason(MakeEvent(EventKind.Reminder), Theirs([Role.Commenter])));
        Assert.Equal(Scenario.General, Scenario.Derive(events: [MakeEvent(EventKind.Reminder)], pr: Theirs([Role.Commenter])));
    }
}
