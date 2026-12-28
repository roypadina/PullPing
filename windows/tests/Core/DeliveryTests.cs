using System.Text;
using static PullPing.TestSupport;
using Action = PullPing.Delivery.Action;
using Facts = PullPing.Delivery.Facts;
using Failure = PullPing.Delivery.Failure;
using Notice = PullPing.Delivery.Notice;
using Outcome = PullPing.Delivery.Outcome;
using Button = PullPing.Delivery.Button;

namespace PullPing.Tests;

public sealed class DeliveryTests : IDisposable
{
    private readonly TestFolder folder = new();
    private static readonly Guid Rule = Guid.Parse("00000000-0000-0000-0000-0000000000AA");

    public void Dispose() => folder.Dispose();

    private LiveAgent Agent(string conversation = "conv-1", int pid = 7, bool asking = false) =>
        new("claude", pid, 100, conversation, folder["w"], T0, Asking: asking);

    private PendingDelivery Record(string e = "e1", string pr = "PR_1", string conversation = "conv-1", AgentKind agent = AgentKind.Claude, PendingDelivery.States? state = null)
    {
        var record = new PendingDelivery
        {
            RuleID = Rule, RuleName = "Re-review", PrID = pr, Url = "https://github.com/o/r/pull/12", Repo = "o/r", Number = 12,
            EventID = e, Label = "New commits", Actor = "ann", Head = "0123456789abcdef", Conversation = conversation, Agent = agent,
            Cwd = folder["code"], Prompt = "PullPing (Re-review): do it", CreatedAt = T0,
        };
        return state is null ? record : record with { State = state };
    }

    private static PendingDelivery.States Pushed => new PendingDelivery.States.Pushed(7, 100, T0);
    private Facts At(EventState e) => new() { Agent = Agent(), Receiver = Agent(), Connected = true, Event = e };
    private static EventState Taken(double after = 0) => new EventState.Taken("listen", T0.Plus(after));
    private SessionLink Link(string conversation) => new(new("o/r", 12), AgentKind.Claude, conversation, folder["new"], T0, "cli", "");

    private static ValueList<Action> Look(ref ValueList<PendingDelivery> list, int i, Facts f, double after, string run = "run") =>
        Delivery.Follow(list[i], ref list, f, run, T0.Plus(after))!.Value.Actions;

    private static ValueList<Action> Look(ref ValueList<PendingDelivery> list, Facts f, double after) => Look(ref list, 0, f, after);

    private static ValueList<Action> Look(PendingDelivery r, Facts f, double after)
    {
        ValueList<PendingDelivery> list = [r];
        return Look(ref list, f, after);
    }

    private static void Launch(ref ValueList<PendingDelivery> list, double after = 0)
    {
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.SecondLook, T0.Plus(after + 10))], Look(ref list, new(), after));
        Assert.Equal(new Action.Resume("run"), Look(ref list, new(), after + 10).LastOrDefault());
    }

    // Routing table
    [Fact]
    public void TestRoute()
    {
        var snapshot = new Snapshot(T0);
        Assert.Equal(new Route.Wait(Why.Starting, T0.Plus(5)), Delivery.RouteOf(snapshot with { LaunchedAt = T0.Plus(-20) }));
        Assert.Equal(new Route.Wait(Why.Starting, T0.Plus(2)), Delivery.RouteOf(snapshot with { LaunchedAt = T0.Plus(-88), RunningElsewhere = true }));
        Assert.Equal(new Route.Push(Agent(), true), Delivery.RouteOf(snapshot with { Agent = Agent(), Connected = true }));
        Assert.Equal(new Route.Push(Agent(), false), Delivery.RouteOf(snapshot with { Agent = Agent(), LaunchedAt = T0.Plus(-5) }));
        Assert.Equal(new Route.Wait(Why.NoConnection, T0.Plus(15)), Delivery.RouteOf(snapshot with { RunningElsewhere = true, NotRunningSince = T0.Plus(-60) }));
        Assert.Equal(new Route.Wait(Why.SecondLook, T0.Plus(10)), Delivery.RouteOf(snapshot));
        Assert.Equal(new Route.Wait(Why.SecondLook, T0.Plus(6)), Delivery.RouteOf(snapshot with { NotRunningSince = T0.Plus(-4) }));
        Assert.Equal(new Route.Resume(), Delivery.RouteOf(snapshot with { NotRunningSince = T0.Plus(-10) }));
        Assert.Equal(new Route.Wait(Why.SecondLook, T0.Plus(10)), Delivery.RouteOf(snapshot with { NotRunningSince = T0.Plus(-3600) }));
        Assert.Equal(new Route.Wait(Why.TakeOver, T0.Plus(840)), Delivery.RouteOf(snapshot with { Agent = Agent(), TookOverAt = T0.Plus(-60) }));
        Assert.Equal(new Route.Push(Agent(), false), Delivery.RouteOf(snapshot with { Agent = Agent(), TookOverAt = T0.Plus(-900) }));
    }

    // After a push
    [Fact]
    public void TestTakenThenRead()
    {
        ValueList<PendingDelivery> list = [Record()];
        Assert.Equal<ValueList<Action>>([new Action.Push(Agent())], Look(ref list, new Facts { Agent = Agent(), Connected = true }, after: 0));
        Assert.Equal(Pushed, list[0].State);
        Assert.Empty(Look(ref list, At(new EventState.Inbox()), after: 1));
        Assert.Equal<ValueList<Action>>([new Action.Log("sent to its session")], Look(ref list, At(Taken(2)), after: 3));
        Assert.Empty(Look(ref list, At(Taken(2)), after: 4));
        Assert.Equal<ValueList<Action>>([new Action.Log("read by its session"), new Action.Done(Outcome.Read)], Look(ref list, At(new EventState.Read()), after: 9));
        Assert.Empty(list);
    }

    [Fact]
    public void TestNoReader()
    {
        ValueList<PendingDelivery> list = [Record(state: Pushed)];
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.NoConnection, T0.Plus(60))], Look(ref list, At(new EventState.Inbox()) with { Connected = false }, after: 5));
        Assert.Empty(Look(ref list, At(new EventState.Inbox()), after: 14));
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.NoConnection, T0.Plus(60))], Look(ref list, At(new EventState.Inbox()), after: 15));
        Assert.Equal<ValueList<Action>>([new Action.ShowNotice(Notice.NoConnection)], Look(ref list, At(new EventState.Inbox()), after: 60));
        Assert.Empty(Look(ref list, At(new EventState.Inbox()), after: 90));
        Assert.Equal<ValueList<Action>>([new Action.Log("sent to its session"), new Action.ClearNotice()], Look(ref list, At(Taken(100)), after: 100));
    }

    [Fact]
    public void TestQuestionOpen()
    {
        ValueList<PendingDelivery> list = [Record(state: Pushed)];
        var asking = At(Taken()) with { Receiver = Agent(asking: true) };
        Assert.Equal<ValueList<Action>>([new Action.Log("sent to its session"), new Action.ShowNotice(Notice.Question)], Look(ref list, asking, after: 1));
        Assert.Empty(Look(ref list, asking, after: 4000));
        Assert.Equal<ValueList<Action>>([new Action.ClearNotice(), new Action.Log("read by its session"), new Action.Done(Outcome.Read)], Look(ref list, At(new EventState.Read()), after: 4001));
    }

    [Fact]
    public void TestRingOnceThenNotPickedUp()
    {
        ValueList<PendingDelivery> list = [Record(state: Pushed)];
        Assert.Equal<ValueList<Action>>([new Action.Log("sent to its session")], Look(ref list, At(Taken()), after: 299));
        Assert.Empty(Look(ref list, At(Taken()) with { Busy = true }, after: 300));
        Assert.Equal<ValueList<Action>>([new Action.Ring(Agent())], Look(ref list, At(Taken()), after: 300));
        Assert.Empty(Look(ref list, At(new EventState.Inbox()), after: 301));
        Assert.Empty(Look(ref list, At(Taken(301)), after: 600));
        Assert.Equal<ValueList<Action>>([new Action.ShowNotice(Notice.NotPickedUp)], Look(ref list, At(Taken(301)), after: 601));
        Assert.Empty(Look(ref list, At(Taken(301)), after: 5000));
        Assert.Equal<ValueList<Action>>([new Action.Log("sent to its session")], Look(Record(state: Pushed), At(Taken()) with { Repeated = true }, after: 400));
        Assert.Equal<ValueList<Action>>([new Action.Log("sent to its session"), new Action.ShowNotice(Notice.NotPickedUp)], Look(Record(state: Pushed), At(Taken()) with { Repeated = true }, after: 600));
    }

    [Fact]
    public void TestTakenUnreadAndAgentEnded()
    {
        foreach (var receiver in new LiveAgent?[] { null, Agent("conv-2") })
        {
            // Closed, or cleared in that window.
            ValueList<PendingDelivery> list = [Record(state: Pushed)];
            var first = list[0].Id;
            Assert.Equal<ValueList<Action>>([new Action.Log("sent to its session"), new Action.Log("not read by its session, trying again"), new Action.Wait(Why.SecondLook, T0.Plus(15))], Look(ref list, new Facts { Event = Taken(), Receiver = receiver }, after: 5));
            Assert.Equal(first + "-2", list[0].Id);
            Assert.Equal<ValueList<Action>>([new Action.Resume("run")], Look(ref list, new Facts(), after: 15));
        }
    }

    [Fact]
    public void TestUndeliveredAndAgentEndedOrMoved()
    {
        foreach (var receiver in new LiveAgent?[] { null, Agent("conv-2") })
        {
            ValueList<PendingDelivery> list = [Record(state: Pushed)];
            Assert.Equal<ValueList<Action>>([new Action.Withdraw(7)], Look(ref list, new Facts { Event = new EventState.Inbox(), Receiver = receiver }, after: 5));
            Assert.Equal(1, list[0].Attempt);
            Assert.Equal(new Action.Wait(Why.SecondLook, T0.Plus(15)), Look(ref list, new Facts { Event = new EventState.Withdrawn(), Receiver = receiver }, after: 5).LastOrDefault());
            Assert.Equal(2, list[0].Attempt);
        }
        Assert.Equal<ValueList<Action>>([new Action.Withdraw(7)], Look(Record(state: Pushed), At(new EventState.Inbox()) with { Link = Link("conv-9") }, after: 5));
    }

    [Fact]
    public void TestPushThatWasNeverWritten()
    {
        Assert.Empty(Look(Record(state: Pushed), At(new EventState.Unknown()), after: 4));
        Assert.Equal<ValueList<Action>>([new Action.Push(Agent())], Look(Record(state: Pushed), At(new EventState.Unknown()), after: 5));
    }

    // Resume
    [Fact]
    public void TestResumeConfirmed()
    {
        foreach (var up in new[] { new Facts { Agent = Agent(pid: 8) }, new Facts { RunningElsewhere = true }, new Facts { Exit = (0, 3) }, new Facts { Exit = (1, 20) } })
        {
            ValueList<PendingDelivery> list = [Record()];
            Launch(ref list);
            Assert.Equal<ValueList<Action>>([new Action.Wait(Why.Starting, T0.Plus(17))], Look(ref list, new Facts(), after: 12));
            Assert.Equal<ValueList<Action>>([new Action.Log("resumed"), new Action.Done(Outcome.Resumed)], Look(ref list, up, after: 14));
            Assert.Empty(list);
        }
    }

    [Fact]
    public void TestResumeFails()
    {
        (Facts Facts, double After, Failure Why)[] cases = [
            (new Facts { LaunchError = "no such app" }, 11, new Failure.Command("no such app")), (new Facts { Exit = (1, 2) }, 13, new Failure.EndedAtOnce(1)),
            (new Facts { PluginKnown = true }, 100, new Failure.NoSign())];
        foreach (var (f, after, why) in cases)
        {
            ValueList<PendingDelivery> list = [Record()];
            Launch(ref list);
            Assert.Equal<ValueList<Action>>([new Action.Failed(why), new Action.ShowNotice(Notice.NotResumed)], Look(ref list, f, after: after));
            foreach (var later in new[] { 120.0, 140, 9000 })
                Assert.Empty(Look(ref list, new Facts(), after: later));
            if (why is Failure.NoSign)
            {
                var late = list;
                Assert.Equal<ValueList<Action>>([new Action.ClearNotice(), new Action.Log("resumed, late"), new Action.Done(Outcome.Resumed)], Look(ref late, new Facts { Agent = Agent() }, after: 9001));
            }
            Assert.Equal<ValueList<Action>>([new Action.Push(Agent())], Look(ref list, new Facts { Agent = Agent(), Exit = (129, 95) }, after: 9001));
        }
    }

    [Fact]
    public void TestNoSignProvesNothingWithoutThePlugin()
    {
        foreach (var (kind, known) in new[] { (AgentKind.Claude, false), (AgentKind.Codex, true) })
        {
            ValueList<PendingDelivery> list = [Record(agent: kind)];
            Launch(ref list);
            Assert.Equal<ValueList<Action>>([new Action.Wait(Why.Starting, T0.Plus(100))], Look(ref list, new Facts { PluginKnown = known }, after: 99));
            Assert.Equal<ValueList<Action>>([new Action.Log("started, not confirmed"), new Action.Done(Outcome.Unconfirmed)], Look(ref list, new Facts { PluginKnown = known }, after: 100));
        }
    }

    /// Only the event that is in the late window's prompt came with it.
    [Fact]
    public void TestALateWindowCarriesItsOwnEventOnly()
    {
        ValueList<PendingDelivery> list = [Record("e1"), Record("e2")];
        Launch(ref list);
        Assert.Equal<ValueList<Action>>([new Action.Failed(new Failure.NoSign()), new Action.ShowNotice(Notice.NotResumed)], Look(ref list, new Facts { PluginKnown = true }, after: 100));
        Assert.Equal<ValueList<Action>>([new Action.ShowNotice(Notice.NotResumed)], Look(ref list, 1, new Facts(), after: 101));
        var up = new Facts { Agent = Agent() };
        Assert.Equal<ValueList<Action>>([new Action.Push(Agent())], Look(ref list, 1, up, after: 130));
        Assert.Equal<ValueList<Action>>([new Action.ClearNotice(), new Action.Log("resumed, late"), new Action.Done(Outcome.Resumed)], Look(ref list, 0, up, after: 131));
        // One that came later opens no second window while the first may still come up.
        ValueList<PendingDelivery> later = [Record("e3")];
        Assert.Equal<ValueList<Action>>([new Action.ShowNotice(Notice.NotResumed)], Look(ref later, new Facts { LaunchOpen = true }, after: 200));
        // Retry neither: its process is there.
        ValueList<PendingDelivery> one = [Record("e1")];
        Launch(ref one);
        _ = Look(ref one, new Facts { PluginKnown = true }, after: 100);
        Assert.Equal<ValueList<Action>>([new Action.ShowNotice(Notice.NotResumed)], Delivery.Retry(one[0], ref one, new Facts { RunningElsewhere = true }, runID: "r", T0.Plus(110))?.Actions);
        Assert.Equal(new Action.Done(Outcome.Resumed), Look(ref one, up, after: 120).LastOrDefault());
    }

    [Fact]
    public void TestRetry()
    {
        ValueList<PendingDelivery> list = [Record()];
        list = list.SetItem(0, list[0] with { Failure = new Failure.NoSign(), Notice = Notice.NotResumed, NotRunningSince = T0 });
        Assert.Equal<ValueList<Action>>([new Action.Resume("again")], Delivery.Retry(list[0], ref list, new Facts(), runID: "again", T0.Plus(30))?.Actions);
        list = [Record(state: Pushed)];
        Assert.Equal<ValueList<Action>>([new Action.Ring(Agent())], Delivery.Retry(list[0], ref list, At(Taken()), runID: "r", T0.Plus(30))?.Actions);
        Assert.Equal(Record().Id, list[0].Id);
        Assert.Equal<ValueList<Action>>([new Action.Log("sent to its session")], Delivery.Retry(list[0], ref list, At(Taken()), runID: "r", T0.Plus(40))?.Actions);
        Assert.Null(Delivery.Retry(Record(), ref list, new Facts(), runID: "r", T0));
    }

    [Fact]
    public void TestAProcessStartedForTheConversationCountsAsOpen()
    {
        var env = folder.Env(("PULLPING_LIVE_DIR", folder["live"]));
        var processes = new FakeProcesses();
        var id = Guid.NewGuid().Lower();
        Assert.False(DeliveryDesk.Running(id, AgentKind.Claude, env, T0, processes));
        processes.Add(5, "sh", arguments: ["sh", "-c", $"sleep 20 # {id}"]);
        Assert.False(DeliveryDesk.Running(id, AgentKind.Claude, env, T0, processes));
        var agent = processes.Add(6, "claude", started: T0, arguments: ["claude", "--resume", id]);
        Assert.True(DeliveryDesk.Running(id, AgentKind.Claude, env, T0, processes));
        Assert.True(DeliveryDesk.Running(id, AgentKind.Codex, env, T0, processes));
        var live = new Live(Live.DirectoryOf(env), processes);
        live.Register(new("claude", agent.Pid, agent.StartedAt.ToUnixTimeSeconds(), "other", folder.Path, T0));
        Assert.False(DeliveryDesk.Running(id, AgentKind.Claude, env, T0, processes));
    }

    // Another session
    [Fact]
    public void TestTakeOver()
    {
        ValueList<PendingDelivery> list = [Record("e1"), Record("e2"), Record("e3", pr: "PR_2")];
        list = list.SetItem(0, list[0] with { TookOverAt = T0 });
        var old = new Facts { Agent = Agent(), Link = Link("conv-1") };
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.TakeOver, T0.Plus(900))], Look(ref list, 0, old, after: 60));
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.TakeOver, T0.Plus(900))], Look(ref list, 1, old, after: 60));
        Assert.Equal<ValueList<Action>>([new Action.Push(Agent())], Look(ref list, 2, new Facts { Agent = Agent() }, after: 60));
        var moved = new Facts { Agent = Agent(), Link = Link("conv-9") };
        Assert.Equal<ValueList<Action>>([new Action.Log("another session is linked now"), new Action.Wait(Why.SecondLook, T0.Plus(70))], Look(ref list, 1, moved, after: 70));
        Assert.Equal<string[]>(["conv-9", folder["new"]], new[] { list[1].Conversation, list[1].Cwd });
        Assert.Equal<ValueList<Action>>([new Action.Log("another session took over"), new Action.Done(Outcome.TookOver)], Look(ref list, 0, moved, after: 70));

        var late = Record();
        late = late with { TookOverAt = T0 };
        Assert.Equal<ValueList<Action>>([new Action.Log("the new session did not link itself in 15 minutes"), new Action.Done(Outcome.TookOver)], Look(late, old, after: 900));
        late = late with { State = Pushed };
        Assert.Equal<ValueList<Action>>([new Action.Withdraw(7)], Look(late, At(new EventState.Inbox()), after: 5));
        list = [late];
        Assert.Equal(new Action.Push(Agent()), Delivery.Retry(late, ref list, At(new EventState.Withdrawn()), runID: "r", T0.Plus(9))?.Actions.LastOrDefault());
    }

    // Once only
    [Fact]
    public void TestAnEventIsDeliveredOnce()
    {
        ValueList<PendingDelivery> list = [];
        Assert.True(Delivery.Add(Record(), ref list));
        Assert.False(Delivery.Add(Record(), ref list));
        list = list.SetItem(0, list[0] with { Attempt = 2 });
        Assert.False(Delivery.Add(Record(), ref list));
        Assert.True(Delivery.Add(Record("e2"), ref list));
        list = [Record()];
        var open = new Facts { Agent = Agent(), Connected = true };
        Assert.Equal<ValueList<Action>>([new Action.Push(Agent())], Look(ref list, open, after: 0));
        Assert.Null(Delivery.Follow(Record(), ref list, open, runID: "r", T0));
        Assert.Equal(Pushed, list[0].State);
    }

    [Fact]
    public void Test_N02_anOpenConversationIsNeverResumedAndAClosedOneOnlyAfterASecondLook()
    {

        foreach (var open in new[] { new Facts { Agent = Agent() }, new Facts { Agent = Agent(asking: true), Connected = true }, new Facts { RunningElsewhere = true } })
        {
            for (var after = 0; after < 86_400; after += 600)
            {
                var r = Record();
                r = r with { NotRunningSince = T0.Plus(after - 30) };
                Assert.DoesNotContain(new Action.Resume("run"), Look(r, open, after: after));
            }
        }
        // Open without a registration: it waits.
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.NoConnection, T0.Plus(15))], Look(Record(), new Facts { RunningElsewhere = true }, after: 0));
        // Gone: looked at twice, 10 seconds apart.
        ValueList<PendingDelivery> list = [Record("e1"), Record("e2", pr: "PR_2")];
        foreach (var after in new[] { 0.0, 9, 10 })
        {
            var actions = Look(ref list, 0, new Facts(), after: after);
            Assert.Equal(after == 10, actions.Contains(new Action.Resume("run")));
        }
        // A second event of the same conversation starts no second resume.
        list = list.SetItem(1, list[1] with { NotRunningSince = T0 });
        var second = Look(ref list, 1, new Facts(), after: 11, run: "other");
        Assert.DoesNotContain(new Action.Resume("other"), second);
    }

    [Fact]
    public void TestOneResumeAtATime()
    {
        ValueList<PendingDelivery> list = [Record("e1"), Record("e2", pr: "PR_2")];
        Launch(ref list);
        list = list.SetItem(1, list[1] with { NotRunningSince = T0 });
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.Starting, T0.Plus(16))], Look(ref list, 1, new Facts(), after: 11));
        Assert.Null(Delivery.Follow(Record(), ref list, new Facts(), runID: "other", T0.Plus(11)));
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.Starting, T0.Plus(16))], Look(ref list, 0, new Facts(), after: 11, run: "other"));
        Assert.Equal(new Action.Failed(new Failure.EndedAtOnce(1)), Look(ref list, 0, new Facts { Exit = (1, 2) }, after: 13).FirstOrDefault());
        Assert.Equal<ValueList<Action>>([new Action.ShowNotice(Notice.NotResumed)], Look(ref list, 1, new Facts(), after: 30));
        list = [Record("e1"), Record("e2")];
        Launch(ref list);
        list = list.SetItem(1, list[1] with { NotRunningSince = T0 });
        Assert.Equal(new Action.Done(Outcome.Resumed), Look(ref list, 0, new Facts { Agent = Agent() }, after: 12).LastOrDefault());
        Assert.Null(list[0].NotRunningSince);
        Assert.Equal<ValueList<Action>>([new Action.Push(Agent())], Look(ref list, 0, new Facts { Agent = Agent() }, after: 13));
    }

    [Fact]
    public void TestAWaitingEventIsNeverDroppedWithoutGivingUp()
    {
        ValueList<PendingDelivery> list = [Record()];
        for (var after = 0; after < 86_400; after += 30)
        {
            _ = Look(ref list, new Facts { RunningElsewhere = true }, after: after);
            Assert.Single(list);
        }
        Assert.Equal<ValueList<Action>>([new Action.ShowNotice(Notice.GaveUp), new Action.Log("not delivered, PullPing stopped trying"), new Action.GiveUp()], Look(ref list, new Facts { RunningElsewhere = true }, after: 86_400));
        Assert.Empty(list);
        list = [Record(state: Pushed)];
        Assert.Equal<ValueList<Action>>([new Action.Withdraw(7)], Look(ref list, At(new EventState.Inbox()), after: 86_400));
        Assert.Equal(new Action.GiveUp(), Look(ref list, At(new EventState.Withdrawn()), after: 86_401).LastOrDefault());
        Assert.Equal(new Action.GiveUp(), Look(Record(state: Pushed), At(Taken()), after: 86_400).LastOrDefault());
    }

    [Fact]
    public void TestSecondTryOnlyWhenUnreadAndGone()
    {
        foreach (var f in new[] { At(new EventState.Inbox()), At(Taken()), At(new EventState.Unknown()), At(Taken()) with { Repeated = true }, At(Taken()) with { Receiver = Agent(asking: true) } })
        {
            ValueList<PendingDelivery> list = [Record(state: Pushed)];
            for (var after = 0; after < 80_000; after += 100)
                _ = Look(ref list, f, after: after);
            Assert.Equal<IEnumerable<int>>([1], list.Select(x => x.Attempt));
        }
        Assert.Equal(new Action.Done(Outcome.Read), Look(Record(state: Pushed), new Facts { Event = new EventState.Read() }, after: 5).LastOrDefault());
        var last = Record(state: Pushed);
        last = last with { Attempt = 9 };
        Assert.Equal(new Action.GiveUp(), Look(last, new Facts { Event = new EventState.Withdrawn() }, after: 5).LastOrDefault());
    }

    // State table (section 6): the first action for each state, twice where a second look decides
    [Fact]
    public void Test_N01_everyRowOfTheRoutingTableAndOfTheAfterPushTablePicksOneAction()
    {
        Facts Connected(LiveAgent a) => new() { Agent = a, Connected = true };
        ValueList<Action> push = [new Action.Push(Agent())];
        Assert.Equal(push, Look(Record(), Connected(Agent()), after: 0));
        Assert.Equal(push, Look(Record(), new Facts { Agent = Agent(), Connected = true, Busy = true }, after: 0));
        Assert.Equal<ValueList<Action>>([new Action.Push(Agent(asking: true))], Look(Record(), Connected(Agent(asking: true)), after: 0));
        Assert.Equal(push, Look(Record(), new Facts { Agent = Agent() }, after: 0));
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.NoConnection, T0.Plus(15))], Look(Record(), new Facts { RunningElsewhere = true }, after: 0));
        Assert.Equal(new Action.ShowNotice(Notice.NoConnection), Look(Record(), new Facts { RunningElsewhere = true }, after: 60).FirstOrDefault());
        ValueList<PendingDelivery> list = [Record()];
        Launch(ref list); // closed, slept; `/clear` in its window
        list = [Record()];
        Assert.Equal<ValueList<Action>>([new Action.Wait(Why.SecondLook, T0.Plus(10))], Look(ref list, new Facts(), after: 0));
        Assert.Equal<ValueList<Action>>([new Action.Push(Agent(pid: 8))], Look(ref list, Connected(Agent(pid: 8)), after: 10));
        list = [Record("e1"), Record("e2", pr: "PR_2")];
        Assert.Equal<ValueList<Action>[]>([push, push], new[] { Look(ref list, 0, Connected(Agent()), after: 0), Look(ref list, 1, Connected(Agent()), after: 0) });

        // After a push: one row per action.
        Action sent = new Action.Log("sent to its session");
        (string Name, Facts Facts, double After, ValueList<Action> Want)[] rows = [
            ("wait: no listener", At(new EventState.Inbox()) with { Connected = false }, 5, [new Action.Wait(Why.NoConnection, T0.Plus(60))]),
            ("ring once more: told, unread, idle 5 minutes", At(Taken()), 300, [sent, new Action.Ring(Agent())]),
            ("take back: another session is linked", At(new EventState.Inbox()) with { Link = Link("conv-9") }, 5, [new Action.Withdraw(7)]),
            ("take back: 24 hours, still in the inbox", At(new EventState.Inbox()), 86_400, [new Action.Withdraw(7)]),
        ];

        foreach (var (_, f, after, want) in rows)
        {
            var got = Look(Record(state: Pushed), f, after: after);
            Assert.Equal(want, got);
        }
        Assert.Equal(new Action.GiveUp(), Look(Record(state: Pushed), At(Taken()), after: 86_400).LastOrDefault());
        // The event id is stable; a second try has another one.
        list = [Record(state: Pushed)];
        var id = list[0].Id;
        Assert.Equal(id, Record().Id);
        _ = Look(ref list, new Facts { Event = new EventState.Withdrawn() }, after: 5);
        Assert.Equal(id + "-2", list.FirstOrDefault()?.Id);
    }

    // Saved
    [Fact]
    public void TestAStateComparesEqualAfterASave()
    {
        ValueList<PendingDelivery> list = [Record()];
        Assert.NotNull(Delivery.Follow(list[0], ref list, new() { Agent = Agent() }, "r", T0.Plus(0.7)));
        var store = new AutomationStore(folder["rules.json"]);
        store.Mutate(file => { file.Deliveries = list; return true; });
        Assert.Equal(list, store.Load().Deliveries);
    }

    [Fact]
    public void TestSavedAndReadBack()
    {
        var full = Record(state: Pushed) with
        { Failure = new Failure.EndedAtOnce(2), Notice = Notice.Question, TookOverAt = T0, Repeated = true, Target = "console" };
        var file = new AutomationFile { Deliveries = [Record(), full, Record(state: new PendingDelivery.States.Launched("r", T0))] };
        var data = AutomationStore.Encode(file);
        Assert.Equal(file.Deliveries, AutomationStore.Decode(data).Deliveries);
        var newer = Encoding.UTF8.GetString(data).Replace("\"launched\"", "\"teleported\"", StringComparison.Ordinal);
        var read = AutomationStore.Decode(Encoding.UTF8.GetBytes(newer));
        Assert.Equal<ValueList<PendingDelivery>>([Record(), full], read.Deliveries);
        Assert.Contains("teleported", Encoding.UTF8.GetString(AutomationStore.Encode(read)));
    }

    // Texts
    [Fact]
    public void TestEventID()
    {
        var id = Delivery.EventIDOf(Rule, "PR_1", "e1", 1);
        Assert.Matches(@"\App-[0-9a-f]{12}\z", id);
        Assert.Equal(Delivery.EventIDOf(Rule, "PR_1", "e1", 1), id);
        Assert.Equal(id + "-2", Delivery.EventIDOf(Rule, "PR_1", "e1", 2));
        Assert.Equal(id + "-9", Delivery.EventIDOf(Rule, "PR_1", "e1", 12));
        Assert.NotEqual(Delivery.EventIDOf(Rule, "a|b", "c", 1), Delivery.EventIDOf(Rule, "a", "b|c", 1));
    }

    [Fact]
    public void TestLines()
    {
        var r = Record();
        Assert.Equal("PullPing (Re-review): New commits by @ann on https://github.com/o/r/pull/12 (o/r #12), newest commit 0123456789ab. "
            + $"Run `pullping live show {r.Id}` now and follow what it prints.", r.LiveEvent.Line);
        Assert.Equal("PullPing: New commits by @ann on https://github.com/o/r/pull/12 "
            + "while your first review is not posted yet. Newest commit 0123456789ab. No new instructions: take it into account and review the newest commit.", Delivery.HeadsUp("New commits", "ann", r.Url, r.Head));
        var lineText = Delivery.Line(rule: "a\nb\u001B[2J" + new string('x', 900), label: "New\ncommits", actor: "ann\r\n", url: r.Url + new string('y', 900),
                                 repo: "o/r", number: 12, head: "", id: "pp-0123456789ab-2");
        Assert.StartsWith("PullPing (a b", lineText);
        Assert.EndsWith(". Run `pullping live show pp-0123456789ab-2` now and follow what it prints.", lineText);
        Assert.InRange(Text.Count(lineText), 0, 600);
        Assert.DoesNotContain(lineText, c => c < 0x20);
    }

    [Fact]
    public void TestNoticeTexts()
    {
        var r = Record() with { Name = "Review 12", Failure = new Failure.EndedAtOnce(1) };
        const string place = "process 7 (claude.exe)";
        Delivery.NoticeText NoticeFor(Notice n, bool canShow = true) => Delivery.TextFor(n, r, place, canShow, folder.Path);
        Assert.Equal(new Delivery.NoticeText("o/r #12: New commits by @ann", $"Session \"Review 12\" · ~{Path.DirectorySeparatorChar}code · id conv-1 · {place}",
            "Delivered. That session has a question open for you; it reads this right after you answer.", [Button.ShowSession, Button.Dismiss]), NoticeFor(Notice.Question));
        Assert.Equal<ValueList<Button>>([Button.Retry, Button.ShowSession, Button.CopyResumeCommand, Button.AnotherSession], NoticeFor(Notice.NoConnection).Buttons);
        Assert.Equal<ValueList<Button>>([Button.Retry, Button.CopyResumeCommand, Button.AnotherSession], NoticeFor(Notice.NoConnection, false).Buttons);
        Assert.StartsWith("Could not reach it: the session is open but has no live connection", NoticeFor(Notice.NoConnection).Text);
        Assert.Equal("Could not reach it and could not resume it: the agent ended at once (exit code 1): "
            + "the conversation may no longer exist on this PC, or the agent is signed out or at a limit.", NoticeFor(Notice.NotResumed).Text);
        Assert.Equal<ValueList<Button>>([Button.Retry, Button.ResumeSession, Button.CopyResumeCommand, Button.AnotherSession], NoticeFor(Notice.NotResumed).Buttons);
        Assert.Equal<ValueList<Button>>([Button.Retry, Button.ShowSession, Button.AnotherSession], NoticeFor(Notice.NotPickedUp).Buttons);
        Assert.Equal<ValueList<Button>>([Button.ResumeSession, Button.CopyResumeCommand, Button.AnotherSession, Button.Dismiss], NoticeFor(Notice.GaveUp).Buttons);
        using var other = new TestFolder();
        r = r with { Name = null, Cwd = other["code"] };
        Assert.Equal($"Session · {other["code"]} · id conv-1", Delivery.TextFor(Notice.GaveUp, r, null, false, folder.Path).Session);
    }
}
