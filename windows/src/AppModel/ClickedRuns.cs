namespace PullPing;

/// <summary>A run the user started with a click: what its item's card says, from the click until a while after its session ended.</summary>
/// <param name="Place">The target's name.</param>
/// <param name="Rule">The handler's id for Handle with Agent.</param>
/// <param name="Event">The event's id.</param>
/// <param name="Key">Its delivery (`PendingDelivery.Key`).</param>
internal sealed record ClickedRun(string Name, string Place, Launcher Launcher, Guid Rule, string? Event, string Key, AgentKind Agent, string? Session, DateTimeOffset At)
{
    internal abstract record Phases
    {
        /// <summary>The click was taken: a closed session is looked at twice before it is reopened, which takes up to 20 seconds.</summary>
        internal sealed record Starting : Phases;
        internal sealed record Running : Phases;
        /// <summary>Its turn is over and its session is still open.</summary>
        internal sealed record Idle(DateTimeOffset Since) : Phases;
        internal sealed record Finished(DateTimeOffset At) : Phases;
    }

    /// <summary>Seconds a card says that a run is over; and how long it says "Starting…", or "Agent running" for a session nothing is known about.</summary>
    internal const double ShownFor = 15 * 60, StartLimit = 90;

    internal Phases Phase { get; init; } = new Phases.Starting();
    internal bool Seen { get; private init; }
    private DateTimeOffset? RunningSince { get; init; }
    /// <summary>Since when it looks over: one look may fall between two turns, or into a wrapper's restart.</summary>
    private DateTimeOffset? QuietSince { get; init; }
    private DateTimeOffset? GoneSince { get; init; }
    private DateTimeOffset? UnknownSince { get; init; }

    /// <summary>Its terminal was opened, or its open session got the prompt. (Swift's `runs(at:)`.)</summary>
    internal ClickedRun RunsAt(DateTimeOffset now) => this with { Phase = new Phases.Running(), RunningSince = now };

    /// <summary>A second click starts nothing.</summary>
    internal bool GoesOn => Phase is Phases.Starting or Phases.Running;

    /// <summary>One look at its session. null: there is nothing more to say about it.</summary>
    internal ClickedRun? Look(DeliveryDesk.Sights sight, DateTimeOffset now)
    {
        if ((Phase as Phases.Finished)?.At is { } done) return now >= done.Plus(ShownFor) ? null : this;
        if ((Phase as Phases.Idle)?.Since is { } idle && now >= idle.Plus(ShownFor)) return null;
        switch (sight)
        {
            case DeliveryDesk.Sights.Unknown:  // open, and maybe done long ago: the button comes back
                var unknown = UnknownSince ?? now;
                return now < unknown.Plus(StartLimit) ? this with { Seen = true, GoneSince = null, UnknownSince = unknown, Phase = new Phases.Running() } : null;
            case DeliveryDesk.Sights.Working:
                return this with { Seen = true, QuietSince = null, GoneSince = null, UnknownSince = null, Phase = new Phases.Running() };
            case DeliveryDesk.Sights.Open:
                var quiet = QuietSince ?? now;
                return this with
                {
                    Seen = true, QuietSince = quiet, GoneSince = null, UnknownSince = null,
                    Phase = Phase is Phases.Idle ? Phase : now >= quiet.Plus(9) ? new Phases.Idle(quiet) : new Phases.Running(),
                };
            default:
                if (!Seen) return now < (RunningSince ?? At).Plus(StartLimit) ? this : null;
                var gone = GoneSince ?? now;
                return this with { GoneSince = gone, Phase = now >= gone.Plus(4) ? new Phases.Finished(gone) : Phase };
        }
    }

    /// <summary>"Done 13:53", where there is little room; null while it goes on.</summary>
    internal string? Brief => Phase switch { Phases.Idle => "Idle", Phases.Finished x => $"Done {Ages.Time(x.At)}", _ => null };
    /// <summary>"Agent finished 13:53"; null while it goes on.</summary>
    internal string? Ended => Phase switch { Phases.Idle => "Agent idle", Phases.Finished x => $"Agent finished {Ages.Time(x.At)}", _ => null };
}

internal sealed partial class Store
{
    /// <summary>The runs the user clicked, by item, until a while after they ended.</summary>
    internal ValueMap<string, ClickedRun> ClickedRuns { get; set => Put(ref field, value); } = [];

    /// <summary>A click that would start what goes on already shows that instead. true: start nothing.</summary>
    /// <param name="rule">A rule's own button or menu item, which only repeats itself; null: Handle with Agent, Resume Session and New Session.</param>
    /// <param name="new">It asks for a session of its own, which only waits for one that is just starting.</param>
    internal bool AlreadyClicked(string prID, Guid? rule = null, PREvent? e = null, bool @new = false, bool show = true)
    {
        if (ClickedRuns.Find(prID) is not { GoesOn: true } run) return false;
        var running = run.Phase is ClickedRun.Phases.Running;
        var news = e is not null && e.Id != run.Event;  // something else happened: its session gets that too
        if (rule is { } own)
        {
            if (own != run.Rule || news) return false;
        }
        else if (running && (@new || news)) return false;
        // Closed a moment ago, and the 5-second look did not see it yet.
        if (running && run is { Seen: true, Session: { } session } && Desk.Sight(session, run.Agent, Clock.Now) == DeliveryDesk.Sights.Gone) return false;
        Notifications.SetRun(prID, new(running ? RunLine.Phases.Running : RunLine.Phases.Starting, running ? "Agent running already" : "Starting already…"));
        return true;
    }

    /// <summary>What the delivery of the click's run says about it. `runs` false: a notice says why it does not start.</summary>
    private void MoveClicked(PendingDelivery r, bool runs)
    {
        if (ClickedRuns.Find(r.PrID) is not { } run || run.Key != r.Key) return;
        if (!runs) { ClickedRuns = ClickedRuns.Remove(r.PrID); return; }
        if (!run.GoesOn) return;
        ClickedRuns = ClickedRuns.SetItem(r.PrID, (run with { Session = r.Conversation, Agent = r.Agent }).RunsAt(Clock.Now));
        FollowClicked();
    }

    private bool followsClicked;
    /// <summary>Looks at the clicked runs' sessions every 5 seconds until all are over.</summary>
    private void FollowClicked()
    {
        if (followsClicked || ClickedRuns.Values.All(x => x.Phase is ClickedRun.Phases.Finished)) return;
        followsClicked = true;
        Later(async () =>
        {
            try
            {
                await Task.Delay(5000);
                await LookAtClicked();
            }
            finally { followsClicked = false; }
            FollowClicked();
        });
    }

    internal async Task LookAtClicked(DateTimeOffset? now = null)
    {
        var (at, desk) = (now ?? Clock.Now, Desk);
        foreach (var (id, seen) in ClickedRuns)
        {
            if (seen.Phase is ClickedRun.Phases.Finished)
            {
                if (ClickedRuns.Find(id)?.Look(DeliveryDesk.Sights.Gone, at) is null) ClickedRuns = ClickedRuns.Remove(id);
                continue;
            }
            // Still being started: its delivery or its launch moves it on.
            if (seen.Phase is ClickedRun.Phases.Starting && at < seen.At.Plus(ClickedRun.StartLimit) &&
                (Launching.Any(x => x.Contains(id, StringComparison.Ordinal)) || AutomationStore.Load().Deliveries.Any(x => x.PrID == id && x.State is not PendingDelivery.States.Pushed))) continue;
            var sight = seen.Session is { } session ? await Task.Run(() => desk.Sight(session, seen.Agent, at)) : DeliveryDesk.Sights.Gone;
            if (ClickedRuns.Find(id) is not { } run || run.At != seen.At) continue;  // clicked again meanwhile
            ClickedRuns = run.Look(sight, at) is { } next ? ClickedRuns.SetItem(id, next) : ClickedRuns.Remove(id);
        }
    }
}
