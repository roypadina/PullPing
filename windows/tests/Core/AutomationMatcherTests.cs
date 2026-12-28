using System.Globalization;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class AutomationMatcherTests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly Account account = new(Me, Guid.Parse("00000000-0000-0000-0000-000000000001"));

    public void Dispose() => folder.Dispose();

    private TrackedPR Pr(string id = "PR_1", string repo = "octo-org/widgets", int number = 12, bool mine = true) =>
        new(id, account.Id, T0) { Repo = repo, Number = number, Roles = mine ? [Role.Author] : [Role.ReviewRequested] };

    private static PREvent Event(string id = "IC_1", EventKind kind = EventKind.Comment, string prID = "PR_1",
        string by = "alice", DateTimeOffset? at = null, bool own = false) =>
        new(id, prID, kind, by, at ?? T0.Plus(60), "", null, own);

    private Automation Rule(ValueSet<EventKind>? kinds = null, RunMode mode = RunMode.Ask) =>
        new("Rule", kinds ?? [EventKind.Comment], folder.Path, createdAt: T0) { Mode = mode };

    private Automation Hook(string repo = "octo-org/widgets", int number = 12, ValueSet<EventKind>? kinds = null) =>
        Rule(kinds) with { Pr = new(repo, number), MaxRunsPerPR = 1, Repos = ["other/*"], Scope = AutomationScope.Others };

    private static Dictionary<string, TrackedPR> ByID(params TrackedPR[] prs) => prs.ToDictionary(x => x.Id);

    private AutomationMatcher.Planned Plan(IReadOnlyList<PREvent> events, TrackedPR[] prs, IReadOnlyList<Automation> automations,
        IReadOnlyList<RunRecord>? runs = null, bool enabled = true, bool paused = false, IReadOnlyList<Account>? accounts = null,
        DateTimeOffset? now = null, IReadOnlyList<QueuedRun>? queue = null, int budget = AutomationMatcher.AutoBudget) =>
        AutomationMatcher.Plan(events, ByID(prs), automations, runs ?? [], enabled, paused, accounts ?? [account],
            now ?? T0.Plus(120), queue: queue, budget: budget);

    [Fact]
    public void TestKinds()
    {
        Assert.True(AutomationMatcher.Matches(Rule([EventKind.Comment]), Pr(), Event(), Me));
        Assert.False(AutomationMatcher.Matches(Rule([EventKind.CiFailed]), Pr(), Event(), Me));
        Assert.False(AutomationMatcher.Matches(Rule([EventKind.Comment]) with { Enabled = false }, Pr(), Event(), Me));
    }

    [Fact]
    public void TestScope()
    {
        var a = Rule();
        foreach (var (scope, mine, expected) in new[]
        {
            (AutomationScope.Any, true, true), (AutomationScope.Any, false, true),
            (AutomationScope.Mine, true, true), (AutomationScope.Mine, false, false),
            (AutomationScope.Others, true, false), (AutomationScope.Others, false, true),
        })
            Assert.Equal(expected, AutomationMatcher.Matches(a with { Scope = scope }, Pr(mine: mine), Event(), Me));
    }

    [Fact]
    public void TestRepos()
    {
        Assert.True(AutomationMatcher.RepoMatches("octo-org/widgets", "octo-org/widgets"));
        Assert.True(AutomationMatcher.RepoMatches("Octo-Org/Widgets", "octo-org/widgets"));
        Assert.True(AutomationMatcher.RepoMatches("octo-org/*", "Octo-Org/gadgets"));
        Assert.False(AutomationMatcher.RepoMatches("octo-org/*", "octo-organization/widgets"));
        Assert.False(AutomationMatcher.RepoMatches("octo-org/widget", "octo-org/widgets"));
        var a = Rule() with { Repos = ["other/thing", "octo-org/*"] };
        Assert.True(AutomationMatcher.Matches(a, Pr(), Event(), Me));
        Assert.False(AutomationMatcher.Matches(a with { Repos = ["other/thing"] }, Pr(), Event(), Me));
    }

    [Fact]
    public void TestActors()
    {
        var a = Rule() with { Actors = ["Alice"] };
        Assert.True(AutomationMatcher.Matches(a, Pr(), Event(by: "alice"), Me));
        Assert.False(AutomationMatcher.Matches(a, Pr(), Event(by: "mallory"), Me));
    }

    [Fact]
    public void TestIssueOpenedRule()
    {
        var issue = Pr("I_1", number: 140, mine: false) with { IsIssue = true, Watched = true, Roles = [] };
        var a = Rule([EventKind.IssueOpened]) with { Repos = ["octo-org/*"] };
        var opened = Event("opened:I_1", EventKind.IssueOpened, "I_1", by: "alice");
        Assert.True(AutomationMatcher.Matches(a, issue, opened, Me));
        Assert.False(AutomationMatcher.Matches(a with { Actors = ["dependabot[bot]"] }, issue, opened, Me));
        Assert.False(AutomationMatcher.Matches(a with { Repos = ["octo-org/gadgets"] }, issue, opened, Me));
        a = a with { Repos = [], Scope = AutomationScope.Mine };
        Assert.False(AutomationMatcher.Matches(a, issue, opened, Me));
        a = a with { Scope = AutomationScope.Others };
        Assert.True(AutomationMatcher.Matches(a, issue, opened, Me));
        Assert.Equal(["opened:I_1"], Plan([opened], [issue], [a]).Offers.Select(x => x.Event.Id));
    }

    [Fact]
    public void TestHooksMatchByRepoAndNumberOnly()
    {
        Assert.True(AutomationMatcher.Matches(Hook(repo: "OCTO-ORG/widgets"), Pr(mine: true), Event(), Me));
        Assert.False(AutomationMatcher.Matches(Hook(number: 13), Pr(), Event(), Me));
        Assert.False(AutomationMatcher.Matches(Hook(repo: "octo-org/gadgets"), Pr(), Event(), Me));
        Assert.Equal(2, AutomationMatcher.Applicable([Rule(), Hook(), Hook(number: 13)], Pr()).Count);
    }

    [Fact]
    public void TestOwnEvents()
    {
        var p = Pr();
        Assert.False(AutomationMatcher.Eligible(Event("E", EventKind.Comment, by: Me, own: true), p, Me));
        Assert.False(AutomationMatcher.Eligible(Event("E", EventKind.NewCommits, by: Me, own: true), p, Me));
        Assert.True(AutomationMatcher.Eligible(Event("E", EventKind.Merged, by: "DANA", own: true), p, Me));
        Assert.False(AutomationMatcher.Eligible(Event("E", EventKind.Merged, by: Me, at: T0.Plus(-60), own: true), p, Me));
        Assert.False(AutomationMatcher.Eligible(Event("E", EventKind.Merged, by: "alice", own: true), p, Me));
        Assert.True(AutomationMatcher.Eligible(Event("E", EventKind.Merged, by: "alice"), p, Me));
        Assert.Single(Plan([Event("E", EventKind.Merged, by: Me, own: true)], [p], [Rule([EventKind.Merged], RunMode.Auto)]).Auto);
    }

    [Fact]
    public void TestIgnoredBotEventsNeverTrigger()
    {
        var e = Event("E", EventKind.Comment, by: "claude", own: true) with { Bot = true };
        Assert.False(AutomationMatcher.Eligible(e, Pr(), Me));
        var result = Plan([e], [Pr()], [Rule([EventKind.Comment], RunMode.Auto), Rule([EventKind.Comment])]);
        Assert.Equal(0, result.Auto.Count + result.Offers.Count);
    }

    [Fact]
    public void TestDuplicateCooldownAndMaxRuns()
    {
        var a = Rule(mode: RunMode.Auto) with { MaxRunsPerPR = 3 };
        var now = T0.Plus(3600);
        RunRecord RecordRun(string eventID, double minutesAgo, bool ok = true) =>
            new(a.Id, "PR_1", eventID, now.Plus(-minutesAgo * 60), ok, "");
        string? Blocked(string e, IReadOnlyList<RunRecord> runs, bool manual = false, string prID = "PR_1") =>
            AutomationMatcher.Blocked(a, prID, e, runs, now, manual);
        Assert.Null(Blocked("e", []));
        Assert.NotNull(Blocked("e", [RecordRun("e", 60)]));
        Assert.NotNull(Blocked("e", [RecordRun("e", 60)], manual: true));
        Assert.NotNull(Blocked("e2", [RecordRun("e", 5)]));
        Assert.Null(Blocked("e2", [RecordRun("e", 5)], manual: true));
        Assert.Null(Blocked("e2", [RecordRun("e", 11)]));
        Assert.Null(Blocked("e2", [RecordRun("e", 5)], prID: "PR_2"));
        RunRecord[] three = [RecordRun("a", 60), RecordRun("b", 50), RecordRun("c", 40)];
        Assert.NotNull(Blocked("d", three, manual: true));
        var failed = three.Select(x => x with { Ok = false }).ToArray();
        Assert.Null(Blocked("d", failed[..2]));
        Assert.Equal("Failed 3 times on this pull request (Failed starts before it stops: the default)", Blocked("d", failed));
        Assert.Null(Blocked("d", failed, manual: true));
        Assert.Equal("Ran less than 10 minutes ago", Blocked("e2", [RecordRun("e", 5)]));
    }

    [Fact]
    public void TestLimitedListsOnlyWhatTheLimitAloneStopped()
    {
        var a = Rule(mode: RunMode.Auto) with { MaxRunsPerPR = 3 };
        var now = T0.Plus(86400);
        RunRecord[] Ran(double[] minutesAgo, Automation rule, bool ok = true) => minutesAgo.Select(n =>
            new RunRecord(rule.Id, "PR_1", $"old{n.ToString("0.0", CultureInfo.InvariantCulture)}", now.Plus(-n * 60), ok, "")).ToArray();
        var full = Ran([60, 50, 40], a);
        var result = Plan([Event("IC_1"), Event("IC_2", at: T0.Plus(90))], [Pr()], [a], runs: full, now: now);
        Assert.Equal(["IC_2"], result.Limited.Select(x => x.Event.Id));
        Assert.True(result.Auto.Count == 0 && result.Offers.Count == 0 && result.Queued.Count == 0);
        Assert.Empty(Plan([Event()], [Pr()], [a], runs: full[..2], now: now).Limited);
        Assert.Empty(Plan([Event("old60.0")], [Pr()], [a], runs: full, now: now).Limited);
        Assert.Empty(Plan([Event()], [Pr()], [a], runs: Ran([60, 50, 5], a), now: now).Limited);
        Assert.Empty(Plan([Event()], [Pr()], [a], runs: [.. full, .. Ran([9000, 9001, 9002], a, ok: false)], now: now).Limited);
        Assert.Empty(Plan([Event("x", EventKind.CiFailed)], [Pr()], [a], runs: full, now: now).Limited);
        Assert.Empty(Plan([Event(own: true)], [Pr()], [a], runs: full, now: now).Limited);
        Assert.Empty(Plan([Event()], [Pr() with { Muted = true }], [a], runs: full, now: now).Limited);
        var ask = Rule(mode: RunMode.Ask);
        Assert.Empty(Plan([Event()], [Pr()], [ask], runs: Ran([60, 50, 40], ask), now: now).Limited);
        var once = Hook() with { Mode = RunMode.Auto };
        Assert.Empty(Plan([Event()], [Pr()], [once], runs: Ran([60], once), now: now).Limited);
    }

    [Fact]
    public void TestLimitedWaitingRuns()
    {
        var a = Rule(mode: RunMode.Auto) with { MaxRunsPerPR = 1 };
        var w = new WaitingRun(a.Id, Event(), "sess-1", T0.Plus(120));
        ValueList<AutomationMatcher.Match> Limited(DateTimeOffset ranAt)
        {
            var run = new RunRecord(a.Id, "PR_1", "other", ranAt, true, "");
            return AutomationMatcher.Limited(Resume([w], [a], runs: [run]).Dropped, ByID(Pr()), [a]);
        }
        Assert.Equal(["IC_1"], Limited(T0).Select(x => x.Event.Id));
        Assert.Empty(Limited(T0.Plus(200)));
    }

    [Fact]
    public void TestNewCommitsAfterARunOnlyOffer()
    {
        var a = Rule([EventKind.NewCommits, EventKind.Comment], RunMode.Auto);
        var later = T0.Plus(3600);
        var ran = new RunRecord(a.Id, "PR_1", "old", T0, true, "");
        var push = Event("head:abc", EventKind.NewCommits, by: "Sam Example", at: later);
        Assert.Single(Plan([push], [Pr()], [a], now: later).Auto);
        var result = Plan([push], [Pr()], [a], runs: [ran], now: later);
        Assert.Empty(result.Auto);
        Assert.Equal(["head:abc"], result.Offers.Select(x => x.Event.Id));
        var failed = ran with { Ok = false };
        Assert.Single(Plan([push], [Pr()], [a], runs: [failed], now: later).Auto);
        Assert.Single(Plan([Event(at: later)], [Pr()], [a], runs: [ran], now: later).Auto);
    }

    [Fact]
    public void TestNewCommitsOnOthersPRStayAutomaticAfterARun()
    {
        var a = Rule([EventKind.NewCommits], RunMode.Auto);
        var later = T0.Plus(3600);
        var ran = new RunRecord(a.Id, "PR_1", "old", T0, true, "");
        var push = Event("head:abc", EventKind.NewCommits, by: "bob", at: later);
        Assert.Single(Plan([push], [Pr(mine: false)], [a], runs: [ran], now: later).Auto);
        Assert.Single(Plan([push], [Pr(mine: true)], [a], runs: [ran], now: later).Offers);
    }

    [Fact]
    public void TestRepoExclusions()
    {
        bool Fits(ValueList<string> repos, string repo) => AutomationMatcher.Matches(Rule() with { Repos = repos }, Pr(repo: repo), Event(), Me);
        Assert.False(Fits(["!acme/*", "!Globex-Corp/*"], "globex-corp/api"));
        Assert.False(Fits(["!acme/*", "!Globex-Corp/*"], "acme/tools"));
        Assert.True(Fits(["!acme/*", "!Globex-Corp/*"], "octo-org/widgets"));
        Assert.True(Fits(["octo-org/*", "!octo-org/legacy"], "octo-org/widgets"));
        Assert.False(Fits(["octo-org/*", "!octo-org/legacy"], "octo-org/legacy"));
        Assert.False(Fits(["octo-org/*", "!octo-org/legacy"], "other/widgets"));
        Assert.False(Fits(["!octo-org/widgets"], "Octo-Org/Widgets"));
    }

    [Fact]
    public void TestMyReviewCondition()
    {
        TrackedPR Reviewed(string? state) => Pr(mine: false) with { MyReview = state is null ? null : new(state, null, T0) };
        bool Fires(MyReviewCondition? condition, string? state) =>
            AutomationMatcher.Matches(Rule() with { MyReview = condition }, Reviewed(state), Event(), Me);
        Assert.True(Fires(null, "APPROVED"));
        Assert.True(Fires(MyReviewCondition.NotReviewed, null));
        Assert.True(Fires(MyReviewCondition.NotReviewed, "DISMISSED"));
        Assert.False(Fires(MyReviewCondition.NotReviewed, "COMMENTED"));
        Assert.True(Fires(MyReviewCondition.ChangesRequested, "CHANGES_REQUESTED"));
        Assert.False(Fires(MyReviewCondition.ChangesRequested, "APPROVED"));
        Assert.True(Fires(MyReviewCondition.Approved, "APPROVED"));
        Assert.True(Fires(MyReviewCondition.Commented, "COMMENTED"));
        Assert.False(Fires(MyReviewCondition.Commented, null));
        Assert.True(Fires(MyReviewCondition.NotApproved, "CHANGES_REQUESTED"));
        Assert.True(Fires(MyReviewCondition.NotApproved, "COMMENTED"));
        Assert.False(Fires(MyReviewCondition.NotApproved, "APPROVED"));
        Assert.False(Fires(MyReviewCondition.NotApproved, "DISMISSED"));
        Assert.False(Fires(MyReviewCondition.NotApproved, null));
        Assert.Single(AutomationMatcher.Applicable([Rule() with { MyReview = MyReviewCondition.Approved }], Reviewed(null)));
    }

    [Fact]
    public void TestCurrentIsTheSavedEnabledUnexpiredAutomation()
    {
        var a = Rule() with { Prompt = "edited" };
        Assert.Equal("edited", AutomationMatcher.Current(a.Id, [Rule(), a], T0)?.Prompt);
        Assert.Null(AutomationMatcher.Current(a.Id, [Rule()], T0));
        Assert.Null(AutomationMatcher.Current(a.Id, [a with { Enabled = false }], T0));
        var expired = Hook() with { ExpiresAt = T0 };
        Assert.Null(AutomationMatcher.Current(expired.Id, [expired], T0));
        Assert.NotNull(AutomationMatcher.Current(expired.Id, [expired with { ExpiresAt = T0.Plus(60) }], T0));
    }

    [Fact]
    public void TestBudgetQueuesFourthAutoMatchAndRunsItNextPoll()
    {
        var a = Rule([EventKind.ReviewRequested], RunMode.Auto);
        var prs = Enumerable.Range(1, 4).Select(i => Pr($"PR_{i}", number: i, mine: false)).ToArray();
        var events = Enumerable.Range(1, 4).Select(i => Event($"RR_{i}", EventKind.ReviewRequested, $"PR_{i}", at: T0.Plus(60 + i))).ToArray();
        var first = Plan(events, prs, [a]);
        Assert.Equal(3, first.Auto.Count);
        Assert.Empty(first.Offers);
        Assert.Equal(["PR_1"], first.Queued.Select(x => x.Event.PrID));
        var runs = first.Auto.Select(x => new RunRecord(a.Id, x.Pr.Id, x.Event.Id, T0.Plus(120), true, "")).ToArray();
        var second = Plan([], prs, [a], runs: runs, now: T0.Plus(180), queue: first.Queued);
        Assert.Equal(["PR_1"], second.Auto.Select(x => x.Pr.Id));
        Assert.Empty(second.Queued);
        Assert.Equal(prs.Select(x => x.Id).ToValueSet(), first.Auto.Concat(second.Auto).Select(x => x.Pr.Id).ToValueSet());
    }

    [Fact]
    public void TestQueuedRunsGoFirstAndShareTheBudget()
    {
        var a = Rule(mode: RunMode.Auto);
        var prs = Enumerable.Range(1, 3).Select(i => Pr($"PR_{i}", number: i)).ToArray();
        QueuedRun[] queue = [new(a.Id, Event("IC_1", prID: "PR_1"))];
        var result = Plan([Event("IC_2", prID: "PR_2"), Event("IC_3", prID: "PR_3")], prs, [a], queue: queue, budget: 2);
        Assert.Equal(["PR_1", "PR_2"], result.Auto.Select(x => x.Pr.Id));
        Assert.Equal(["PR_3"], result.Queued.Select(x => x.Event.PrID));
        Assert.Single(Plan([], prs, [a], queue: queue, budget: 0).Auto);
    }

    [Fact]
    public void TestQueueSurvivesPauseAndDropsWhatNoLongerFits()
    {
        var a = Rule(mode: RunMode.Auto);
        ValueList<QueuedRun> queue = [new(a.Id, Event())];
        Assert.Equal(queue, Plan([], [Pr()], [a], paused: true, queue: queue).Queued);
        Assert.Equal(queue, Plan([], [Pr()], [a], enabled: false, queue: queue).Queued);
        Assert.Empty(Plan([], [Pr()], [a, Rule()], queue: queue).Offers);
        var ran = new RunRecord(a.Id, "PR_1", "IC_1", T0, true, "");
        var done = Plan([], [Pr()], [a], runs: [ran], queue: queue);
        Assert.True(done.Auto.Count == 0 && done.Queued.Count == 0);
        var offer = Plan([], [Pr()], [a with { Mode = RunMode.Ask }], queue: queue);
        Assert.Equal(["IC_1"], offer.Offers.Select(x => x.Event.Id));
        Assert.True(offer.Auto.Count == 0 && offer.Queued.Count == 0);
        var off = Plan([], [Pr()], [a with { Enabled = false }], queue: queue);
        Assert.True(off.Auto.Count == 0 && off.Queued.Count == 0);
        Assert.Empty(Plan([], [], [Rule(mode: RunMode.Auto)], queue: queue).Queued);
    }

    private (Automation Rule, TrackedPR Pr, RunRecord Ran) ReviewedAt(string head)
    {
        var a = Rule([EventKind.NewCommits, EventKind.ReviewRequested, EventKind.Comment], RunMode.Auto);
        var p = Pr(mine: false) with { HeadOID = head };
        return (a, p, new(a.Id, p.Id, "head:a1", T0, true, "", Head: "a1"));
    }

    private static DateTimeOffset Minutes(double n) => T0.Plus(n * 60);


    [Fact]
    public void TestAPushInsideTheCooldownWaitsAndStartsOnceAfterARestart()
    {
        var (a, p, ran) = ReviewedAt("b2");
        var push = Event("head:b2", EventKind.NewCommits, at: Minutes(5));
        var held = Plan([push], [p], [a], runs: [ran], now: Minutes(5));
        Assert.True(held.Auto.Count == 0 && held.Offers.Count == 0 && held.Skipped.Count == 0);
        Assert.Equal<QueuedRun>([new(a.Id, push, Until: Minutes(10))], held.Queued);
        var queue = AutomationStore.Decode(AutomationStore.Encode(new AutomationFile { QueuedRuns = held.Queued })).QueuedRuns;
        Assert.Equal(queue, Plan([], [p], [a], runs: [ran], now: Minutes(9.9), queue: queue).Queued);
        var woke = Plan([], [p], [a], runs: [ran], now: Minutes(300), queue: queue);
        Assert.Equal(["head:b2"], woke.Auto.Select(x => x.Event.Id));
        Assert.Empty(woke.Queued);
    }

    [Fact]
    public void TestSeveralEventsInTheCooldownBecomeOneRunForTheNewest()
    {
        var (a, p, ran) = ReviewedAt("b2");
        a = a with { MaxRunsPerPR = 10 };
        var first = Plan([Event("head:b2", EventKind.NewCommits, at: Minutes(3)), Event("IC_1", at: Minutes(2))],
            [p], [a], runs: [ran], now: Minutes(3));
        Assert.Equal(["head:b2"], first.Queued.Select(x => x.Event.Id));
        p = p with { HeadOID = "c3" };
        var second = Plan([Event("head:c3", EventKind.NewCommits, at: Minutes(6))], [p], [a], runs: [ran], now: Minutes(6), queue: first.Queued);
        Assert.Equal(["head:c3"], second.Queued.Select(x => x.Event.Id));
        p = p with { HeadOID = "d4" };
        var start = Plan([Event("head:d4", EventKind.NewCommits, at: Minutes(11))], [p], [a], runs: [ran], now: Minutes(11), queue: second.Queued);
        Assert.Equal(["d4"], start.Auto.Select(x => x.Pr.HeadOID));
        Assert.Empty(start.Queued);
    }

    [Fact]
    public void TestAHeldRunIsDroppedOnceItIsNotNeeded()
    {
        var (a, p, ran) = ReviewedAt("b2");
        QueuedRun[] queue = [new(a.Id, Event("head:b2", EventKind.NewCommits, at: Minutes(5)), Until: Minutes(10))];
        (int Started, IEnumerable<string> Why) Later(TrackedPR? pr = null, Automation? rule = null, IReadOnlyList<RunRecord>? runs = null)
        {
            var result = Plan([], [pr ?? p], [rule ?? a], runs: [ran, .. runs ?? []], now: Minutes(11), queue: queue);
            Assert.Empty(result.Queued);
            return (result.Auto.Count, result.Skipped.Select(x => x.Why));
        }

        Assert.Equal(1, Later().Started);
        foreach (var state in new[] { PRState.Closed, PRState.Merged })
        {
            var gone = Later(p with { State = state });
            Assert.Equal(0, gone.Started);
            Assert.Equal(["the pull request was closed or merged"], gone.Why);
        }
        Assert.Equal(0, Later(p with { Muted = true }).Started);
        var approved = a with { MyReview = MyReviewCondition.NotApproved };
        var off = a with { Enabled = false };
        Assert.Equal(0, Later(p with { MyReview = new("APPROVED", "a1", T0) }, rule: approved).Started);
        Assert.Equal(0, Later(rule: off).Started);
        var manual = new RunRecord(a.Id, p.Id, "manual:x", Minutes(6), true, "", Head: "b2");
        Assert.Equal(["a run already covered this commit"], Later(runs: [manual]).Why);
        foreach (var (head, ok) in new[] { ("a1", true), ("b2", false) })
        {
            var other = new RunRecord(a.Id, p.Id, "manual:y", T0, ok, "", Head: head);
            Assert.Equal(1, Later(runs: [other]).Started);
        }
    }

    [Fact]
    public void TestAReviewRequestForTheCommitJustReviewedIsNotHeldACommentIs()
    {
        var (a, p, ran) = ReviewedAt("a1");
        var request = Plan([Event("rr", EventKind.ReviewRequested, at: Minutes(3))], [p], [a], runs: [ran], now: Minutes(3));
        Assert.True(request.Queued.Count == 0 && request.Auto.Count == 0);
        Assert.Equal(["a run already covered this commit"], request.Skipped.Select(x => x.Why));
        var seen = Plan([Event("IC_1", at: T0.Plus(-5))], [p], [a], runs: [ran], now: Minutes(3));
        Assert.Equal(["a run already covered it"], seen.Skipped.Select(x => x.Why));
        Assert.Equal(["IC_2"], Plan([Event("IC_2", at: Minutes(2))], [p], [a], runs: [ran], now: Minutes(3)).Queued.Select(x => x.Event.Id));
    }

    [Fact]
    public void TestMyOwnCommentOrReviewNeverHoldsARun()
    {
        var (a, p, ran) = ReviewedAt("a1");
        a = a with { Kinds = [EventKind.Comment, EventKind.Mentioned, EventKind.ReviewCommented, EventKind.ReviewChangesRequested, EventKind.ReviewApproved, EventKind.ReadyForReview] };
        p = p with { Roles = [Role.Author] };
        foreach (var kind in new[] { EventKind.Comment, EventKind.ReviewCommented, EventKind.ReviewChangesRequested, EventKind.ReviewApproved, EventKind.ReadyForReview })
        {
            var own = Plan([Event("own", kind, by: Me, at: Minutes(4), own: true)], [p], [a], runs: [ran], now: Minutes(4));
            Assert.True(own.Queued.Count == 0 && own.Auto.Count == 0 && own.Offers.Count == 0, kind.Raw());
        }
        var second = new Account("Me-At-Work");
        var other = Plan([Event("IC_9", by: "me-at-work", at: Minutes(4))], [p], [a], runs: [ran], accounts: [account, second], now: Minutes(4));
        Assert.True(other.Queued.Count == 0 && other.Auto.Count == 0);
        Assert.Equal(["your own change within 10 minutes of a run"], other.Skipped.Select(x => x.Why));
    }

    [Fact]
    public void TestHeldRunsKeepTheBudgetAndTheRunsPerPullRequest()
    {
        var a = Rule(mode: RunMode.Auto);
        var prs = Enumerable.Range(1, 3).Select(i => Pr($"PR_{i}", number: i)).ToArray();
        var ran = prs.Select(p => new RunRecord(a.Id, p.Id, "old", T0, true, "")).ToArray();
        var events = Enumerable.Range(1, 3).Select(i => Event($"IC_{i}", prID: $"PR_{i}", at: Minutes(5))).ToArray();
        var held = Plan(events, prs, [a], runs: ran, now: Minutes(5), budget: 2);
        Assert.Equal(3, held.Queued.Count);
        var due = Plan([], prs, [a], runs: ran, now: Minutes(11), queue: held.Queued, budget: 2);
        Assert.Equal([2, 1], new[] { due.Auto.Count, due.Queued.Count });
        var closed = prs.Select(p => p with { State = PRState.Closed }).ToArray();
        Assert.Single(Plan([], closed, [a], runs: ran, now: Minutes(12), queue: due.Queued, budget: 2).Skipped);
        a = a with { MaxRunsPerPR = 1 };
        var full = Plan([], prs, [a], runs: ran, now: Minutes(11), queue: held.Queued, budget: 2);
        Assert.True(full.Auto.Count == 0 && full.Queued.Count == 0);
        Assert.Equal(3, full.Limited.Count);
    }

    [Fact]
    public void TestAnAskRuleAndThreeFailuresHoldNothing()
    {
        var (a, p, ran) = ReviewedAt("b2");
        var push = Event("head:b2", EventKind.NewCommits, at: Minutes(5));
        var ask = a with { Mode = RunMode.Ask };
        var offered = Plan([push], [p], [ask], runs: [ran], now: Minutes(5));
        Assert.Equal([1, 0], new[] { offered.Offers.Count, offered.Queued.Count });
        var failed = Enumerable.Range(1, 3).Select(i => new RunRecord(a.Id, p.Id, $"f{i}", T0, false, "", Head: "b2")).ToArray();
        Assert.Empty(Plan([push], [p], [a], runs: failed, now: Minutes(5)).Queued);
    }

    [Fact]
    public void TestAutoRunsPerPollSetting()
    {
        var prefs = Prefs.Memory();
        int Run(string[] line) => AutomationCLI.Run(line, new AutomationStore(null), folder.Env(), T0, prefs: prefs).Status;
        Assert.Equal(AutomationMatcher.AutoBudget, new AppSettings().AutoRunsPerPoll);
        Assert.Equal(1, Run(["settings", "set", "autoRunsPerPoll", "0"]));
        Assert.Equal(1, Run(["settings", "set", "autoRunsPerPoll", "101"]));
        Assert.Equal(0, Run(["settings", "set", "autoRunsPerPoll", "5"]));
        var stored = prefs.Get(DefaultsKey.Settings);
        Assert.Equal(5, stored is null ? null : (int?)AppSettings.FromJson(stored).AutoRunsPerPoll);
    }

    [Fact]
    public void TestQueuedRunsSurviveSaveAndLoad()
    {
        var file = new AutomationFile { QueuedRuns = [new(Guid.NewGuid(), Event())] };
        var decoded = AutomationStore.Decode(AutomationStore.Encode(file));
        Assert.Equal(file.QueuedRuns, decoded.QueuedRuns);
    }

    [Fact]
    public void TestAWorkingSessionIsNotHeldByTheCooldown()
    {
        var a = Rule([EventKind.NewCommits], RunMode.Auto) with { SessionID = Automation.LinkedSession };
        var tracked = Pr(mine: false) with { HeadOID = "b" };
        var link = new SessionLink(tracked.Ref, AgentKind.Claude, "sess-1", folder.Path, T0, "t", "");
        var ran = new RunRecord(a.Id, "PR_1", "old", T0, true, "", Head: "a");
        (int Auto, int Queued, int Skipped) Check(ValueSet<string> working, PREvent e)
        {
            var p = AutomationMatcher.Plan([e], ByID(tracked), [a], [ran], true, false, [account], T0.Plus(120),
                [link], working: working.Contains);
            return (p.Auto.Count, p.Queued.Count, p.Skipped.Count);
        }
        var push = Event("head:b", EventKind.NewCommits);
        Assert.Equal((0, 1, 0), Check([], push));
        Assert.Equal((0, 1, 0), Check(["other"], push));
        Assert.Equal((1, 0, 0), Check(["sess-1"], push));
        Assert.Equal(0, Check(["sess-1"], push with { IsOwn = true }).Auto);
        a = a with { MaxRunsPerPR = 1 };
        Assert.Equal((0, 0, 0), Check(["sess-1"], push));
    }

    private (ValueList<AutomationMatcher.Match> Start, ValueList<WaitingRun> Keep, ValueList<(WaitingRun Run, string Why)> Dropped) Resume(
        IReadOnlyList<WaitingRun> waiting, IReadOnlyList<Automation> automations, TrackedPR[]? prs = null, IReadOnlyList<RunRecord>? runs = null,
        bool paused = false, DateTimeOffset? now = null) =>
        AutomationMatcher.Resume(waiting, ByID(prs ?? [Pr()]), automations, runs ?? [], true, paused, [account], now ?? T0.Plus(3600));

    [Fact]
    public void TestAWaitingRunStartsOnce()
    {
        var a = Rule(mode: RunMode.Auto);
        var w = new WaitingRun(a.Id, Event(), "sess-1", T0.Plus(120));
        var stopped = Resume([w], [a]);
        Assert.Equal(["IC_1"], stopped.Start.Select(x => x.Event.Id));
        Assert.Empty(stopped.Keep);
        var paused = Resume([w], [a], paused: true);
        Assert.Equal<WaitingRun>([w], paused.Keep);
        Assert.Empty(paused.Start);
    }

    [Fact]
    public void TestAReReviewRuleWithNoLinkedSessionStartsANewOne()
    {
        var after = Rule([EventKind.ReviewRequested], RunMode.Auto) with
        { SessionID = Automation.LinkedSession, MyReview = MyReviewCondition.NotApproved };
        var approved = Rule([EventKind.NewCommits], RunMode.Auto) with
        { SessionID = Automation.LinkedSession, MyReview = MyReviewCondition.Approved };
        var comments = Rule([EventKind.NewCommits], RunMode.Auto) with { SessionID = Automation.LinkedSession };
        var commented = Pr(mine: false) with { MyReview = new("COMMENTED", "a", T0) };
        var accepted = Pr("PR_2", number: 13, mine: false) with { MyReview = new("APPROVED", "a", T0) };
        var result = Plan([Event("rr", EventKind.ReviewRequested), Event("head:b", EventKind.NewCommits, "PR_2")],
            [commented, accepted], [after, approved, comments]);
        Assert.Equal<ValueSet<Guid>>([after.Id, approved.Id], result.Auto.Select(x => x.Automation.Id).ToValueSet());
        var w = new WaitingRun(approved.Id, Event("head:b", EventKind.NewCommits, "PR_2"), "gone", T0.Plus(120));
        Assert.Single(Resume([w], [approved], prs: [accepted]).Start);
    }

    [Fact]
    public void TestAWaitingRunSaysTheLinkIsGone()
    {
        var a = Rule(mode: RunMode.Auto) with { SessionID = Automation.LinkedSession };
        var w = new WaitingRun(a.Id, Event(), "gone", T0.Plus(120));
        Assert.Equal(["the pull request has no linked session any more"], Resume([w], [a]).Dropped.Select(x => x.Why));
    }

    [Fact]
    public void TestAStartedWaitingRunClaimsItsPullRequestInThisPollsPlan()
    {
        var a = Rule([EventKind.Comment], RunMode.Auto);
        var started = new AutomationMatcher.Match(a, Pr(), Event("IC_1"));
        var result = AutomationMatcher.Plan([Event("IC_2", at: T0.Plus(90))], ByID(Pr()), [a], [], true, false, [account],
            T0.Plus(120), started: [started]);
        Assert.True(result.Auto.Count == 0 && result.Offers.Count == 0 && result.Queued.Count == 0);
        Assert.Single(Plan([Event("IC_2", at: T0.Plus(90))], [Pr()], [a]).Auto);
    }

    [Fact]
    public void TestWaitingRunDropsWhenItRanAlreadyOrIsTooOld()
    {
        var a = Rule(mode: RunMode.Auto);
        var w = new WaitingRun(a.Id, Event(), "sess-1", T0.Plus(120));
        var clicked = new RunRecord(a.Id, "PR_1", "manual:x", T0.Plus(200), true, "");
        Assert.Equal(["it ran on this pull request since"], Resume([w], [a], runs: [clicked]).Dropped.Select(x => x.Why));
        var same = new RunRecord(a.Id, "PR_1", "IC_1", T0, true, "");
        Assert.Single(Resume([w], [a], runs: [same]).Dropped);
        Assert.Single(Resume([w], [a], now: w.Since.Plus(24 * 3600)).Dropped);
        Assert.Single(Resume([w], [a with { Enabled = false }]).Dropped);
    }

    [Fact]
    public void TestWaitingRunKeepsInsideTheCooldown()
    {
        var a = Rule(mode: RunMode.Auto);
        var w = new WaitingRun(a.Id, Event(), "sess-1", T0.Plus(120));
        var earlier = new RunRecord(a.Id, "PR_1", "IC_0", T0.Plus(100), true, "");
        var now = earlier.At.Plus(600 - 1);
        Assert.Equal(["cooldown"], Resume([w], [a], runs: [earlier], now: now).Keep.Select(x => x.Why));
        Assert.Single(Resume([w], [a], runs: [earlier], now: now.Plus(2)).Start);
    }

    [Fact]
    public void TestWaitingRunsKeepTheNewestPerAutomationAndPullRequestAndSurviveSaveAndLoad()
    {
        var id = Guid.NewGuid();
        var first = new WaitingRun(id, Event("IC_1"), "s", T0);
        var second = new WaitingRun(id, Event("IC_2"), "s", T0.Plus(60));
        var other = new WaitingRun(id, Event("IC_3", prID: "PR_2"), "s", T0);
        Assert.Equal<WaitingRun>([other, second], WaitingRun.Adding(second, [first, other]));
        var file = new AutomationFile { WaitingRuns = [other, second] };
        var decoded = AutomationStore.Decode(AutomationStore.Encode(file));
        Assert.Equal(file.WaitingRuns, decoded.WaitingRuns);
    }

    [Fact]
    public void TestOneMatchPerAutomationAndPullRequest()
    {
        var result = Plan([Event("IC_1"), Event("IC_2", at: T0.Plus(90))], [Pr()], [Rule(mode: RunMode.Auto)]);
        Assert.Equal(["IC_2"], result.Auto.Select(x => x.Event.Id));
        Assert.Empty(result.Offers);
    }

    [Fact]
    public void TestAskModeOffersAndSkipsCooldown()
    {
        var a = Rule();
        var recent = new RunRecord(a.Id, "PR_1", "old", T0.Plus(100), true, "");
        var result = Plan([Event()], [Pr()], [a], runs: [recent]);
        Assert.Single(result.Offers);
        Assert.Empty(result.Auto);
    }

    [Fact]
    public void TestGatesSkip()
    {
        var a = Rule(mode: RunMode.Auto);
        PREvent[] events = [Event()];
        Assert.Single(Plan(events, [Pr()], [a]).Auto);
        Assert.Empty(Plan(events, [Pr()], [a], enabled: false).Auto);
        Assert.Empty(Plan(events, [Pr()], [a], paused: true).Auto);
        foreach (var p in new[] { Pr() with { Muted = true }, Pr() with { Hidden = true }, Pr() with { SnoozedUntil = T0.Plus(3600) } })
            Assert.Empty(Plan(events, [p], [a]).Auto);
        Assert.Empty(Plan(events, [Pr()], [a], accounts: [account with { Enabled = false }]).Auto);
        Assert.Empty(Plan(events, [Pr()], [a], accounts: []).Auto);
        var expired = Hook() with { Mode = RunMode.Auto, ExpiresAt = T0 };
        Assert.Empty(Plan(events, [Pr()], [expired]).Auto);
    }

    [Fact]
    public void TestMutedRepositoryStartsNothing()
    {
        var state = new TrackedState { Prs = ValueMap.Of(("PR_1", Pr())) };
        RepoMute.Mute((ValueSet<string>)["octo-org/widgets"], state);
        var muted = state.Prs["PR_1"];
        PREvent[] events = [Event()];
        var hookAuto = Hook() with { Mode = RunMode.Auto };
        foreach (var a in new[] { Rule(mode: RunMode.Auto), Rule(mode: RunMode.Ask), hookAuto, Hook() })
        {
            var result = Plan(events, [muted], [a]);
            Assert.True(result.Auto.Count == 0 && result.Offers.Count == 0);
            var active = Plan(events, [Pr()], [a]);
            Assert.False(active.Auto.Count == 0 && active.Offers.Count == 0, "unmuted: it would");
        }
    }

    [Fact]
    public void TestLinkedSessionNeedsALink()
    {
        var linkedRule = Rule() with { SessionID = Automation.LinkedSession };
        var linkedHook = Hook() with { SessionID = Automation.LinkedSession };
        var plain = Rule();
        var link = new SessionLink(new("Octo-Org/Widgets", 12), AgentKind.Claude, "s1", folder.Path, T0, "cli", "");
        Automation[] all = [linkedRule, linkedHook, plain];
        Assert.Equal([plain.Id], Plan([Event()], [Pr()], all).Offers.Select(x => x.Automation.Id));
        Assert.Equal([plain.Id], AutomationMatcher.Applicable(all, Pr()).Select(x => x.Id));
        var linked = AutomationMatcher.Plan([Event()], ByID(Pr()), all, [], true, false, [account], T0.Plus(120), sessions: [link]);
        Assert.Equal(all.Select(x => x.Id).ToValueSet(), linked.Offers.Select(x => x.Automation.Id).ToValueSet());
        Assert.Equal(3, AutomationMatcher.Applicable(all, Pr(), [link]).Count);
        Assert.Equal([plain.Id], AutomationMatcher.Applicable(all, Pr(number: 13), [link]).Select(x => x.Id));
    }

    [Fact]
    public void TestHandlerEvent()
    {
        var handler = Automation.DefaultHandler();
        Assert.Equal(EventKind.Comment, handler.HandlerEvent([Event("a", EventKind.Comment)], Pr())?.Kind);
        Assert.Null(handler.HandlerEvent([Event("a", EventKind.CiPassed)], Pr()));
        Assert.Null(handler.HandlerEvent([], Pr()));
        Assert.Equal("a", handler.HandlerEvent([Event("a", EventKind.Comment), Event("b", EventKind.CiPassed), Event("c", EventKind.Merged)], Pr())?.Id);
        Assert.Equal("b", handler.HandlerEvent([Event("a", EventKind.Comment), Event("b", EventKind.CiFailed)], Pr())?.Id);
        Assert.Equal(EventKind.ReviewReminder, handler.HandlerEvent([Event("a", EventKind.ReviewReminder)], Pr())?.Kind);
        handler = handler with { Kinds = [EventKind.CiFailed] };
        Assert.Null(handler.HandlerEvent([Event("a", EventKind.Comment), Event("b", EventKind.ReviewReminder)], Pr()));
        handler = handler with { Kinds = [] };
        Assert.Equal("b", handler.HandlerEvent([Event("a", EventKind.CiPassed), Event("b", EventKind.Merged)], Pr())?.Id);
    }
}
