using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

public sealed class SecondLookTests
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
    public void ANoticeThatWaitsIsShownAgainAfterAStart(bool busy) => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("Re-review", linked: true)]);
        var store = disk.Start();
        await world.Check(store, world.Event("rr1"));
        disk.Terminals.Error = "no such app";
        await Looks(world, store, 3);
        Assert.NotNull(Assert.Single(disk.Rules.Load().Deliveries).Notice);
        store = disk.Start();
        world.Notifications.Notes.Clear();
        if (busy) { using (Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1))) store.Start(); } else store.Start();
        for (var i = 0; i < 3; i++) { world.Pass(30); store.Tick(); await Calm(store); }
        store.Stop();
        Assert.True(world.Notifications.Notes.Count > 0, "no notice; " + All(disk));
    });

    [Fact]
    public void AnEventOpensNoSecondWindowBesideANewSessionOfTheCommandLine() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Re-review", linked: true) with { Agent = AgentKind.Claude }]; x.Handler = x.Handler with { Enabled = true, Agent = AgentKind.Claude, WorkingDirectory = world.Work }; });
        var store = disk.Start();
        var h = disk.Rules.Load().Handler;
        var setup = new RunCLI.Setup { Env = world.Folder.Env(("PULLPING_LIVE_DIR", world.Folder["live"]), ("PULLPING_ACTIVITY", disk.Files.Activity)), Store = new(disk.Files.Automations, repair: false), Prefs = Prefs.File(disk.Files.Settings), Launcher = disk.Terminals, Now = world.Clock.Now, Processes = world.Processes };
        var answer = await RunCLI.Start(new RunRequest(h, h, store.Pr(), "manual:x", false, false) { Target = StoreFixture.Target("console", Launcher.Console), Prompt = true, NewSessionID = Guid.NewGuid().Lower() }, setup);
        Assert.True(answer!.Status == 0, answer.Error);
        Assert.Single(disk.Terminals.Opened);
        store = disk.Start();
        await world.Check(store, world.Event("rr1"));
        await Calm(store);
        await Looks(world, store, 2);
        Assert.True(disk.Terminals.Opened.Count == 1, string.Join(" | ", disk.Terminals.Opened.Select(x => string.Join(" ", x.Command.Concat(x.Arguments)))));
    });

    [Fact]
    public void ALateSaveDoesNotReplaceANewerLink() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review") with { Agent = AgentKind.Claude }]; x.Handler = x.Handler with { Enabled = true, Agent = AgentKind.Claude, WorkingDirectory = world.Work }; });
        var store = disk.Start();
        IDisposable? held = null;
        disk.Terminals.During = () => held = Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1));
        await world.Check(store, world.Event("rr1"));
        await Calm(store);
        held!.Dispose(); disk.Terminals.During = null;
        world.Pass(10);
        store.RunHandler(PrID, Store.HandlerMode.New, null);
        await Calm(store);
        Assert.Equal(2, disk.Terminals.Opened.Count);
        var newer = disk.Rules.Load().Sessions.Single().SessionID;
        world.Pass(20); store.Tick(); await Calm(store);
        Assert.True(disk.Rules.Load().Sessions.Single().SessionID == newer, "the older session is linked again");
    });

    [Fact]
    public void TwoRulesOnOneSessionTellItOnce() => On(async world =>
    {
        var disk = new Disk(world, x => x.Automations = [world.Rule("One", linked: true), world.Rule("Two", linked: true)]);
        var store = disk.Start();
        var held = Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1));
        using var end = new Timer(_ => held.Dispose(), null, 1300, Timeout.Infinite);
        await world.Check(store, world.Event("rr1"));
        await Calm(store);
        world.Pass(5); store.Tick(); await Calm(store);
        Assert.True(disk.Rules.Load().Runs.Count == 1, All(disk) + " deliveries " + disk.Rules.Load().Deliveries.Count);
    });
}
