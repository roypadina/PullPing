using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class CatchUpTests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly Account account = new(Me);
    private readonly Automation first;
    private readonly Automation after;

    public CatchUpTests()
    {
        first = new("First review", [EventKind.ReviewRequested], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, MyReview = MyReviewCondition.NotReviewed, Scope = AutomationScope.Others };
        after = new("After my review", [EventKind.NewCommits], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, MyReview = MyReviewCondition.NotApproved, SessionID = Automation.LinkedSession };
    }

    public void Dispose() => folder.Dispose();

    private static DateTimeOffset Minutes(double n) => T0.Plus(n * 60);

    private TrackedPR Pr(string head, string id = "PR_1", string? reviewed = null) => new(id, account.Id, T0)
    {
        Repo = "octo-org/widgets", Number = 12, AuthorLogin = "alice", HeadOID = head,
        Roles = reviewed is null ? [Role.ReviewRequested] : [Role.Reviewer],
        MyReview = reviewed is null ? null : new("COMMENTED", reviewed, T0),
    };

    private static ValueMap<string, SeenHead>? Baseline(params string[] ids) => ids.ToValueMap(x => x, _ => new SeenHead("a1", T0, true));

    private ValueList<QueuedRun> Missed(ref ValueMap<string, SeenHead>? heads, IReadOnlyList<TrackedPR> prs, DateTimeOffset at,
        IReadOnlyList<RunRecord>? runs = null, ValueSet<string>? busy = null, IReadOnlyList<PREvent>? events = null, IReadOnlyList<Automation>? rules = null) =>
        CatchUp.Missed(ref heads, prs.ToDictionary(x => x.Id), rules ?? [first, after], runs ?? [], busy ?? [], events ?? [], [account], [], at);

    [Fact]
    public void TestTheFirstCheckOfThisVersionStartsNothing()
    {
        ValueMap<string, SeenHead>? heads = null;
        var old = Enumerable.Range(1, 20).Select(i => Pr("a1", $"PR_{i}")).ToArray();
        Assert.Empty(Missed(ref heads, old, T0));
        Assert.Empty(Missed(ref heads, old, Minutes(600)));
        Assert.Equal(20, heads?.Values.Count(x => x.Done));
    }

    [Fact]
    public void TestAMissedPushIsCaughtUpOncePerCommit()
    {
        (string What, string? Reviewed, Automation Rule)[] cases = [("a first review", null, first), ("a re-review", "a1", after)];
        foreach (var (what, reviewed, rule) in cases)
        {
            var heads = Baseline("PR_1");
            Assert.True(Missed(ref heads, [Pr("b2", reviewed: reviewed)], Minutes(1)).Count == 0, what);
            Assert.True(Missed(ref heads, [Pr("b2", reviewed: reviewed)], Minutes(30)).Count == 0, $"{what}: 29 minutes");
            heads = AutomationStore.Decode(AutomationStore.Encode(new AutomationFile { Heads = heads })).Heads;
            var run = Missed(ref heads, [Pr("b2", reviewed: reviewed)], Minutes(31));
            Assert.Equal([rule.Id], run.Select(x => x.AutomationID));
            Assert.Equal(["missed:b2"], run.Select(x => x.Event.Id));
            Assert.Empty(Missed(ref heads, [Pr("b2", reviewed: reviewed)], Minutes(300)));
            Assert.Empty(Missed(ref heads, [Pr("c3", reviewed: reviewed)], Minutes(301)));
            Assert.Single(Missed(ref heads, [Pr("c3", reviewed: reviewed)], Minutes(331)));
        }
    }

    [Fact]
    public void TestWhatIsNotMissed()
    {
        int Count(TrackedPR pr, IReadOnlyList<RunRecord>? runs = null, ValueSet<string>? busy = null, IReadOnlyList<Automation>? rules = null)
        {
            var heads = Baseline("PR_1");
            Missed(ref heads, [pr], Minutes(1), rules: rules);
            return Missed(ref heads, [pr], Minutes(60), runs, busy, rules: rules).Count;
        }

        static RunRecord[] Ran(Guid rule, string head, bool ok = true) => [new(rule, "PR_1", "e", Minutes(2), ok, "", Head: head)];
        Assert.Equal(1, Count(Pr("b2")));
        Assert.Equal(0, Count(Pr("b2", reviewed: "b2"))); // My review covers it.
        Assert.Equal(0, Count(Pr("b2"), runs: Ran(first.Id, "b2")));
        Assert.Equal(0, Count(Pr("b2"), runs: Ran(Automation.HandlerID, "b2")));
        Assert.Equal(1, Count(Pr("b2"), runs: Ran(first.Id, "a1")));
        Assert.Equal(1, Count(Pr("b2"), runs: Ran(first.Id, "b2", ok: false)));
        Assert.Equal(0, Count(Pr("b2"), busy: ["PR_1"]));
        Assert.Equal(0, Count(Pr("b2") with { IsDraft = true }));
        Assert.Equal(0, Count(Pr("b2") with { State = PRState.Merged }));
        Assert.Equal(0, Count(Pr("b2") with { Muted = true }));
        Assert.Equal(0, Count(Pr("b2") with { Roles = [Role.Author] }));
        Assert.Equal(0, Count(Pr("b2") with { Roles = [Role.Commenter] }));
        Assert.Equal(0, Count(Pr("b2"), rules: [first with { Mode = RunMode.Ask }, first with { Enabled = false }]));
    }

    [Fact]
    public void TestTheHalfHourStartsAgainWhileSomethingWaitsOrHappens()
    {
        var heads = Baseline("PR_1");
        var now = Pr("b2");
        Missed(ref heads, [now], Minutes(1));
        Assert.Empty(Missed(ref heads, [now], Minutes(40), busy: ["PR_1"]));
        Assert.Empty(Missed(ref heads, [now], Minutes(69)));
        var request = new PREvent("rr", "PR_1", EventKind.ReviewRequested, "alice", Minutes(69), "", null, false);
        Assert.Empty(Missed(ref heads, [now], Minutes(70), events: [request])); // The event itself runs.
        Assert.Empty(Missed(ref heads, [now], Minutes(99)));
        Assert.Single(Missed(ref heads, [now], Minutes(100)));
    }

    [Fact]
    public void TestLimitsApplyToACatchUp()
    {
        var heads = Baseline("PR_1");
        var now = Pr("b2", reviewed: "a1");
        Missed(ref heads, [now], Minutes(1));
        var queue = Missed(ref heads, [now], Minutes(31));

        (int Auto, int Limited, int Queued, int Failed) Plan(IReadOnlyList<RunRecord> runs)
        {
            var p = AutomationMatcher.Plan([], new Dictionary<string, TrackedPR> { ["PR_1"] = now },
                [first, after], runs, true, false, [account], Minutes(31), queue: queue);
            return (p.Auto.Count, p.Limited.Count, p.Queued.Count, p.Failed.Count);
        }

        RunRecord[] Runs(int n, bool ok = true, double at = -60) =>
            Enumerable.Range(0, n).Select(i => new RunRecord(after.Id, "PR_1", $"e{i}", Minutes(at), ok, "", Head: ok ? "a1" : "b2")).ToArray();

        Assert.Equal((1, 0, 0, 0), Plan([]));
        Assert.Equal((0, 1, 0, 0), Plan(Runs(10)));
        Assert.Equal((0, 0, 0, 1), Plan(Runs(3, ok: false)));
        Assert.Equal((0, 0, 1, 0), Plan(Runs(1, at: 25)));
    }

    [Fact]
    public void TestAStackIsCaughtUpAsOneRun()
    {
        TrackedPR Member(int i) => Pr($"b{i}", $"s{i}", "a1") with
        { Number = 100 + i, HeadRef = $"part-{i}", BaseRef = i == 1 ? "main" : $"part-{i - 1}", DefaultBranch = "main" };
        var heads = Baseline("s1", "s2", "s3");
        TrackedPR[] prs = [Member(1), Member(2), Member(3)];
        var byID = prs.ToDictionary(x => x.Id);
        Missed(ref heads, prs, Minutes(1));
        var queue = Missed(ref heads, prs, Minutes(31));
        Assert.Equal(3, queue.Count);
        var p = AutomationMatcher.Plan([], byID, [first, after], [], true, false, [account], Minutes(31),
            queue: queue, budget: 1, stacked: Stacks.Keys(byID).Keys.ToHashSet());
        var held = p.Auto.Select(x => new WaitingRun(x.Automation.Id, x.Event, "", Minutes(31))).ToArray();
        var release = Stacks.Release(held, byID, [first, after], [], true, false, [account], Minutes(35), [], 3);
        Assert.Equal([2], release.Start.Select(x => x.Also.Count));
    }

    [Fact]
    public void TestABackgroundOrUnlinkedRuleSaysWhyItDidNotStart()
    {
        var background = first with { Background = BackgroundAction.Review };
        var linked = after with { MyReview = null };

        string[] Why(Automation rule, EventKind kind, bool on, TrackedPR pr)
        {
            var e = new PREvent("e", "PR_1", kind, "alice", Minutes(1), "", null, false);
            return AutomationMatcher.Plan([e], new Dictionary<string, TrackedPR> { ["PR_1"] = pr }, [rule], [], true, false,
                [account], Minutes(1), background: on).Skipped.Select(x => x.Why).ToArray();
        }

        Assert.Equal(["Background Runs are off"], Why(background, EventKind.ReviewRequested, false, Pr("b2")));
        Assert.Single(Why(background, EventKind.ReviewRequested, true, Pr("b2") with { IsDraft = true }));
        Assert.Empty(Why(background, EventKind.ReviewRequested, true, Pr("b2")));
        Assert.Equal(["no session is linked to it"], Why(linked, EventKind.NewCommits, false, Pr("b2")));
        Assert.Empty(Why(linked, EventKind.Comment, false, Pr("b2")));
    }
}
