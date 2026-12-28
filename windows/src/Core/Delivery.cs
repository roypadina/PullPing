using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>
/// One event for a linked conversation, in `automations.json` (`deliveries`) from the moment it has to be delivered until it is read,
/// its resume is confirmed, or it is given up. `Delivery.Follow` moves it on.
/// </summary>
internal sealed partial record PendingDelivery
{
    /// <summary>Stored as Swift writes an enum with values: `{"waiting":{"since":…}}`. (Swift's `PendingDelivery.State`.)</summary>
    internal abstract record States
    {
        internal sealed record Waiting(DateTimeOffset Since) : States;
        internal sealed record Pushed(int Pid, double Started, DateTimeOffset At) : States;
        /// <summary>Saved before the launch command runs, so no second process starts the same conversation.</summary>
        internal sealed record Launched(string RunID, DateTimeOffset At) : States;

        internal static States FromJson(JsonNode? node)
        {
            var (key, o) = Delivery.OneCase(node);
            return key switch
            {
                "waiting" => new Waiting(o.Need("since", Json.IsoDate)),
                "pushed" => new Pushed(o.Need("pid", Json.Int), o.Need("started", Json.Double), o.Need("at", Json.IsoDate)),
                "launched" => new Launched(o.Need("runID", Json.Text), o.Need("at", Json.IsoDate)),
                _ => throw new DecodeException("unknown state"),
            };
        }

        internal JsonObject ToJson() => this switch
        {
            Waiting x => Json.Object(("waiting", Json.Object(("since", x.Since.Iso())))),
            Pushed x => Json.Object(("pushed", Json.Object(("pid", x.Pid), ("started", x.Started), ("at", x.At.Iso())))),
            Launched x => Json.Object(("launched", Json.Object(("runID", x.RunID), ("at", x.At.Iso())))),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>`Automation.HandlerID` for Handle with Agent and `session resume`</summary>
    internal required Guid RuleID { get; init; }
    internal required string RuleName { get; init; }
    /// <summary>TrackedPR.Id</summary>
    internal required string PrID { get; init; }
    internal required string Url { get; init; }
    internal required string Repo { get; init; }
    internal required int Number { get; init; }
    /// <summary>PREvent.Id, or "manual:&lt;ISO date&gt;"</summary>
    internal required string EventID { get; init; }
    internal required string Label { get; init; }
    internal required string Actor { get; init; }
    internal required string Head { get; init; }
    internal required string Conversation { get; init; }
    internal required AgentKind Agent { get; init; }
    internal required string Cwd { get; init; }
    /// <summary>Rendered when the event came: a push and a resume say the same, also when a hook is gone or a rule changed since.</summary>
    internal required string Prompt { get; init; }
    /// <summary>Whole seconds, and `State` starts as waiting since then, unless it is set too.</summary>
    internal required DateTimeOffset CreatedAt { get; init { field = value.WholeSecond(); State ??= new States.Waiting(field); } }
    internal int Attempt { get; init; } = 1;
    internal States State { get => field!; init; }
    internal string? Name { get; init; }
    /// <summary>What a resume needs beside the prompt: the rule's own agent command, the `LaunchTarget.Id`, and whether it shows.</summary>
    internal string? AgentCommand { get; init; }
    internal string? Target { get; init; }
    internal OpenFocus? Focus { get; init; }
    /// <summary>Renders the rule's prompt anew for another session; null for a manual run.</summary>
    internal PREvent? Event { get; init; }
    /// <summary>Another session was started with this event; `State` stays what it was, for Retry.</summary>
    internal DateTimeOffset? TookOverAt { get; init; }
    /// <summary>Why the last resume failed: no other one starts until Retry.</summary>
    internal Delivery.Failure? Failure { get; init; }
    /// <summary>The notice shown last.</summary>
    internal Delivery.Notice? Notice { get; init; }
    internal DateTimeOffset? NotRunningSince { get; init; }
    /// <summary>First delivered at, for this attempt.</summary>
    internal DateTimeOffset? TakenAt { get; init; }
    internal bool? Repeated { get; init; }
    /// <summary>The last resume's run id: its exit file tells whether that window still holds the agent.</summary>
    internal string? RunID { get; init; }
    /// <summary>Its rule's `Limit.HoursWaiting` when the event came: given up after that. null: saved by 0.17, 24.</summary>
    internal int? Hours { get; init; }

    internal DateTimeOffset GiveUpAt => CreatedAt.Plus((Hours ?? Limit.HoursWaiting.BuiltIn) * 3600.0);
    internal string HoursWords => Limit.HoursWaiting.Words(Hours ?? Limit.HoursWaiting.BuiltIn);
    internal PRRef Ref => new(Repo, Number, Url);

    /// <summary>A new try of one PullPing gave up on. (Swift's `reopen`.)</summary>
    internal PendingDelivery Reopened(DateTimeOffset now) => this with
    {
        CreatedAt = now, Attempt = Math.Min(Attempt + 1, 9), State = new States.Waiting(now.WholeSecond()),
        TookOverAt = null, Failure = null, Notice = null, NotRunningSince = null, TakenAt = null, Repeated = null,
    };

    /// <summary>The id in the live folder; another one for each attempt.</summary>
    internal string Id => Delivery.EventIDOf(RuleID, PrID, EventID, Attempt);

    internal LiveEvent LiveEvent => new(Id, Conversation, Url, Delivery.Line(RuleName, Label, Actor, Url, Repo, Number, Head, Id), Prompt, CreatedAt);

    internal static PendingDelivery FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new()
        {
            RuleID = o.Need("ruleID", Json.Guid), RuleName = o.Need("ruleName", Json.Text), PrID = o.Need("prID", Json.Text), Url = o.Need("url", Json.Text), Repo = o.Need("repo", Json.Text),
            Number = o.Need("number", Json.Int), EventID = o.Need("eventID", Json.Text), Label = o.Need("label", Json.Text), Actor = o.Need("actor", Json.Text), Head = o.Need("head", Json.Text),
            Conversation = o.Need("conversation", Json.Text), Agent = o.Need("agent", Json.Word<AgentKind>), Cwd = o.Need("cwd", Json.Text), Prompt = o.Need("prompt", Json.Text),
            CreatedAt = o.Need("createdAt", Json.IsoDate), Attempt = o.Need("attempt", Json.Int), State = o.Need("state", States.FromJson), Name = o.Read("name", Json.Text),
            AgentCommand = o.Read("agentCommand", Json.Text), Target = o.Read("target", Json.Text), Focus = o.Read("focus", Json.Word<OpenFocus>), Event = o.Read("event", PREvent.FromJson),
            TookOverAt = o.Read("tookOverAt", Json.IsoDate), Failure = o.Read("failure", Delivery.Failure.FromJson), Notice = o.Read("notice", Json.Word<Delivery.Notice>),
            NotRunningSince = o.Read("notRunningSince", Json.IsoDate), TakenAt = o.Read("takenAt", Json.IsoDate), Repeated = o.Read("repeated", Json.Flag), RunID = o.Read("runID", Json.Text),
            Hours = o.Read("hours", Json.Int),
        };
    }

    internal JsonObject ToJson() => Json.Object(("ruleID", RuleID.Upper()), ("ruleName", RuleName), ("prID", PrID), ("url", Url), ("repo", Repo), ("number", Number), ("eventID", EventID), ("label", Label),
        ("actor", Actor), ("head", Head), ("conversation", Conversation), ("agent", Agent.Raw()), ("cwd", Cwd), ("prompt", Prompt), ("createdAt", CreatedAt.Iso()), ("attempt", Attempt),
        ("state", State.ToJson()), ("name", Name), ("agentCommand", AgentCommand), ("target", Target), ("focus", Focus?.Raw()), ("event", Event?.ToJson()), ("tookOverAt", TookOverAt?.Iso()),
        ("failure", Failure?.ToJson()), ("notice", Notice?.Raw()), ("notRunningSince", NotRunningSince?.Iso()), ("takenAt", TakenAt?.Iso()), ("repeated", Repeated), ("runID", RunID), ("hours", Hours));
}

/// <summary>What the router sees of one conversation at one moment.</summary>
/// <param name="Agent">The live process that holds the conversation (`Live.AgentHolding`).</param>
/// <param name="RunningElsewhere">Not registered, but the agent's own files show it running.</param>
/// <param name="LaunchedAt">PullPing started a resume of it that is neither confirmed nor failed.</param>
internal sealed record Snapshot(DateTimeOffset Now, LiveAgent? Agent = null, bool Connected = false, bool RunningElsewhere = false, DateTimeOffset? LaunchedAt = null,
    DateTimeOffset? NotRunningSince = null, DateTimeOffset? TookOverAt = null);

internal enum Why { Starting, SecondLook, NoConnection, TakeOver }

internal abstract record Route
{
    /// <summary>Not connected: written all the same, the Stop hook hands it over at the next turn end.</summary>
    internal sealed record Push(LiveAgent To, bool Connected) : Route;
    internal sealed record Resume : Route;
    internal sealed record Wait(Why Why, DateTimeOffset Until) : Route;
}

/// <summary>Where the events for a linked conversation go. Pure: the caller reads the facts, saves the list and executes the actions.</summary>
internal static partial class Delivery
{
    /// <summary>Seconds.</summary>
    internal const double StartLimit = 90, SecondLook = 10, TakeOverLimit = 15 * 60;

    internal enum Notice { Question, NoConnection, NotResumed, NotPickedUp, GaveUp }

    /// <summary>Stored as Swift writes an enum with values: `{"command":{"_0":"text"}}`, `{"endedAtOnce":{"code":1}}`, `{"noSign":{}}`.</summary>
    internal abstract record Failure
    {
        internal sealed record Command(string Error) : Failure;
        internal sealed record EndedAtOnce(int Code) : Failure;
        internal sealed record NoSign : Failure;

        internal static Failure FromJson(JsonNode? node)
        {
            var (key, o) = OneCase(node);
            return key switch
            {
                "command" => new Command(o.Need("_0", Json.Text)),
                "endedAtOnce" => new EndedAtOnce(o.Need("code", Json.Int)),
                "noSign" => new NoSign(),
                _ => throw new DecodeException("unknown failure"),
            };
        }

        internal JsonObject ToJson() => this switch
        {
            Command x => Json.Object(("command", Json.Object(("_0", x.Error)))),
            EndedAtOnce x => Json.Object(("endedAtOnce", Json.Object(("code", x.Code)))),
            _ => Json.Object(("noSign", new JsonObject())),
        };
    }

    /// <summary>An enum with values has exactly one key.</summary>
    internal static (string Key, JsonObject Values) OneCase(JsonNode? node) =>
        Json.Object(node) is { Count: 1 } o ? (o.First().Key, Json.Object(o.First().Value)) : throw new DecodeException("expected one case");

    internal enum Outcome { Read, Resumed, Unconfirmed, TookOver }

    internal abstract record Action
    {
        /// <summary>`Live.Push` of the record's `LiveEvent`. It throws when that id was delivered already: then there is nothing to do.</summary>
        internal sealed record Push(LiveAgent Agent) : Action;
        /// <summary>The same event once more, with `Again`.</summary>
        internal sealed record Ring(LiveAgent Agent) : Action;
        /// <summary>`Live.Withdraw`. The next look sees whether it won, and routes again.</summary>
        internal sealed record Withdraw(int Pid) : Action;
        /// <summary>Launch the resume with this run id. Its result comes back as `Facts.LaunchError` or `Facts.Exit`.</summary>
        internal sealed record Resume(string RunID) : Action;
        internal sealed record Wait(Why Why, DateTimeOffset Until) : Action;
        internal sealed record ShowNotice(Notice Notice) : Action;
        internal sealed record ClearNotice : Action;
        internal sealed record Log(string Text) : Action;
        /// <summary>Counts as a failed start of the rule.</summary>
        internal sealed record Failed(Failure Failure) : Action;
        /// <summary>The record is gone from the list.</summary>
        internal sealed record Done(Outcome Outcome) : Action;
        internal sealed record GiveUp : Action;
    }

    internal sealed record Facts
    {
        /// <summary>The live process that holds the record's conversation.</summary>
        internal LiveAgent? Agent { get; init; }
        internal bool RunningElsewhere { get; init; }
        /// <summary>Pushed: the live process with that pid and start time, whatever it holds now; null = it ended.</summary>
        internal LiveAgent? Receiver { get; init; }
        /// <summary>Of the receiver when pushed, else of `Agent`. Unknown counts as not busy.</summary>
        internal bool Connected { get; init; }
        internal bool Busy { get; init; }
        /// <summary>Pushed: `Live.State` of the record's id, and whether the Stop hook repeated it.</summary>
        internal EventState Event { get; init; } = new EventState.Unknown();
        internal bool Repeated { get; init; }
        /// <summary>The pull request's link now; null when the run names a session of its own.</summary>
        internal SessionLink? Link { get; init; }
        /// <summary>The last resume: the launch command's error, and the exit file.</summary>
        internal string? LaunchError { get; init; }
        internal (int Code, double Seconds)? Exit { get; init; }
        /// <summary>Another delivery's resume of this conversation gave no sign, and its window has not reported an end: it may still come up.</summary>
        internal bool LaunchOpen { get; init; }
        /// <summary>A registration was seen on this computer in the last days.</summary>
        internal bool PluginKnown { get; init; }
    }

    internal static Route RouteOf(Snapshot s)
    {
        if (s.TookOverAt is { } taken && s.Now < taken.Plus(TakeOverLimit)) return new Route.Wait(Why.TakeOver, taken.Plus(TakeOverLimit));
        if (s.Agent is { } agent) return new Route.Push(agent, s.Connected);
        if (s.LaunchedAt is { } at && s.Now < at.Plus(StartLimit)) return new Route.Wait(Why.Starting, Earlier(s.Now.Plus(5), at.Plus(StartLimit)));
        if (s.RunningElsewhere) return new Route.Wait(Why.NoConnection, s.Now.Plus(15));
        // An old first look says nothing about now (the PC slept, or PullPing was not running): look twice again.
        if (s.NotRunningSince is not { } since || s.Now >= since.Plus(120)) return new Route.Wait(Why.SecondLook, s.Now.Plus(SecondLook));
        return s.Now < since.Plus(SecondLook) ? new Route.Wait(Why.SecondLook, since.Plus(SecondLook)) : new Route.Resume();
    }

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>false: this event is in the list already.</summary>
    internal static bool Add(PendingDelivery r, ref ValueList<PendingDelivery> list)
    {
        if (list.Any(x => x.RuleID == r.RuleID && x.PrID == r.PrID && x.EventID == r.EventID)) return false;
        list = list.Add(r);
        return true;
    }

    /// <summary>
    /// One look at one record. Call it inside `AutomationStore.Mutate` and execute the actions after it came back (the file is saved then), so of two processes
    /// only one starts a resume. `seen`: the record the facts were read for; null when another process moved it on or ended it since
    /// (load it and look again). The record comes back as it is after the look. `runID`: a new one for every call.
    /// </summary>
    internal static (PendingDelivery Record, ValueList<Action> Actions)? Follow(PendingDelivery seen, ref ValueList<PendingDelivery> list, Facts facts, string runID, DateTimeOffset now)
    {
        var i = Index(seen, list);
        if (i < 0) return null;
        var others = list.RemoveAt(i);
        var look = new Look(list[i], facts, others, runID, now.WholeSecond());
        var actions = look.Step();
        list = actions.Any(x => x is Action.Done or Action.GiveUp) ? others : others.Insert(i, look.R);
        // Whatever others saw before this resume is out of date: they look twice again.
        if (seen.State is PendingDelivery.States.Launched) list = Changed(list, look.R.Conversation, x => x with { NotRunningSince = null });
        return (look.R, actions);
    }

    /// <summary>The Retry button and `live retry`: a look that also resumes after a failure, takes the event back from another session, and rings at once.</summary>
    internal static (PendingDelivery Record, ValueList<Action> Actions)? Retry(PendingDelivery seen, ref ValueList<PendingDelivery> list, Facts facts, string runID, DateTimeOffset now)
    {
        var i = Index(seen, list);
        if (i < 0) return null;
        // A window that gave no sign but whose agent process is there has the event in its prompt: no push on top, no second window.
        var coming = list[i].Failure is Failure.NoSign && facts.Exit is null && facts.RunningElsewhere;
        if (!coming) list = Changed(list, list[i].Conversation, x => x with { Failure = null });
        var r = list[i] with { TookOverAt = null, Notice = null };
        list = list.SetItem(i, r);
        if (r.State is PendingDelivery.States.Pushed && facts.Event is EventState.Taken && facts.Receiver is { } agent && agent.Conversation == r.Conversation &&
            !agent.Asking && !facts.Repeated && r.Repeated != true)
        {
            list = list.SetItem(i, r = Rung(r, agent, now.WholeSecond()));
            return (r, [new Action.Ring(agent)]);
        }
        return Follow(r, ref list, facts, runID, now);
    }

    private static int Index(PendingDelivery seen, ValueList<PendingDelivery> list) => list.FindIndex(x => x.Id == seen.Id && x.State == seen.State);

    private static ValueList<PendingDelivery> Changed(ValueList<PendingDelivery> list, string conversation, Func<PendingDelivery, PendingDelivery> change) =>
        list.Select(x => x.Conversation == conversation ? change(x) : x).ToValueList();

    private static PendingDelivery Rung(PendingDelivery r, LiveAgent agent, DateTimeOffset now) =>
        r with { Repeated = true, State = new PendingDelivery.States.Pushed(agent.Pid, agent.Started, now) };

    /// <param name="r">Swift's `inout` record: `R`.</param>
    private sealed class Look(PendingDelivery r, Facts f, ValueList<PendingDelivery> others, string runID, DateTimeOffset now)
    {
        internal PendingDelivery R => r;

        internal ValueList<Action> Step()
        {
            if (r.State is PendingDelivery.States.Pushed && f.Event is EventState.Read) return [.. Clear(), new Action.Log("read by its session"), new Action.Done(Outcome.Read)];
            if (r.TookOverAt is { } at)
            {
                if (LinkMoved) return [.. Clear(), new Action.Log("another session took over"), new Action.Done(Outcome.TookOver)];
                if (now >= at.Plus(TakeOverLimit)) return [.. Clear(), new Action.Log("the new session did not link itself in 15 minutes"), new Action.Done(Outcome.TookOver)];
                if (r.State is PendingDelivery.States.Pushed pushed && f.Event is EventState.Inbox) return [new Action.Withdraw(pushed.Pid)];  // or both sessions handle it
                return [new Action.Wait(Why.TakeOver, at.Plus(TakeOverLimit))];
            }
            return r.State switch
            {
                PendingDelivery.States.Waiting x => Waiting(x.Since),
                PendingDelivery.States.Pushed x => Pushed(x.Pid, x.At),
                PendingDelivery.States.Launched x => Launched(x.At),
                _ => throw new InvalidOperationException(),
            };
        }

        private ValueList<Action> Waiting(DateTimeOffset since)
        {
            if (now >= r.GiveUpAt) return GiveUp();
            if (f.Link is { } link && LinkMoved)  // the facts are about the old one: look again for the new one
            {
                r = r with
                {
                    Conversation = link.SessionID, Agent = link.Agent, Cwd = link.Cwd, Name = null, Failure = null, NotRunningSince = null, State = new PendingDelivery.States.Waiting(now),
                };
                return [.. Clear(), new Action.Log("another session is linked now"), new Action.Wait(Why.SecondLook, now)];
            }
            var mine = others.Where(x => x.Conversation == r.Conversation).ToValueList();
            var launchedAt = mine.Max(x => (x.State as PendingDelivery.States.Launched)?.At);
            var tookOverAt = mine.Where(x => x.PrID == r.PrID).Max(x => x.TookOverAt);
            var next = RouteOf(new Snapshot(now, f.Agent, f.Connected, f.RunningElsewhere, launchedAt, r.NotRunningSince, tookOverAt));
            // It came up after all, slower than 90 seconds (a question at its start, a sign-in), and has the event in its prompt.
            if (r.Failure is Failure.NoSign && r.RunID is not null && f.Exit is null && f.Agent is not null)
                return [.. Clear(), new Action.Log("resumed, late"), new Action.Done(Outcome.Resumed)];
            if (next is Route.Push { To: var agent })
            {
                r = r with { State = new PendingDelivery.States.Pushed(agent.Pid, agent.Started, now), Failure = null, NotRunningSince = null };
                return [new Action.Push(agent)];
            }
            // A resume that failed while this one waited would fail again: one notice, no second window.
            if (r.Failure is null && f.LaunchOpen) r = r with { Failure = new Failure.NoSign() };
            if (r.Failure is null)
                r = r with { Failure = mine.FirstOrDefault(x => x.State is PendingDelivery.States.Waiting w && x.Failure is not null && w.Since >= r.CreatedAt)?.Failure };
            if (r.Failure is not null) return Show(Notice.NotResumed);
            if (next is not Route.Wait wait)
            {
                r = r with { State = new PendingDelivery.States.Launched(runID, now), RunID = runID };
                return [.. Clear(), new Action.Resume(runID)];
            }
            r = r with { NotRunningSince = wait.Why == Why.SecondLook ? wait.Until.Plus(-SecondLook) : null };
            return [.. wait.Why == Why.NoConnection && now >= since.Plus(60) ? Show(Notice.NoConnection) : [], new Action.Wait(wait.Why, wait.Until)];
        }

        private ValueList<Action> Pushed(int pid, DateTimeOffset at)
        {
            // `/clear` ends a conversation as much as closing the window does.
            var receiver = f.Receiver?.Conversation == r.Conversation ? f.Receiver : null;
            switch (f.Event)
            {
                case EventState.Read: return [];  // `Step`
                case EventState.Withdrawn: return Again();
                case EventState.Unknown:  // saved, but PullPing ended before it wrote the file; another process may be writing it now
                    if (receiver is null) return Again();
                    return now < at.Plus(5) ? [] : [new Action.Push(receiver)];
                case EventState.Inbox:
                    // A new session takes over this pull request: its other events are not for this one either.
                    var tookOver = others.Any(x => x.Conversation == r.Conversation && x.PrID == r.PrID && x.TookOverAt is { } t && now < t.Plus(TakeOverLimit));
                    if (receiver is null || tookOver || LinkMoved || now >= r.GiveUpAt) return [new Action.Withdraw(pid)];
                    if (now >= at.Plus(60)) return Show(Notice.NoConnection);
                    return f.Connected && now < at.Plus(15) ? [] : [new Action.Wait(Why.NoConnection, at.Plus(60))];
                case EventState.Taken { At: var last }:
                    var first = r.TakenAt ?? last;
                    ValueList<Action> actions = r.TakenAt is null ? [new Action.Log("sent to its session")] : [];
                    r = r with { TakenAt = first };
                    if (receiver is null) return actions.AddRange(Again());
                    if (receiver.Asking) return actions.AddRange(Show(Notice.Question));
                    if (r.Notice is Notice.NoConnection or Notice.NotResumed) actions = actions.AddRange(Clear());
                    if (now >= r.GiveUpAt) return actions.AddRange([new Action.Log($"not read by its session in {r.HoursWords}"), new Action.GiveUp()]);
                    if (f.Busy || now < last.Plus(300)) return actions;
                    if (!f.Repeated && r.Repeated != true)
                    {
                        r = Rung(r, receiver, now);
                        return actions.Add(new Action.Ring(receiver));
                    }
                    return now < first.Plus(600) ? actions : actions.AddRange(Show(Notice.NotPickedUp));
                default: throw new InvalidOperationException();
            }
        }

        private ValueList<Action> Launched(DateTimeOffset at)
        {
            ValueList<Action> up = [.. Clear(), new Action.Log("resumed"), new Action.Done(Outcome.Resumed)];
            if (f.Agent is not null || f.RunningElsewhere) return up;
            if (f.LaunchError is { } error) return Failed(new Failure.Command(Suffix(error, 300)));
            if (f.Exit is { } exit) return exit.Code != 0 && exit.Seconds < 20 ? Failed(new Failure.EndedAtOnce(exit.Code)) : up;
            if (now < at.Plus(StartLimit)) return [new Action.Wait(Why.Starting, Earlier(now.Plus(5), at.Plus(StartLimit)))];
            // Only Claude Code registers by itself, so another agent's silence proves nothing.
            if (f.PluginKnown && r.Agent == AgentKind.Claude) return Failed(new Failure.NoSign());
            return [.. Clear(), new Action.Log("started, not confirmed"), new Action.Done(Outcome.Unconfirmed)];
        }

        private ValueList<Action> Failed(Failure why)
        {
            r = r with { Failure = why, State = new PendingDelivery.States.Waiting(now), NotRunningSince = null };
            return [new Action.Failed(why), .. Show(Notice.NotResumed)];
        }

        /// <summary>The second try: only for an event nobody read, taken back or shown in a conversation that ended.</summary>
        private ValueList<Action> Again()
        {
            if (r.Attempt >= 9) return GiveUp();
            r = r with { Attempt = r.Attempt + 1, State = new PendingDelivery.States.Waiting(now), TakenAt = null, Repeated = null, NotRunningSince = null };
            return [new Action.Log("not read by its session, trying again"), .. Waiting(now)];
        }

        private ValueList<Action> GiveUp() => [.. Show(Notice.GaveUp), new Action.Log("not delivered, PullPing stopped trying"), new Action.GiveUp()];

        private bool LinkMoved => f.Link is { } link && link.SessionID != r.Conversation;

        private ValueList<Action> Show(Notice notice)
        {
            if (r.Notice == notice) return [];
            r = r with { Notice = notice };
            return [new Action.ShowNotice(notice)];
        }

        private ValueList<Action> Clear()
        {
            if (r.Notice is null) return [];
            r = r with { Notice = null };
            return [new Action.ClearNotice()];
        }
    }

    /// <summary>The last `n` characters as a person sees them.</summary>
    private static string Suffix(string s, int n) => Text.Count(s) is var count && count <= n ? s : s[Text.Prefix(s, count - n).Length..];

    // Texts

    /// <summary>
    /// The same event always gets the same id, so a repeat is refused; attempts 2 to 9 add "-2" to "-9". The length keeps the joined parts apart.
    /// (Swift's `eventID(rule:pr:event:attempt:)`.)
    /// </summary>
    internal static string EventIDOf(Guid rule, string pr, string e, int attempt)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{rule.Upper()}|{Encoding.UTF8.GetByteCount(pr)}|{pr}|{e}")));
        return "pp-" + Convert.ToHexStringLower(hash.AsSpan(0, 6)) + (attempt > 1 ? FormattableString.Invariant($"-{Math.Min(attempt, 9)}") : "");
    }

    /// <summary>The one line the listener prints.</summary>
    internal static string Line(string rule, string label, string actor, string url, string repo, int number, string head, string id) =>
        Bounded(FormattableString.Invariant($"PullPing ({PromptTemplate.Clean(rule, 80)}): {What(label, actor)} on {PRRef.KindWord(url)}{url} ({repo} #{number})")
            + (head.Length == 0 ? "" : $", newest commit {Text.Prefix(head, 12)}"), $". Run `pullping live show {id}` now and follow what it prints.");

    /// <summary>For a session whose first review is not posted yet: nothing to fetch, so no record either.</summary>
    internal static string HeadsUp(string label, string actor, string url, string head) =>
        Bounded($"PullPing: {What(label, actor)} on {PRRef.KindWord(url)}{url}", $" while your first review is not posted yet. Newest commit {PromptTemplate.Clean(head, 12)}. "
            + "No new instructions: take it into account and review the newest commit.");

    private static string What(string label, string actor) => label + (actor.Length == 0 ? "" : $" by @{PromptTemplate.Clean(actor, 64)}");
    private static string Bounded(string text, string end) => PromptTemplate.Clean(text, 600 - Text.Count(end)) + end;

    /// <summary>Raw value = the button's title.</summary>
    internal enum Button { Retry, ShowSession, ResumeSession, CopyResumeCommand, AnotherSession, Dismiss }
    internal sealed record NoticeText(string Title, string Session, string Text, ValueList<Button> Buttons);

    /// <summary>Swift's `text(_:for:place:canShow:home:)`.</summary>
    /// <param name="place">Where the session runs ("process 123 (claude.exe)"), when known.</param>
    /// <param name="canShow">The launcher can bring its window to the front.</param>
    internal static NoticeText TextFor(Notice notice, PendingDelivery r, string? place, bool canShow, string home)
    {
        var name = PromptTemplate.Clean(r.Name ?? "", 80);
        var folder = Paths.Inside(r.Cwd, home) ? "~" + r.Cwd[Math.Min(r.Cwd.Length, Path.TrimEndingDirectorySeparator(home).Length)..] : r.Cwd;
        var session = string.Join(" · ", new[] { name.Length == 0 ? "Session" : $"Session \"{name}\"", folder, $"id {Text.Prefix(r.Conversation, 8)}", place }.OfType<string>());
        (string text, ValueList<Button> buttons) = notice switch
        {
            Notice.Question => ("Delivered. That session has a question open for you; it reads this right after you answer.", [Button.ShowSession, Button.Dismiss]),
            Notice.NoConnection => ("Could not reach it: the session is open but has no live connection to PullPing (the plugin is not loaded there, or its listener stopped). "
                + "It was not resumed, because a second copy of an open conversation damages it. The event waits and is delivered when the session connects or closes.",
                [Button.Retry, Button.ShowSession, Button.CopyResumeCommand, Button.AnotherSession]),
            Notice.NotResumed => ($"Could not reach it and could not resume it: {Reason(r.Failure)}.", [Button.Retry, Button.ResumeSession, Button.CopyResumeCommand, Button.AnotherSession]),
            Notice.NotPickedUp => ("Delivered, but the session has not read it. It may be at a usage limit or stopped on an error.", [Button.Retry, Button.ShowSession, Button.AnotherSession]),
            Notice.GaveUp => ((string, ValueList<Button>))($"Not delivered in {r.HoursWords}. PullPing stopped trying.", [Button.ResumeSession, Button.CopyResumeCommand, Button.AnotherSession, Button.Dismiss]),
            _ => throw new InvalidOperationException(),
        };
        return new(FormattableString.Invariant($"{r.Repo} {PRRef.KindWord(r.Url)}#{r.Number}: {What(r.Label, r.Actor)}"), session, text, buttons.RemoveAll(x => !canShow && x == Button.ShowSession));
    }

    /// <summary>Also `{lost_reason}` and what `live retry` prints.</summary>
    internal static string Reason(Failure? failure) => failure switch
    {
        Failure.Command x => $"the terminal command failed: {PromptTemplate.Clean(x.Error, 300)}",
        Failure.EndedAtOnce x => FormattableString.Invariant($"the agent ended at once (exit code {x.Code}): the conversation may no longer exist on {Words.ThisComputer}, or the agent is signed out or at a limit"),
        Failure.NoSign => "the window opened but the session did not come up in 90 seconds",
        _ => "the reason is not known",
    };
}
