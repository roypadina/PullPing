using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class AutomationsQATests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly Account account = new(Me);
    private readonly Automation first;
    private readonly Automation after;
    private readonly Automation approved;

    public AutomationsQATests()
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

    private TrackedPR Pr(string head, string id = "PR_1", int number = 12, string repo = "octo-org/widgets", ValueSet<Role>? roles = null) =>
        new(id, account.Id, T0) { Repo = repo, Number = number, AuthorLogin = "alice", HeadOID = head, Roles = roles ?? [Role.ReviewRequested] };

    private static Dictionary<string, TrackedPR> ByID(IEnumerable<TrackedPR> prs) => prs.ToDictionary(x => x.Id);

    private static PREvent Event(EventKind kind, DateTimeOffset at, string id = "PR_1", string name = "e") =>
        new($"{name}:{id}:{kind.Raw()}", id, kind, "alice", at, "", null, false);

    private static RunRecord Record(Automation rule, DateTimeOffset at, string id = "PR_1", string head = "a1", string eventID = "old") =>
        new(rule.Id, id, eventID, at, true, "", Head: head);

    private void Dismissed(bool linked)
    {
        Automation[] rules = [first, after, approved];
        var pr = Pr("b2", roles: [Role.Reviewer]) with { MyReview = new("DISMISSED", "a1", Minutes(5)) };
        SessionLink[] sessions = linked ? [new(pr.Ref, AgentKind.Codex, "thread-1", folder.Path, T0, "qa", "")] : [];
        var runs = new List<RunRecord> { Record(first, T0) };
        AutomationMatcher.Planned Check(IReadOnlyList<PREvent> events, DateTimeOffset now, IReadOnlyList<QueuedRun> queue)
        {
            var p = AutomationMatcher.Plan(events, ByID([pr]), rules, runs, true, false, [account], now, sessions, queue: queue);
            runs.AddRange(p.Auto.Select(x => Record(x.Automation, now, head: "b2", eventID: x.Event.Id)));
            return p;
        }
        var one = Check([Event(EventKind.NewCommits, Minutes(60)), Event(EventKind.ReviewDismissed, Minutes(60))], Minutes(60), []);
        var two = Check([], Minutes(91), one.Queued);
        Assert.Equal([approved.Id], one.Auto.Select(x => x.Automation.Id));
        Assert.All(one.Queued, run => Assert.Null(run.FirstReview));
        Assert.True(two.Auto.Count == 0 && two.Queued.Count == 0);

        var again = Minutes(50);
        var held = AutomationMatcher.Plan([Event(EventKind.NewCommits, Minutes(60))], ByID([pr]), rules, [Record(first, again)],
            true, false, [account], Minutes(60), sessions);
        Assert.Empty(held.Auto);
        Assert.Equal([again], held.Queued.Select(x => x.FirstReview));
    }

    [Fact]
    public void Test_A01_APushAfterMyReviewWasDismissedGoesToTheReReviewRuleAtOnce() => Dismissed(linked: true);

    [Fact]
    public void Test_A02_APushAfterMyReviewWasDismissedStartsOneReReviewWithoutALink()
    {
        Assert.True(approved.StartsNewWithoutLink, "the rule starts a new session without a link");
        Dismissed(linked: false);
    }

    [Fact]
    public void Test_A08_APushThatDismissedMyApprovalStartsOneRunWhenAFirstReviewRuleListensToPushes()
    {
        var any = first with { Kinds = [EventKind.ReviewRequested, EventKind.NewCommits] };
        var pr = Pr("b2", roles: [Role.Reviewer]) with { MyReview = new("DISMISSED", "a1", Minutes(5)) };
        IEnumerable<Guid> Started(IReadOnlyList<Automation> rules) =>
            AutomationMatcher.Plan([Event(EventKind.NewCommits, Minutes(60))], ByID([pr]), rules, [], true, false, [account], Minutes(60))
                .Auto.Select(x => x.Automation.Id);
        Assert.Equal([any.Id], Started([any, approved]));
        Assert.Equal([any.Id], Started([approved, any]));
        Assert.Equal([approved.Id], Started([approved]));
    }

    [Fact]
    public void Test_A09_ARequestThatArrivesDuringAPauseOnANewPullRequestIsCaughtUpOnce()
    {
        var heads = Baseline();
        var prs = ByID([Pr("a1"), Pr("x1", "PR_2", 13)]);
        IEnumerable<string> Check(double n, bool paused, params PREvent[] events) =>
            CatchUp.Missed(ref heads, prs, [first], [], ValueSet<string>.Empty, events, [account], [], Minutes(n), paused: paused).Select(x => x.Event.PrID);
        Assert.Empty(Check(1, true, Event(EventKind.ReviewRequested, Minutes(1), "PR_2")));
        Assert.Empty(Check(60, true));
        Assert.Equal(["PR_2"], Check(61, false));
        Assert.Empty(Check(120, false));
    }

    // The known pull request gets a new commit at minute one.
    private int[] After(IReadOnlyList<Automation> rules, double[] checks, IReadOnlyList<RunRecord>? runs = null,
        IReadOnlyList<PREvent>? events = null, ValueSet<Role>? roles = null)
    {
        var heads = Baseline();
        return checks.Select(n => CatchUp.Missed(ref heads, ByID([Pr("b2", roles: roles)]), rules, runs ?? [],
            ValueSet<string>.Empty, n == checks[0] ? events ?? [] : [], [account], [], Minutes(n)).Count).ToArray();
    }

    [Fact]
    public void Test_A10_ARuleForSomePeoplesEventsIsNeverCaughtUp()
    {
        var some = first with { Actors = ["alice"] };
        Assert.Equal([0, 0, 0], After([some], [1, 32, 90]));
        Assert.Equal([0, 1, 0], After([first], [1, 32, 90]));
    }

    [Fact]
    public void Test_A11_MyOwnPushIsNoMissedRun()
    {
        var push = Event(EventKind.NewCommits, Minutes(1)) with { IsOwn = true };
        Assert.Equal([0, 0, 0], After([first], [1, 32, 90], events: [push]));
        Assert.Equal([0, 1, 0], After([first], [1, 32, 90]));
    }

    [Fact]
    public void Test_A12_APushRightAfterAFirstReviewStartedWaitsForThatReview()
    {
        Assert.Equal([0, 0, 0, 0, 1, 0], After([first], [1, 29, 32, 58, 60, 120], runs: [Record(first, Minutes(0.5))]));
        Assert.Equal([0, 0, 1], After([first], [1, 29, 32]));
    }

    private static ValueMap<string, SeenHead>? Baseline() => ValueMap.Of(("PR_1", new SeenHead("a1", T0, true)));

    private ValueList<QueuedRun> CatchUpAt(ref ValueMap<string, SeenHead>? heads, TrackedPR[] prs, IReadOnlyList<Automation> rules, DateTimeOffset now,
        IReadOnlyList<PREvent>? events = null, Account? who = null) =>
        CatchUp.Missed(ref heads, ByID(prs), rules, [], ValueSet<string>.Empty, events ?? [], [who ?? account], [], now);

    [Fact]
    public void Test_A03_APullRequestSeenFirstWithoutAnEventIsABaseline()
    {
        var heads = Baseline();
        TrackedPR[] prs = [Pr("b2"), Pr("x1", "PR_2", 13), Pr("y1", "PR_3", 14), Pr("z1", "PR_4", 15)];
        var request = Event(EventKind.ReviewRequested, Minutes(1), "PR_4");
        var missed = CatchUpAt(ref heads, prs, [first], Minutes(1), [request]).Select(x => x.Event.PrID).ToList();
        Assert.Empty(missed);
        foreach (var n in new[] { 32, 90 }) missed.AddRange(CatchUpAt(ref heads, prs, [first], Minutes(n)).Select(x => x.Event.PrID));
        Assert.False(missed.Contains("PR_2") || missed.Contains("PR_3"));
        Assert.Single(missed, x => x == "PR_1");
        Assert.Single(missed, x => x == "PR_4");
    }

    [Fact]
    public void Test_A04_ACommitNoRuleCouldTakeWhenItsThirtyMinutesWereOverStartsNothingLater()
    {
        var off = first with { Enabled = false };
        var elsewhere = first with { Repos = ["octo-org/other"] };
        var disabled = account with { Enabled = false };
        (string What, Automation Rule, Account Who, TrackedPR Pr)[] cases =
        [
            ("rule off", off, account, Pr("b2")),
            ("repository outside the rule", elsewhere, account, Pr("b2")),
            ("muted", first, account, Pr("b2") with { Muted = true }),
            ("hidden", first, account, Pr("b2") with { Hidden = true }),
            ("snoozed", first, account, Pr("b2") with { SnoozedUntil = T0.Plus(86400) }),
            ("account disabled", first, disabled, Pr("b2")),
            ("draft", first, account, Pr("b2") with { IsDraft = true }),
        ];
        var late = new List<string>();
        foreach (var (what, rule, who, pr) in cases)
        {
            var saved = Baseline();
            TrackedPR[] clear = [Pr("b2")];
            Assert.True(CatchUpAt(ref saved, [pr], [rule], Minutes(1), who: who).Count == 0, what);
            Assert.True(CatchUpAt(ref saved, [pr], [rule], Minutes(32), who: who).Count == 0, $"{what}: the obstacle holds it");
            var runs = CatchUpAt(ref saved, clear, [first], Minutes(33)).Count;
            saved = AutomationStore.Decode(AutomationStore.Encode(new AutomationFile { Heads = saved })).Heads;
            runs += CatchUpAt(ref saved, clear, [first], Minutes(93)).Count;
            if (runs > 0) late.Add(what);
        }
        Assert.Empty(late);

        var heads = Baseline();
        var counts = new List<int> { CatchUpAt(ref heads, [Pr("b2")], [off], Minutes(1)).Count };
        foreach (var n in new[] { 21, 32, 60 }) counts.Add(CatchUpAt(ref heads, [Pr("b2")], [first], Minutes(n)).Count);
        Assert.Equal([0, 0, 1, 0], counts);
    }

    [Fact]
    public void Test_A07_ADelayedStackACooldownWaitAndAFirstReviewWaitSurviveARestart()
    {
        var delayed = new Automation("Delayed stack", [EventKind.NewCommits], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, DelayMinutes = 30, Repos = ["octo-org/stack"] };
        var firstRule = first with { Repos = ["!octo-org/stack"] };
        var reReview = after with { Repos = ["!octo-org/stack"] };
        Automation[] rules = [delayed, firstRule, reReview];

        TrackedPR Stacked(string id, int number, string head, string @base) =>
            Pr("b2", id, number, "octo-org/stack", [Role.Reviewer]) with { HeadRef = head, BaseRef = @base, DefaultBranch = "main" };
        var low = Stacked("S_1", 1, "part-1", "main");
        var high = Stacked("S_2", 2, "part-2", "part-1");
        var cooling = Pr("b2", "PR_cool", 3, roles: [Role.Reviewer]) with { MyReview = new("COMMENTED", "a1", T0) };
        var waiting = Pr("b2", "PR_first", 4);
        var file = new AutomationFile { Runs = [Record(reReview, Minutes(-2), "PR_cool"), Record(firstRule, Minutes(-5), "PR_first")] };
        var started = new List<(int At, Guid Rule, string[] Prs)>();
        for (var n = 0; n <= 90; n += 3)
        {
            if (n >= 20) waiting = waiting with { MyReview = new("COMMENTED", "a1", Minutes(20)) };
            var prs = ByID([low, high, cooling, waiting]);
            var now = Minutes(n);
            file = AutomationStore.Decode(AutomationStore.Encode(file));

            string[] ids = ["S_1", "S_2", "PR_cool", "PR_first"];
            PREvent[] events = n == 0 ? ids.Select(id => Event(EventKind.NewCommits, T0, id, "push")).ToArray() : [];
            var p = AutomationMatcher.Plan(events, prs, rules, file.Runs, true, false, [account], now,
                queue: file.QueuedRuns, stacked: Stacks.Keys(prs).Keys.ToHashSet());
            file.QueuedRuns = p.Queued;
            var go = new List<AutomationMatcher.Match>();
            foreach (var match in p.Auto)
            {
                if (prs.GetValueOrDefault(match.Pr.Id)?.Repo == "octo-org/stack")
                    file.StackRuns = Stacks.Adding(new(match.Automation.Id, match.Event, "", now), file.StackRuns);
                else
                    go.Add(match);
            }
            var released = Stacks.Release(file.StackRuns, prs, rules, file.Runs, true, false, [account], now, [], 3);
            Assert.True(released.Dropped.Count == 0 && p.Skipped.Count == 0,
                $"nothing dropped at {n}: {string.Join(", ", released.Dropped.Select(x => x.Why))} {string.Join(", ", p.Skipped.Select(x => x.Why))}");
            file.StackRuns = released.Keep;
            foreach (var match in go.Concat(released.Start))
            {
                var all = match.Also.Prepend(match).ToArray();
                started.Add((n, match.Automation.Id, all.Select(x => x.Pr.Id).Order(StringComparer.Ordinal).ToArray()));
                file.Runs = file.Runs.AddRange(all.Select(x => Record(x.Automation, now, x.Pr.Id, "b2", x.Event.Id)));
            }
        }
        Assert.Equal(3, started.Count);
        (string[] Prs, Automation Rule, int Earliest)[] expected = [(["S_1", "S_2"], delayed, 30), (["PR_cool"], reReview, 8), (["PR_first"], reReview, 20)];
        foreach (var (prs, rule, earliest) in expected)
        {
            var mine = started.Where(x => x.Prs.SequenceEqual(prs)).ToArray();
            Assert.Equal([rule.Id], mine.Select(x => x.Rule));
            Assert.True(mine[0].At >= earliest, string.Join(", ", prs));
        }
        Assert.True(file.QueuedRuns.Count == 0 && file.StackRuns.Count == 0);
    }
}
