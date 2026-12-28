namespace PullPing.Tests;

/// <summary>What the tests about starting and following agents share, on top of `StoreFixture`. Nothing here starts a program: the agents are made-up processes.</summary>
internal static class RunWorld
{
    internal const string PrID = StoreFixture.PrID, Thread1 = StoreFixture.Thread1;
    internal const int Agent = 500, Listener = 501;

    /// <summary>One test on the app's thread. The clock starts now, because the live folder's files have real times, and stands still until the test moves it.</summary>
    internal static void On(Func<StoreFixture, Task> test) => MainThread.Run(async () =>
    {
        using var world = new StoreFixture();
        world.Clock.Now = DateTimeOffset.UtcNow.WholeSecond();
        await test(world);
    });

    internal static void Pass(this StoreFixture world, double seconds) => world.Clock.Now = world.Clock.Now.Plus(seconds);
    internal static TrackedPR Pr(this Store store) => StoreFixture.Pr(store);
    internal static void Edit(this Store store, Func<TrackedPR, TrackedPR> change, string id = PrID) => store.Mutate(x => x.Prs = x.Prs.SetItem(id, change(x.Prs[id])));
    internal static void EditRule(this Store store, Func<Automation, Automation> change, int index = 0) =>
        store.MutateAutomationFile(x => x.Automations = x.Automations.SetItem(index, change(x.Automations[index])));
    internal static AutomationFile Saved(this Store store) => store.AutomationStore.Load();
    /// <summary>No pop-up of the events themselves: they are not under test.</summary>
    internal static void NoPopups(this Store store) => store.Settings = store.Settings with { NeedStyles = store.Settings.NeedStyles.SetItem(NeedReason.ToReview, NotificationStyle.Off) };

    internal static PREvent Event(this StoreFixture world, string id, EventKind kind = EventKind.ReviewRequested, string prID = PrID) => new(id, prID, kind, "alice", world.Clock.Now, "", null, false);
    internal static AutomationMatcher.Match Match(this StoreFixture world, Store store, Automation rule, string id) => new(rule, store.Pr(), world.Event(id));

    /// <summary>One check of GitHub that brought these events.</summary>
    internal static Task Check(this StoreFixture world, Store store, params PREvent[] events) => store.Handle(new([], events.ToValueList(), world.Clock.Now, world.Clock.Now, false));

    internal static Live LiveOf(this StoreFixture world) => new(world.Folder["live"], world.Processes);
    internal static ValueList<LiveEvent> Inbox(this StoreFixture world, int pid = Agent) => world.LiveOf().Inbox(pid);

    /// <summary>A session that is open: its agent registered itself, and with `connected` its listener runs.</summary>
    internal static LiveAgent Open(this StoreFixture world, bool connected, bool asking = false, string conversation = Thread1, int pid = Agent)
    {
        var started = world.Processes.Add(pid, "codex").StartedAt;
        var agent = new LiveAgent("codex", pid, started.Unix(), conversation, world.Work, world.Clock.Now, "review of 12", Asking: asking);
        var live = world.LiveOf();
        live.Register(agent);
        if (connected) Files.Write(live.ListenerFile(pid), Live.Encode(new LiveProcess(pid + 1, world.Processes.Add(pid + 1, "pullping").StartedAt.Unix()).ToJson()));
        return agent;
    }

    /// <summary>Every open session ends.</summary>
    internal static void Close(this StoreFixture world, params int[] pids)
    {
        foreach (var pid in pids.Length == 0 ? [Agent] : pids) { world.Processes.End(pid); world.Processes.End(pid + 1); }
        Directory.Delete(world.Folder["live"], recursive: true);
    }

    /// <summary>So many looks at the deliveries, each 11 seconds after the one before (`StoreFixture`).</summary>
    internal static async Task Settle(this Store store, int looks = 1)
    {
        for (var i = 0; i < looks; i++)
        {
            store.FollowDeliveries();
            await Until(() => !store.Following);
        }
    }

    internal static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++) await Task.Delay(5);
        Assert.True(done(), "it did not happen in time");
    }

    internal static async Task StartAndLook(this Store store, params AutomationMatcher.Match[] matches)
    {
        store.StartAutomatic(matches);
        await Until(() => !store.Following && store.Launching.Count == 0);
    }

    /// <summary>What the activity log says beside events, oldest first, without the example world's own lines.</summary>
    internal static async Task<ValueList<string>> Lines(this Store store)
    {
        store.ActivityLog.Flush();
        await Task.Delay(1);  // the log hands its entries over on the app's thread
        return store.Activity.Select(x => x.Error).OfType<string>().ToValueList();
    }

    internal static string States(this Store store) => string.Join("; ", store.Saved().Deliveries.Select(x => $"{x.EventID} {x.State} taken over: {x.TookOverAt is not null}"));
    internal static string Line(this LaunchPlan plan) => plan.LaunchLine;
}

/// <summary>
/// Whether a run shows its session, and stacks (Swift: `StoreFocusQATests`). The Mac's ghostex target is `console` here, the one that can open without showing.
/// </summary>
public sealed class StoreFocusTests
{
    private const string PrID = RunWorld.PrID, Thread1 = RunWorld.Thread1;

    /// <summary>In Swift the rule was not in the file; here a run by hand is the saved rule's too (`AutomationStore.Admit`), so it is saved first.</summary>
    [Fact]
    public void S01AutomaticRunOpensAsRuleAndSettingSayNotAsAClickWould() => RunWorld.On(async world =>
    {
        foreach (var (label, autoFocus, ruleFocus, expected) in new (string, OpenFocus, OpenFocus?, OpenFocus)[]
                 { ("autoFocus keep", OpenFocus.Keep, null, OpenFocus.Keep), ("autoFocus show", OpenFocus.Show, null, OpenFocus.Show), ("autoFocus show, rule keep", OpenFocus.Show, OpenFocus.Keep, OpenFocus.Keep) })
        {
            var r = world.Rule("Auto rule", focus: ruleFocus);
            var store = world.MakeStore(autoFocus, configure: x => x.Automations = [r]);
            var plan = Assert.Single(await world.Capture(store, () => store.Run(r, PrID, null, auto: true)));
            Assert.True(plan.Focus == expected, label);
            Assert.Equal(Launcher.Console.Title, store.Saved().Runs[^1].Detail);
        }
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void S02PlainClickShowsEvenWhenTheFileSaysKeepEverywhere() => RunWorld.On(async world =>
    {
        foreach (var focus in new[] { OpenFocus.Show, OpenFocus.Keep })
        {
            var r = world.Rule("Resume rule", focus: OpenFocus.Keep, linked: true);
            var store = world.MakeStore(OpenFocus.Keep);
            store.MutateAutomationFile(x => { x.SetLink(world.Link(store, focus: OpenFocus.Keep)); x.Automations = [r]; });
            var plans = await world.Capture(store, () => { if (focus == OpenFocus.Show) store.Run(r, PrID, null); else store.Run(r, PrID, null, focus: OpenFocus.Keep); });
            Assert.Equal(focus, Assert.Single(plans).Focus);
        }
        Assert.Empty(world.Failures);
    });

    /// <summary>Two pull requests, one on top of the other, both reviewed by me before.</summary>
    private static (TrackedPR Lower, TrackedPR Upper) Stack(StoreFixture world, Store store)
    {
        var mine = new MyReview("COMMENTED", "0", world.Clock.Now);
        var lower = store.Pr() with { HeadRef = "part-1", BaseRef = "main", DefaultBranch = "main", HeadOID = "aaaa", MyReview = mine };
        var upper = new TrackedPR("PR_UP", lower.AccountID, lower.FirstTrackedAt)
        {
            Repo = lower.Repo, Number = 99, Url = new($"https://github.com/{lower.Repo}/pull/99"), AuthorLogin = lower.AuthorLogin, Roles = lower.Roles, HeadRef = "part-2", BaseRef = "part-1", DefaultBranch = "main",
            HeadOID = "bbbb", MyReview = mine,
        };
        store.Mutate(x => x.Prs = x.Prs.SetItem(lower.Id, lower).SetItem(upper.Id, upper));
        return (lower, upper);
    }

    private static Automation ReReview(StoreFixture world, AgentKind agent = AgentKind.Claude) =>
        world.Rule("Re-review", linked: true) with { MyReview = MyReviewCondition.Commented, Agent = agent, Kinds = [EventKind.NewCommits] };

    private static ValueList<AutomationMatcher.Match> Pushes(StoreFixture world, Store store, params TrackedPR[] prs) => prs.Select(x =>
        new AutomationMatcher.Match(store.AutomationFile.Automations[0], x, new($"head:{x.HeadOID}", x.Id, EventKind.NewCommits, "alice", world.Clock.Now.Plus(-600), "", null, false))).ToValueList();

    /// <summary>A held stack starts one run that counts against, and links, every pull request it covers.</summary>
    [Fact]
    public void S12AStackStartsOneRunForAllItsPullRequests() => RunWorld.On(async world =>
    {
        var store = world.MakeStore(targets: [StoreFixture.Target("console", Launcher.Console)]);
        var (lower, upper) = Stack(world, store);
        store.MutateAutomationFile(x => x.Automations = [ReReview(world)]);
        store.HoldStacks(Pushes(world, store, lower, upper));
        Assert.Equal(2, store.Saved().StackRuns.Count);
        var plan = Assert.Single(await world.Capture(store, () => store.ReleaseStacks(), runs: 2));
        Assert.StartsWith("PullPing (stack):", plan.PromptText);
        foreach (var part in new[] { "covers 2 pull requests", "(head aaaa)", "(head bbbb)" }) Assert.Contains(part, plan.PromptText);
        await RunWorld.Until(() => store.Launching.Count == 0);
        var file = store.Saved();
        Assert.Empty(file.StackRuns);
        Assert.Equal([lower.Id, upper.Id], file.Runs.Select(x => x.PrID).Order());
        var session = file.LinkFor(lower.Ref)?.SessionID;
        Assert.NotNull(session);
        Assert.Equal(session, file.LinkFor(upper.Ref)?.SessionID);
        Assert.Empty(world.Failures);
    });

    /// <summary>A stack that is already linked to one session.</summary>
    [Fact]
    public void S13ALinkedStackResumesItsSessionOnce() => RunWorld.On(async world =>
    {
        world.Folder.Write("", ".claude", "projects", "p", $"{Thread1}.jsonl");
        var store = world.MakeStore(targets: [StoreFixture.Target("console", Launcher.Console)]);
        var (lower, upper) = Stack(world, store);
        Assert.Equal("part-1", TrackedPR.FromJson(upper.ToJson()).BaseRef);
        store.MutateAutomationFile(x =>
        {
            x.Automations = [ReReview(world)];
            foreach (var pr in new[] { lower, upper }) x.SetLink(world.Link(store) with { Pr = pr.Ref, Agent = AgentKind.Claude });
        });
        store.HoldStacks(Pushes(world, store, lower, upper));
        var plan = Assert.Single(await world.Capture(store, () => store.ReleaseStacks(), runs: 2));
        Assert.Equal([Thread1, Thread1], new[] { lower, upper }.Select(x => store.Saved().LinkFor(x.Ref)?.SessionID));
        Assert.StartsWith("PullPing (stack):", plan.PromptText);
        Assert.Contains("--resume", plan.LaunchLine);
        // A push seconds later waits out the cooldown: a second run does not start on the session.
        store.HoldStacks([Pushes(world, store, upper)[0] with { Event = new("head:new", upper.Id, EventKind.NewCommits, "alice", world.Clock.Now.Plus(-600), "", null, false) }]);
        store.ReleaseStacks();
        await store.Settle();
        Assert.Single(world.Launcher.Plans);
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void S11AReReviewRuleWithNoLinkStartsANewSessionAndLinksIt() => RunWorld.On(async world =>
    {
        var store = world.MakeStore(targets: [StoreFixture.Target("console", Launcher.Console)]);
        store.MutateAutomationFile(x => x.Automations = [ReReview(world) with { Kinds = [EventKind.ReviewRequested] }]);
        var rule = store.AutomationFile.Automations[0];
        Assert.Null(store.RunBlocked(rule, store.Pr()));
        var plan = Assert.Single(await world.Capture(store, () => store.StartAutomatic([world.Match(store, rule, "e")])));
        await RunWorld.Until(() => store.Launching.Count == 0);
        Assert.Equal(plan.Cwd, store.Saved().LinkFor(store.Pr().Ref)?.Cwd);
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void S10AReminderOffersTheWaitingRunAndSaysWhatItWaitsFor() => RunWorld.On(world =>
    {
        var store = world.MakeStore(targets: [StoreFixture.Target("console", Launcher.Console)]);
        var r = world.Rule("Resume rule", linked: true);
        store.MutateAutomationFile(x =>
        {
            x.SetLink(world.Link(store));
            x.Automations = [r];
            x.WaitingRuns = [new(r.Id, world.Event("e"), Thread1, world.Clock.Now, WaitReason.Cooldown.Raw())];
        });
        var (actions, waiting) = store.AgentButtons(store.Pr(), [Reminders.EventFor(store.Pr(), world.Clock.Now)], [], world.Clock.Now);
        Assert.Equal(["Run Resume rule"], actions.Select(x => x.Title));
        Assert.Equal([false], actions.Select(x => x.KeepsOpen));
        Assert.Equal("Waiting to run Resume rule: it ran on this pull request a short time ago", waiting);
        Assert.Empty(store.AgentButtons(store.Pr(), [world.Event("e")], [], world.Clock.Now).Actions);
        return Task.CompletedTask;
    });

    /// <summary>Windows only: Windows Terminal has no way to open without showing, so it gets no twin either.</summary>
    [Fact]
    public void S04OfferGetsAKeepTwinUnlessBackgroundOrCustom() => RunWorld.On(async world =>
    {
        ValueList<PanelAction> Offers(Store store)
        {
            ValueList<Automation> rules =
            [
                world.Rule("Console rule"), world.Rule("Second rule", "second"), world.Rule("Background rule", null) with { Background = BackgroundAction.Review }, world.Rule("Custom rule", "custom"), world.Rule("Tabs rule", "tabs"),
            ];
            store.MutateAutomationFile(x =>
            {
                x.Targets = [StoreFixture.Target("console", Launcher.Console), StoreFixture.Target("second", Launcher.Console), StoreFixture.Target("custom", Launcher.Custom), StoreFixture.Target("tabs", Launcher.WindowsTerminal)];
                x.Automations = rules;
            });
            return store.OfferActions(store.Pr(), rules.Select(x => new AutomationMatcher.Match(x, store.Pr(), store.Pr().Events[^1])).ToValueList());
        }
        var first = world.MakeStore();
        var actions = Offers(first);
        Assert.Equal(["Run Console rule", "Run Second rule", "Review in Background", "Run Custom rule", "Run Tabs rule"], actions.Select(x => x.Title));
        Assert.Equal([true, true, false, false, false], actions.Select(x => x.Quiet is not null));
        Assert.Equal(OpenFocus.Keep, Assert.Single(await world.Capture(first, () => actions[0].Quiet!.Run())).Focus);
        var second = world.MakeStore();
        Assert.Equal(OpenFocus.Show, Assert.Single(await world.Capture(second, () => Offers(second)[0].Run.Run())).Focus);
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void S05HandleWithAgentButtonsGetKeepTwinsOnlyWhenTheDefaultTargetCanOpenWithoutShowing() => RunWorld.On(async world =>
    {
        LaunchTarget console = StoreFixture.Target("console", Launcher.Console), custom = StoreFixture.Target("custom", Launcher.Custom);
        var store = world.MakeStore(targets: [console, custom], handler: true);
        store.MutateAutomationFile(x => x.SetLink(world.Link(store)));
        var first = store.HandlerActions(store.Pr(), null, null);
        Assert.Equal(["Resume Session", "New Session"], first.Take(2).Select(x => x.Title));
        Assert.All(first.Take(2), x => Assert.NotNull(x.Quiet));
        Assert.Equal(OpenFocus.Keep, Assert.Single(await world.Capture(store, () => first.First(x => x.Title == "Resume Session").Quiet!.Run())).Focus);
        store.MutateAutomationFile(x => x.Targets = [custom, console]);
        var second = store.HandlerActions(store.Pr(), null, null);
        Assert.NotEmpty(second);
        Assert.All(second, x => Assert.Null(x.Quiet));
        Assert.Empty(world.Failures);
    });
}
