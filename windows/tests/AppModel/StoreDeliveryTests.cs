using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>
/// Runs for a linked session, with a live folder in the test's folder and a made-up process as the agent that holds the session. (Swift: `StoreDeliveryTests`.)
/// Left out: that the plugin names no Ghostex (`PluginTests` compare its files with the Mac's), and the calls that bring a Ghostex window forward, which no terminal here can.
/// </summary>
public sealed class StoreDeliveryTests
{
    private const string PrID = RunWorld.PrID, Thread1 = RunWorld.Thread1;

    private static (Store Store, Automation Rule) Linked(StoreFixture world, Action<AutomationFile>? configure = null)
    {
        var r = world.Rule("Re-review", "tabs", linked: true);
        var store = world.MakeStore(configure: x => { x.Automations = [r]; configure?.Invoke(x); });
        store.MutateAutomationFile(x => x.SetLink(world.Link(store)));
        return (store, r);
    }

    private static Task Start(StoreFixture world, Store store, Automation r, string id) => store.StartAndLook(world.Match(store, r, id));
    private static ValueList<FakeNotifications.NoteCall> Notices(StoreFixture world) => world.Notifications.Notes.ToValueList();

    /// <summary>The app ends and starts again: a second store gets the first one's rule file as it is on disk, and the live folder stays.</summary>
    private static Store Restart(StoreFixture world, Store old)
    {
        var data = AutomationStore.Encode(old.Saved());
        old.SetAutomationsEnabled(false);  // the old program looks no more
        var store = world.MakeStore();
        store.AutomationStore.Replace(AutomationStore.Decode(data));
        store.Reload();
        return store;
    }

    [Fact]
    public void N09ARestartWithAnEventOnItsWayDeliversItOnce() => On(async world =>
    {
        // A resume was launched.
        var (first, r) = Linked(world);
        await Start(world, first, r, "rr1");
        await first.Settle();
        Assert.Single(world.Launcher.Plans);
        Assert.IsType<PendingDelivery.States.Launched>(first.Saved().Deliveries[0].State);
        var second = Restart(world, first);
        await second.Settle(8);
        Assert.Single(world.Launcher.Plans);  // no second resume
        world.Open(connected: false);  // the resumed session registers
        await second.Settle();
        Assert.True(second.Saved().Deliveries.Count == 0, second.States());
        Assert.Empty(world.Inbox());  // the resume's prompt carried it

        // Pushed into a connected session.
        Restart(world, second);
        world.Close();
        var (third, r2) = Linked(world);
        world.Open(connected: true);
        await Start(world, third, r2, "rr2");
        Assert.Single(world.Inbox());
        var fourth = Restart(world, third);
        await fourth.Settle(8);
        Assert.Single(world.Inbox());
        Assert.Single(world.Launcher.Plans);  // no resume for a pushed event

        // Still waiting: the second store does deliver, once.
        Restart(world, fourth);
        world.Close();
        var (fifth, r3) = Linked(world);
        await Start(world, fifth, r3, "rr3");
        Assert.Single(world.Launcher.Plans);
        var sixth = Restart(world, fifth);
        await sixth.Settle(8);
        Assert.Equal(2, world.Launcher.Plans.Count);  // resumed once after the restart
        Assert.Contains($"resume {Thread1}", world.Launcher.Plans[^1].LaunchLine);
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void N12AClosedSessionResumesInItsTerminalAndAnOpenOneWaits() => On(async world =>
    {
        world.Launcher.Installed = [Launcher.Console];
        (Store, Automation) ConsoleOnly()
        {
            var (store, _) = Linked(world, x =>
            {
                x.Targets = [StoreFixture.Target("console", Launcher.Console)];
                x.Automations = [x.Automations[0] with { Focus = OpenFocus.Show, Target = null }];
            });
            return (store, store.Rules[0]);
        }
        // Closed.
        var (closed, r) = ConsoleOnly();
        await Start(world, closed, r, "rr1");
        await closed.Settle(3);
        Assert.Equal(Launcher.Console, Assert.Single(world.Launcher.Plans).Launcher);

        // Open, without a live connection, in another terminal: no registration, only a process that was started for it.
        closed.SetAutomationsEnabled(false);
        world.Notifications.Notes.Clear();
        var (store, r2) = ConsoleOnly();
        world.Processes.Add(700, "codex", arguments: ["codex", "resume", Thread1]);
        await Start(world, store, r2, "rr2");
        await store.Settle(8);
        Assert.Single(world.Launcher.Plans);  // nothing is resumed
        Assert.Equal(["rr2"], store.Saved().Deliveries.Select(x => x.EventID));  // the event waits
        Assert.Equal(["Retry", "Copy Resume Command", "Handle with Another Session"], Assert.Single(Notices(world)).Actions.Select(x => x.Title));
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void AConnectedSessionGetsTheEventAndNothingStarts() => On(async world =>
    {
        var (store, r) = Linked(world);
        var agent = world.Open(connected: true);
        await Start(world, store, r, "rr1");
        await store.Settle();
        var one = Assert.Single(world.Inbox());
        Assert.StartsWith("PullPing (Re-review): ", one.Line);
        Assert.Contains($"pullping live show {one.Id}", one.Line);
        Assert.Contains(store.Pr().Url.Text, one.Prompt);
        Assert.NotNull(world.LiveOf().Take(one, "listener", agent, world.Clock.Now));
        await store.Settle();
        world.LiveOf().MarkRead(one.Id);
        await store.Settle();
        Assert.Empty(store.Saved().Deliveries);
        Assert.Empty(world.Launcher.Plans);
        Assert.Single(store.Saved().Runs, x => x.Ok);
        Assert.Equal(["sent to its session", "read by its session"], (await store.Lines()).Where(x => x.Contains("its session")));
        Assert.Empty(Notices(world));
    });

    [Fact]
    public void AQuestionShowsANoticeAtOnce() => On(async world =>
    {
        var (store, r) = Linked(world);
        var agent = world.Open(connected: true, asking: true);
        await Start(world, store, r, "rr1");
        Assert.NotNull(world.LiveOf().Take(world.Inbox()[0], "listener", agent, world.Clock.Now));
        await store.Settle(2);
        var notice = Assert.Single(Notices(world));
        Assert.Contains("has a question open for you", notice.Text);
        Assert.Equal(["Dismiss"], notice.Actions.Select(x => x.Title));  // no terminal here can show the session
        notice.Actions[0].Run.Run();
        Assert.Equal([INotifications.NoteID(notice.Id)], world.Notifications.Dismissed);
    });

    [Fact]
    public void AnOpenSessionWithoutAConnectionIsNeverResumed() => On(async world =>
    {
        var (store, r) = Linked(world);
        world.Open(connected: false);
        await Start(world, store, r, "rr1");
        await store.Settle(8);
        Assert.Empty(world.Launcher.Plans);
        var notice = Assert.Single(Notices(world));
        Assert.Contains("#", notice.Title);
        Assert.Contains($"id {Text.Prefix(Thread1, 8)}", notice.Text);
        Assert.Contains("no live connection", notice.Text);
        Assert.Contains($"process {Agent}", notice.Text);
        Assert.Equal(["Retry", "Copy Resume Command", "Handle with Another Session"], notice.Actions.Select(x => x.Title));
        // The listener comes back: the same event, not another one.
        world.Open(connected: true);
        await store.Settle();
        Assert.Single(world.Inbox());
        // It closes instead: taken back, then resumed after the second look.
        world.Processes.End(Agent);
        File.Delete(world.LiveOf().AgentFile(Agent));
        await store.Settle(4);
        Assert.Empty(world.Inbox());
        Assert.Equal(world.Work, Assert.Single(world.Launcher.Plans).Cwd);
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void TwoEventsStartOneResumeAndTheSecondIsPushedWhenItIsUp() => On(async world =>
    {
        var (store, r) = Linked(world);
        await Start(world, store, r, "rr1");
        store.MutateAutomationFile(x => x.Runs = []);  // no cooldown here: only the router is under test
        await Start(world, store, r, "rr2");
        await store.Settle(3);
        Assert.Contains($"resume {Thread1}", Assert.Single(world.Launcher.Plans).LaunchLine);
        world.Open(connected: true);
        await store.Settle(2);
        Assert.Single(world.Launcher.Plans);
        Assert.Single(world.Inbox());
        Assert.Equal(["rr2"], store.Saved().Deliveries.Select(x => x.EventID));
    });

    [Fact]
    public void AFailedResumeSaysWhyAndRetryStartsOneMore() => On(async world =>
    {
        var (store, r) = Linked(world);
        world.Launcher.Error = "no such app";
        await Start(world, store, r, "rr1");
        await store.Settle(6);
        Assert.Single(world.Launcher.Plans);  // no second try by itself
        Assert.Equal([false], store.Saved().Runs.Select(x => x.Ok));  // a failed start of the rule
        var notice = Assert.Single(Notices(world));
        Assert.Contains("the terminal command failed: no such app", notice.Text);
        Assert.Equal(["Retry", "Resume Session", "Copy Resume Command", "Handle with Another Session"], notice.Actions.Select(x => x.Title));
        world.Launcher.Error = null;
        notice.Actions[2].Run.Run();
        Assert.Contains(Thread1, Assert.Single(world.Windows.Copied));
        notice.Actions[0].Run.Run();
        for (var i = 0; i < 100 && world.Launcher.Plans.Count < 2; i++) await store.Settle();
        Assert.Equal(2, world.Launcher.Plans.Count);
        Assert.Equal(world.Launcher.Plans[0].PromptText, world.Launcher.Plans[1].PromptText);
        Assert.NotEqual(world.Launcher.Plans[0].RunID, world.Launcher.Plans[1].RunID);
    });

    /// <summary>Two events for one session that is open without a connection, both waiting, the notice showing.</summary>
    private static async Task<Store> TwoPending(StoreFixture world)
    {
        var (store, r) = Linked(world);
        world.Open(connected: false);
        await Start(world, store, r, "rr1");
        store.MutateAutomationFile(x => x.Runs = []);  // no cooldown here
        await Start(world, store, r, "rr2");
        await store.Settle(8);
        Assert.Equal(["rr1", "rr2"], store.Saved().Deliveries.Select(x => x.EventID));
        Assert.NotEmpty(Notices(world));
        return store;
    }

    [Fact]
    public void N10HandleWithAnotherSessionNeverLetsTheOldSessionRunASecondEventBesideTheNewOne() => On(async world =>
    {
        // Without the press both events go to the old session.
        var untouched = await TwoPending(world);
        world.Open(connected: true);
        await untouched.Settle(2);
        Assert.Equal(2, world.Inbox().Count);
        Restart(world, untouched);
        world.Close();
        world.Notifications.Notes.Clear();

        var store = await TwoPending(world);
        Notices(world)[^1].Actions[^1].Run.Run();
        await Until(() => world.Launcher.Plans.Count > 0 && store.Launching.Count == 0);
        var plan = world.Launcher.Plans[0];
        Assert.DoesNotContain(Thread1, plan.LaunchLine);  // a new session
        Assert.Contains(Thread1, plan.PromptText);
        Assert.Contains("no live connection", plan.PromptText);
        Assert.Contains("pullping live retry", plan.PromptText);
        Assert.DoesNotContain("{lost_", plan.PromptText);
        Assert.Contains("PullPing automation \"Re-review\"", plan.PromptText);  // the rule's own prompt

        // The old session gets its connection back: neither event goes to it.
        world.Open(connected: true);
        await store.Settle(4);
        Assert.Empty(world.Inbox());
        Assert.Equal(Thread1, store.Saved().LinkFor(store.Pr().Ref)?.SessionID);

        // The new session links itself.
        world.Open(connected: true, conversation: "thread-2", pid: 600);
        store.MutateAutomationFile(x => x.SetLink(world.Link(store, "thread-2")));
        await store.Settle(4);
        Assert.Equal(["thread-2"], world.Inbox(600).Select(x => x.Conversation));  // once, into the new conversation
        Assert.Empty(world.Inbox());
        Assert.True(store.Saved().Deliveries.Count == 1, store.States());
        Assert.Single(world.Launcher.Plans);
    });

    [Fact]
    public void N14AWaitingEventHoldsDuringAPauseAndGoesWhenItsPullRequestIsMuted() => On(async world =>
    {
        var (store, r) = Linked(world);
        world.Open(connected: false);
        await Start(world, store, r, "rr1");
        Assert.Single(store.Saved().Deliveries);
        world.Close();  // its session closes
        store.Pause(world.Clock.Now.Plus(3600));
        await store.Settle(4);
        Assert.Empty(world.Launcher.Plans);  // nothing opens while paused
        Assert.Single(store.Saved().Deliveries);  // and it is kept
        store.Pause(null);
        store.Edit(x => x with { Muted = true });
        await store.Settle(4);
        Assert.Empty(world.Launcher.Plans);
        Assert.Empty(store.Saved().Deliveries);  // muted: dropped
        Assert.Contains(await store.Lines(), x => x.Contains("it is muted"));
    });

    [Fact]
    public void ATakeOverThatDoesNotStartGivesTheEventBack() => On(async world =>
    {
        var (store, r) = Linked(world);
        world.Open(connected: false);
        await Start(world, store, r, "rr1");
        await store.Settle(8);
        world.Launcher.Error = "no such app";
        Notices(world)[0].Actions[^1].Run.Run();
        await Until(() => world.Launcher.Plans.Count > 0 && !store.Following && store.Launching.Count == 0);
        await store.Settle(3);
        Assert.Null(store.Saved().Deliveries[0].TookOverAt);
        Assert.Single(world.Inbox());  // it waits for the old session again
    });

    /// <summary>New: a rule at its limit can still be handed to another session, and one that was turned off too: it is the run that was counted when its event came.</summary>
    [Fact]
    public void ATakeOverStartsPastTheLimit() => On(async world =>
    {
        var (store, r) = Linked(world, x => x.Automations = [x.Automations[0] with { MaxRunsPerPR = 1 }]);
        world.Open(connected: false);
        await Start(world, store, r, "rr1");
        await store.Settle(8);
        Notices(world)[0].Actions[^1].Run.Run();
        await Until(() => world.Launcher.Plans.Count > 0 && store.Launching.Count == 0);
        Assert.Empty(world.Failures);
        Assert.NotNull(store.Saved().Deliveries[0].TookOverAt);
    });

    /// <summary>The new session's `live retry`: a session that was told and never reads (a usage limit) is not "delivered".</summary>
    [Fact]
    public void RetryBelievesOnlyAReader() => On(async world =>
    {
        var (store, r) = Linked(world);
        var agent = world.Open(connected: true);
        await Start(world, store, r, "rr1");
        var told = world.Inbox()[0];
        Assert.NotNull(world.LiveOf().Take(told, "listener", agent, world.Clock.Now));
        store.MutateAutomationFile(x => x.Deliveries = [x.Deliveries[0] with { TookOverAt = world.Clock.Now }]);
        var desk = new DeliveryDesk(store.AutomationStore, store.LiveEnvironment, world.LiveOf());
        var waiting = store.Saved().Deliveries[0];
        Assert.IsType<DeliveryDesk.Reached.Unreachable>(await desk.Reach(waiting, true, true, world.Work, world.Work, _ => true, _ => Task.FromResult<string?>("no launch expected"), readLimit: 1));
        Assert.True(desk.TakeOver(waiting, world.Clock.Now));
        var late = LiveCLI.Run(["show", told.Id, "--any"], store.AutomationStore, store.LiveEnvironment, world.Clock.Now, world.Processes);
        Assert.Contains("another session handles this event now", late.Output);
        Assert.NotNull(store.Saved().Deliveries[0].TookOverAt);
    });

    [Fact]
    public void AHeadsUpGoesToTheConnectedSessionOnly() => On(async world =>
    {
        var (store, r) = Linked(world);
        var match = world.Match(store, r, "push");
        store.SendHeadsUps([match], [world.Open(connected: false)]);
        Assert.Empty(world.Inbox());
        store.SendHeadsUps([match], [world.Open(connected: true)]);
        var one = Assert.Single(world.Inbox());
        Assert.Equal("", one.Prompt);
        Assert.Contains("while your first review is not posted yet", one.Line);
        Assert.Equal(2, (await store.Lines()).Count);
    });

    [Fact]
    public void ALinkTakesItsSessionsName() => On(async world =>
    {
        var (store, _) = Linked(world);
        world.Open(connected: true);
        store.LookAtSessions();
        await Until(() => store.AutomationFile.Sessions[0].Name is not null);
        Assert.Equal("review of 12", store.Saved().Sessions[0].Name);
    });

    [Fact]
    public void ARuleTurnedOffDeliversNothingMore() => On(async world =>
    {
        var (store, r) = Linked(world);
        await Start(world, store, r, "rr1");
        store.EditRule(x => x with { Enabled = false });
        await store.Settle(3);
        Assert.Empty(world.Launcher.Plans);
        Assert.Empty(store.Saved().Deliveries);
    });

    /// <summary>New: the id of a notice is the same in every run of the app, and as on the Mac.</summary>
    [Fact]
    public void ANoticeKeepsItsId() => On(async world =>
    {
        var (store, r) = Linked(world);
        await Start(world, store, r, "rr1");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{PrID}|{Thread1}")).AsSpan(0, 16));
        Assert.Equal(hash, Store.NoticeID(store.Saved().Deliveries[0]).Upper().Replace("-", ""));
    });
}
