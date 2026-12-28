using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class StacksTests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly Account account = new(Me);
    private readonly Automation after;
    private readonly Automation approved;

    public StacksTests()
    {
        after = new("After my review", [EventKind.NewCommits, EventKind.ReviewRequested], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, SessionID = Automation.LinkedSession, MyReview = MyReviewCondition.NotApproved, MaxRunsPerPR = 10 };
        approved = new("After my approval", [EventKind.NewCommits], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, SessionID = Automation.LinkedSession, MyReview = MyReviewCondition.Approved, MaxRunsPerPR = 10 };
    }

    public void Dispose() => folder.Dispose();

    // The lower half is approved, the upper half commented.
    private TrackedPR[] Stack(int count, string prefix = "s", int first = 100, bool chained = true) =>
        Enumerable.Range(1, count).Select(i => new TrackedPR($"{prefix}{i}", account.Id, T0)
        {
            Repo = "octo-org/widgets", Number = first + i, AuthorLogin = "alice", Roles = [Role.Reviewer],
            HeadRef = $"{prefix}-{i}", BaseRef = i == 1 || !chained ? "main" : $"{prefix}-{i - 1}", DefaultBranch = "main",
            MyReview = new(i <= count / 2 ? "APPROVED" : "COMMENTED", "a", T0),
        }).ToArray();

    private static Dictionary<string, TrackedPR> ByID(IEnumerable<TrackedPR> prs) => prs.ToDictionary(x => x.Id);

    private SessionLink[] Links(IEnumerable<TrackedPR> prs, string session = "old") =>
        prs.Select(x => new SessionLink(x.Ref, AgentKind.Claude, session, folder.Path, T0, "test", "")).ToArray();

    private static PREvent[] Push(IEnumerable<TrackedPR> prs, DateTimeOffset at) =>
        prs.Select(x => new PREvent($"head:{x.Id}:{at.ToUnixTimeSeconds()}", x.Id, EventKind.NewCommits, "alice", at, "", null, false)).ToArray();

    private (AutomationMatcher.Match[] Direct, ValueList<WaitingRun> Held) Poll(IReadOnlyList<PREvent> events, TrackedPR[] prs,
        ValueList<WaitingRun> held, IReadOnlyList<RunRecord> runs, SessionLink[] sessions, DateTimeOffset at)
    {
        var byID = ByID(prs);
        var stacked = Stacks.Keys(byID).Keys.ToHashSet();
        var plan = AutomationMatcher.Plan(events, byID, [after, approved], runs, true, false, [account], at, sessions, budget: 3, stacked: stacked);
        Assert.True(plan.Queued.Count == 0 || stacked.Count == 0, "a stack takes nothing from the per-poll budget");
        foreach (var match in plan.Auto.Where(x => stacked.Contains(x.Pr.Id)))
            held = Stacks.Adding(new(match.Automation.Id, match.Event, "", at), held);
        return (plan.Auto.Where(x => !stacked.Contains(x.Pr.Id)).ToArray(), held);
    }

    private (ValueList<AutomationMatcher.Match> Start, ValueList<WaitingRun> Keep, ValueList<(WaitingRun Run, string Why)> Dropped) Release(
        IReadOnlyList<WaitingRun> held, TrackedPR[] prs, SessionLink[] sessions, DateTimeOffset at, IReadOnlyList<RunRecord>? runs = null, int count = 3) =>
        Stacks.Release(held, ByID(prs), [after, approved], runs ?? [], true, false, [account], at, sessions, count);

    private static IEnumerable<RunRecord> Records(AutomationMatcher.Match match, DateTimeOffset at) =>
        match.Also.Prepend(match).Select(x => new RunRecord(x.Automation.Id, x.Pr.Id, x.Event.Id, at, true, ""));

    [Fact]
    public void TestBranchesMakeAStackAndTheDefaultBranchDoesNot()
    {
        Assert.Single(Stacks.Keys(ByID(Stack(3))).Values.Distinct());
        Assert.Empty(Stacks.Keys(ByID(Stack(3, chained: false))));
        var other = Stack(2);
        other[1] = other[1] with { AuthorLogin = "bob" };
        Assert.Empty(Stacks.Keys(ByID(other)));
        var release = Stack(1)[0] with { HeadRef = "main", BaseRef = "stable", DefaultBranch = "main" };
        Assert.Empty(Stacks.Keys(ByID([.. Stack(3, chained: false), Copy(release, "r")])));
    }

    [Fact]
    public void TestATwelvePullRequestStackGivesOneRunBottomFirst()
    {
        var prs = Stack(12);
        var sessions = Links(prs);
        var polled = Poll(Push(prs, T0), prs, [], [], sessions, T0.Plus(30));
        Assert.Empty(polled.Direct);
        Assert.Equal(12, polled.Held.Count);
        Assert.Empty(Release(polled.Held, prs, sessions, T0.Plus(179)).Start);
        var result = Release(polled.Held, prs, sessions, T0.Plus(180));
        var match = Assert.Single(result.Start);
        Assert.Equal(Enumerable.Range(101, 12), match.Also.Prepend(match).Select(x => x.Pr.Number));
        Assert.Equal(approved.Id, match.Automation.Id);
        Assert.True(result.Keep.Count == 0 && result.Dropped.Count == 0);
    }

    [Fact]
    public void TestTwoStacksGiveTwoRunsAndUnrelatedPullRequestsStayOnTheirOwn()
    {
        TrackedPR[] prs = [.. Stack(3), .. Stack(3, prefix: "t", first: 200), .. Stack(2, prefix: "u", first: 300, chained: false)];
        var polled = Poll(Push(prs, T0), prs, [], [], Links(prs), T0.Plus(30));
        Assert.Equal(new HashSet<string> { "u1", "u2" }, polled.Direct.Select(x => x.Pr.Id).ToHashSet());
        SessionLink[] apart = [.. Links(prs[..3], "one"), .. Links(prs[3..6], "two")];
        Assert.Equal([3, 3], Release(polled.Held, prs, apart, T0.Plus(200)).Start.Select(x => x.Also.Count + 1));
        var shared = Release(polled.Held, prs, Links(prs), T0.Plus(200));
        Assert.Equal(2, shared.Start.Count);
    }

    [Fact]
    public void TestASecondPushInTheWindowUpdatesTheGroupAndItSurvivesARestart()
    {
        var prs = Stack(4);
        var sessions = Links(prs);
        var held = Poll(Push(prs, T0), prs, [], [], sessions, T0.Plus(10)).Held;
        held = Poll(Push(prs, T0.Plus(120)), prs, held, [], sessions, T0.Plus(130)).Held;
        Assert.Equal(4, held.Count);
        held = AutomationStore.Decode(AutomationStore.Encode(new AutomationFile { StackRuns = held })).StackRuns;
        Assert.Equal(Enumerable.Repeat(T0.Plus(10), 4), held.Select(x => x.Since)); // The limit counts from the first push.
        Assert.Empty(Release(held, prs, sessions, T0.Plus(240)).Start); // Quiet counts from the last push.
        var result = Release(held, prs, sessions, T0.Plus(300));
        Assert.Equal(3, Assert.Single(result.Start).Also.Count);
    }

    [Fact]
    public void TestAStackThatNeverGoesQuietRunsAtTheLimit()
    {
        var prs = Stack(3);
        var sessions = Links(prs);
        ValueList<WaitingRun> held = [];
        int? started = null;
        for (var minute = 0; minute <= 20 && started is null; minute += 2)
        {
            var now = T0.Plus(minute * 60);
            held = Poll(Push(prs, now), prs, held, [], sessions, now).Held;
            if (Release(held, prs, sessions, now.Plus(60)).Start.Count > 0) started = minute * 60 + 60;
        }
        Assert.Equal(15 * 60, started);
    }

    [Fact]
    public void TestARealNightOfPushesGivesOneRunEach()
    {
        var prs = Stack(12);
        var sessions = Links(prs);
        ValueList<WaitingRun> held = [];
        var runs = new List<RunRecord>();
        var starts = 0;
        int[] pushes = [0, 15, 19, 42, 94, 148];
        var next = 0;
        for (var minute = 0; minute < 200; minute++)
        {
            var now = T0.Plus(minute * 60);
            if (next < pushes.Length && pushes[next] <= minute)
            {
                held = Poll(Push(prs, T0.Plus(pushes[next] * 60)), prs, held, runs, sessions, now).Held;
                next++;
            }
            var result = Release(held, prs, sessions, now, runs);
            held = result.Keep;
            foreach (var match in result.Start)
            {
                starts++;
                runs.AddRange(Records(match, now));
                Assert.Equal(11, match.Also.Count);
            }
        }
        Assert.Equal(6, starts);
        Assert.Empty(held);
    }

    [Fact]
    public void TestAHeldRunJoinsTheStackItsPullRequestBecamePartOf()
    {
        var prs = Stack(2);
        var sessions = Links(prs);
        var ran = new RunRecord(approved.Id, "s1", "old", T0, true, "");
        AutomationMatcher.Planned Plan(PREvent[] events, TrackedPR[] pulls, IReadOnlyList<QueuedRun> queue, DateTimeOffset at)
        {
            var byID = ByID(pulls);
            return AutomationMatcher.Plan(events, byID, [after, approved], [ran], true, false, [account],
                at, sessions, queue: queue, stacked: Stacks.Keys(byID).Keys.ToHashSet());
        }

        var alone = Plan(Push([prs[0]], T0.Plus(300)), [prs[0]], [], T0.Plus(300));
        Assert.Empty(alone.Auto);
        Assert.Equal(["s1"], alone.Queued.Select(x => x.Event.PrID));
        var joined = Plan(Push([prs[1]], T0.Plus(400)), prs, alone.Queued, T0.Plus(400));
        Assert.Empty(joined.Queued);
        Assert.Equal(new HashSet<string> { "s1", "s2" }, joined.Auto.Select(x => x.Pr.Id).ToHashSet());
        var held = joined.Auto.Select(x => new WaitingRun(x.Automation.Id, x.Event, "", T0.Plus(400))).ToArray();
        Assert.Empty(Release(held, prs, sessions, T0.Plus(590), [ran]).Start);
        Assert.Equal([1], Release(held, prs, sessions, T0.Plus(601), [ran]).Start.Select(x => x.Also.Count));
    }

    [Fact]
    public void TestTheSessionWithMostOfTheStackGetsTheRun()
    {
        var prs = Stack(5);
        SessionLink[] sessions = [.. Links(prs[..2], "low"), .. Links(prs[^3..], "most")];
        var held = Poll(Push(prs, T0), prs, [], [], sessions, T0).Held;
        var result = Release(held, prs, sessions, T0.Plus(400));
        Assert.Equal(103, result.Start.FirstOrDefault()?.Pr.Number);
    }

    private static TrackedPR Copy(TrackedPR pr, string id) => new(id, pr.AccountID, pr.FirstTrackedAt)
    {
        Repo = pr.Repo, Number = pr.Number + 500, AuthorLogin = pr.AuthorLogin, HeadRef = pr.HeadRef, BaseRef = pr.BaseRef, DefaultBranch = pr.DefaultBranch,
    };
}
