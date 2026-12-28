using System.Text.Json.Nodes;
using static PullPing.TestSupport;
using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

public sealed class KeptRunsTests
{
    private const string OtherPr = "PR_2", CommentId = "comment-1", OtherCommentId = "comment-2";

    private sealed class Disk : IDisposable
    {
        private readonly StoreFixture world;
        private readonly Account account = new(Me, label: "Work");
        private readonly FakeGitHub github = new();
        private readonly StoreFiles files;
        private readonly string stateFile;
        private readonly ILauncher launcher;
        private Store? active;

        internal Disk(StoreFixture world, ValueList<Automation> rules, int budget = 1, ILauncher? launcher = null)
        {
            this.world = world;
            this.launcher = launcher ?? world.Launcher;
            files = StoreFiles.In(world.Folder.Folder("data"));
            stateFile = world.Folder["data", "state.json"];
            world.Secrets.Set(account.TokenService, "test-token");
            var prefs = Prefs.File(files.Settings);
            prefs.Save([account], []);
            prefs.Save(new AppSettings { AutoRunsPerPoll = budget, SessionCleanup = false }, new AppSettings());
            new AutomationStore(files.Automations).Mutate(file =>
            {
                file.Automations = rules;
                file.Targets = [StoreFixture.Target("console", Launcher.Console)];
                file.RepoFolders = file.RepoFolders with { Roots = [] };
            });
            Pull();
        }

        internal void Pull(string id = PrID, string? comment = null, string body = "Could you take a look?", bool requested = false,
            bool assigned = false, string head = "part-1", string basis = "main")
        {
            var number = id == PrID ? 1 : 2;
            var now = world.Clock.Now;
            var timeline = comment is null ? "" : $$"""
                { "__typename": "IssueComment", "id": "{{comment}}", "createdAt": "{{now.Iso()}}", "body": "{{body}}", "author": { "login": "alice" } }
                """;
            var node = Json.Object(Json.Parse(PrNode(id, number, now, author: "bob", requested: requested ? [Me] : [], timeline: timeline)));
            node["headRefName"] = head;
            node["baseRefName"] = basis;
            if (assigned) node["assignees"] = new JsonObject { ["nodes"] = new JsonArray(new JsonObject { ["login"] = Me }) };
            github.Prs[id] = new(now, Json.Write(node, JsonStyle.Line));
            if (!github.Involved.Contains(id)) github.Involved.Add(id);
        }

        // Search can lag behind the snapshot GitHub will serve when the item is refreshed.
        internal void ReportUpdate(DateTimeOffset at) => github.Prs[PrID] = github.Prs[PrID] with { UpdatedAt = at };

        internal async Task<Store> Start()
        {
            var prefs = Prefs.File(files.Settings);
            var store = active = new(new StateStore(stateFile), prefs.Accounts, prefs.Settings, files,
                world.Seams with { Http = github.Transport, Launcher = launcher });
            var previous = world.Notifications.StaleLooks;
            store.Start();
            await Handled(store, previous);
            return store;
        }

        internal async Task<Store> Baseline()
        {
            var store = await Start();
            await Until(() => !store.State.IsHeld);
            Assert.True(store.State.Save(), "The baseline state could not be saved.");
            Assert.Empty(world.Launcher.Plans);
            return store;
        }

        internal Task Check(Store store)
        {
            var previous = world.Notifications.StaleLooks;
            store.Refresh();
            return Handled(store, previous);
        }

        // A handled report can leave a state save pending while its runs still need to be saved.
        private async Task Handled(Store store, int previous)
        {
            await Until(() => world.Notifications.StaleLooks > previous && store.Launching.Count == 0);
            Assert.Equal(AccountStatus.Ok, store.Statuses.Find(account.Id));
        }

        internal Task TickAndCheck(Store store)
        {
            world.Pass(30);
            var previous = world.Notifications.StaleLooks;
            store.Tick();
            return store.Syncing ? Handled(store, previous) : Check(store);
        }

        internal IDisposable LockRules() => Files.Lock(world.Folder["data", "automations.lock"], TimeSpan.FromSeconds(1));
        internal TrackedPR OnDisk(string id = PrID) => Assert.IsType<TrackedPR>(StateStore.Peek(stateFile).Prs.Find(id));

        internal string Outcome(Store store)
        {
            store.ActivityLog.Flush();
            var lines = ActivityLog.Read(files.Activity).Select(x => x.Error).OfType<string>();
            var runs = store.Saved().Runs.Select(x => $"{x.EventID} ({x.Detail})");
            var details = string.Join(" | ", lines.Concat(runs).Concat(world.Failures).Distinct(StringComparer.Ordinal));
            return $"{world.Launcher.Plans.Count} terminal starts. {details}";
        }

        internal void Started(Store store, params (Automation Rule, string Item, string Event)[] expected)
        {
            Assert.True(world.Launcher.Plans.Count == expected.Length, $"Expected {expected.Length} terminal starts. {Outcome(store)}");
            Assert.Equal(expected.Select(x => (x.Rule.Id, x.Item, x.Event)).Order(),
                store.Saved().Runs.Where(x => x.Ok).Select(x => (x.AutomationID, x.PrID, x.EventID)).Order());
        }

        public void Dispose() => active?.Stop();
    }

    private static Automation OnComment(StoreFixture world, string name = "Check comment") => world.Rule(name) with { Kinds = [EventKind.Comment] };

    [Fact]
    public void BothRulesStartOnceWhenSavingTheBudgetQueueWasBlocked() => On(async world =>
    {
        var first = OnComment(world);
        var second = OnComment(world, "Check links");
        using var disk = new Disk(world, [first, second]);
        var store = await disk.Baseline();
        world.Pass(30);
        disk.Pull(comment: CommentId);
        using (disk.LockRules()) await disk.Check(store);
        Assert.Empty(world.Launcher.Plans);

        await disk.TickAndCheck(store);
        var afterFirstCheck = world.Launcher.Plans.Count;
        await disk.TickAndCheck(store);
        await disk.TickAndCheck(store);
        disk.Started(store, (first, PrID, CommentId), (second, PrID, CommentId));
        Assert.InRange(afterFirstCheck, 1, 2);
    });

    [Fact]
    public void ADelaySurvivesTheBusyFileAndStartsOnceWhenDue() => On(async world =>
    {
        var rule = OnComment(world) with { DelayMinutes = 1 };
        using var disk = new Disk(world, [rule]);
        var store = await disk.Baseline();
        world.Pass(30);
        disk.Pull(comment: CommentId);
        using (disk.LockRules()) await disk.Check(store);
        Assert.Empty(world.Launcher.Plans);

        await disk.TickAndCheck(store);
        Assert.Empty(world.Launcher.Plans);
        var waiting = store.StartsLine(PrID)?.Line.Phase;
        await disk.TickAndCheck(store);
        var whenDue = world.Launcher.Plans.Count;
        await disk.TickAndCheck(store);
        disk.Started(store, (rule, PrID, CommentId));
        Assert.Equal(RunLine.Phases.Waiting, waiting);
        Assert.Equal(1, whenDue);
    });

    [Fact]
    public void AStackStartsOnceAfterItsQuietTimeWhenSavingItsWaitWasBlocked() => On(async world =>
    {
        var rule = world.Rule("Review stack");
        using var disk = new Disk(world, [rule]);
        disk.Pull(OtherPr, head: "part-2", basis: "part-1");
        var store = await disk.Baseline();
        world.Pass(30);
        disk.Pull(OtherPr, head: "part-2", basis: "part-1", requested: true);
        using (disk.LockRules()) await disk.Check(store);
        Assert.Empty(world.Launcher.Plans);

        await disk.TickAndCheck(store);
        Assert.Empty(world.Launcher.Plans);
        world.Pass(rule.Seconds(Limit.StackQuietMinutes) - 60);
        await disk.TickAndCheck(store);
        var afterQuietTime = world.Launcher.Plans.Count;
        await disk.TickAndCheck(store);
        Assert.True(world.Launcher.Plans.Count == 1, $"Expected one stack start. {disk.Outcome(store)}");
        Assert.Equal(1, afterQuietTime);
        var run = Assert.Single(store.Saved().Runs, x => x.Ok);
        Assert.Equal((rule.Id, OtherPr), (run.AutomationID, run.PrID));
        Assert.StartsWith($"rr:{Me}:", run.EventID);
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void QuittingBeforeTheRetryLeavesTheEventOnDiskForTheNextLaunch(bool overBudget, bool stillLocked) => On(async world =>
    {
        var first = OnComment(world);
        var second = OnComment(world, "Check links");
        using var disk = new Disk(world, overBudget ? [first, second] : [first]);
        var store = await disk.Baseline();
        world.Pass(30);
        disk.Pull(comment: CommentId);
        using (disk.LockRules())
        {
            await disk.Check(store);
            Assert.Empty(world.Launcher.Plans);
            if (stillLocked) store.Stop();
        }
        if (!stillLocked) store.Stop();
        var markedSeen = disk.OnDisk().SeenEventIDs.Contains(CommentId);

        world.Pass(30);
        var restarted = await disk.Start();
        await disk.TickAndCheck(restarted);
        await disk.TickAndCheck(restarted);
        var expected = overBudget ? 2 : 1;
        Assert.True((!stillLocked || !markedSeen) && world.Launcher.Plans.Count == expected,
            $"State file marked the event seen at quit: {markedSeen}. Expected {expected} terminal starts across quit and restart. {disk.Outcome(restarted)}");
        disk.Started(restarted, overBudget ? [(first, PrID, CommentId), (second, PrID, CommentId)] : [(first, PrID, CommentId)]);
    });

    private sealed class TakingOverLauncher(FakeLauncher terminal) : ILauncher
    {
        internal Action? CheckingTarget { get; set; }

        public bool IsInstalled(Launcher launcher)
        {
            CheckingTarget?.Invoke();
            return terminal.IsInstalled(launcher);
        }

        public Task<(string? Error, string Note)> Launch(LaunchPlan plan) => terminal.Launch(plan);
    }

    private static async Task<DateTimeOffset?> TakeOverAfterLockFailure(StoreFixture world, bool takeOverAgain)
    {
        var rule = world.Rule("Review", linked: true);
        var terminal = new TakingOverLauncher(world.Launcher);
        using var disk = new Disk(world, [rule], launcher: terminal);
        var store = await disk.Baseline();
        store.MutateAutomationFile(file => file.SetLink(world.Link(store)));
        world.Processes.Add(Agent, "codex", arguments: ["codex", "resume", Thread1]);
        world.Pass(30);
        disk.Pull(requested: true);
        await disk.Check(store);
        await Until(() => !store.Following);
        world.Pass(60);
        store.Tick();
        await Until(() => world.Notifications.Notes.Any(x => x.Actions.Any(a => a.Title == Delivery.Button.AnotherSession.Raw())));
        await Until(() => !store.Following);
        var click = world.Notifications.Notes.SelectMany(x => x.Actions).Last(x => x.Title == Delivery.Button.AnotherSession.Raw());
        Assert.IsType<PendingDelivery.States.Waiting>(Assert.Single(store.Saved().Deliveries).State);

        // The click has set TookOverAt by the time it checks whether the terminal is installed.
        IDisposable? held = null;
        terminal.CheckingTarget = () => held ??= disk.LockRules();
        try
        {
            click.Run.Run();
            await Until(() => held is not null && store.Launching.Count == 0);
            Assert.Empty(world.Launcher.Plans);
        }
        finally
        {
            terminal.CheckingTarget = null;
            held?.Dispose();
        }

        DateTimeOffset? second = null;
        if (takeOverAgain)
        {
            world.Pass(1);
            second = world.Clock.Now;
            store.Press(Delivery.Button.AnotherSession, Assert.Single(store.Saved().Deliveries));
            await Until(() => store.Launching.Count == 0);
            Assert.Single(world.Launcher.Plans);
            Assert.Equal(second, Assert.Single(store.Saved().Deliveries).TookOverAt);
        }
        world.Pass(30);
        store.Tick();
        await Until(() => !store.Following && store.Launching.Count == 0);
        Assert.Equal(takeOverAgain ? 1 : 0, world.Launcher.Plans.Count);
        var remaining = Assert.Single(store.Saved().Deliveries).TookOverAt;
        if (takeOverAgain) Assert.Equal(second, remaining);
        return remaining;
    }

    [Fact]
    public void AnUnadmittedTakeoverGivesBackTheDeliveryAndKeepsAnyNewerTakeover() => On(async world =>
    {
        var remaining = await TakeOverAfterLockFailure(world, takeOverAgain: false);
        using var another = new StoreFixture();
        another.Clock.Now = world.Clock.Now;
        await TakeOverAfterLockFailure(another, takeOverAgain: true);
        Assert.True(remaining is null, $"The first takeover still owns the waiting delivery after the next tick (TookOverAt {remaining:O}).");
    });

    [Fact]
    public void WithoutALockTheStateIsSavedAndTheEventStartsOnce() => On(async world =>
    {
        var rule = OnComment(world);
        using var disk = new Disk(world, [rule]);
        var store = await disk.Baseline();
        world.Pass(30);
        disk.Pull(comment: CommentId);
        await disk.Check(store);
        await Until(() => disk.OnDisk().SeenEventIDs.Contains(CommentId));
        await disk.TickAndCheck(store);
        await disk.TickAndCheck(store);
        disk.Started(store, (rule, PrID, CommentId));
    });

    [Fact]
    public void TurningOneRuleOffAndMutingTheOtherPullRequestStopsBothRetries() => On(async world =>
    {
        var first = OnComment(world);
        var second = world.Rule("Check mention") with { Kinds = [EventKind.Mentioned] };
        using var disk = new Disk(world, [first, second], budget: 2);
        disk.Pull(OtherPr);
        var store = await disk.Baseline();
        world.Pass(30);
        disk.Pull(comment: CommentId);
        disk.Pull(OtherPr, comment: OtherCommentId, body: $"Could you take a look, @{Me}?");
        using (disk.LockRules()) await disk.Check(store);
        Assert.Empty(world.Launcher.Plans);
        store.SetEnabled(first.Id, false);
        store.SetMuted([OtherPr], true);

        await disk.TickAndCheck(store);
        await disk.TickAndCheck(store);
        disk.Started(store);
    });

    [Fact]
    public void OneRunStartsAfterThreeChecksWithTheFileLocked() => On(async world =>
    {
        var rule = OnComment(world);
        using var disk = new Disk(world, [rule]);
        var store = await disk.Baseline();
        world.Pass(30);
        disk.Pull(comment: CommentId);
        using (disk.LockRules())
        {
            await disk.Check(store);
            Assert.Empty(world.Launcher.Plans);
            await disk.TickAndCheck(store);
            Assert.Empty(world.Launcher.Plans);
            await disk.TickAndCheck(store);
            Assert.Empty(world.Launcher.Plans);
        }

        await disk.TickAndCheck(store);
        var afterFirstCheck = world.Launcher.Plans.Count;
        await disk.TickAndCheck(store);
        disk.Started(store, (rule, PrID, CommentId));
        Assert.Equal(1, afterFirstCheck);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWithdrawalSeenAfterACrashLetsTheNextRequestStart(bool assigned) => On(world => CrashAndRequestAgain(world, assigned, withdrawn: true, quietChecks: 0));

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public void TheSameRequestAfterACrashStartsNoSecondRun(int quietChecks) => On(world => CrashAndRequestAgain(world, assigned: false, withdrawn: false, quietChecks));

    private static async Task CrashAndRequestAgain(StoreFixture world, bool assigned, bool withdrawn, int quietChecks)
    {
        var kind = assigned ? EventKind.Assigned : EventKind.ReviewRequested;
        var rule = world.Rule(assigned ? "Check assignment" : "Review") with { Kinds = [kind] };
        using var disk = new Disk(world, [rule]);
        var store = await disk.Baseline();
        var baseline = disk.OnDisk();
        world.Pass(30);
        disk.Pull(requested: !assigned, assigned: assigned);
        var prefix = $"{(assigned ? "assign" : "rr")}:{Me}:";
        var original = prefix + world.Clock.Now.Iso();
        // The process dies with the state write still held. Its run file is already on disk.
        _ = store.State.Hold();
        await disk.Check(store);
        disk.Started(store, (rule, PrID, original));
        store.Stop();
        Assert.Equal(baseline, disk.OnDisk());

        world.Pass(3600);
        if (withdrawn) disk.Pull();
        else if (quietChecks > 0) disk.ReportUpdate(baseline.UpdatedAt);
        var restarted = await disk.Start();
        if (withdrawn)
        {
            Assert.True(restarted.Pr().UpdatedAt > baseline.UpdatedAt);
            Assert.DoesNotContain(restarted.Pr().Reviewers, x => x.Login == Me && x.Requested);
            Assert.DoesNotContain(Me, restarted.Pr().Assignees);
            Assert.Single(world.Launcher.Plans);
        }
        else if (quietChecks == 0)
        {
            Assert.Contains(restarted.Pr().Reviewers, x => x.Login == Me && x.Requested);
            Assert.Single(world.Launcher.Plans);
        }
        for (var i = 1; i < quietChecks; i++) await disk.TickAndCheck(restarted);
        if (quietChecks > 0) Assert.Equal(baseline.UpdatedAt, restarted.Pr().UpdatedAt);

        world.Pass(30);
        if (withdrawn) disk.Pull(requested: !assigned, assigned: assigned);
        else if (quietChecks > 0) disk.ReportUpdate(store.Pr().UpdatedAt);
        var received = prefix + world.Clock.Now.Iso();
        await disk.Check(restarted);
        if (assigned) Assert.Contains(Me, restarted.Pr().Assignees);
        else Assert.Contains(restarted.Pr().Reviewers, x => x.Login == Me && x.Requested);
        await disk.TickAndCheck(restarted);
        disk.Started(restarted, withdrawn ? [(rule, PrID, original), (rule, PrID, received)] : [(rule, PrID, original)]);
    }
}
