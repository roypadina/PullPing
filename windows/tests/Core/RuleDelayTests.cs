using System.Globalization;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class RuleDelayTests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly Account account = new(Me);
    private Automation review;
    private Automation again;
    private ValueList<QueuedRun> queue = [];
    private AutomationMatcher.Planned last = null!;

    public RuleDelayTests()
    {
        review = new("Review", [EventKind.ReviewRequested, EventKind.ReadyForReview], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, Scope = AutomationScope.Others, DelayMinutes = 120 };
        again = new("Re-review", [EventKind.NewCommits, EventKind.ReviewRequested], folder.Path, createdAt: T0)
        { Mode = RunMode.Auto, MyReview = MyReviewCondition.NotApproved, DelayMinutes = 30 };
    }

    public void Dispose() => folder.Dispose();

    private static DateTimeOffset Minutes(double n) => T0.Plus(n * 60);

    private TrackedPR Pr(string head = "a1", string id = "PR_1") => new(id, account.Id, T0)
    { Repo = "octo-org/widgets", Number = 12, AuthorLogin = "alice", Roles = [Role.ReviewRequested], HeadOID = head };

    private static PREvent Event(EventKind kind = EventKind.ReviewRequested, string id = "rr1", double at = 0, string pr = "PR_1", string by = "alice", bool own = false) =>
        new(id, pr, kind, by, Minutes(at), "", null, own);

    private static RunRecord Ran(Automation a, double at, string @event = "old", string head = "a1", bool ok = true) =>
        new(a.Id, "PR_1", @event, Minutes(at), ok, "", Head: head);

    private static Dictionary<string, TrackedPR> ByID(params TrackedPR[] prs) => prs.ToDictionary(x => x.Id);

    // The queue goes through the file between checks, as over a restart.
    private string[] Check(double at, IReadOnlyList<PREvent>? events = null, TrackedPR[]? prs = null, IReadOnlyList<Automation>? rules = null,
        IReadOnlyList<RunRecord>? runs = null, bool enabled = true, bool paused = false, bool refreshed = true, IReadOnlyList<SessionLink>? sessions = null,
        int budget = 3, bool working = false, IReadOnlyList<QueuedRun>? missed = null)
    {
        var byID = ByID(prs ?? [Pr()]);
        last = AutomationMatcher.Plan(events ?? [], byID, rules ?? [review], runs ?? [], enabled, paused, [account], Minutes(at),
            sessions, background: true, queue: queue.AddRange(missed ?? []), budget: budget,
            stacked: Stacks.Keys(byID).Keys.ToHashSet(), working: _ => working, refreshed: _ => refreshed);
        queue = AutomationStore.Decode(AutomationStore.Encode(new AutomationFile { QueuedRuns = last.Queued })).QueuedRuns;
        Assert.Equal(last.Queued.Count, queue.Count);
        return last.Auto.Select(x => x.Automation.Name).ToArray();
    }

    private IEnumerable<string> Skipped => last.Skipped.Select(x => x.Why);

    [Fact]
    public void TestNothingStartsBeforeTheDelayAndOneRunAfterIt()
    {
        Assert.Empty(Check(1, [Event()]));
        var since = queue.FirstOrDefault()?.Delay?.Since;
        var id = queue.FirstOrDefault()?.Delay?.Id;
        Assert.Equal(T0, since);
        Assert.Empty(Check(119));
        Assert.Equal([id], queue.Select(x => x.Delay?.Id));
        Assert.Equal(["Review"], Check(120));
        Assert.True(queue.Count == 0 && last.Skipped.Count == 0);
        Assert.Empty(Check(121));
    }

    [Fact]
    public void TestMoreEventsAreOneRunWithTheNewestStateAndDoNotRestartTheClock()
    {
        Check(1, [Event(EventKind.ReviewRequested, "rr1", 0)]);
        Check(60, [Event(EventKind.ReadyForReview, "ready", 59)], [Pr("b2")]);
        Assert.Equal(["ready"], queue.Select(x => x.Event.Id));
        Assert.Equal(T0, queue.FirstOrDefault()?.Delay?.Since);
        Assert.Equal(["Review"], Check(120, [Event(EventKind.ReviewRequested, "rr3", 119)], [Pr("c3")]));
        Assert.Equal(["rr3"], last.Auto.Select(x => x.Event.Id));
        Assert.Equal(["c3"], last.Auto.Select(x => x.Pr.HeadOID));
        Assert.Empty(queue);
    }

    [Fact]
    public void TestTheClockStartsAtTheFirstEventOfACheckNeverLaterThanNow()
    {
        Check(30, [Event(EventKind.ReadyForReview, "b", 20), Event(EventKind.ReviewRequested, "a", 10)]);
        Assert.Equal(["b"], queue.Select(x => x.Event.Id));
        Assert.Equal(Minutes(10), queue.FirstOrDefault()?.Delay?.Since);
        queue = [];
        Check(30, [Event(at: 45)]);
        Assert.Equal(Minutes(30), queue.FirstOrDefault()?.Delay?.Since);
        queue = [];
        Assert.Equal(["Review"], Check(300, [Event(at: 10)]));
    }

    [Fact]
    public void TestDueDuringSleepStartsAfterTheWake()
    {
        Check(1, [Event()]);
        Assert.Equal(["Review"], Check(3 * 1440));
    }

    [Fact]
    public void TestAFailedOrOfflineCheckStartsNothing()
    {
        Check(1, [Event()]);
        Assert.Empty(Check(121, refreshed: false));
        Assert.Single(queue);
        Assert.Equal(["Review"], Check(122));
    }

    [Fact]
    public void TestNoDelayStartsAtOnce()
    {
        review = review with { DelayMinutes = 0 };
        Assert.Equal(["Review"], Check(1, [Event()]));
        Assert.Empty(queue);
    }

    [Fact]
    public void TestOnlyAutomaticRulesWait()
    {
        var ask = review with { Mode = RunMode.Ask };
        var hook = review with { Pr = new("octo-org/widgets", 12), Id = Guid.NewGuid() };
        Assert.Empty(Check(1, [Event()], rules: [ask]));
        Assert.Single(last.Offers);
        Assert.Equal(["Review"], Check(1, [Event()], rules: [hook]));
        Assert.Empty(queue);
        Check(1, [Event()]);
        Check(5, rules: [ask]);
        Assert.Equal(["rr1"], last.Offers.Select(x => x.Event.Id));
        Assert.Empty(queue);
    }

    [Fact]
    public void TestABackgroundRuleWaitsToo()
    {
        review = review with { Background = BackgroundAction.Review };
        Assert.Empty(Check(1, [Event()]));
        Assert.Single(queue);
        Assert.Equal(["Review"], Check(120));
    }

    [Fact]
    public void TestTwoRulesOnOneItemEachWaitTheirOwnTime()
    {
        var quick = review with { Id = Guid.NewGuid(), Name = "Quick", DelayMinutes = 30 };
        Check(1, [Event()], rules: [review, quick]);
        Assert.Equal(2, queue.Count);
        Assert.Equal(["Quick"], Check(31, rules: [review, quick]));
        Assert.Equal(["Review"], Check(121, rules: [review, quick], runs: [Ran(quick, 31, "rr1")]));
    }

    [Fact]
    public void TestWhatNoLongerAsksIsNotStartedAndSaysWhy()
    {
        IEnumerable<string> Why(Func<TrackedPR, TrackedPR> change, ValueSet<EventKind>? kinds = null, EventKind kind = EventKind.ReviewRequested,
            IReadOnlyList<RunRecord>? runs = null, Func<Automation, Automation>? rule = null)
        {
            queue = [];
            var a = review with { Kinds = kinds ?? [EventKind.ReviewRequested] };
            Check(1, [Event(kind)], [Pr() with { Ci = kind == EventKind.CiFailed ? CIState.Failure : CIState.None }], rules: [a]);
            Assert.Single(queue);
            a = rule?.Invoke(a) ?? a;
            Assert.Empty(Check(121, [], [change(Pr())], rules: [a], runs: runs));
            Assert.Empty(queue);
            return Skipped;
        }
        Assert.Equal(["the pull request was closed or merged"], Why(pr => pr with { State = PRState.Merged, ClosedAt = Minutes(50) }));
        Assert.Equal(["you reviewed it meanwhile"], Why(pr => pr with { Roles = [Role.Reviewer], MyReview = new("APPROVED", "a1", Minutes(40)) }));
        Assert.Equal(["your review is no longer requested"], Why(pr => pr with { Roles = [Role.Reviewer] }));
        Assert.Equal(["the pull request is muted"], Why(pr => pr with { Muted = true }));
        Assert.Equal(["the pull request is dismissed"], Why(pr => pr with { Hidden = true }));
        Assert.Equal(["it is a draft again"], Why(pr => pr with { IsDraft = true }, [EventKind.ReadyForReview], EventKind.ReadyForReview));
        Assert.Equal(["CI no longer fails"], Why(pr => pr with { Ci = CIState.Success }, [EventKind.CiFailed], EventKind.CiFailed));
        Assert.Equal(["your review already covers the newest commit"],
            Why(pr => pr with { MyReview = new("COMMENTED", "a1", Minutes(40)) }, [EventKind.NewCommits], EventKind.NewCommits));
        Assert.Equal(["the rule no longer matches it"], Why(pr => pr, rule: a => a with { Repos = ["other/*"] }));
        Assert.Equal(["it ran on this pull request meanwhile"], Why(pr => pr, runs: [Ran(review, 60, "manual:x")]));

        queue = [];
        Check(1, [Event()]);
        Assert.Equal(new PRRef("octo-org/widgets", 12), queue.FirstOrDefault()?.Placeholder.Ref);
        Assert.Empty(Check(121, [], []));
        Assert.Equal(["PullPing no longer tracks it"], Skipped);
    }

    [Fact]
    public void TestAMergeRuleWaitsPastTheMerge()
    {
        review = review with { Kinds = [EventKind.Merged], Scope = AutomationScope.Any };
        var merged = Pr() with { State = PRState.Merged, ClosedAt = T0 };
        Check(1, [Event(EventKind.Merged, "m", own: false)], [merged]);
        Assert.Equal(["Review"], Check(121, [], [merged]));
        Check(1, [Event(EventKind.Merged, "m")], [merged]);
        Assert.Empty(Check(121));
        Assert.Equal(["the pull request was reopened"], Skipped);
    }

    [Fact]
    public void TestADroppedRunTakesItsEventsAlong()
    {
        review = review with { Kinds = [EventKind.Comment] };
        Check(1, [Event(EventKind.Comment, "c1")]);
        Assert.Empty(Check(121, [Event(EventKind.Comment, "c2", 119)], [Pr() with { State = PRState.Closed, ClosedAt = Minutes(120) }]));
        Assert.Equal(["the pull request was closed or merged"], Skipped);
        Assert.Empty(queue);
    }

    [Fact]
    public void TestANewRequestAfterAReviewStillStarts()
    {
        Check(1, [Event()]);
        var asked = Pr() with { MyReview = new("COMMENTED", "a1", Minutes(40)) };
        Check(50, [Event(EventKind.ReviewRequested, "rr2", 49)], [asked]);
        Assert.Equal(["Review"], Check(120, [], [asked]));
    }

    [Fact]
    public void TestASnoozeThatEndsLaterWins()
    {
        Check(1, [Event()]);
        var snoozed = Pr() with { SnoozedUntil = Minutes(200) };
        Assert.Empty(Check(130, [], [snoozed]));
        Assert.Single(queue);
        Assert.Equal(["Review"], Check(200, [], [snoozed]));
    }

    private TrackedPR ReviewedPush() => Pr("b2") with { MyReview = new("COMMENTED", "a1", T0) };

    [Fact]
    public void TestDelayShorterThanTheCooldown()
    {
        again = again with { DelayMinutes = 5 };
        var old = ReviewedPush();
        RunRecord[] runs = [Ran(again, 0)];
        Check(1, [Event(EventKind.NewCommits, "head:b2", 1)], [old], rules: [again], runs: runs);
        Assert.Null(queue.FirstOrDefault()?.Until);
        Assert.Empty(Check(6, [], [old], rules: [again], runs: runs));
        Assert.Equal(Minutes(10), queue.FirstOrDefault()?.Until);
        Assert.NotNull(queue.FirstOrDefault()?.Delay);
        Check(9, [Event(EventKind.NewCommits, "head:c3", 9)], [old], rules: [again], runs: runs);
        Assert.Equal(["head:c3"], queue.Select(x => x.Event.Id));
        Assert.Equal(["Re-review"], Check(10, [], [old], rules: [again], runs: runs));
        Assert.Empty(queue);
    }

    [Fact]
    public void TestDelayLongerThanTheCooldown()
    {
        var old = ReviewedPush();
        RunRecord[] runs = [Ran(again, 0)];
        Check(1, [Event(EventKind.NewCommits, "head:b2", 1)], [old], rules: [again], runs: runs);
        Assert.Empty(Check(11, [], [old], rules: [again], runs: runs));
        Assert.Equal(["Re-review"], Check(31, [], [old], rules: [again], runs: runs));
    }

    [Fact]
    public void TestAWorkingSessionGetsNothingEarly()
    {
        again = again with { SessionID = Automation.LinkedSession };
        var old = ReviewedPush();
        SessionLink[] link = [new(old.Ref, AgentKind.Claude, "s1", folder.Path, T0, "test", "")];
        Assert.Empty(Check(1, [Event(EventKind.NewCommits, "head:b2", 1)], [old], rules: [again], runs: [Ran(again, 0)], sessions: link, working: true));
        Assert.Single(queue);
    }

    [Fact]
    public void TestOverTheBudgetItStartsOnTheNextCheckWithoutASecondDelay()
    {
        TrackedPR[] prs = [Pr(), Pr(id: "PR_2") with { Number = 13 }];
        Check(1, [Event(), Event(pr: "PR_2")], prs);
        Check(119, [Event(EventKind.ReadyForReview, "r1", 118), Event(EventKind.ReadyForReview, "r2", 118, "PR_2")], prs);
        Assert.Equal(["Review"], Check(120, [], prs, budget: 1));
        Assert.Equal([T0], queue.Select(x => x.Delay?.Since));
        Assert.Equal(["Review"], Check(121, [], prs, budget: 1));
        Assert.Empty(queue);
    }

    [Fact]
    public void TestTheLimitReachedWhileWaitingAndBefore()
    {
        review = review with { MaxRunsPerPR = 1 };
        Check(1, [Event()]);
        Check(30, [Event(EventKind.ReadyForReview, "ready", 29)]);
        Assert.Empty(Check(120, runs: [Ran(review, 10)]));
        Assert.Single(last.Limited);
        Assert.Empty(queue);
        Assert.Empty(Check(200, [Event(EventKind.ReviewRequested, "rr9", 199)], runs: [Ran(review, 10)]));
        Assert.Single(last.Limited);
        Assert.Empty(queue);
    }

    [Fact]
    public void TestAStackOfThreeIsOneRun()
    {
        var prs = Enumerable.Range(1, 3).Select(i => Pr($"h{i}", $"S{i}") with
        { Number = 100 + i, HeadRef = $"s-{i}", BaseRef = i == 1 ? "main" : $"s-{i - 1}", DefaultBranch = "main" }).ToArray();

        Check(1, [Event(pr: "S1")], prs);
        Check(4, [Event(at: 4, pr: "S2")], prs);
        Check(9, [Event(at: 9, pr: "S3")], prs);
        Assert.Empty(Check(121, [], prs));
        Assert.Empty(Check(125, [], prs));
        Assert.Equal(3, Check(129, [], prs).Length);
        var held = last.Auto.Select(x => new WaitingRun(x.Automation.Id, x.Event, "", Minutes(129))).ToArray();
        var result = Stacks.Release(held, ByID(prs), [review], [], true, false, [account], Minutes(129), [], 3);
        Assert.Equal(2, Assert.Single(result.Start).Also.Count);

        queue = [];
        Check(1, [Event(pr: "S1")], prs);
        Check(60, [Event(at: 60, pr: "S2")], prs);
        Assert.Single(Check(120, [], prs));
        Assert.Equal(["S2"], queue.Select(x => x.Event.PrID));
    }

    [Fact]
    public void TestADelayedReReviewDuringTheFirstReview()
    {
        review = review with { DelayMinutes = 0 };
        RunRecord[] runs = [Ran(review, 0)];
        Check(5, [Event(EventKind.NewCommits, "head:b2", 5)], [Pr("b2")], rules: [review, again], runs: runs);
        Assert.Empty(last.HeadsUp);
        Assert.NotNull(queue.FirstOrDefault()?.FirstReview);
        var posted = Pr("b2") with { Roles = [Role.Reviewer], MyReview = new("COMMENTED", "a1", Minutes(12)) };
        Assert.Empty(Check(13, [], [posted], rules: [review, again], runs: runs));
        Assert.Equal([Minutes(5)], queue.Select(x => x.Delay?.Since));
        Assert.Equal([again.Id], queue.Select(x => x.AutomationID));
        Assert.Equal(["Re-review"], Check(35, [], [posted], rules: [review, again], runs: runs));
        again = again with { DelayMinutes = 0 };
        queue = [];
        Check(5, [Event(EventKind.NewCommits, "head:b2", 5)], [Pr("b2")], rules: [review, again], runs: runs);
        Assert.Single(last.HeadsUp);
    }

    [Fact]
    public void TestAMissedRunWaitsAndAWaitingOneIsNotMissed()
    {
        var missed = new QueuedRun(review.Id, Event(EventKind.ReviewRequested, "missed:a1", 40));
        Assert.Empty(Check(40, missed: [missed]));
        Assert.Equal(Minutes(40), queue.FirstOrDefault()?.Delay?.Since);
        ValueMap<string, SeenHead>? heads = ValueMap.Of(("PR_1", new SeenHead("a1", T0, false)));
        Assert.Empty(CatchUp.Missed(ref heads, ByID(Pr()), [review], [], queue.Select(x => x.Event.PrID).ToHashSet(), [], [account], [], Minutes(100)));
        Assert.Equal(["Review"], Check(160));
    }

    [Fact]
    public void TestAnotherDelayCountsFromTheSameStart()
    {
        Check(1, [Event()]);
        review = review with { DelayMinutes = 180 };
        Assert.Empty(Check(120));
        review = review with { DelayMinutes = 60 };
        Assert.Equal(["Review"], Check(121));
        Check(1, [Event()]);
        review = review with { DelayMinutes = 0 };
        Assert.Equal(["Review"], Check(2));
    }

    [Fact]
    public void TestARuleTurnedOnAWaitTakesItsWaitingRunsAlong()
    {
        var rule = again with { DelayMinutes = 0 };
        var old = ReviewedPush();
        Check(1, [Event(EventKind.NewCommits, "head:b2", 1)], [old], rules: [rule], runs: [Ran(rule, 0)]);
        Assert.NotNull(queue.FirstOrDefault()?.Until);
        Assert.Null(queue.FirstOrDefault()?.Delay);
        rule = rule with { DelayMinutes = 30 };
        Assert.Empty(Check(11, [], [old], rules: [rule], runs: [Ran(rule, 0)]));
        Assert.Equal(["Re-review"], Check(31, [], [old], rules: [rule], runs: [Ran(rule, 0)]));
    }

    [Fact]
    public void TestARuleTurnedOffOrRemovedCancelsAndAPauseKeeps()
    {
        Check(1, [Event()]);
        Assert.Empty(Check(130, paused: true));
        Assert.Empty(Check(130, enabled: false));
        Assert.Single(queue);
        var file = new AutomationFile { Automations = [review], QueuedRuns = queue };
        Assert.Empty(RuleDelay.Cancelled(file));
        file.Automations = [review with { Enabled = false }];
        Assert.Equal(["its rule was turned off"], RuleDelay.Cancelled(file).Select(x => x.Why));
        file.Automations = [];
        Assert.Equal(["its rule was removed"], RuleDelay.Cancelled(file).Select(x => x.Why));
        Assert.Equal(["Review"], Check(131));
    }

    [Fact]
    public void TestCancelIsNotUndoneByTheCatchUpAndANewEventMayWaitAgain()
    {
        Check(1, [Event()]);
        var file = new AutomationFile
        { Automations = [review], QueuedRuns = queue, Heads = ValueMap.Of(("PR_1", new SeenHead("a1", T0, false))) };
        var id = Assert.IsType<Guid>(queue.FirstOrDefault()?.Delay?.Id);
        Assert.NotNull(RuleDelay.Cancel(id, file, "a1", Minutes(2)));
        Assert.Null(RuleDelay.Take(id, file));
        queue = file.QueuedRuns;
        var heads = file.Heads;
        Assert.Empty(CatchUp.Missed(ref heads, ByID(Pr()), [review], [], ValueSet<string>.Empty, [], [account], [], Minutes(300)));
        file.Heads = heads;
        Assert.Empty(Check(301));
        Check(302, [Event(EventKind.ReviewRequested, "rr2", 302)]);
        Assert.Single(queue);
    }

    [Fact]
    public void TestACheckIsAskedForWhenTheTimeCame()
    {
        Check(1, [Event()]);
        var state = new TrackedState { Prs = ValueMap.Of(("PR_1", Pr())), LastPollAt = ValueMap.Of((account.Id, Minutes(119))) };
        int Asks(double at) => RuleDelay.Unchecked(queue, [review], state, Minutes(at)).Count;
        Assert.Equal([0, 1, 1], new[] { Asks(119.5), Asks(120), Asks(121) });
        state.LastPollAt = ValueMap.Of((account.Id, Minutes(120.5)));
        Assert.Equal(0, Asks(121));
    }

    [Fact]
    public void TestAFileWithoutTheSettingReadsAndWritesAsBefore()
    {
        review = review with { DelayMinutes = 0 };
        var plain = Json.Write(review.ToJson(), JsonStyle.Pretties);
        Assert.DoesNotContain("delayMinutes", plain);
        Assert.Equal(review, Automation.FromJson(Json.Parse(plain)));
        review = review with { DelayMinutes = 45 };
        var obj = review.ToJson();
        (JsonNode Raw, int Want)[] cases = [(45, 45), (-5, 0), (99_999, 10_080), ("soon", 0)];
        foreach (var (raw, want) in cases)
        {
            obj["delayMinutes"] = raw;
            Assert.Equal(want, Automation.FromJson(Json.Parse(Json.Write(obj, JsonStyle.Line))).DelayMinutes);
        }
        var old = $$"""{ "automationID":"{{review.Id.Upper()}}","event":{"id":"e","prID":"PR_1","kind":"comment","actor":"alice","at":"2026-12-01T10:00:00Z","summary":"","isOwn":false},"until":"2026-12-01T10:10:00Z" }""";
        var queued = QueuedRun.FromJson(Json.Parse(old));
        Assert.Null(queued.Delay);
        Assert.NotNull(queued.Until);
    }

    [Fact]
    public void TestWords()
    {
        Assert.Equal([30, 120, 1440, 10_080, 0, 0, null, null, null, null, null, null, null],
            new[] { "30m", "2h", "1d", "7d", "0", "0m", "8d", "169h", "90", "-1h", "1w", "", "99999999999999999999h" }.Select(RuleDelay.Parse));
        Assert.Equal(["1 minute", "1 hour", "90 minutes", "2 hours", "2 days"], new[] { 1, 60, 90, 120, 2880 }.Select(RuleDelay.Words));
        Assert.Equal(["0", "90m", "2h", "1d"], new[] { 0, 90, 120, 1440 }.Select(RuleDelay.Short));
        var noon = new DateTimeOffset(T0.LocalDateTime.Date.AddHours(12));
        var later = noon.Plus(3600);
        var tomorrow = noon.Plus(86400);
        Assert.Equal($"Starts at {later.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}", RuleDelay.StartsWords(later, noon));
        var datePattern = CultureInfo.CurrentCulture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal);
        Assert.Contains(tomorrow.ToLocalTime().ToString(datePattern, CultureInfo.CurrentCulture), RuleDelay.StartsWords(tomorrow, noon));
        Assert.Equal("Starts at the next check", RuleDelay.StartsWords(noon, noon));
    }
}

public sealed class RuleDelayCLITests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly AutomationStore store;
    private readonly Guid accountID = Guid.NewGuid();

    public RuleDelayCLITests() => store = new(folder["automations.json"]);

    public void Dispose() => folder.Dispose();

    private TrackedState State()
    {
        var pr = new TrackedPR("PR_12", accountID, T0)
        { Repo = "octo-org/widgets", Number = 12, HeadOID = "a1", Roles = [Role.ReviewRequested] };
        return new() { Prs = ValueMap.Of((pr.Id, pr)) };
    }

    private Dictionary<string, string> Env => folder.Env(("PWD", folder.Path));

    private CliResult Run(params string[] line) => AutomationCLI.Run(line, store, Env, T0, state: State);

    private string Waiting()
    {
        Run("rule", "add", "--name", "Review", "--on", "reviewRequested", "--auto", "--delay", "2h", "--actors", "alice", "--agent", "codex", "--cwd", folder.Path);
        var e = new PREvent("rr1", "PR_12", EventKind.ReviewRequested, "alice", T0, "", null, false);
        var delay = new RunDelay(T0, "Review", new("octo-org/widgets", 12));
        store.Mutate(file => file.QueuedRuns = [new(file.Automations[0].Id, e, Delay: delay)]);
        return delay.Id.ToString("D")[..8];
    }

    [Fact]
    public void TestTheRuleOption()
    {
        var added = Run("rule", "add", "--name", "Review", "--on", "reviewRequested", "--delay", "30m");
        Assert.Equal(0, added.Status);
        Assert.Contains("no effect until the rule runs automatically", added.Error);
        var id = store.Load().Automations.First().Id.Upper()[..8];
        Assert.Contains("auto after 2 hours", Run("rule", "edit", id, "--auto", "--delay", "2h").Output);
        Assert.Equal(120, store.Load().Automations[0].DelayMinutes);
        Assert.Contains("delay 2h", Run("rule", "list").Output);
        Assert.Contains("\ndelay           2h\n", Run("rule", "show", id).Output);
        Assert.Contains("\"delayMinutes\" : 120", Run("rule", "show", id, "--json").Output);
        Assert.Equal(2, Run("rule", "edit", id, "--delay", "8d").Status);
        Run("rule", "edit", id, "--delay", "0");
        Assert.Equal(0, store.Load().Automations[0].DelayMinutes);
        Assert.DoesNotContain("delay", Run("rule", "list").Output);
        var hook = Run("hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment", "--prompt", "Go", "--delay", "1h");
        Assert.True(hook.Status == 2 && hook.Error.Contains("--delay is for rules only", StringComparison.Ordinal), hook.Error);
        Assert.Equal(2, Run("handler", "set", "--delay", "1h").Status);
    }

    [Fact]
    public void TestTheListOfWaitingRuns()
    {
        Assert.Equal("No waiting runs.", Run("runs", "--waiting").Output);
        var id = Waiting();
        var time = RuleDelay.StartsWords(T0.Plus(7200), T0);
        Assert.Equal($"{id}  octo-org/widgets #12  Review  {time}  its rule waits 2 hours", Run("runs", "--waiting").Output);
        var json = Json.Array(Json.Parse(Run("runs", "--waiting", "--json").Output));
        var row = json.FirstOrDefault();
        Assert.Equal(Iso(T0.Plus(7200)), Json.AsText(row?["startsAt"]));
        Assert.Equal(12, row is null ? null : (int?)Json.Int(row["number"]));
        Assert.Equal(2, Run("runs", "--waiting", "--all").Status);
        Assert.Equal("No runs yet.", Run("runs").Output);
    }

    [Fact]
    public void TestRunNowTakesItOnce()
    {
        var id = Waiting();
        RunRequest Now(params string[] more) => AutomationCLI.PrepareRun(["now", id, .. more], store, State(), Env, T0);
        Now("--dry-run");
        Assert.Single(store.Load().QueuedRuns);
        store.Mutate(file => file.Enabled = false);
        Assert.NotNull(Record.Exception(() => Now()));
        Assert.Single(store.Load().QueuedRuns);
        store.Mutate(file => file.Enabled = true);
        var request = Now();
        Assert.Equal(["rr1", "rr1", "PR_12"], new[] { request.EventID, request.Event?.Id, request.Pr.Id });
        // The wait stays until the run is saved, both in one write: nothing can lose it in between.
        Assert.Single(store.Load().QueuedRuns);
        Assert.True(store.Admit(new() { Automation = request.Saved, Pr = request.Pr, Event = request.Event, EventID = request.EventID, From = [request.From!], Name = "Review", Detail = "", RunID = "run-1", Now = T0 }).Go);
        Assert.Empty(store.Load().QueuedRuns);
        var error = Record.Exception(() => Now());
        Assert.NotNull(error);
        Assert.Contains("no waiting run matches", error.Message);
    }

    [Fact]
    public void TestCancelAndABackgroundRulesRunNow()
    {
        string? WaitingCommand(string[] args, Action<QueuedRun>? log = null) => AutomationCLI.Waiting(args, store, State(), T0, (q, _, _) => log?.Invoke(q));
        Assert.Null(WaitingCommand(["abcd1234"]));
        var id = Waiting();
        var logged = 0;
        store.Mutate(file => file.Heads = ValueMap.Of(("PR_12", new SeenHead("a1", T0, false))));
        Assert.Null(WaitingCommand(["now", id]));
        Assert.Equal("Cancelled Review on octo-org/widgets #12.", WaitingCommand(["cancel", id], _ => logged++));
        Assert.Equal(1, logged);
        Assert.Empty(store.Load().QueuedRuns);
        Assert.True(store.Load().Heads?.GetValueOrDefault("PR_12")?.Done);
        Assert.NotNull(Record.Exception(() => WaitingCommand(["cancel", id])));

        store.Mutate(file => file.Automations = []);
        id = Waiting();
        store.Mutate(file =>
        {
            file.Automations = [file.Automations[0] with { Background = BackgroundAction.Review, Agent = AgentKind.Claude }];
            file.Background = file.Background with { Enabled = true };
        });
        Assert.StartsWith("Queued Review on octo-org/widgets #12", WaitingCommand(["now", id]));
        Assert.Equal([BackgroundStatus.Queued], store.Load().Runs.Select(x => x.Status));
        Assert.Empty(store.Load().QueuedRuns);
    }
}
