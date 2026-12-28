using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>
/// New, the Mac has no such tests: one start per event, and no start lost. Two stores and the command line on one rule file; and a crash after each step of a start:
/// the objects are dropped and new ones are made from the files, as after the end of the program. Never two agents, never a silent restart, nothing lost without a
/// line in the activity log.
/// </summary>
public sealed class StartOnceTests
{
    private const string PrID = RunWorld.PrID;

    /// <summary>Where the program ends.</summary>
    public enum Ends { WhilePlanning, BeforeTheWindow, AfterTheWindow, AfterTheEnd }

    private sealed class Crash : Exception;

    /// <summary>Terminals that all stores of a test share: `Opened` is every window that really opened. The next start ends the program where `End` says.</summary>
    private sealed class Terminals(string runsDir) : ILauncher
    {
        internal List<LaunchPlan> Opened { get; } = [];
        internal Ends? End { get; set; }
        /// <summary>The program got to where it ends.</summary>
        internal bool Ended { get; private set; }
        private bool Ending(Ends at) => End == at && (Ended = true);
        /// <summary>The run's files are written, as `TerminalLauncher` does before it opens a window.</summary>
        internal bool WritesFiles { get; set; } = true;
        internal string? Error { get; set; }

        /// <summary>Asked while the run is planned: after the queue was saved, before `Admit`.</summary>
        public bool IsInstalled(Launcher launcher) => Ending(Ends.WhilePlanning) ? throw new Crash() : true;

        public async Task<(string? Error, string Note)> Launch(LaunchPlan plan)
        {
            if (Ending(Ends.BeforeTheWindow)) await new TaskCompletionSource().Task;
            if (Error is not null) return (Error, "");
            if (WritesFiles)
            {
                if (plan.PromptPath.Length > 0) Assert.True(Files.Claim(plan.PromptPath, System.Text.Encoding.UTF8.GetBytes(plan.PromptText)));
                Assert.True(Files.Claim(AgentRun.RecordPath(runsDir, plan.RunID), Json.Bytes(plan.ToJson(), JsonStyle.Pretties)));
            }
            Opened.Add(plan);
            if (Ending(Ends.AfterTheWindow)) await new TaskCompletionSource().Task;
            return (null, "");
        }

        /// <summary>What `agent-run` writes when the agent is up.</summary>
        internal void Seen(LaunchPlan plan)
        {
            Files.Claim(AgentRun.ClaimedPath(runsDir, plan.RunID));
            Files.Write(AgentRun.StartedPath(runsDir, plan.RunID), Json.Bytes(new LiveProcess(900, TestSupport.T0.Unix()).ToJson(), JsonStyle.Live));
        }
    }

    /// <summary>One installation: its files, and stores made from them.</summary>
    private sealed class Disk
    {
        internal StoreFixture World { get; }
        internal StoreFiles Files { get; }
        internal Terminals Terminals { get; }
        private readonly TrackedState state;
        internal AutomationStore Rules => new(Files.Automations, repair: false);

        internal Disk(StoreFixture world, Action<AutomationFile> configure)
        {
            World = world;
            Files = StoreFiles.In(world.Folder.Folder("data"));
            Terminals = new(Rules.RunsDirectory!);
            var sample = world.MakeStore();
            sample.Edit(x => x with { HeadOID = "a1", MyReview = null, Roles = [Role.ReviewRequested], IsDraft = false, State = PRState.Open });
            sample.Mutate(x => x.Prs = ValueMap.Of<string, TrackedPR>((PrID, x.Prs[PrID])));
            state = sample.Tracked;
            Rules.Mutate(x =>
            {
                x.RepoFolders = x.RepoFolders with { Roots = [] };
                x.Targets = [StoreFixture.Target("console", Launcher.Console)];
                x.Heads = ValueMap.Of<string, SeenHead>((PrID, new("a1", world.Clock.Now, true)));
                configure(x);
            });
        }

        /// <summary>The program starts. The state is what it was: it is saved only after the runs of a check are (`StateStore.Hold`), so a crash brings the same events again.</summary>
        internal Store Start()
        {
            var store = new Store(new StateStore(null), [Fixtures.Personal, Fixtures.Work], new AppSettings(), Files, World.Seams with { Launcher = Terminals });
            store.SetTracked(x => (x.Prs, x.LastPollAt, x.BaselinedAccounts) = (state.Prs, state.Prs.Values.ToValueMap(y => y.AccountID, _ => World.Clock.Now), state.BaselinedAccounts));
            store.NoPopups();
            store.DeliveryClock = () => World.Clock.Now;
            return store;
        }

        internal ValueList<string> Log() => ActivityLog.Read(Files.Activity).Select(x => x.Error).OfType<string>().ToValueList();
    }

    private static PREvent Event(StoreFixture world, string id = "rr1") => new(id, PrID, EventKind.ReviewRequested, "alice", world.Clock.Now, "", null, false);

    private static async Task Calm(params Store[] stores)
    {
        for (var i = 0; i < 20; i++) await Task.Delay(1);
        await Until(() => stores.All(x => x.Launching.Count == 0 && !x.Following));
        foreach (var store in stores) store.ActivityLog.Flush();
    }

    /// <summary>What a due run waited as.</summary>
    public enum Waits { Not, Queued, Delayed, ForItsSession, ForItsStack, Missed }

    /// <summary>One automatic run that starts at the next check, however it waited until then. Returns that check's events.</summary>
    private static (Disk Disk, PREvent[] Events, Automation Rule) Due(StoreFixture world, Waits waits)
    {
        var rule = world.Rule("Review") with { DelayMinutes = waits == Waits.Delayed ? 120 : 0 };
        var e = Event(world);
        var old = world.Clock.Now.Plus(-86_400);
        var disk = new Disk(world, x =>
        {
            x.Automations = [rule];
            switch (waits)
            {
                case Waits.Queued: x.QueuedRuns = [new(rule.Id, e)]; break;
                case Waits.Delayed: x.QueuedRuns = [new(rule.Id, e, Delay: new(old, rule.Name, new("octo-org/widgets", 123)))]; break;
                case Waits.ForItsSession: x.WaitingRuns = [new(rule.Id, e, "", world.Clock.Now, WaitReason.Cooldown.Raw())]; break;
                case Waits.ForItsStack: x.StackRuns = [new(rule.Id, e with { At = world.Clock.Now.Plus(-3000) }, "", world.Clock.Now.Plus(-3000), WaitReason.Stack.Raw())]; break;
                case Waits.Missed: x.Heads = ValueMap.Of<string, SeenHead>((PrID, new("a1", world.Clock.Now.Plus(-1860), false))); break;
            }
        });
        return (disk, waits == Waits.Not ? [e] : [], rule);
    }

    private static Task Check(StoreFixture world, Store store, params PREvent[] events) => store.Handle(new([], events.ToValueList(), world.Clock.Now, world.Clock.Now, false));

    /// <summary>
    /// The heart of it: however a run waited and wherever the program ends, one window at most opens by itself; a start that is not known is said, once, with
    /// Retry; and nothing stays in a queue.
    /// </summary>
    [Theory]
    [CombinatorialEnds]
    public void ACrashStartsNothingTwiceAndLosesNothing(Waits waits, Ends ends) => On(async world =>
    {
        var (disk, events, _) = Due(world, waits);
        disk.Terminals.End = ends;
        var first = disk.Start();
        try { await Check(world, first, events); }
        catch (Crash) { Assert.Equal(Ends.WhilePlanning, ends); }
        for (var i = 0; i < 20; i++) await Task.Delay(1);
        var before = disk.Terminals.Opened.Count;
        Assert.Equal(ends is Ends.AfterTheWindow or Ends.AfterTheEnd ? 1 : 0, before);

        // The program is gone. A new one, twice, on what is on the disk; the same events come again.
        disk.Terminals.End = null;
        world.Notifications.Notes.Clear();
        for (var again = 0; again < 2; again++)
        {
            world.Pass(1);
            var next = disk.Start();
            await Check(world, next, events);
            await Calm(next);
        }
        Assert.Equal(ends == Ends.BeforeTheWindow ? 0 : 1, disk.Terminals.Opened.Count);
        var file = disk.Rules.Load();
        Assert.Empty(file.QueuedRuns);
        Assert.Empty(file.WaitingRuns);
        Assert.Empty(file.StackRuns);
        Assert.Single(file.Runs);

        // 90 seconds later: what nobody saw succeed is said, and nothing starts by itself.
        if (ends is Ends.WhilePlanning or Ends.AfterTheEnd) disk.Terminals.Seen(disk.Terminals.Opened[0]);
        world.Pass(120);
        var last = disk.Start();
        for (var i = 0; i < 2; i++) { last.Tick(); await Calm(last); }
        var known = ends is Ends.WhilePlanning or Ends.AfterTheEnd;
        var asked = world.Notifications.Notes.Where(x => x.Title == "Review: not confirmed").ToList();
        Assert.Equal(known ? 0 : 1, asked.Count);
        Assert.Equal(known ? 0 : 1, disk.Log().Count(x => x.StartsWith("not confirmed: ", StringComparison.Ordinal)));
        Assert.Equal(ends == Ends.BeforeTheWindow ? 0 : 1, disk.Terminals.Opened.Count);
        if (known) return;

        // Retry starts exactly one more.
        var opened = disk.Terminals.Opened.Count;
        asked[0].Actions[0].Run.Run();
        await Until(() => disk.Terminals.Opened.Count > opened);
        await Calm(last);
        Assert.Equal(opened + 1, disk.Terminals.Opened.Count);
        Assert.Equal(2, disk.Rules.Load().Runs.Count);
        if (ends == Ends.AfterTheWindow)
        {
            // The very same run under another id; a window of the first one that comes late finds it taken.
            var (one, two) = (disk.Terminals.Opened[0], disk.Terminals.Opened[1]);
            Assert.Equal((one.PromptText, one.LaunchLine, one.Cwd), (two.PromptText, two.LaunchLine, two.Cwd));
            Assert.NotEqual(one.RunID, two.RunID);
            Assert.False(Files.Claim(AgentRun.ClaimedPath(disk.Rules.RunsDirectory!, one.RunID)));
        }
    });

    private sealed class CombinatorialEndsAttribute : Xunit.v3.DataAttribute
    {
        public override ValueTask<IReadOnlyCollection<ITheoryDataRow>> GetData(System.Reflection.MethodInfo testMethod, Xunit.Sdk.DisposalTracker disposalTracker) =>
            new(Enum.GetValues<Waits>().SelectMany(x => Enum.GetValues<Ends>().Select(y => (ITheoryDataRow)new TheoryDataRow<Waits, Ends>(x, y))).ToList());
        public override bool SupportsDiscoveryEnumeration() => true;
    }

    /// <summary>An event for an open or closed conversation is saved with its run: after a crash the new program goes on with it, once.</summary>
    [Fact]
    public void ACrashDuringAResumeResumesOnce() => On(async world =>
    {
        foreach (var ends in new[] { Ends.WhilePlanning, Ends.BeforeTheWindow, Ends.AfterTheWindow, Ends.AfterTheEnd })
        {
            using var own = new StoreFixture();
            own.Clock.Now = world.Clock.Now;
            var disk = new Disk(own, x => x.Automations = [own.Rule("Re-review", linked: true)]);
            var first = disk.Start();
            first.MutateAutomationFile(x => x.SetLink(own.Link(own.MakeStore())));
            disk.Terminals.End = ends;
            async Task Look(Store store)
            {
                for (var i = 0; i < 4; i++)
                {
                    own.Pass(11);
                    store.FollowDeliveries();
                    for (var j = 0; j < 40 || j < 2000 && store.Following && !disk.Terminals.Ended; j++) await Task.Delay(1);  // one that ended in the middle never comes back
                }
            }
            try { await Check(own, first, Event(own)); } catch (Crash) { }
            await Look(first);
            first.DeliveryClock = () => throw new Crash();  // it looks no more
            disk.Terminals.End = null;
            var second = disk.Start();
            await Check(own, second, Event(own));
            await Look(second);
            // Not opened again by itself. After 90 seconds: gone with its line, or, when no window ever opened, kept with a notice that offers Retry.
            Assert.Equal(ends == Ends.BeforeTheWindow ? 0 : 1, disk.Terminals.Opened.Count);
            own.Pass(100);
            await Look(second);
            await Calm(second);
            Assert.Equal(ends == Ends.BeforeTheWindow ? 0 : 1, disk.Terminals.Opened.Count);
            Assert.Equal(ends == Ends.BeforeTheWindow ? 1 : 0, disk.Rules.Load().Deliveries.Count);
            Assert.Equal(ends != Ends.BeforeTheWindow, disk.Log().Contains("started, not confirmed"));
            Assert.Single(disk.Rules.Load().Runs);
        }
    });

    [Fact]
    public void TwoStoresAndOneEventStartOneRun() => On(async world =>
    {
        foreach (var waits in Enum.GetValues<Waits>())
        {
            using var own = new StoreFixture();
            own.Clock.Now = world.Clock.Now;
            var (disk, events, _) = Due(own, waits);
            var (one, two) = (disk.Start(), disk.Start());
            await Task.WhenAll(Check(own, one, events), Check(own, two, events));  // both read the file before either starts
            await Calm(one, two);
            Assert.True(disk.Terminals.Opened.Count == 1, $"{waits}: {disk.Terminals.Opened.Count}");
            Assert.Single(disk.Rules.Load().Runs);
            Assert.Empty(disk.Rules.Load().QueuedRuns);
        }
    });

    /// <summary>`pullping run now` as `PrepareRun` hands it over.</summary>
    private static RunRequest Request(StoreFixture world, Disk disk, Automation rule, QueuedRun? waited, string eventID, string? conversation = null) =>
        new(rule with { SessionID = conversation }, rule, disk.Start().Pr(), eventID, false, false)
        {
            Target = StoreFixture.Target("console", Launcher.Console), Event = waited?.Event, From = waited is null ? null : QueueEntry.Of(waited), Prompt = conversation is null, Handoff = conversation is not null,
        };
    private static RunCLI.Setup Setup(StoreFixture world, Disk disk) => new()
    {
        Env = world.Folder.Env(("PULLPING_LIVE_DIR", world.Folder["live"]), ("PULLPING_ACTIVITY", disk.Files.Activity)), Store = disk.Rules, Prefs = Prefs.File(disk.Files.Settings), Launcher = disk.Terminals,
        Now = world.Clock.Now, Processes = world.Processes,
    };

    /// <summary>Run Now in two copies, on the command line, and the check that finds it due, all at once: whoever takes it from the queue starts it.</summary>
    [Fact]
    public void RunNowFromEverywhereStartsOneRun() => On(async world =>
    {
        for (var first = 0; first < 4; first++)
        {
            using var own = new StoreFixture();
            own.Clock.Now = world.Clock.Now;
            var (disk, _, _) = Due(own, Waits.Delayed);
            var (one, two) = (disk.Start(), disk.Start());
            var waited = disk.Rules.Load().QueuedRuns[0];
            var request = Request(own, disk, disk.Rules.Load().Automations[0], waited, waited.Event.Id);
            var setup = Setup(own, disk);
            List<Func<Task>> ways =
            [
                () => { one.RunDelayed(waited.Delay!.Id); return Task.CompletedTask; },
                () => { two.RunDelayed(waited.Delay!.Id); return Task.CompletedTask; },
                () => Check(own, one),
                () => Task.Run(() => RunCLI.Start(request, setup)),
            ];
            await Task.WhenAll([.. ways.Skip(first).Concat(ways.Take(first)).Select(x => x())]);
            await Calm(one, two);
            Assert.True(disk.Terminals.Opened.Count == 1, $"{first}: {disk.Terminals.Opened.Count}");
            Assert.Single(disk.Rules.Load().Runs);
            Assert.Empty(disk.Rules.Load().QueuedRuns);
        }
    });

    /// <summary>A resume without a prompt: the command line and the app at once open one window on the conversation.</summary>
    [Fact]
    public void AResumeWithoutPromptOpensOneWindow() => On(async world =>
    {
        var disk = new Disk(world, x => x.Handler = x.Handler with { Enabled = true, Agent = AgentKind.Codex, WorkingDirectory = world.Work });
        var store = disk.Start();
        store.MutateAutomationFile(x => x.SetLink(world.Link(store)));
        store.RunHandler(PrID, Store.HandlerMode.Resume, null, prompt: false);
        var answer = await RunCLI.Start(Request(world, disk, disk.Rules.Load().Handler, null, "manual:another", RunWorld.Thread1), Setup(world, disk));
        Assert.Equal(1, answer!.Status);
        Assert.Contains("This session is being resumed already", answer.Error);
        await Calm(store);
        // Its window is open, its agent is up, and it is over: only then can it be resumed again.
        var plan = Assert.Single(disk.Terminals.Opened);
        disk.Terminals.Seen(plan);
        world.Processes.Add(900, "codex");
        world.Pass(5);
        Task<CliResult?> Again() => RunCLI.Start(Request(world, disk, disk.Rules.Load().Handler, null, "manual:once more", RunWorld.Thread1), Setup(world, disk));
        Assert.Contains("This session is being resumed already", (await Again())!.Error);
        var restarted = disk.Start();  // and so for the app, that knows of no click of its own
        restarted.RunHandler(PrID, Store.HandlerMode.Resume, null, prompt: false);
        await Calm(restarted);
        Assert.Contains("This session is being resumed already", Assert.Single(world.Failures));
        Assert.Single(disk.Terminals.Opened);
        world.Processes.End(900);
        world.Pass(60);  // the command's own brake, a minute
        await Again();
        Assert.Equal(2, disk.Terminals.Opened.Count);
    });

    /// <summary>The verbs themselves, from the arguments to the window: two at once start one, and `live retry` finds what waits.</summary>
    [Fact]
    public void TheCommandLineStartsOnce() => On(async world =>
    {
        var disk = new Disk(world, x =>
        {
            x.Automations = [world.Rule("Review")];
            x.Handler = x.Handler with { Enabled = true, Agent = AgentKind.Codex, WorkingDirectory = world.Work };
        });
        disk.Start().MutateAutomationFile(x => x.SetLink(world.Link(world.MakeStore())));
        var pr = disk.Start().Pr();
        var state = world.Folder.Write(System.Text.Encoding.UTF8.GetString(StateStore.Encode(disk.Start().Tracked)), "tracked.json");
        RunCLI.Setup Now()
        {
            var setup = Setup(world, disk);
            return setup with { Env = setup.Env.Append(new("PULLPING_STATE", state)).ToDictionary(x => x.Key, x => x.Value) };
        }
        Task<CliResult> Verb(params string[] args) => Task.Run(() => RunCLI.Run([.. args, "--pr", pr.Url.Text], Now()));
        var id = disk.Rules.Load().Automations[0].Id.Lower()[..8];

        var runs = await Task.WhenAll(Verb("run", id), Verb("run", id));
        Assert.True(runs.Count(x => x.Status == 0) == 1, string.Join(" / ", runs.Select(x => x.Error)));
        Assert.Single(disk.Terminals.Opened);

        var resumes = await Task.WhenAll(Verb("session", "resume"), Verb("session", "resume"));
        Assert.True(resumes.Count(x => x.Status == 0) == 1, string.Join(" / ", resumes.Select(x => x.Error)));
        Assert.Contains($"resume {RunWorld.Thread1}", disk.Terminals.Opened[^1].LaunchLine);
        Assert.Equal(2, disk.Terminals.Opened.Count);

        disk.Rules.Mutate(x => { x.Deliveries = []; });
        Assert.Equal(1, (await RunCLI.Retry(["live", "retry", "--pr", pr.Url.Text], Now())).Status);  // nothing waits
        var dry = await Verb("handler", "run", "--dry-run");
        Assert.True(dry.Status == 0, dry.Error);
        Assert.Equal(2, disk.Terminals.Opened.Count);
        Assert.Equal(2, disk.Rules.Load().Runs.Count);
    });

    /// <summary>The rule changed between the plan and the start: it is read and planned again, and the new one runs.</summary>
    [Fact]
    public void ARuleChangedMeanwhileRunsAsItIsNow() => On(async world =>
    {
        var (disk, events, rule) = Due(world, Waits.Not);
        var store = disk.Start();
        store.Run(rule, PrID, events[0]);  // the copy a pop-up holds
        await Calm(store);
        disk.Rules.Mutate(x => { x.Automations = [x.Automations[0] with { Prompt = "the new words" }]; });
        world.Pass(3600);
        store.Run(rule, PrID, Event(world, "rr2"));
        await Calm(store);
        Assert.Equal("the new words", disk.Terminals.Opened[^1].PromptText);
        var answer = await RunCLI.Start(Request(world, disk, rule, null, "manual:x"), Setup(world, disk));
        Assert.Null(answer);  // prepared from the old one: the caller prepares it again
        Assert.Equal(2, disk.Terminals.Opened.Count);
    });

    /// <summary>The lock can't be taken: nothing starts, the activity log says so, and what waited goes on waiting.</summary>
    [Fact]
    public void NothingStartsWithoutTheLock() => On(async world =>
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a folder in place of the lock file counts as busy there, and every try would wait 10 seconds");
        var (disk, _, _) = Due(world, Waits.Queued);
        var store = disk.Start();
        var held = Path.Combine(Path.GetDirectoryName(disk.Files.Automations)!, "automations.lock");
        File.Delete(held);
        Directory.CreateDirectory(held);
        await Check(world, store, Event(world, "rr2") with { Kind = EventKind.ReviewRequested });
        await Calm(store);
        Assert.Empty(disk.Terminals.Opened);
        Assert.Contains(disk.Log(), x => x.Contains("could not save"));
        Assert.Single(disk.Rules.Load().QueuedRuns);
        Directory.Delete(held);
        await Check(world, store);
        await Calm(store);
        Assert.Single(disk.Terminals.Opened);
    });

    /// <summary>A start that failed does not use up its event, but nothing starts it again by itself.</summary>
    [Fact]
    public void AFailedStartIsRecordedAndSaid() => On(async world =>
    {
        var (disk, events, _) = Due(world, Waits.Not);
        disk.Terminals.Error = "no such app";
        var store = disk.Start();
        await Check(world, store, events);
        await Calm(store);
        var run = Assert.Single(disk.Rules.Load().Runs);
        Assert.Equal((false, "no such app"), (run.Ok, run.Detail));
        Assert.Contains("no such app", disk.Log());
        Assert.Equal(["Couldn't start Review: octo-org/widgets #123: no such app"], world.Failures);
        // A folder that is not there: known before any window, and recorded in the same way.
        disk.Rules.Mutate(x => { x.Automations = [x.Automations[0] with { WorkingDirectory = world.Folder["gone"] }]; });
        world.Pass(3600);
        await Check(world, store, Event(world, "rr2"));
        await Calm(store);
        Assert.Contains("not an existing folder", disk.Rules.Load().Runs[^1].Detail);
        Assert.False(disk.Rules.Load().Runs[^1].Ok);
        Assert.Empty(disk.Terminals.Opened);
    });

    /// <summary>A rule the command line made automatic is told once, with what several computers do.</summary>
    [Fact]
    public void ANewAutomaticRuleIsToldOnce() => On(async world =>
    {
        var (disk, _, _) = Due(world, Waits.Not);
        disk.Rules.Mutate(x => { x.Automations = [x.Automations[0] with { Source = "cli", By = "1234567890abcdef" }]; });
        for (var i = 0; i < 2; i++) disk.Start().Reload();
        var note = Assert.Single(world.Notifications.Notes);
        Assert.Equal("Review runs automatically", note.Title);
        Assert.Equal("Added from the command line (by 1234567890ab…). PullPing starts codex in Default terminal without asking when Review requested arrives on pull requests. "
            + "Every computer with this rule on automatic starts its own agent. Use it on one of them.", note.Text);
        note.Actions[0].Run.Run();
        Assert.Equal(SettingsPages.Rules, world.Windows.Settings[^1].Page);
        await Task.CompletedTask;
    });
}
