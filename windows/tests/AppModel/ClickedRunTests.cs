using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>
/// A click on the agent's button: what the card says from then on, and that a second click starts nothing. Left out: Swift's two tests about tooltips of a closing
/// window (AppKit), and that a click on a running session brings its window forward, which no terminal here can.
/// </summary>
public sealed class ClickedRunTests
{
    private const string PrID = RunWorld.PrID, Thread1 = RunWorld.Thread1;

    private static Store Linked(StoreFixture world, OpenFocus autoFocus = OpenFocus.Keep, OpenFocus? focus = null)
    {
        var store = world.MakeStore(autoFocus, [StoreFixture.Target("t", Launcher.Console)], handler: true);
        store.MutateAutomationFile(x =>
        {
            x.Handler = x.Handler with { WorkingDirectory = world.Work };
            x.SetLink(world.Link(store, focus: focus));
        });
        return store;
    }

    private static string? Words(Store store) => store.AgentStepOf(store.Pr())?.Words;
    private static void Click(Store store) => store.AgentStepOf(store.Pr())!.Run!.Run();

    /// <summary>A pull request that is only on the watch list has no button, but the run I started from its menu ends on the card as any other.</summary>
    [Fact]
    public void MyRunOnAListOnlyPullRequestEndsOnTheCard() => On(async world =>
    {
        var (store, t) = (Linked(world), world.Clock.Now);
        store.Edit(x => x with { FoundByList = true, Roles = [], MyReview = null });
        Assert.True(store.Pr().IsListOnly);
        Assert.Null(store.AgentStepOf(store.Pr()));
        store.RunHandler(PrID, Store.HandlerMode.Resume, null);
        Assert.Equal("Starting…", Words(store));
        await store.Settle(3);
        world.Open(connected: true);
        await store.Settle();
        await store.LookAtClicked(t.Plus(25));
        world.Close();
        await store.LookAtClicked(t.Plus(54));
        await store.LookAtClicked(t.Plus(59));
        var step = store.AgentStepOf(store.Pr())!;
        Assert.StartsWith("Agent finished", step.Words);
        Assert.Equal("Resume Session", step.Title);
    });

    [Fact]
    public void AClosedSessionStartsRunsAndEndsOnTheCardAndMoreClicksStartNothing() => On(async world =>
    {
        var (store, t) = (Linked(world), world.Clock.Now);
        Assert.Equal("Resume Session", store.AgentStepOf(store.Pr())?.Title);
        Click(store);
        Assert.Equal("Starting…", Words(store));  // at once, not when the session is there
        Assert.Null(store.AgentStepOf(store.Pr())?.Run);  // no button to click again
        foreach (var mode in new[] { Store.HandlerMode.Resume, Store.HandlerMode.Handle, Store.HandlerMode.New }) store.RunHandler(PrID, mode, null);  // from a pop-up or a menu
        Assert.Single(store.Saved().Deliveries);
        await store.Settle(3);
        Assert.Single(world.Launcher.Plans);
        Assert.Equal("Agent running", Words(store));
        store.RunHandler(PrID, Store.HandlerMode.Resume, null);
        await store.Settle(2);
        Assert.Single(world.Launcher.Plans);
        Assert.Equal((PrID, "Agent running already"), (world.Notifications.Runs[^1].PrID, world.Notifications.Runs[^1].Line.Text));

        await store.LookAtClicked(t.Plus(20));
        Assert.Equal("Agent running", Words(store));  // not there yet
        world.Open(connected: true);
        await store.Settle();  // the resume is confirmed
        Assert.Empty(store.Saved().Deliveries);
        await store.LookAtClicked(t.Plus(25));
        Assert.Equal("Agent running", Words(store));
        world.Close();
        var end = t.Plus(54);
        await store.LookAtClicked(end);
        Assert.Equal("Agent running", Words(store));  // one look may miss it
        await store.LookAtClicked(end.Plus(5));
        var step = store.AgentStepOf(store.Pr())!;
        Assert.Equal($"Agent finished {Ages.Time(end)}", step.Words);
        Assert.Equal(("Resume Session", "Resume"), (step.Title, step.Short));  // with Resume again beside it
        Assert.NotNull(step.Run);
        await store.LookAtClicked(end.Plus(14 * 60));
        Assert.NotNull(Words(store));
        await store.LookAtClicked(end.Plus(16 * 60));
        Assert.Null(Words(store));  // for a while only
        Assert.Empty(store.ClickedRuns);
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void AFailedStartAndAnUnseenSessionLeaveTheButton() => On(async world =>
    {
        var (store, t) = (Linked(world), world.Clock.Now);
        world.Launcher.Error = "no such app";
        Click(store);
        await store.Settle(4);
        Assert.Empty(store.ClickedRuns);  // the notice says why
        Assert.NotNull(store.AgentStepOf(store.Pr())?.Run);

        world.Launcher.Error = null;
        var other = Linked(world);
        Click(other);
        await other.Settle(14);  // 11 seconds each
        Assert.Empty(other.Saved().Deliveries);
        await other.LookAtClicked(t.Plus(60));
        Assert.Equal("Agent running", Words(other));
        await other.LookAtClicked(t.Plus(200));
        Assert.Null(Words(other));  // never seen: say nothing
    });

    /// <summary>Terminals that take their time, as real ones do.</summary>
    private sealed class Slow(ILauncher terminals) : ILauncher
    {
        public bool IsInstalled(Launcher launcher) => terminals.IsInstalled(launcher);
        public async Task<(string? Error, string Note)> Launch(LaunchPlan plan)
        {
            await Task.Delay(20);
            return await terminals.Launch(plan);
        }
    }

    [Fact]
    public void ANewSessionSaysTheSame() => On(async world =>
    {
        var store = Fixtures.SampleStore(world.Seams with { Launcher = new Slow(world.Launcher) });
        store.MutateAutomationFile(x =>
        {
            x.Targets = [StoreFixture.Target("t", Launcher.Console)];
            x.Handler = x.Handler with { Enabled = true, Agent = AgentKind.Codex, WorkingDirectory = world.Work };
        });
        store.RunHandler(PrID, Store.HandlerMode.Handle, null);
        Assert.Equal("Starting…", Words(store));
        store.RunHandler(PrID, Store.HandlerMode.Handle, null);
        await Until(() => store.Launching.Count == 0);
        Assert.Equal("Agent running", Words(store));
        Assert.Single(world.Launcher.Plans);
    });

    /// <summary>"Buttons you click open and show": also a resumed session, with automatic runs and the session itself set to stay behind.</summary>
    [Fact]
    public void AClickedResumeOpensInFront() => On(async world =>
    {
        foreach (var (auto, own) in new (OpenFocus, OpenFocus?)[] { (OpenFocus.Keep, null), (OpenFocus.Keep, OpenFocus.Keep), (OpenFocus.Show, OpenFocus.Keep) })
        {
            var (store, before) = (Linked(world, auto, own), world.Launcher.Plans.Count);
            Click(store);
            await store.Settle(3);
            Assert.Equal([OpenFocus.Show], world.Launcher.Plans.Skip(before).Select(x => x.Focus));
        }
    });

    [Fact]
    public void OnlyAClickSaysThatSomebodyWaits() => On(async world =>
    {
        var store = Linked(world);
        Click(store);
        await store.Settle(3);
        Assert.Contains(ScenarioText.StartedByHand, world.Launcher.Plans[^1].PromptText);  // a click
        var auto = Linked(world);
        var r = world.Rule("Re-review", "t", linked: true) with { Prompt = "x {session_life_note}" };
        auto.MutateAutomationFile(x => x.Automations = [r]);
        await auto.StartAndLook(world.Match(auto, r, "rr1"));
        await auto.Settle(3);
        Assert.Contains("x When a round on this", world.Launcher.Plans[^1].PromptText);
        Assert.False(auto.ClickedRuns.ContainsKey(PrID));  // a run that started by itself is no click
    });

    [Fact]
    public void WhatOneLookMeans()
    {
        var t = DateTimeOffset.FromUnixTimeSeconds(1_000_000);
        ClickedRun? run = new ClickedRun("Handle with Agent", "T", Launcher.Console, Automation.HandlerID, null, "", AgentKind.Claude, "s", t).RunsAt(t);
        ClickedRun? Look(DeliveryDesk.Sights sight, double at) => run!.Look(sight, t.Plus(at));
        Assert.NotNull(run = Look(DeliveryDesk.Sights.Working, 10));
        Assert.NotNull(run = Look(DeliveryDesk.Sights.Open, 20));
        Assert.Equal(new ClickedRun.Phases.Running(), run.Phase);  // between two turns
        Assert.NotNull(run = Look(DeliveryDesk.Sights.Open, 30));
        Assert.Equal(new ClickedRun.Phases.Idle(t.Plus(20)), run.Phase);
        Assert.Equal("Agent idle", run.Ended);
        Assert.False(run.GoesOn);  // a click sends it on
        Assert.NotNull(run = Look(DeliveryDesk.Sights.Working, 40));
        Assert.Equal(new ClickedRun.Phases.Running(), run.Phase);
        Assert.NotNull(run = Look(DeliveryDesk.Sights.Unknown, 600));  // one unclear look, long after the start
        Assert.NotNull(run = Look(DeliveryDesk.Sights.Working, 605));
        Assert.NotNull(run = Look(DeliveryDesk.Sights.Unknown, 700));
        Assert.Null(Look(DeliveryDesk.Sights.Unknown, 800));  // nothing is known any more
        Assert.NotNull(run = Look(DeliveryDesk.Sights.Gone, 50));
        Assert.NotNull(run = Look(DeliveryDesk.Sights.Gone, 55));
        Assert.Equal(new ClickedRun.Phases.Finished(t.Plus(50)), run.Phase);
    }

    // What a click may still do meanwhile

    private static ValueList<QueuedRun> Delayed(StoreFixture world, Store store, IEnumerable<Automation> rules) =>
        rules.Select(x => new QueuedRun(x.Id, world.Event("rr1"), Delay: new(world.Clock.Now, x.Name, store.Pr().Ref))).ToValueList();

    [Fact]
    public void RunNowOnTwoRulesStartsBoth() => On(async world =>
    {
        var store = world.MakeStore(targets: [StoreFixture.Target("t", Launcher.Console)]);
        ValueList<Automation> rules = [world.Rule("One", "t"), world.Rule("Two", "t")];
        store.MutateAutomationFile(x => { x.Automations = rules; x.QueuedRuns = Delayed(world, store, rules); });
        var plans = await world.Capture(store, () => { foreach (var run in store.DelayedOn(PrID)) store.RunDelayed(run.Id); }, runs: 2);
        Assert.Equal(2, plans.Count);  // on the Mac the second one was once taken out of the list and never ran
        Assert.Equal(rules.Select(x => x.Id).Order(), store.Saved().Runs.Select(x => x.AutomationID).Order());
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void AClickCountsWhilePullPingIsPaused() => On(async world =>
    {
        var (store, r) = (Linked(world), world.Rule("Re-review", "t", linked: true));
        store.MutateAutomationFile(x => x.Automations = [r]);
        store.Pause(world.Clock.Now.Plus(3600));
        await store.StartAndLook(world.Match(store, r, "rr1"));
        await store.Settle(3);
        Assert.Empty(world.Launcher.Plans);  // what started by itself waits
        store.MutateAutomationFile(x => x.Deliveries = []);
        store.Run(r, PrID, world.Event("rr2"));
        await store.Settle(3);
        Assert.Single(world.Launcher.Plans);
        Assert.Equal("Agent running", Words(store));
    });

    /// <summary>The second click's run is the one the card shows; the first one's is still neither held (paused) nor dropped (muted).</summary>
    [Fact]
    public void ASecondClickLeavesTheFirstOnesRunAlone() => On(async world =>
    {
        foreach (var paused in new[] { true, false })
        {
            var store = Linked(world);
            ValueList<Automation> rules = [world.Rule("One", "t", linked: true), world.Rule("Two", "t", linked: true)];
            store.MutateAutomationFile(x => { x.Automations = rules; x.QueuedRuns = Delayed(world, store, rules); });
            if (paused) store.Pause(world.Clock.Now.Plus(3600));
            else store.Edit(x => x with { Muted = true });
            foreach (var run in store.DelayedOn(PrID)) store.RunDelayed(run.Id);
            await store.Settle();
            var first = store.Saved().Deliveries;
            Assert.Equal(["One", "Two"], first.Select(x => x.RuleName).Order());
            Assert.All(first, x => Assert.NotNull(x.NotRunningSince));  // both were looked at
            Assert.Equal(first.Select(x => x.Key).ToValueSet(), store.ClickedDeliveries);
            store.MutateAutomationFile(x => x.Deliveries = []);
        }
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void TryRunsAgainWhileTheFirstOneRuns() => On(async world =>
    {
        var (store, r) = (world.MakeStore(targets: [StoreFixture.Target("t", Launcher.Console)]), world.Rule("One", "t"));
        await world.Capture(store, () => store.Run(r, PrID, null, trying: true));
        world.Pass(1);
        Assert.Single(await world.Capture(store, () => store.Run(r, PrID, null, trying: true)));  // maybe with another prompt
    });

    [Fact]
    public void StartingNeverStays() => On(async world =>
    {
        var (store, t) = (Linked(world), world.Clock.Now);
        store.ClickedRuns = store.ClickedRuns.SetItem(PrID, new("x", "T", Launcher.Console, Automation.HandlerID, null, "", AgentKind.Codex, null, t));
        store.Launching.Add($"x|{PrID}|e");
        await store.LookAtClicked(t.Plus(60));
        Assert.Equal("Starting…", Words(store));
        await store.LookAtClicked(t.Plus(100));
        Assert.NotNull(store.AgentStepOf(store.Pr())?.Run);
    });

    /// <summary>Codex does not say whether it works: a window left open must not hold the button.</summary>
    [Fact]
    public void AnOpenCodexSessionGivesTheButtonBack() => On(async world =>
    {
        var (store, t) = (Linked(world), world.Clock.Now);
        Click(store);
        await store.Settle(3);
        world.Open(connected: true);
        await store.Settle();
        await store.LookAtClicked(t.Plus(50));
        Assert.Equal("Agent running", Words(store));
        await store.LookAtClicked(t.Plus(145));
        Assert.Null(Words(store));
        Assert.NotNull(store.AgentStepOf(store.Pr())?.Run);
    });

    [Fact]
    public void SomethingNewGoesToTheRunningSessionAndAClosedOneIsResumed() => On(async world =>
    {
        var store = Linked(world);
        int Taken() => store.Saved().Runs.Count;
        store.RunHandler(PrID, Store.HandlerMode.Resume, world.Event("c1"));
        await store.Settle(3);
        world.Open(connected: true);
        await store.Settle();
        await store.LookAtClicked();
        Assert.Equal(1, Taken());
        store.RunHandler(PrID, Store.HandlerMode.Resume, world.Event("c1"));
        store.RunHandler(PrID, Store.HandlerMode.Resume, null);
        Assert.Equal(1, Taken());  // the same again
        world.Close();
        world.Pass(1);  // a run by hand has the second in its id
        store.RunHandler(PrID, Store.HandlerMode.Resume, null);
        Assert.Equal(2, Taken());  // closed a moment ago
        await store.Settle(3);
        Assert.Equal("Agent running", Words(store));
        world.Pass(1);
        store.RunHandler(PrID, Store.HandlerMode.Resume, world.Event("c2"));
        Assert.Equal(3, Taken());  // a new comment
    });

    [Fact]
    public void ItLooksForTheLinkedSessionsAgent() => On(async world =>
    {
        var store = Linked(world);
        store.MutateAutomationFile(x => x.Handler = x.Handler with { Agent = AgentKind.Claude });
        Click(store);
        Assert.Equal(AgentKind.Codex, store.ClickedRuns[PrID].Agent);
        await store.Settle(3);
        Assert.Equal(AgentKind.Codex, store.ClickedRuns[PrID].Agent);
    });
}
