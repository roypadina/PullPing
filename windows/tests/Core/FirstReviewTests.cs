using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class FirstReviewTests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly Account account = new(Me);
    private Automation first;
    private readonly Automation after;
    private readonly Automation approved;

    public FirstReviewTests()
    {
        first = new("First review", [EventKind.ReviewRequested, EventKind.ReadyForReview], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, MyReview = MyReviewCondition.NotReviewed, Scope = AutomationScope.Others };
        after = new("After my review", [EventKind.NewCommits, EventKind.ReviewRequested, EventKind.Comment], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, MyReview = MyReviewCondition.NotApproved, SessionID = Automation.LinkedSession };
        approved = new("After my approval", [EventKind.NewCommits], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, MyReview = MyReviewCondition.Approved, SessionID = Automation.LinkedSession };
    }

    public void Dispose() => folder.Dispose();

    private static DateTimeOffset Minutes(double n) => T0.Plus(n * 60);

    private TrackedPR Pr(string head, string id = "PR_1") => new(id, account.Id, T0)
    { Repo = "octo-org/widgets", Number = 12, AuthorLogin = "alice", Roles = [Role.ReviewRequested], HeadOID = head };

    private static TrackedPR Reviewed(TrackedPR pr, string commit, string state = "COMMENTED") =>
        pr with { MyReview = new(state, commit, T0) };

    private static PREvent Push(string head, DateTimeOffset at, string id = "PR_1", bool own = false) =>
        new($"head:{head}", id, EventKind.NewCommits, own ? Me : "alice", at, "", null, own);

    private RunRecord Started(string id = "PR_1", DateTimeOffset? at = null, string head = "a1", bool ok = true) =>
        new(first.Id, id, $"rr:{(at ?? T0).ToUnixTimeSeconds()}", at ?? T0, ok, "", Head: head);

    private AutomationMatcher.Planned Poll(IReadOnlyList<PREvent> events, IEnumerable<TrackedPR> prs, IReadOnlyList<RunRecord> runs, DateTimeOffset at,
        IReadOnlyList<QueuedRun>? queue = null, IReadOnlyList<Automation>? rules = null, int budget = 3)
    {
        var byID = prs.ToDictionary(x => x.Id);
        return AutomationMatcher.Plan(events, byID, rules ?? [first, after, approved], runs, true, false, [account], at,
            queue: queue, budget: budget, stacked: Stacks.Keys(byID).Keys.ToHashSet());
    }

    // Two pushes during the review, saved and loaded in between.
    private ValueList<QueuedRun> Held()
    {
        var one = Poll([Push("b2", Minutes(12))], [Pr("b2")], [Started()], Minutes(12));
        Assert.True(one.Auto.Count == 0 && one.Skipped.Count == 0);
        Assert.Equal([T0], one.Queued.Select(x => x.FirstReview));
        var loaded = AutomationStore.Decode(AutomationStore.Encode(new AutomationFile { QueuedRuns = one.Queued })).QueuedRuns;
        Assert.Equal(one.Queued, loaded);
        var two = Poll([Push("c3", Minutes(20))], [Pr("c3")], [Started()], Minutes(20), loaded);
        Assert.Equal(["head:c3"], two.Queued.Select(x => x.Event.Id)); // One wait, for the newest push.
        return two.Queued;
    }

    [Fact]
    public void TestAPushDuringTheFirstReviewStartsOneReReviewOnceItIsPosted()
    {
        var queue = Held();
        foreach (var (state, rule) in new[] { ("COMMENTED", after), ("APPROVED", approved) })
        {
            var posted = Poll([], [Reviewed(Pr("c3"), "a1", state)], [Started()], Minutes(25), queue);
            Assert.Equal([rule.Id], posted.Auto.Select(x => x.Automation.Id));
            Assert.Equal(["head:c3"], posted.Auto.Select(x => x.Event.Id));
            Assert.True(posted.Queued.Count == 0 && posted.Skipped.Count == 0);
        }
        var both = Poll([Push("d4", Minutes(25))], [Reviewed(Pr("d4"), "a1")], [Started()], Minutes(25), queue);
        Assert.Equal([1, 0], new[] { both.Auto.Count, both.Queued.Count });
    }

    [Fact]
    public void TestAReviewThatCoversTheNewestCommitEndsTheWait()
    {
        var covered = Poll([], [Reviewed(Pr("c3"), "c3")], [Started()], Minutes(25), Held());
        Assert.True(covered.Auto.Count == 0 && covered.Queued.Count == 0);
        Assert.Equal(["your review already covers this commit"], covered.Skipped.Select(x => x.Why));
        var unmatched = Poll([], [Reviewed(Pr("c3"), "a1", "APPROVED")], [Started()], Minutes(25), Held(), [first, after]);
        Assert.Equal(["no re-review rule fits the review you posted"], unmatched.Skipped.Select(x => x.Why));
    }

    [Fact]
    public void TestAReviewThatWasNeverPostedStartsAgainOnce()
    {
        var queue = Held();
        Assert.Equal([Minutes(20)], queue.Select(x => x.HeadsUp));
        Assert.Equal(queue, Poll([], [Pr("c3")], [Started()], Minutes(49), queue).Queued);
        var gone = Poll([], [Pr("c3")], [Started()], Minutes(50), queue);
        Assert.Equal([first.Id], gone.Auto.Select(x => x.Automation.Id));
        Assert.Equal([EventKind.ReviewRequested], gone.Auto.Select(x => x.Event.Kind));
        Assert.Empty(gone.Queued);
        var next = Poll([], [Pr("c3")], [Started(), Started(at: Minutes(50), head: "c3")], Minutes(90));
        Assert.True(next.Auto.Count == 0 && next.Queued.Count == 0);
    }

    [Fact]
    public void TestEveryKindAReReviewRuleListsGivesAHeadsUp()
    {
        var comment = new PREvent("comment:1", "PR_1", EventKind.Comment, "alice", Minutes(15), "", null, false);
        var alone = Poll([comment], [Pr("a1")], [Started()], Minutes(15));
        Assert.Equal(["comment:1"], alone.HeadsUp.Select(x => x.Event.Id));
        Assert.Equal([first.Id], alone.HeadsUp.Select(x => x.Automation.Id));
        Assert.True(alone.Auto.Count == 0 && alone.Queued.Count == 0);
        var both = Poll([comment], [Pr("c3")], [Started()], Minutes(25), Held());
        Assert.Equal([Minutes(25)], both.Queued.Select(x => x.HeadsUp));
        Assert.Empty(Poll([comment], [Pr("a1")], [], Minutes(15)).HeadsUp);
        Assert.Empty(Poll([comment], [Pr("a1")], [Started()], Minutes(15), rules: [first, approved]).HeadsUp);
    }

    [Fact]
    public void TestTheNewRunWaitsOutTheCooldownAndKeepsTheLimits()
    {
        var queue = Poll([Push("b2", Minutes(2))], [Pr("b2")], [Started()], Minutes(2)).Queued;
        RunRecord[] runs = [Started(), Started(at: Minutes(25))];
        Assert.Equal(queue, Poll([], [Pr("b2")], runs, Minutes(32), queue).Queued);
        Assert.Single(Poll([], [Pr("b2")], runs, Minutes(35), queue).Auto);
        first = first with { MaxRunsPerPR = 1 };
        var full = Poll([], [Pr("b2")], [Started()], Minutes(32), queue);
        Assert.Equal([0, 0, 1], new[] { full.Auto.Count, full.Queued.Count, full.Limited.Count });
        var ran = new RunRecord(after.Id, "PR_1", "x", Minutes(5), true, "", Head: "a1");
        var cooling = Poll([], [Reviewed(Pr("b2"), "a1")], [Started(), ran], Minutes(8), queue);
        Assert.Empty(cooling.Auto);
        Assert.Equal([Minutes(15)], cooling.Queued.Select(x => x.Until));
        Assert.Equal([after.Id], cooling.Queued.Select(x => x.AutomationID));
    }

    [Fact]
    public void TestTheWaitEndsOnADraftAClosedPullRequestAndAfterADay()
    {
        var queue = Held();
        AutomationMatcher.Planned End(TrackedPR pr, DateTimeOffset now) => Poll([], [pr], [Started()], now, queue);
        foreach (var (result, why) in new[]
        {
            (End(Pr("c3") with { IsDraft = true }, Minutes(25)), "the pull request is a draft"),
            (End(Pr("c3") with { State = PRState.Merged }, Minutes(25)), "the pull request was closed or merged"),
            (End(Pr("c3"), T0.Plus(24 * 3600)), "the first review did not end within 24 hours"),
        })
        {
            Assert.True(result.Auto.Count == 0 && result.Queued.Count == 0);
            Assert.Equal([why], result.Skipped.Select(x => x.Why));
        }
        Assert.Empty(End(Pr("c3") with { Muted = true }, Minutes(25)).Queued);
    }

    [Fact]
    public void TestWhatNeverWaitsForAFirstReview()
    {
        RunRecord[] runs = [Started()];
        var at = Minutes(12);
        int Queued(PREvent e, TrackedPR pr, IReadOnlyList<RunRecord> ledger, IReadOnlyList<Automation>? rules = null) =>
            Poll([e], [pr], ledger, at, rules: rules).Queued.Count;
        Assert.Equal(1, Queued(Push("b2", at), Pr("b2"), runs));
        Assert.Equal(0, Queued(Push("b2", at, own: true), Pr("b2"), runs));
        var mine = Push("review", at, own: true) with { Kind = EventKind.ReviewCommented };
        Assert.Equal(0, Queued(mine, Pr("b2"), runs));
        Assert.Equal(0, Queued(Push("b2", at), Pr("b2"), []));
        Assert.Equal(0, Queued(Push("b2", at), Pr("b2"), [Started(ok: false)]));
        Assert.Equal(0, Queued(Push("b2", at), Pr("b2"), runs, [first]));
        Assert.Equal(0, Queued(Push("a1", at), Pr("a1"), runs));
        var any = after with { Id = Guid.NewGuid(), MyReview = null, SessionID = null };
        var direct = Poll([Push("b2", at)], [Pr("b2")], runs, at, rules: [first, after, any]);
        Assert.Equal([any.Id], direct.Auto.Select(x => x.Automation.Id));
        Assert.Empty(direct.Queued);
    }

    [Fact]
    public void TestAStackWaitsForAllItsFirstReviews()
    {
        TrackedPR Member(int i, string head) => Pr(head, $"s{i}") with
        { Number = 100 + i, HeadRef = $"part-{i}", BaseRef = i == 1 ? "main" : $"part-{i - 1}", DefaultBranch = "main" };
        RunRecord[] runs = [Started("s1"), Started("s2")];
        TrackedPR[] now = [Member(1, "b1"), Member(2, "b2")];
        var queue = Poll([Push("b1", Minutes(12), "s1"), Push("b2", Minutes(12), "s2")], now, runs, Minutes(12)).Queued;
        Assert.Equal(2, queue.Count);
        var half = Poll([], [Reviewed(now[0], "a1"), now[1]], runs, Minutes(20), queue);
        Assert.Empty(half.Auto);
        Assert.Equal(new HashSet<string> { "s1", "s2" }, half.Queued.Select(x => x.Event.PrID).ToHashSet());
        var done = now.Select(x => Reviewed(x, "a1")).ToArray();
        var all = Poll([], done, runs, Minutes(25), half.Queued, budget: 1);
        Assert.Equal(2, all.Auto.Count);
        Assert.Empty(all.Queued);
        var held = all.Auto.Select(x => new WaitingRun(x.Automation.Id, x.Event, "", Minutes(25))).ToArray();
        var release = Stacks.Release(held, done.ToDictionary(x => x.Id), [first, after, approved], runs, true, false, [account], Minutes(26), [], 3);
        Assert.Equal([1], release.Start.Select(x => x.Also.Count));
    }

    [Fact]
    public void TestThreeFailedStartsStopTheRuleUntilANewCommit()
    {
        var failed = Enumerable.Range(1, 3).Select(i => new RunRecord(after.Id, "PR_1", $"f{i}", Minutes(i), false, "Ghostex did not answer", Head: $"b{i}")).ToArray();
        AutomationMatcher.Planned Start(string head, IReadOnlyList<RunRecord> runs) =>
            Poll([Push($"e{head}", Minutes(60))], [Reviewed(Pr(head), "a1")], runs, Minutes(60));
        Assert.Single(Start("b3", failed[..2]).Auto);
        var stopped = Start("b3", failed);
        Assert.True(stopped.Auto.Count == 0 && stopped.Queued.Count == 0);
        Assert.Equal([after.Id], stopped.Failed.Select(x => x.Automation.Id));
        Assert.Single(Start("c4", failed).Auto);
        RunRecord[] More(int n) =>
            [.. failed, .. Enumerable.Range(0, n).Select(i => new RunRecord(after.Id, "PR_1", $"g{i}", Minutes(20), false, "", Head: "c4"))];
        Assert.Single(Start("c4", More(2)).Auto);
        Assert.Single(Start("c4", More(3)).Failed);
    }

    [Fact]
    public void TestOneNoticePerRuleAndPullRequestAndPerError()
    {
        var file = new AutomationFile();
        Assert.True(file.NoteFailure(after, "PR_1", "Ghostex did not answer", Minutes(1)));
        Assert.False(file.NoteFailure(after, "PR_2", "Ghostex did not answer", Minutes(2)));
        file = AutomationStore.Decode(AutomationStore.Encode(file));
        Assert.False(file.NoteFailure(after, "PR_1", "Another error", Minutes(3)));
        Assert.True(file.NoteFailure(after, "PR_2", "Another error", Minutes(4)));
        file.Runs = [new(after.Id, "PR_3", "e", Minutes(5), true, "")];
        Assert.False(file.NoteFailure(after, "PR_1", "Ghostex did not answer", Minutes(6)));
        Assert.True(file.NoteFailure(after, "PR_4", "Ghostex did not answer", Minutes(6)));
        AutomationStore.Prune(file, Minutes(7).Plus(SessionLink.MaxAge));
        Assert.Empty(file.FailureNotices);
    }
}
