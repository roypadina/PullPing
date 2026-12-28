using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

public sealed class LastReadTests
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


    private static PREvent Asked(StoreFixture world) => world.Event($"rr:dana:{world.Clock.Now.Iso()}");
    private static string LockOf(Disk disk) => Path.Combine(Path.GetDirectoryName(disk.Files.Automations)!, "automations.lock");
    private static string All(Disk disk) => string.Join(" | ", disk.Log()) + " || " + string.Join(" | ", disk.Rules.Load().Runs.Select(x => $"{x.EventID} {x.Ok} {x.Detail}"));

    [Theory] [InlineData(false)] [InlineData(true)]
    public void AReviewAskedForAgainDaysLaterStarts(bool crashed) => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review")]; });
        disk.State.LastPollAt = disk.State.Prs.Values.ToValueMap(y => y.AccountID, _ => world.Clock.Now);
        var store = disk.Start();
        world.Pass(60);
        if (crashed)
        {
            var id = Asked(world);
            store.Edit(x => x with { SeenEventIDs = x.SeenEventIDs });
            await world.Check(store, id);
            await Calm(store);
            Assert.Single(disk.Terminals.Opened);
            world.Pass(60);
            store = disk.Start();            // ended before the state was saved
            await world.Check(store, Asked(world));  // the same request comes back
            await Calm(store);
            Assert.Single(disk.Terminals.Opened);
        }
        var before = disk.Terminals.Opened.Count;
        world.Pass(2 * 86_400);
        store.Edit(x => x with { HeadOID = "b2" });
        await world.Check(store, Asked(world));  // new commits, asked again
        await Calm(store);
        Assert.True(disk.Terminals.Opened.Count == before + 1, All(disk));
    });

    [Theory] [InlineData(0.5)] [InlineData(2.5)]
    public void AStartSurvivesALockHeldFor(double seconds) => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review")]; });
        var store = disk.Start();
        var held = Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1));
        using var end = new Timer(_ => held.Dispose(), null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
        await world.Check(store, world.Event("ci1") with { Kind = EventKind.ReviewRequested });
        await Calm(store);
        for (var i = 0; i < 4; i++) { world.Pass(60); store.Tick(); await world.Check(store); await Calm(store); }
        Assert.True(disk.Terminals.Opened.Count == 1, All(disk) + " notes: " + string.Join(" / ", world.Notifications.Notes.Select(x => $"{x.Title}: {x.Text} [{x.Actions.Count}]")));
    });

    [Fact]
    public void ALinkSurvivesALockHeldAfterTheWindowOpened() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review") with { Agent = AgentKind.Claude }]; });
        disk.Rules.Mutate(x => { x.Sessions = []; });
        var store = disk.Start();
        IDisposable? held = null; Timer? end = null;
        disk.Terminals.During = () => { held = Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1)); end = new Timer(_ => held.Dispose(), null, 2500, Timeout.Infinite); };
        await world.Check(store, world.Event("rr1"));
        await Calm(store);
        await Task.Delay(2600);
        world.Pass(30); store.Tick(); await Calm(store);
        Assert.Single(disk.Terminals.Opened);
        Assert.True(disk.Rules.Load().Sessions.Count == 1, All(disk));
        end!.Dispose();
    });

    [Fact]
    public void AClickInSettingsSurvives() => On(async world =>
    {
        var disk = new Disk(world, x => { });
        var store = disk.Start();
        var held = Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1));
        using var end = new Timer(_ => held.Dispose(), null, 2500, Timeout.Infinite);
        var was = disk.Rules.Load().FindSessions;
        var error = Record.Exception(() => store.SetFindSessions(!was));
        await Task.CompletedTask;
        Assert.True(error is null && disk.Rules.Load().FindSessions != was, error?.GetType().Name + " " + error?.Message);
    });

    /// A new session whose window is still coming up is linked; an event for it comes.
    [Fact]
    public void AnEventOpensNoSecondWindowBesideANewSessionThatComesUp() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Re-review", linked: true) with { Agent = AgentKind.Claude }]; x.Handler = x.Handler with { Enabled = true, Agent = AgentKind.Claude, WorkingDirectory = world.Work }; });
        var store = disk.Start();
        store.RunHandler(PrID, Store.HandlerMode.New, null);
        await Calm(store);
        var first = Assert.Single(disk.Terminals.Opened);
        await world.Check(store, world.Event("rr1"));
        await Calm(store);
        await Looks(world, store, 2);
        Assert.True(disk.Terminals.Opened.Count == 1, string.Join(" | ", disk.Terminals.Opened.Select(x => string.Join(" ", x.Command.Concat(x.Arguments)))));
    });

    /// The launch file check when the store recovers late.
    [Fact]
    public void ABackgroundRunOfTheLastTimeDoesNotBlockWhenTheLockWasBusyAtLaunch() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Runs = [new RunRecord(Automation.BackgroundID, PrID, "manual:x", world.Clock.Now, false, "Running") { RunID = Guid.NewGuid().Lower(), Background = BackgroundAction.Summarize, Status = BackgroundStatus.Running }]; });
        var store = disk.Start();
        using (Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1))) store.Start();
        for (var i = 0; i < 3; i++) { world.Pass(60); store.Tick(); await Calm(store); }
        var status = disk.Rules.Load().Runs[0].Status;
        store.Stop();
        Assert.True(status == BackgroundStatus.Interrupted, $"{status}");
    });
}
