using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>An event started once must not start again after PullPing ended before its state was saved.</summary>
public sealed class CameBackTests
{
    private const string PrID = RunWorld.PrID;

    private sealed class Windows(string runsDir) : ILauncher
    {
        internal List<LaunchPlan> Opened { get; } = [];
        public bool IsInstalled(Launcher launcher) => true;
        public Task<(string? Error, string Note)> Launch(LaunchPlan plan)
        {
            if (plan.PromptPath.Length > 0) Files.Claim(plan.PromptPath, System.Text.Encoding.UTF8.GetBytes(plan.PromptText));
            Files.Claim(AgentRun.RecordPath(runsDir, plan.RunID), Json.Bytes(plan.ToJson(), JsonStyle.Pretties));
            Opened.Add(plan);
            return Task.FromResult<(string? Error, string Note)>((null, ""));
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
            State.LastPollAt = State.Prs.Values.ToValueMap(y => y.AccountID, _ => world.Clock.Now);
            State.Prs = State.Prs.SetItem(PrID, State.Prs[PrID] with { UpdatedAt = world.Clock.Now });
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
            // As after a real launch: the store finds the saved state, so `atLaunch` is that one.
            var saved = new StateStore(null);
            saved.Update(x => { (x.Prs, x.LastPollAt, x.BaselinedAccounts) = (State.Prs, State.LastPollAt, State.BaselinedAccounts); });
            var store = new Store(saved, [Fixtures.Personal, Fixtures.Work], new AppSettings(), Files, World.Seams with { Launcher = Terminals });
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
    private static PREvent Asked(StoreFixture world) => world.Event($"rr:dana:{world.Clock.Now.Iso()}");
    private static string LockOf(Disk disk) => Path.Combine(Path.GetDirectoryName(disk.Files.Automations)!, "automations.lock");
    private static string All(Disk disk) => string.Join(" | ", disk.Log()) + " || " + string.Join(" | ", disk.Rules.Load().Runs.Select(x => $"{x.EventID} {x.Ok} {x.Detail}"));

    private static void Second(Disk disk) => disk.State.Prs = disk.State.Prs.SetItem("PR_2", disk.State.Prs[PrID] with { Id = "PR_2", Number = 9912, HeadRef = "other-branch", Url = new Url("https://github.com/octo-org/widgets/pull/9912"), HeadOID = "z9" });
    private static TrackedPR Req(TrackedPR x, bool on, double at, StoreFixture w) => x with { Reviewers = on ? [new ReviewSummary("dana", "", null, true)] : [], UpdatedAt = w.Clock.Now.Plus(at) };

    /// <summary>Two pull requests asked for in one check share the id rr:dana:TIME.</summary>
    [Fact]
    public void TwoAskedInOneCheckCrash() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review")]; });
        Second(disk);
        var store = disk.Start();
        world.Pass(60);
        var a = Asked(world);
        await world.Check(store, a, a with { PrID = "PR_2" });
        await Calm(store);
        Assert.True(disk.Terminals.Opened.Count == 2, "first: " + All(disk));
        world.Pass(3600);
        store = disk.Start();
        var b = Asked(world);
        await world.Check(store, b, b with { PrID = "PR_2" });
        await Calm(store);
        Assert.True(disk.Terminals.Opened.Count == 2, disk.Terminals.Opened.Count + " " + All(disk));
    });

    /// <summary>The first was withdrawn. The second, with the same id, comes back in a later check: its account failed at first.</summary>
    [Fact]
    public void ForgettingOneForgetsTheOther() => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review")]; });
        Second(disk);
        var store = disk.Start();
        world.Pass(60);
        var a = Asked(world);
        await world.Check(store, a, a with { PrID = "PR_2" });
        await Calm(store);
        world.Pass(3600);
        store = disk.Start();
        store.Edit(x => Req(x, false, 0, world));
        await world.Check(store);
        await Calm(store);
        world.Pass(300);
        await world.Check(store, Asked(world) with { PrID = "PR_2" });
        await Calm(store);
        Assert.True(disk.Terminals.Opened.Count == 2, disk.Terminals.Opened.Count + " " + All(disk));
    });

    /// <summary>Quit saved the queue but not the state, because a check was under way. After the launch there is no network at first.</summary>
    [Theory] [InlineData(true)] [InlineData(false)]
    public void QuitDuringACheckThenOffline(bool offlineFirst) => On(async world =>
    {
        var disk = new Disk(world, x => { x.Automations = [world.Rule("Review")]; });
        var store = disk.Start();
        world.Pass(60);
        using (Files.Lock(LockOf(disk), TimeSpan.FromSeconds(1))) { await world.Check(store, Asked(world)); await Calm(store); }
        Assert.Empty(disk.Terminals.Opened);
        Assert.True(store.State.IsHeld);
        var check = store.State.Hold();   // as `PollNow` does
        store.Stop();
        Assert.True(store.State.IsHeld);  // the file does not know the request
        Assert.Single(disk.Rules.Load().QueuedRuns);
        world.Pass(60);
        store = disk.Start();
        if (offlineFirst) { await world.Check(store); await Calm(store); world.Pass(1800); }
        await world.Check(store, Asked(world));
        await Calm(store);
        for (var i = 0; i < 3; i++) { world.Pass(900); await world.Check(store); await Calm(store); }
        Assert.True(disk.Terminals.Opened.Count == 1, disk.Terminals.Opened.Count + " " + All(disk));
    });
}
