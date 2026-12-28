using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>"Wait before starting" in the app: what is saved, shown, started and logged. The pictures of Swift's file are the look tests'.</summary>
public sealed class RuleDelayStoreTests
{
    private const string PrID = RunWorld.PrID;

    private static Automation Waits(StoreFixture world, int minutes = 120) => world.Rule("Review") with { DelayMinutes = minutes };

    /// <summary>Only PR_1, asking for my review.</summary>
    private static Store Make(StoreFixture world, Automation rule)
    {
        var store = StoreCatchUpTests.OnlyOne(world, rule, "a1");
        store.NoPopups();
        return store;
    }

    /// <summary>A check that read the account (`failed`: one that did not).</summary>
    private static async Task Check(StoreFixture world, Store store, string? id = null, bool failed = false)
    {
        var started = world.Clock.Now;
        if (failed) world.Pass(1);
        else store.Mutate(x => x.LastPollAt = x.LastPollAt.SetItem(store.Pr().AccountID, started));
        await store.Handle(new([], id is null ? [] : [world.Event(id)], world.Clock.Now, world.Clock.Now, failed));
        await Until(() => store.Launching.Count == 0);
    }

    private static ValueList<QueuedRun> Queue(Store store) => store.Saved().QueuedRuns;
    /// <summary>Moves the clock's start back, as if the delay were over.</summary>
    private static void Over(StoreFixture world, Store store) => store.MutateAutomationFile(x => x.QueuedRuns = [x.QueuedRuns[0] with { Delay = x.QueuedRuns[0].Delay! with { Since = world.Clock.Now.Plus(-8 * 86_400) } }]);

    [Fact]
    public void ItWaitsIsShownAndStartsOnceOnAFreshCheck() => On(async world =>
    {
        var store = Make(world, Waits(world));
        await Check(world, store, "rr1");
        world.Pass(1);
        await Check(world, store, "rr2");
        Assert.Empty(world.Launcher.Plans);
        var q = Assert.Single(Queue(store));
        Assert.Equal("rr2", q.Event.Id);
        var at = RuleDelay.StartsWords(RuleDelay.Due(q, store.Rules[0], null), world.Clock.Now);
        Assert.Equal([$"{at}: this rule waits 2 hours before it starts"], await store.Lines());  // once, not per event
        var (line, actions) = store.StartsLine(PrID)!.Value;
        Assert.Equal(($"{at} · Review", RunLine.Phases.Waiting), (line.Text, line.Phase));
        Assert.Equal(["Run Now", "Cancel"], actions.Select(x => x.Title));
        Assert.Empty(store.Saved().Runs);  // a waiting run is no run

        Over(world, store);
        Assert.False(store.WantsDelayPoll(world.Clock.Now.Plus(1)));  // a check ran since
        await Check(world, store, failed: true);
        Assert.Empty(world.Launcher.Plans);  // a failed check starts nothing
        Assert.Single(await world.Capture(store, () => _ = Check(world, store)));
        await Check(world, store);
        Assert.Single(world.Launcher.Plans);
        Assert.Equal(["rr2"], store.Saved().Runs.Select(x => x.EventID));
        Assert.Empty(Queue(store));
        Assert.Null(store.StartsLine(PrID));
        Assert.Single(await store.Lines());  // no dropped line
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void AReviewDoneMeanwhileIsNotStartedAndSaysWhyOnce() => On(async world =>
    {
        var store = Make(world, Waits(world));
        await Check(world, store, "rr1");
        store.Edit(x => x with { Roles = [Role.Reviewer], MyReview = new("APPROVED", "a1", world.Clock.Now.Plus(1)) });
        Assert.Equal("Won't start: you reviewed it meanwhile · Review", store.StartsLine(PrID)?.Line.Text);
        Over(world, store);
        await Check(world, store);
        Assert.Empty(world.Launcher.Plans);
        Assert.Empty(Queue(store));
        Assert.Equal(["not started: you reviewed it meanwhile"], (await store.Lines()).Skip(1));
    });

    [Fact]
    public void RunNowStartsOneRunAlsoWhenItIsDue() => On(async world =>
    {
        var store = Make(world, Waits(world));
        await Check(world, store, "rr1");
        var id = Queue(store)[0].Delay!.Id;
        Over(world, store);
        Assert.Single(await world.Capture(store, () =>
        {
            store.RunDelayed(id);
            store.RunDelayed(id);
            _ = Check(world, store);
        }));
        await Check(world, store);
        Assert.Single(world.Launcher.Plans);
        Assert.Equal(["rr1"], store.Saved().Runs.Select(x => x.EventID));
        Assert.Empty(world.Failures);
    });

    /// <summary>`pullping run now|cancel` took it from the file after this check read it: the app must not start it too.</summary>
    [Fact]
    public void ARunTakenByAnotherProcessDuringTheCheckDoesNotStart() => On(async world =>
    {
        var store = Make(world, Waits(world));
        // Due, and still waiting with another event on this check.
        foreach (var due in new[] { true, false })
        {
            await Check(world, store, $"rr1-{due}");
            if (due) Over(world, store);
            var id = Queue(store)[0].Delay!.Id;
            world.Pass(1);
            var more = world.Event($"rr2-{due}");
            store.Mutate(x => x.LastPollAt = x.LastPollAt.SetItem(store.Pr().AccountID, world.Clock.Now));
            // The check reads the file, then asks which sessions are open: the other process comes in between.
            var task = store.Handle(new([], due ? [] : [more], Dates.DistantPast, world.Clock.Now, false));
            Assert.False(task.IsCompleted);
            Assert.NotNull(store.AutomationStore.Mutate(x => RuleDelay.Take(id, x)));
            await task;
            Assert.Empty(store.Launching);
            Assert.Empty(world.Launcher.Plans);
            Assert.Empty(Queue(store));  // not written back
        }
        Assert.DoesNotContain(await store.Lines(), x => x.Contains("dropped"));
    });

    /// <summary>Cancel in the app while the check waits for the open sessions, on the check that looks for missed starts: it stays cancelled.</summary>
    [Fact]
    public void ACancelDuringTheCheckIsNotCaughtUp() => On(async world =>
    {
        var store = Make(world, Waits(world));
        await Check(world, store, "rr1");
        Over(world, store);
        var id = Queue(store)[0].Delay!.Id;
        store.Mutate(x => x.LastPollAt = x.LastPollAt.SetItem(store.Pr().AccountID, world.Clock.Now));
        store.AutomationStore.Mutate(x => { x.Heads = ValueMap.Of<string, SeenHead>((PrID, new("a1", Dates.DistantPast, false))); });
        var task = store.Handle(new([], [], Dates.DistantPast, world.Clock.Now, false));
        Assert.False(task.IsCompleted);
        Assert.Single(Queue(store));
        store.CancelDelayed(id);
        await task;
        await Check(world, store);
        Assert.Empty(Queue(store));
        Assert.Empty(store.Launching);
        Assert.Empty(world.Launcher.Plans);
    });

    [Fact]
    public void RunNowIgnoresTheCooldownAndKeepsARefusedRun() => On(async world =>
    {
        var a = Waits(world) with { MaxRunsPerPR = 1 };
        var store = Make(world, a);
        await Check(world, store, "rr1");
        var id = Queue(store)[0].Delay!.Id;
        store.MutateAutomationFile(x => x.Runs = [new(a.Id, PrID, "old", world.Clock.Now.Plus(-60), true, "")]);
        store.RunDelayed(id);
        Assert.Equal(["Review didn't run: Already ran 1 time on this pull request (Runs per pull request: this rule)"], world.Failures);
        Assert.Single(Queue(store));
        store.EditRule(x => x with { MaxRunsPerPR = 3 });
        Assert.Single(await world.Capture(store, () => store.RunDelayed(id)));  // a minute after the last one
    });

    [Fact]
    public void CancelAndARuleTurnedOffOrRemoved() => On(async world =>
    {
        var a = Waits(world);
        var store = Make(world, a);
        await Check(world, store);  // the first check marks every commit as seen
        await Check(world, store, "rr1");
        store.CancelDelayed(Queue(store)[0].Delay!.Id);
        Assert.Empty(Queue(store));
        Assert.True(store.Saved().Heads![PrID].Done);
        await Check(world, store, "rr2");
        Assert.Single(Queue(store));  // a new event waits again
        store.SetEnabled(a.Id, false);
        Assert.Empty(Queue(store));
        store.SetEnabled(a.Id, true);
        await Check(world, store, "rr3");
        store.RemoveAutomation(a.Id);
        Assert.Empty(Queue(store));
        Assert.Equal(["cancelled before it started", "not started: its rule was turned off while it waited", "not started: its rule was removed while it waited"],
            (await store.Lines()).Where(x => !x.StartsWith("Starts", StringComparison.Ordinal)));
        Assert.Equal("Review", store.Activity[^1].Automation);  // the rule's name outlives it
        Assert.Empty(world.Launcher.Plans);
    });

    [Fact]
    public void OneCheckIsAskedForPerDueRun() => On(async world =>
    {
        var store = Make(world, Waits(world, 1));
        await Check(world, store, "rr1");
        var due = RuleDelay.Due(Queue(store)[0], store.Rules[0], null);
        Assert.False(store.WantsDelayPoll(due.Plus(-1)));
        Assert.True(store.WantsDelayPoll(due.Plus(1)));
        Assert.False(store.WantsDelayPoll(due.Plus(31)));  // that check failed: no storm
        store.SetAutomationsEnabled(false);
        store.AskedDelays = [];
        Assert.False(store.WantsDelayPoll(due.Plus(61)));
        Assert.Equal("Waits: Run Automations is off · Review", store.StartsLine(PrID)?.Line.Text);
    });

    /// <summary>The pop-up keeps its buttons; the line comes above them.</summary>
    [Fact]
    public void ThePopupsLine() => On(async world =>
    {
        var store = Make(world, Waits(world));
        await Check(world, store, "rr1");
        var m = new PanelModel(store.Pr(), Queue(store).Select(x => x.Event).ToValueList(), false, null) { Starts = store.StartsLine(PrID) };
        var c = NotificationText.Content(m, PanelCommands.None, world.Clock.Now);
        Assert.Equal(RunLine.Phases.Waiting, c.Progress?.Phase);
        Assert.Equal(["Run Now", "Cancel"], c.ProgressActions.Select(x => x.Title));
        Assert.NotNull(c.Primary);
        Assert.False(NotificationPanels.StaysUp(m));  // it hides like any banner
        c.ProgressActions[1].Run!.Run();
        Assert.Empty(Queue(store));
        // A run that starts takes the line's place.
        NotificationPanels.Apply(new(RunLine.Phases.Starting, "Starting Review…"), m);
        Assert.Equal(RunLine.Phases.Starting, NotificationText.Content(m, PanelCommands.None, world.Clock.Now).Progress?.Phase);
    });
}
