using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

public sealed class ReviewOnceTests
{
    private const string PrID = RunWorld.PrID;

    private sealed class Windows(string runsDir) : ILauncher
    {
        internal List<LaunchPlan> Opened { get; } = [];
        internal string? Error { get; set; }
        internal Action? During { get; set; }
        internal bool Hang { get; set; }
        public bool IsInstalled(Launcher launcher) => true;
        public async Task<(string? Error, string Note)> Launch(LaunchPlan plan)
        {
            During?.Invoke();
            if (Hang) await new TaskCompletionSource().Task;
            if (Error is not null) return (Error, "");
            if (plan.PromptPath.Length > 0) Files.Claim(plan.PromptPath, System.Text.Encoding.UTF8.GetBytes(plan.PromptText));
            Files.Claim(AgentRun.RecordPath(runsDir, plan.RunID), Json.Bytes(plan.ToJson(), JsonStyle.Pretties));
            Opened.Add(plan);
            return (null, "");
        }
    }

    private sealed class Disk
    {
        internal StoreFixture World { get; }
        internal StoreFiles Files { get; }
        internal Windows Terminals { get; }
        internal TrackedState State { get; set; }
        internal AutomationStore Rules => new(Files.Automations, repair: false);
        internal string Runs => Rules.RunsDirectory!;
        internal Disk(StoreFixture world, Action<AutomationFile> configure)
        {
            World = world;
            Files = StoreFiles.In(world.Folder.Folder("data"));
            Terminals = new(Runs);
            var sample = world.MakeStore();
            sample.Edit(x => x with { HeadOID = "a1", MyReview = null, Roles = [Role.ReviewRequested], IsDraft = false, State = PRState.Open });
            sample.Mutate(x => x.Prs = ValueMap.Of<string, TrackedPR>((PrID, x.Prs[PrID])));
            State = sample.Tracked;
            Rules.Mutate(x =>
            {
                x.RepoFolders = x.RepoFolders with { Roots = [] };
                x.Targets = [StoreFixture.Target("console", Launcher.Console)];
                x.Heads = ValueMap.Of<string, SeenHead>((PrID, new("a1", world.Clock.Now, true)));
                configure(x);
                if (x.Automations.Any(a => a.UsesLinkedSession) || x.Sessions.Count == 0) x.SetLink(world.Link(sample));
            });
        }
        internal Store Start()
        {
            var store = new Store(new StateStore(null), [Fixtures.Personal, Fixtures.Work], new AppSettings(), Files, World.Seams with { Launcher = Terminals });
            store.SetTracked(x => (x.Prs, x.LastPollAt, x.BaselinedAccounts) = (State.Prs, State.Prs.Values.ToValueMap(y => y.AccountID, _ => World.Clock.Now), State.BaselinedAccounts));
            store.NoPopups();
            store.DeliveryClock = () => World.Clock.Now;
            return store;
        }
        internal ValueList<string> Log() => ActivityLog.Read(Files.Activity).Select(x => x.Error).OfType<string>().ToValueList();
    }

    private static async Task Calm(Store store)
    {
        for (var i = 0; i < 20; i++) await Task.Delay(1);
        await Until(() => store.Launching.Count == 0 && !store.Following);
        store.ActivityLog.Flush();
    }
    private static async Task Looks(StoreFixture world, Store store, int n)
    {
        for (var i = 0; i < n; i++) { world.Pass(11); store.FollowDeliveries(); await Calm(store); }
    }

    /// 1: an event waits its ten seconds for a closed session; the user resumes that session without a prompt.
    [Fact]
    public void ADueDeliveryOpensNoSecondWindowBesideAResumeWithoutPrompt() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Re-review", linked: true)]; x.Handler = x.Handler with { Enabled = true, Agent = AgentKind.Codex, WorkingDirectory = world.Work }; });
        var store = disk.Start();
        await world.Check(store, world.Event("rr1"));
        await Calm(store);
        Assert.IsType<PendingDelivery.States.Waiting>(Assert.Single(disk.Rules.Load().Deliveries).State);
        store.RunHandler(PrID, Store.HandlerMode.Resume, null, prompt: false);
        await Calm(store);
        Assert.Single(disk.Terminals.Opened);  // its window opens; agent-run is not there yet
        await Looks(world, store, 1);
        Assert.True(disk.Terminals.Opened.Count == 1, string.Join(" | ", disk.Terminals.Opened.Select(x => x.LaunchLine)));
    });

    /// 2: the window of a resume needs more than 90 seconds (SmartScreen, a scanner). Retry opens another one; the first still starts.
    [Fact]
    public void AWindowThatWasGivenUpStartsNothingAfterRetry() => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("Re-review", linked: true) with { Agent = AgentKind.Claude }]);
        disk.Rules.Mutate(x => { x.Sessions = [x.Sessions[0] with { Agent = AgentKind.Claude }]; });
        world.Open(connected: false, conversation: "22222222-2222-4222-8222-222222222222", pid: 800);  // the plugin is in use here
        var store = disk.Start();
        await world.Check(store, world.Event("rr1"));
        await Looks(world, store, 2);
        var first = Assert.Single(disk.Terminals.Opened);
        await Looks(world, store, 10);
        Assert.IsType<Delivery.Failure.NoSign>(disk.Rules.Load().Deliveries[0].Failure);
        world.Notifications.Notes[^1].Actions[0].Run.Run();
        await Until(() => !store.Following);
        await Looks(world, store, 3);
        Assert.Equal(2, disk.Terminals.Opened.Count);
        Assert.False(Files.Claim(AgentRun.ClaimedPath(disk.Runs, first.RunID)), "the first window can still start its agent");
    });

    /// 3a: the event is still in the old session's inbox when it is handed to another session.
    [Fact]
    public void AnEventHandedToAnotherSessionIsNotToldToTheOldOne() => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("Re-review", linked: true)]);
        var store = disk.Start();
        var agent = world.Open(connected: false);
        await world.Check(store, world.Event("rr1"));
        await Looks(world, store, 8);
        Assert.Single(world.Inbox());
        var told = "";
        disk.Terminals.During = () => told = LiveCLI.Hook("stop", System.Text.Encoding.UTF8.GetBytes($$"""{"session_id":"{{RunWorld.Thread1}}"}"""), store.LiveEnvironment, new LiveProcess(agent.Pid, agent.Started), null, world.Clock.Now, world.Processes);
        world.Notifications.Notes[^1].Actions[^1].Run.Run();
        await Until(() => disk.Terminals.Opened.Count == 1);
        await Calm(store);
        Assert.Equal("", told);
    });

    /// 3b: told, not read, handed to another session: the old one reads it late.
    [Fact]
    public void AnEventHandedToAnotherSessionIsNotReadByTheOldOne() => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("Re-review", linked: true)]);
        var store = disk.Start();
        var agent = world.Open(connected: true);
        await world.Check(store, world.Event("rr1"));
        await Looks(world, store, 1);
        var e = Assert.Single(world.Inbox());
        Assert.NotNull(world.LiveOf().Take(e, "listener", agent, world.Clock.Now));
        var i = 0;
        for (; i < 100 && world.Notifications.Notes.All(x => x.Actions.Count == 0); i++)
        {
            if (world.Inbox() is [var again]) world.LiveOf().Take(again, "listener", agent, world.Clock.Now);
            await Looks(world, store, 1);
        }
        world.Notifications.Notes[^1].Actions[^1].Run.Run();
        await Until(() => disk.Terminals.Opened.Count == 1);
        await Calm(store);
        var late = LiveCLI.Run(["show", e.Id], store.AutomationStore, store.LiveEnvironment, world.Clock.Now, world.Processes, [new LiveProcess(agent.Pid, agent.Started)]);
        Assert.Contains("another session handles this event now", late.Output);
    });

    /// 4: a start that failed at first and then worked is not started again by the catch-up.
    [Fact]
    public void ARetriedDeliveryIsNotCaughtUpAgain() => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("Re-review", linked: true)]);
        var store = disk.Start();
        await world.Check(store, world.Event("rr1"));
        disk.Terminals.Error = "no such app";
        await Looks(world, store, 3);
        disk.Terminals.Error = null;
        world.Notifications.Notes.Last(x => x.Actions.Count > 0).Actions[0].Run.Run();
        await Until(() => !store.Following);
        await Looks(world, store, 3);
        Assert.Single(disk.Terminals.Opened);
        world.Open(connected: true);
        await Looks(world, store, 1);
        Assert.Empty(disk.Rules.Load().Deliveries);  // resumed
        for (var i = 0; i < 8; i++) { world.Pass(300); await world.Check(store); await Calm(store); }
        Assert.True(world.Inbox().Count == 0, string.Join(" | ", disk.Log()) + " || " + string.Join(" | ", disk.Rules.Load().Runs.Select(x => $"{x.EventID} {x.Ok} {x.Detail}")));
    });

    /// 5: the PC goes down between the start and the save of the state, and comes back after the cooldown.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void AStampedEventThatComesBackHoursLaterStartsNoSecondRun(bool assigned) => On(async world =>
    {
        var kind = assigned ? EventKind.Assigned : EventKind.ReviewRequested;
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review") with { Kinds = [kind] }]; });
        var old = TestSupport.Snap(PrID, head: "a1", updatedAt: world.Clock.Now) with { Repo = "octo-org/widgets", Number = 123 };
        var next = kind == EventKind.Assigned ? old with { Assignees = ["dana"] } : old with { Reviewers = [new("dana", "", null, true)] };
        async Task Once()
        {
            var store = disk.Start();
            var before = disk.State.Prs[PrID] with { Reviewers = [], Assignees = [], Roles = [] };
            var (pr, events) = EventEngine.Diff(before, next, "dana", before.AccountID, false, false, now: world.Clock.Now);
            store.Edit(_ => pr);
            await world.Check(store, [.. events]);
            await Calm(store);
        }
        await Once();
        Assert.Single(disk.Terminals.Opened);
        world.Pass(3600);
        await Once();
        Assert.True(disk.Terminals.Opened.Count == 1, string.Join(" | ", disk.Rules.Load().Runs.Select(x => x.EventID)));
    });

    /// 6: live.lock is held; how long is the rule file's lock?
    [Fact]
    public void ABusyLiveFolderDoesNotHoldTheRuleFile() => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("Re-review", linked: true)]);
        var store = disk.Start();
        await world.Check(store, world.Event("rr1"));
        await Calm(store);
        world.Open(connected: true);
        var desk = new DeliveryDesk(store.AutomationStore, store.LiveEnvironment, world.LiveOf());
        using var held = Files.Lock(world.LiveOf().LockFile, TimeSpan.FromSeconds(1));
        var look = Task.Run(() => desk.Look(disk.Rules.Load().Deliveries[0]));
        await Task.Delay(300);
        var time = System.Diagnostics.Stopwatch.StartNew();
        store.SetFindSessions(false);  // any click in Settings, on the app's thread
        var took = time.Elapsed;
        await look;
        Assert.True(took.TotalSeconds < 1, $"the app's thread waited {took.TotalSeconds:0.0} s");
    });

    /// 7: Retry of "not confirmed" while the user has the session open by hand.
    [Fact]
    public void RetryOfANotConfirmedResumeLooksWhetherTheSessionIsOpen() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = []; x.Handler = x.Handler with { Enabled = true, Agent = AgentKind.Codex, WorkingDirectory = world.Work }; });
        var store = disk.Start();
        store.RunHandler(PrID, Store.HandlerMode.Resume, null, prompt: false);
        await Calm(store);
        Assert.Single(disk.Terminals.Opened);  // Windows asks whether to run it, and the user closes that
        world.Processes.Add(700, "codex", arguments: ["codex", "resume", RunWorld.Thread1]);  // he opens the session in his own terminal
        world.Pass(120);
        store.Tick();
        await Calm(store);
        world.Notifications.Notes.Single(x => x.Title.Contains("not confirmed")).Actions[0].Run.Run();
        for (var i = 0; i < 50; i++) await Task.Delay(2);
        Assert.Single(disk.Terminals.Opened);
    });

    /// 8: agent-run could not write `.started`: the agent runs, and Retry starts another.
    [Fact]
    public void RetryStartsNoSecondAgentBesideAWindowThatIsAlive() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review")]; });
        var store = disk.Start();
        await world.Check(store, world.Event("rr1"));
        await Calm(store);
        Files.Claim(AgentRun.ClaimedPath(disk.Runs, Assert.Single(disk.Terminals.Opened).RunID));
        world.Pass(120);
        store.Tick();
        await Calm(store);
        world.Notifications.Notes.Single(x => x.Title.Contains("not confirmed")).Actions[0].Run.Run();
        for (var i = 0; i < 50; i++) await Task.Delay(2);
        Assert.Single(disk.Terminals.Opened);
    });

    /// 9: the clock was three hours ahead when the run began.
    [Fact]
    public void ARunFromTheFutureIsNotStartingForHours() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review")]; });
        disk.Terminals.Hang = true;
        var store = disk.Start();
        world.Pass(3 * 3600);
        await world.Check(store, world.Event("rr1"));
        world.Pass(-3 * 3600 + 600);
        Assert.Single(disk.Rules.Unconfirmed(world.Clock.Now));
    });

    /// 10: PullPing ends between the save of a resume and its window.
    [Fact]
    public void AResumeWhoseWindowNeverOpenedIsNotCalledStarted() => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("Re-review", linked: true)]);
        var first = disk.Start();
        await world.Check(first, world.Event("rr1"));
        await Calm(first);
        disk.Terminals.Hang = true;
        world.Pass(11);
        first.FollowDeliveries();
        for (var i = 0; i < 100; i++) await Task.Delay(1);
        first.DeliveryClock = () => throw new InvalidOperationException("ended");
        disk.Terminals.Hang = false;
        var next = disk.Start();
        world.Notifications.Notes.Clear();
        await Looks(world, next, 10);
        Assert.Empty(disk.Terminals.Opened);
        Assert.True(disk.Rules.Load().Deliveries.Count == 1 && world.Notifications.Notes.Count > 0, string.Join(" | ", disk.Log()));
    });

    /// 11
    [Fact]
    public void AnEventIsNotCoveredByARunThatDidNotStart() => On(async world =>
    {
        var disk = new Disk(world, x =>
        {
            x.Targets = [StoreFixture.Target("console", Launcher.Console), new("empty", "Empty", Launcher.Custom, "")];
            x.Automations = [world.Rule("Bad", "empty", linked: true), world.Rule("Good", linked: true)];
        });
        var store = disk.Start();
        await world.Check(store, world.Event("rr1"));
        await Looks(world, store, 3);
        Assert.True(disk.Terminals.Opened.Count == 1, string.Join(" | ", disk.Log()));
    });

    /// 12: a receipt that cannot be read for a moment.
    [Fact]
    public void ADropBelievesAReceiptItCannotRead() => On(async world =>
    {
        if (OperatingSystem.IsWindows()) return;
        var disk = new Disk(world, x => x.Automations = [world.Rule("Re-review", linked: true)]);
        var store = disk.Start();
        var agent = world.Open(connected: true);
        await world.Check(store, world.Event("rr1"));
        await Looks(world, store, 1);
        var e = Assert.Single(world.Inbox());
        world.LiveOf().Take(e, "listener", agent, world.Clock.Now);
        var receipt = world.LiveOf().TakenFile(e.Id);
        File.SetUnixFileMode(receipt, UnixFileMode.None);
        var desk = new DeliveryDesk(store.AutomationStore, store.LiveEnvironment, world.LiveOf());
        var dropped = desk.Drop(disk.Rules.Load().Deliveries[0]);
        File.SetUnixFileMode(receipt, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.False(dropped, "the session was told, and the caller hears that it was not");
    });

    private static RunCLI.Setup Setup(StoreFixture world, Disk disk, double wait) => new()
    {
        Env = world.Folder.Env(("PULLPING_LIVE_DIR", world.Folder["live"]), ("PULLPING_ACTIVITY", disk.Files.Activity)), Store = new(disk.Files.Automations, repair: false) { LockWait = TimeSpan.FromSeconds(wait) },
        Prefs = Prefs.File(disk.Files.Settings), Launcher = disk.Terminals, Now = world.Clock.Now, Processes = world.Processes,
    };
    private static string LockOf(Disk disk) => Path.Combine(Path.GetDirectoryName(disk.Files.Automations)!, "automations.lock");

    /// 13: the command line started the agent; only the note about it could not be saved.
    [Fact]
    public void ACommandThatStartedAnAgentDoesNotAnswerThatItFailed() => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("Review")]);
        var rule = disk.Rules.Load().Automations[0];
        IDisposable? held = null;
        disk.Terminals.During = () => held = Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1));
        var answer = await RunCLI.Start(new(rule, rule, disk.Start().Pr(), "manual:x", false, false) { Target = StoreFixture.Target("console", Launcher.Console) }, Setup(world, disk, 0.3));
        held!.Dispose();
        Assert.Single(disk.Terminals.Opened);
        Assert.True(answer!.Status == 0, answer.Error);
    });

    /// 14: a hand-off whose look finds the rule file busy: the caller hears "failed" and does the work; the event stays in the list and is delivered.
    [Fact]
    public void AHandOffThatFailedIsNotDeliveredLater() => On(async world =>
    {
        var disk = new Disk(world, x => x.Handler = x.Handler with { Enabled = true, Agent = AgentKind.Codex, WorkingDirectory = world.Work });
        var h = disk.Rules.Load().Handler;
        var setup = Setup(world, disk, 0.3);
        var request = new RunRequest(h with { SessionID = RunWorld.Thread1 }, h, disk.Start().Pr(), "manual:x", false, false) { Target = StoreFixture.Target("console", Launcher.Console), Prompt = true, Handoff = true };
        var started = Task.Run(async () => { try { return (await RunCLI.Start(request, setup))!.Status; } catch (TimeoutException) { return 1; } });
        await Until(() => disk.Rules.Load().Deliveries.Count == 1);
        using (Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1))) await Task.Delay(1500);
        Assert.True(await started == 0 || disk.Rules.Load().Deliveries.Count == 0, "the caller hears that it failed, and the event is delivered later");
    });

    /// 15: another program holds the rule file's lock; how long does one tick of the clock stop the app's thread?
    /// <summary>A rule file that a scanner holds still costs 4 seconds: known.</summary>
    [Fact]
    public void ATickDoesNotStopTheAppForLong() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review")]; });
        var store = disk.Start();
        TimeSpan took;
        using (Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1))) { var t = System.Diagnostics.Stopwatch.StartNew(); store.Tick(); took = t.Elapsed; }
        await Task.CompletedTask;
        Assert.True(took.TotalSeconds < 3, $"{took.TotalSeconds:0.0} s");
    });

    [Fact]
    public void ACheckWithAHeldRuleFile() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review")]; });
        var store = disk.Start();
        TimeSpan took;
        using (Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1))) { var t = System.Diagnostics.Stopwatch.StartNew(); await world.Check(store, world.Event("rr1")); took = t.Elapsed; }
        await Calm(store);
        Assert.True(took.TotalSeconds < 3, $"{took.TotalSeconds:0.0} s; " + string.Join(" | ", disk.Log()));
    });

    /// 4b: no click at all: the PC slept while the window opened, and the session came up after the 90 seconds.
    [Fact]
    public void AResumeThatCameUpLateIsNotCaughtUpAgain() => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("Re-review", linked: true) with { Agent = AgentKind.Claude }]);
        disk.Rules.Mutate(x => { x.Sessions = [x.Sessions[0] with { Agent = AgentKind.Claude }]; });
        world.Open(connected: false, conversation: "22222222-2222-4222-8222-222222222222", pid: 800);  // the plugin is in use here
        var store = disk.Start();
        await world.Check(store, world.Event("rr1"));
        await Looks(world, store, 2);
        Assert.Single(disk.Terminals.Opened);
        world.Pass(3 * 3600);  // asleep
        await Looks(world, store, 1);
        world.Open(connected: true);
        await Looks(world, store, 1);
        Assert.Empty(disk.Rules.Load().Deliveries);
        for (var i = 0; i < 8; i++) { world.Pass(300); await world.Check(store); await Calm(store); }
        Assert.True(world.Inbox().Count == 0, string.Join(" | ", disk.Log()));
    });
}
