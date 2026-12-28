using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class LimitsTests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly Account account = new(Me);
    private readonly AutomationStore store;
    private readonly Prefs prefs = Prefs.Memory();

    public LimitsTests()
    {
        folder.Folder("clones");
        store = new(folder["automations.json"], repair: false);
    }

    public void Dispose() => folder.Dispose();

    private static DateTimeOffset After(double minutes) => T0.Plus(minutes * 60);

    private Automation Rule(string name = "Review", ValueSet<EventKind>? kinds = null) =>
        new(name, kinds ?? [EventKind.Comment], folder.Path, createdAt: T0) { Mode = RunMode.Auto };

    private Automation Loaded(Automation a, Limit? limit = null, int? app = null, int? own = null)
    {
        var file = new AutomationFile();
        if (limit is { } l)
        {
            file.SetLimit(l, app);
            a = a.WithOwn(l, own);
        }
        file.Automations = [a];
        store.Replace(file);
        return store.Load().Automations[0];
    }

    private TrackedPR Pr(string id = "PR_1", string head = "a1") => new(id, account.Id, T0)
    { Repo = "octo-org/widgets", Number = 12, AuthorLogin = "alice", Roles = [Role.ReviewRequested], HeadOID = head };

    private static PREvent Event(DateTimeOffset at, EventKind kind = EventKind.Comment, string id = "e", string pr = "PR_1") =>
        new(id, pr, kind, "alice", at, "", null, false);

    private static RunRecord Record(Automation a, DateTimeOffset at, bool ok = true, string pr = "PR_1", string head = "a1") =>
        new(a.Id, pr, $"r{at.ToUnixTimeSeconds()}", at, ok, "", Head: head);

    private (Automation Rule, int Number, string From)[] Levels(Automation a, Limit l, int app, int own) =>
        [(Loaded(a), l.BuiltIn, "the default"), (Loaded(a, l, app), app, "the default"), (Loaded(a, l, app, own), own, "this rule")];

    private static Dictionary<string, TrackedPR> ByID(params TrackedPR[] prs) => prs.ToDictionary(x => x.Id);

    private CliResult Cli(params string[] line) => AutomationCLI.Run(line, store, folder.Env(("PWD", folder.Path)), T0);

    private CliResult Run(params string[] line) => AutomationCLI.Run(["settings", .. line], store,
        folder.Env(("PWD", folder.Path), ("PULLPING_REQUESTS", folder["requests"])), T0, installed: _ => true, prefs: prefs);

    [Fact]
    public void TestRunsPerPullRequest()
    {
        foreach (var (a, n, from) in Levels(Rule(), Limit.MaxRunsPerPR, 4, 6))
        {
            string? Blocked(int runs) => AutomationMatcher.Blocked(a, "PR_1", "e",
                Enumerable.Range(0, runs).Select(i => Record(a, After(i))).ToArray(), After(6000));
            Assert.Null(Blocked(n - 1));
            Assert.Equal($"Already ran {n} times on this pull request (Runs per pull request: {from})", Blocked(n));
        }
        Assert.Equal(10, Limit.MaxRunsPerPR.BuiltIn);
    }

    [Fact]
    public void TestNoLimitAtEitherLevel()
    {
        foreach (var a in new[] { Loaded(Rule(), Limit.MaxRunsPerPR, Limits.None), Loaded(Rule(), Limit.MaxRunsPerPR, 2, Limits.None) })
        {
            var runs = Enumerable.Range(0, 2000).Select(i => Record(a, After(i))).ToArray();
            Assert.Null(AutomationMatcher.Blocked(a, "PR_1", "e", runs, After(9000)));
            Assert.Equal("no limit", Limit.MaxRunsPerPR.Words(a.LimitOf(Limit.MaxRunsPerPR)));
        }
    }

    [Fact]
    public void TestMinutesBetweenRuns()
    {
        foreach (var (a, n, _) in Levels(Rule(), Limit.MinutesBetweenRuns, 25, 2))
        {
            AutomationMatcher.Planned Plan(double minutes) => AutomationMatcher.Plan([Event(After(minutes))], ByID(Pr()),
                [a], [Record(a, T0)], true, false, [account], After(minutes));
            Assert.Empty(Plan(n - 0.1).Auto);
            Assert.Equal(After(n), Plan(n - 0.1).Queued.FirstOrDefault()?.Until);
            Assert.Single(Plan(n).Auto);
        }
    }

    [Fact]
    public void TestFailedStarts()
    {
        foreach (var (a, n, from) in Levels(Rule(), Limit.FailedStarts, 5, 1))
        {
            (int Auto, int Failed) Plan(int failures, string head = "a1")
            {
                var p = AutomationMatcher.Plan([Event(After(6000))], ByID(Pr(head: head)), [a],
                    Enumerable.Range(0, failures).Select(i => Record(a, After(i), ok: false)).ToArray(), true, false, [account], After(6000));
                return (p.Auto.Count, p.Failed.Count);
            }
            Assert.Equal((1, 0), Plan(n - 1));
            Assert.Equal((0, 1), Plan(n));
            Assert.Equal((1, 0), Plan(n, head: "b2"));
            Assert.Equal($"Failed {n} {(n == 1 ? "time" : "times")} on this pull request (Failed starts before it stops: {from})", AutomationMatcher.FailureReason(a));
        }
    }

    [Fact]
    public void TestHoursWaiting()
    {
        foreach (var (a, n, _) in Levels(Rule(), Limit.HoursWaiting, 48, 2))
        {
            var w = new WaitingRun(a.Id, Event(T0), "s", T0);
            (int Start, IEnumerable<string> Dropped) Resume(double minutes)
            {
                var r = AutomationMatcher.Resume([w], ByID(Pr()), [a], [], true, false, [account], After(minutes));
                return (r.Start.Count, r.Dropped.Select(x => x.Why));
            }
            Assert.Equal(1, Resume(n * 60 - 1).Start);
            Assert.Equal([$"its session was not free for {n} {(n == 1 ? "hour" : "hours")}"], Resume(n * 60).Dropped);
        }

        // An older saved delivery uses a day when it has no hours of its own.
        (int? Hours, int Expected)[] cases = [(null, 24), (2, 2)];
        foreach (var (hours, expected) in cases)
        {
            var r = new PendingDelivery
            {
                RuleID = Guid.NewGuid(), RuleName = "R", PrID = "PR_1", Url = "https://github.com/o/r/pull/12", Repo = "o/r",
                Number = 12, EventID = "e", Label = "", Actor = "", Head = "", Conversation = "c", Agent = AgentKind.Claude,
                Cwd = folder.Path, Prompt = "", CreatedAt = T0, Hours = hours, State = new PendingDelivery.States.Waiting(T0),
            };
            ValueList<PendingDelivery> list = [r];
            Assert.DoesNotContain(Delivery.Follow(r, ref list, new(), "x", After(expected * 60 - 1))!.Value.Actions, x => x is Delivery.Action.GiveUp);
            list = [r];
            Assert.Contains(Delivery.Follow(r, ref list, new(), "x", After(expected * 60))!.Value.Actions, x => x is Delivery.Action.GiveUp);
            Assert.Equal($"Not delivered in {expected} hours. PullPing stopped trying.", Delivery.TextFor(Delivery.Notice.GaveUp, r, null, true, folder.Path).Text);
        }
    }

    private TrackedPR[] StackMembers() =>
    [
        Pr("s1") with { HeadRef = "one", BaseRef = "main", DefaultBranch = "main" },
        Pr("s2") with { HeadRef = "two", BaseRef = "one", DefaultBranch = "main", Number = 13 },
    ];

    [Fact]
    public void TestStackTimes()
    {
        var prs = StackMembers();
        bool Starts(Automation[] rules, double pushed, double since, double now)
        {
            var held = prs.Zip(new[] { rules[0], rules[^1] }, (pr, rule) =>
                new WaitingRun(rule.Id, Event(After(pushed), EventKind.NewCommits, $"p{pr.Id}", pr.Id), "", After(since))).ToArray();
            return Stacks.Release(held, ByID(prs), rules, [], true, false, [account], After(now), [], 3).Start.Count > 0;
        }
        foreach (var (a, n, _) in Levels(Rule("R", [EventKind.NewCommits]), Limit.StackQuietMinutes, 7, 1))
        {
            Assert.False(Starts([a], 0, 0, n - 0.1));
            Assert.True(Starts([a], 0, 0, n));
        }
        foreach (var (a, n, _) in Levels(Rule("R", [EventKind.NewCommits]), Limit.StackMaxMinutes, 60, 5))
        {
            Assert.False(Starts([a], n - 1, 0, n - 0.1));
            Assert.True(Starts([a], n - 1, 0, n));
        }

        // The longer of the two rules' times counts for the stack.
        var slow = Rule("Slow", [EventKind.NewCommits]).WithOwn(Limit.StackQuietMinutes, 9);
        var quick = Rule("Quick", [EventKind.NewCommits]).WithOwn(Limit.StackQuietMinutes, 1);
        Assert.False(Starts([quick, slow], 0, 0, 8));
        Assert.True(Starts([quick, slow], 0, 0, 9));
    }

    [Fact]
    public void TestALongTimeNeverDropsTheRunItHolds()
    {
        var prs = StackMembers();
        var a = Rule("R", [EventKind.NewCommits]).WithOwn(Limit.HoursWaiting, 1)
            .WithOwn(Limit.StackMaxMinutes, 1440).WithOwn(Limit.MinutesBetweenRuns, 2000);
        var held = prs.Select(x => new WaitingRun(a.Id, Event(After(1999), EventKind.NewCommits, $"p{x.Id}", x.Id), "", T0)).ToArray();
        (int Start, int Dropped) Release(double minutes)
        {
            var r = Stacks.Release(held, ByID(prs), [a], [Record(a, T0, pr: "s1")], true, false, [account], After(minutes), [], 3);
            return (r.Start.Count, r.Dropped.Count);
        }
        Assert.Equal((0, 0), Release(1990));
        Assert.Equal((1, 0), Release(2003));
        var slow = (Rule("R", [EventKind.ReviewRequested]) with { MyReview = MyReviewCondition.NotReviewed })
            .WithOwn(Limit.HoursWaiting, 1).WithOwn(Limit.FirstReviewMinutes, 300);
        var q = new QueuedRun(slow.Id, Event(After(1), EventKind.NewCommits), FirstReview: T0);
        Assert.IsType<FirstReview.End.Wait>(FirstReview.EndOf(q, Pr(head: "b2"), [slow], [Record(slow, T0)], After(200), Me, []));
        Assert.IsType<FirstReview.End.Run>(FirstReview.EndOf(q, Pr(head: "b2"), [slow], [Record(slow, T0)], After(300), Me, []));
    }

    [Fact]
    public void TestFirstReviewMinutes()
    {
        foreach (var (a, n, _) in Levels(Rule("R", [EventKind.ReviewRequested]) with { MyReview = MyReviewCondition.NotReviewed }, Limit.FirstReviewMinutes, 90, 12))
        {
            var q = new QueuedRun(a.Id, Event(After(1), EventKind.NewCommits), FirstReview: T0);
            bool Ends(double minutes) => FirstReview.EndOf(q, Pr(head: "b2"), [a], [Record(a, T0)], After(minutes), Me, []) is FirstReview.End.Run;
            Assert.False(Ends(n - 0.1));
            Assert.True(Ends(n));
        }
    }

    [Fact]
    public void TestCatchUpMinutes()
    {
        var a = Rule("R", [EventKind.ReviewRequested]);
        foreach (var n in new[] { Limit.CatchUpMinutes.BuiltIn, 5, 200 })
        {
            int Missed(double minutes)
            {
                ValueMap<string, SeenHead>? heads = ValueMap.Of(("PR_1", new SeenHead("a1", T0, false)));
                return CatchUp.Missed(ref heads, ByID(Pr()), [a], [], ValueSet<string>.Empty, [], [account], [], After(minutes), minutes: n).Count;
            }
            Assert.Equal(0, Missed(n - 0.1));
            Assert.Equal(1, Missed(n));
        }
    }

    [Fact]
    public void TestRunsPerCheckTakesAnyNumber()
    {
        var a = Rule();
        var prs = Enumerable.Range(1, 9).Select(i => Pr($"PR_{i}")).ToArray();
        foreach (var n in new[] { 1, 4, 7 })
        {
            var p = AutomationMatcher.Plan(prs.Select(pr => Event(T0, pr: pr.Id)).ToArray(), ByID(prs), [a], [], true, false, [account], T0, budget: n);
            Assert.Equal([n, 9 - n], new[] { p.Auto.Count, p.Queued.Count });
        }
    }

    [Fact]
    public void TestBackgroundLine()
    {
        RunRecord Run(int i, BackgroundStatus status) =>
            RunRecord.InBackground(BackgroundAction.Review, Pr($"P{i}"), null, $"e{i}", $"run-000{i}", After(i)) with { Status = status };
        var queued = Enumerable.Range(0, 5).Select(i => Run(i, BackgroundStatus.Queued)).ToValueList();
        Assert.Equal(3, BackgroundQueue.Next(queued, running: 1, atOnce: 4).Count);
        var on = new BackgroundSettings { Enabled = true, DailyCap = 1000 };
        Assert.Null(BackgroundQueue.Admit(BackgroundAction.Review, Pr(), on, queued, After(10), auto: false, waiting: 6));
        Assert.Equal("5 background runs are already waiting", BackgroundQueue.Admit(BackgroundAction.Review, Pr(), on, queued, After(10), auto: false, waiting: 5));
        var runs = queued;
        BackgroundQueue.Recover(ref runs, 30, After(31.5));
        Assert.Equal([BackgroundStatus.Failed, BackgroundStatus.Failed, BackgroundStatus.Queued, BackgroundStatus.Queued, BackgroundStatus.Queued], runs.Select(x => x.Status));
        Assert.Equal("Not started within 30 minutes: PullPing was not running", runs[0].Detail);
        foreach (var (a, n, _) in Levels(Rule(), Limit.BackgroundMinutes, 45, 7)) Assert.Equal(n, a.LimitOf(Limit.BackgroundMinutes));
    }

    [Fact]
    public void TestAHookStaysOneShotUnlessSet()
    {
        store.Mutate(file => { file.SetLimit(Limit.MaxRunsPerPR, 25); file.SetLimit(Limit.HookDays, 3); });
        Assert.Equal(0, Cli("hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment", "--prompt", "x").Status);
        var hook = store.Load().Automations[0];
        Assert.Equal(1, hook.LimitOf(Limit.MaxRunsPerPR));
        Assert.Equal(T0.Plus(3 * 86400), hook.ExpiresAt);
        Assert.Equal("Already ran 1 time on this pull request (Runs per pull request: this hook)", AutomationMatcher.LimitReason(hook));
        Assert.Equal(0, Cli("hook", "edit", hook.Id.Upper(), "--repeat", "default", "--minutes-between-runs", "3").Status);
        hook = store.Load().Automations[0];
        Assert.Equal([25, 3], new[] { hook.LimitOf(Limit.MaxRunsPerPR), hook.LimitOf(Limit.MinutesBetweenRuns) });
        Assert.Contains("for rules only", Cli("hook", "edit", hook.Id.Upper(), "--background-minutes", "3").Error);
        Assert.Equal(0, Cli("hook", "edit", hook.Id.Upper(), "--repeat", "none").Status);
        store.Mutate(file =>
        {
            file.Runs = Enumerable.Range(0, 40).Select(i => Record(hook, After(i))).ToValueList();
            AutomationStore.Prune(file, T0.Plus(86400));
        });
        Assert.Single(store.Load().Automations);
    }

    [Fact]
    public void TestAClickHasNoLimitUntilHandleWithAgentGetsOne()
    {
        store.Mutate(file => file.SetLimit(Limit.MaxRunsPerPR, 2));
        var h = store.Load().Handler;
        Assert.Equal(10, h.MaxRunsPerPR);
        var runs = Enumerable.Range(0, 50).Select(i => Record(h, After(i))).ToArray();
        Assert.Null(AutomationMatcher.Blocked(h, "PR_1", "manual:", runs, After(100), manual: true));
        Assert.Equal(0, Cli("handler", "set", "--repeat", "50", "--hours-waiting", "2").Status);
        h = store.Load().Handler;
        Assert.Equal("Already ran 50 times on this pull request (Runs per pull request: Handle with Agent)",
            AutomationMatcher.Blocked(h, "PR_1", "manual:", runs, After(100), manual: true));
        Assert.Equal([2, 10], new[] { h.LimitOf(Limit.HoursWaiting), h.MaxRunsPerPR ?? 0 });
        Assert.Equal(0, Cli("handler", "set", "--repeat", "none").Status);
        Assert.True(store.Load().Handler.LimitOf(Limit.MaxRunsPerPR) >= Limits.None);
        Assert.Equal(2, Cli("handler", "set", "--failed-starts", "2").Status);
    }

    [Fact]
    public void TestEveryLimitHasASettingAndAnOption()
    {
        Assert.EndsWith("ask, 10 runs (the default) per pull request.", Cli("rule", "add", "--name", "R", "--on", "comment").Output);
        var id = store.Load().Automations[0].Id.Upper();
        foreach (var l in RawValue.All<Limit>())
        {
            var (low, high) = l.Range;
            foreach (var n in new[] { low, high })
            {
                Assert.Equal(0, Run("set", $"limits.{l.Raw()}", $"{n}").Status);
                Assert.Equal(n, store.Load().Automations[0].LimitOf(l));
            }
            foreach (var n in new[] { low - 1, high + 1 }) Assert.Equal(1, Run("set", $"limits.{l.Raw()}", $"{n}").Status);
            Assert.Equal(0, Run("reset", $"limits.{l.Raw()}").Status);
            if (l.IsShared) continue;

            var own = low + 1;
            Assert.Equal(0, Cli("rule", "edit", id, $"--{l.Option}", $"{own}").Status);
            Assert.Equal(own, store.Load().Automations[0].Own(l));
            Assert.Contains($"{l.Raw()}  ", Cli("rule", "show", id).Output);
            Assert.Contains($"--{l.Option} ", Cli("rule", "--help").Output);
            foreach (var bad in new[] { "0", $"{high + 1}", "x", "1.5" }) Assert.Equal(2, Cli("rule", "edit", id, $"--{l.Option}", bad).Status);
            Assert.Equal(0, Cli("rule", "edit", id, $"--{l.Option}", "default").Status);
            Assert.Null(store.Load().Automations[0].Own(l));
        }
        Assert.Null(store.Load().Limits);
        Assert.Null(store.Load().Automations[0].Limits);
        Assert.Equal(0, Run("set", "limits.maxRunsPerPR", "none").Status);
        Assert.Equal("none", Run("get", "limits.maxRunsPerPR").Output);
        Assert.Contains("no limit (default)", Cli("rule", "show", id).Output);
        Assert.Equal(0, Cli("rule", "edit", id, "--repeat", "7").Status);
        Assert.Contains("  7/pr  ", Cli("rule", "list").Output);
        Assert.Equal(1, Run("set", "limits.minutesBetweenRuns", "none").Status);
    }

    [Fact]
    public void TestExportAndImportCarryBothLevels()
    {
        var own = Rule("Own") with { MaxRunsPerPR = Limits.None, Limits = ValueMap.Of(("failedStarts", 8)) };
        var plain = Rule("Plain");
        store.Mutate(file =>
        {
            file.Automations = [own, plain];
            file.SetLimit(Limit.MaxRunsPerPR, Limits.None);
            file.SetLimit(Limit.StackQuietMinutes, 6);
            file.Handler = file.Handler.WithOwn(Limit.MaxRunsPerPR, 4);
        });
        var before = store.Load();
        var text = Run("export").Output;
        var obj = Json.Object(Json.Parse(text));
        var settings = Json.Object(obj["settings"]);
        var rules = Json.Array(obj["rules"]).Select(Json.Object).ToArray();
        Assert.Equal("none", Json.AsText(settings["limits.maxRunsPerPR"]));
        Assert.Equal(6, Json.Int(settings["limits.stackQuietMinutes"]));
        Assert.Equal(4, Json.Int(settings["handler.limits.maxRunsPerPR"]));
        Assert.Equal("none", Json.AsText(rules[0]["maxRunsPerPR"]));
        Assert.Equal(ValueMap.Of(("failedStarts", 8)), Json.Map(rules[0]["limits"], Json.Int));
        Assert.True(rules[1].ContainsKey("maxRunsPerPR") && rules[1]["maxRunsPerPR"] is null &&
            rules[1].ContainsKey("limits") && rules[1]["limits"] is null && !rules[1].ContainsKey("defaults"));
        store.Replace(new AutomationFile());
        var file = folder.Write(text, "all.json");
        Assert.Equal(0, Run("import", file).Status);
        var now = store.Load();
        Assert.Equal(before.Limits, now.Limits);
        Assert.Equal(before.Handler.Limits, now.Handler.Limits);
        Assert.Equal([Limits.None, null], now.Automations.Select(x => x.MaxRunsPerPR));
        Assert.Equal([ValueMap.Of(("failedStarts", 8)), null], now.Automations.Select(x => x.Limits));
        Assert.Equal("no changes", Run("import", file).Output);
        foreach (var (bad, why) in new[]
        {
            ("""{"failedStarts":0}""", "failed-starts must be 1 to 100 or default"),
            ("""{"nope":3}""", "limits: no limit nope"),
            ("""{"hookDays":3}""", "limits: no limit hookDays"),
        })
        {
            folder.Write($$"""{ "format":"pullping-settings","version":1,"rules":[{ "id":"{{own.Id.Upper()}}","limits":{{bad}} }] }""", "all.json");
            var result = Run("import", file);
            Assert.Equal(1, result.Status);
            Assert.Contains(why, result.Error);
        }
    }

    [Fact]
    public void TestAnOlderFileKeepsItsNumbersAndIsNotRewritten()
    {
        var file = new AutomationFile { Version = 4 };
        file.Handler = file.Handler with { Kinds = [EventKind.Comment], AppliesTo = [AutomationTarget.Issues] };
        file.Automations =
        [
            Rule() with { MaxRunsPerPR = 3, AppliesTo = [AutomationTarget.Issues] },
            Rule() with { MaxRunsPerPR = 30, AppliesTo = [AutomationTarget.Issues] },
            Rule("Hook") with { MaxRunsPerPR = 1, AppliesTo = [AutomationTarget.Issues], Pr = new("o/r", 1) },
        ];
        var data = AutomationStore.Encode(file);
        var text = System.Text.Encoding.UTF8.GetString(data);
        Assert.False(text.Contains("\"limits\"", StringComparison.Ordinal) || text.Contains("\"defaults\"", StringComparison.Ordinal));
        folder.Write(data, "automations.json");
        var now = store.Load();
        Assert.Equal([3, 30, 1], now.Automations.Select(x => x.LimitOf(Limit.MaxRunsPerPR)));
        Assert.Equal(["this rule", "this rule", "this hook"], now.Automations.Select(x => x.SourceOf(Limit.MaxRunsPerPR)));
        store.Mutate(f => f.SetLimit(Limit.MaxRunsPerPR, 99));
        Assert.Equal(file.Automations, store.Load().Automations);
        store.Mutate(f => f.SetLimit(Limit.MaxRunsPerPR, null));
        Assert.Equal(data, Assert.IsType<byte[]>(Files.Read(folder["automations.json"])));
    }

    [Fact]
    public void TestVersion017ReadsANewFile()
    {
        store.Mutate(file =>
        {
            file.Automations = [Rule(), Rule() with { MaxRunsPerPR = 12 }, Rule() with { MaxRunsPerPR = Limits.None, Limits = ValueMap.Of(("hoursWaiting", 2)) }];
            file.SetLimit(Limit.FailedStarts, 9);
        });
        // 0.17's reader fell back to three when it could not read a number.
        static int OldLimit(JsonNode? rule) => Json.Object(rule).Try("maxRunsPerPR", Json.Int) ?? 3;
        var old = Json.Object(Json.Parse(Files.Read(folder["automations.json"])!));
        Assert.Equal([3, 12, 1_000_000], Json.Array(old["automations"]).Select(OldLimit));
        Assert.Equal(10, OldLimit(old["handler"]));
    }

    [Fact]
    public void TestAHandWrittenNumberOutOfRangeIsTheNearest()
    {
        var a = Loaded(Rule() with { MaxRunsPerPR = 0, Limits = ValueMap.Of(("minutesBetweenRuns", 0), ("future", 5)) });
        Assert.Equal(1, a.LimitOf(Limit.MaxRunsPerPR));
        Assert.Equal(1, a.LimitOf(Limit.MinutesBetweenRuns));
        Assert.False(a.Fits(Limit.MinutesBetweenRuns));
        Assert.Equal(5, a.Limits?.GetValueOrDefault("future"));
    }

    [Fact]
    public void TestTheNoticeComesAgainWhenTheDefaultChanges()
    {
        store.Mutate(file => file.Automations = [Rule()]);
        Assert.True(store.Mutate(file => file.NoteLimit(file.Automations[0], "PR_1")));
        Assert.False(store.Mutate(file => file.NoteLimit(file.Automations[0], "PR_1")));
        store.Mutate(file => file.SetLimit(Limit.MaxRunsPerPR, 20));
        Assert.True(store.Mutate(file => file.NoteLimit(file.Automations[0], "PR_1")));
    }
}
