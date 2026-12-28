using System.Security.Cryptography;
using System.Text;

namespace PullPing;

/// <summary>
/// Runs for a conversation that exists already: each waits in `AutomationFile.Deliveries` while `Delivery` decides whether it is pushed into the open session,
/// resumes a closed one, or waits. Here: the clock, the launches, the notices and the activity lines.
/// </summary>
internal sealed partial class Store
{
    private Live Sessions => new(Live.DirectoryOf(LiveEnvironment), Programs);
    private DeliveryDesk Desk => new(AutomationStore, LiveEnvironment, Sessions);

    // MARK: The clock

    /// <summary>One look at the deliveries at a time; tests wait for it to end.</summary>
    internal bool Following { get; private set; }
    /// <summary>What a look takes as now. Tests let every look be some seconds after the one before.</summary>
    internal Func<DateTimeOffset> DeliveryClock { get; set; }
    /// <summary>The deliveries a click started (`PendingDelivery.Key`), while they are in the list: a pause or a mute does not hold them.</summary>
    internal ValueSet<string> ClickedDeliveries { get; private set; } = [];
    /// <summary>Another look was asked for during this one.</summary>
    private bool followMore;
    /// <summary>Ends the wait for the next look.</summary>
    private CancellationTokenSource? followSoon;
    /// <summary>What the launch of a resume said, by run id, until the next look.</summary>
    private readonly Dictionary<string, string> launchErrors = new(StringComparer.Ordinal);
    /// <summary>The notices on screen about a delivery, with its key; "" = it was given up, so it stays until dismissed.</summary>
    private readonly Dictionary<Guid, string> deliveryNotes = [];

    /// <summary>Looks at every delivery now, then every 5 seconds while one is on the move (the 30-second tick sees the rest).</summary>
    internal void FollowDeliveries()
    {
        if (Following) { followMore = true; return; }
        if (!AutomationFile.Enabled || (AutomationFile.Deliveries.Count == 0 && deliveryNotes.Values.All(x => x.Length == 0))) return;
        Following = true;
        followSoon?.Cancel();
        Later(async () =>
        {
            try
            {
                await Task.Yield();  // the caller goes on first
                do
                {
                    followMore = false;
                    foreach (var seen in AutomationStore.Load().Deliveries) await Look(seen);
                } while (followMore);
            }
            finally { Following = false; }
            Reload();
            ClickedDeliveries = ClickedDeliveries.Intersect(AutomationFile.Deliveries.Select(x => x.Key));
            DropOldNotes();
            if (!AutomationFile.Deliveries.Any(Moves)) return;
            var stop = followSoon = new();
            try { await Task.Delay(5000, stop.Token); } catch (OperationCanceledException) { return; }
            FollowDeliveries();
        });
    }

    /// <summary>Starting, looked at a second time, or pushed moments ago.</summary>
    private bool Moves(PendingDelivery r) => r.State switch
    {
        PendingDelivery.States.Launched => true,
        PendingDelivery.States.Pushed x => Clock.Now.Since(x.At) < 120,
        _ => r.Failure is null && (r.NotRunningSince is not null || Clock.Now.Since(r.CreatedAt) < 60),
    };

    /// <summary>The outcome of one look, or null when the record moved on meanwhile.</summary>
    internal async Task<PendingDelivery?> Look(PendingDelivery seen, bool retry = false)
    {
        if (seen.State is PendingDelivery.States.Waiting)
        {
            string? over = null;
            // Turned off meanwhile: it starts and sends nothing more. (A removed hook was used up by this very run.)
            if (AutomationStore.Load().Automations.FirstOrDefault(x => x.Id == seen.RuleID) is { Enabled: false }) over = $"{seen.RuleName} was turned off";
            // What an event started by itself holds while PullPing is paused, and goes once its pull request is muted; a click still counts.
            else if (!retry && seen.Event is not null && seen.RuleID != Automation.HandlerID && !ClickedDeliveries.Contains(seen.Key))
            {
                if (IsPaused) return null;
                if (Tracked.Prs.Find(seen.PrID)?.Muted == true) over = "it is muted";
            }
            if (over is not null)
            {
                // Only as it was seen: the command line may have moved it on.
                var gone = false;
                Change(file =>
                {
                    gone = file.Deliveries.Any(x => x.Id == seen.Id && x.State == seen.State);
                    if (gone) file.Deliveries = file.Deliveries.RemoveAll(x => x.Key == seen.Key);
                });
                if (gone) Note(seen, $"not delivered: {over}");
                return null;
            }
        }
        var (desk, at) = (Desk, DeliveryClock());
        var error = seen.RunID is { } id ? launchErrors.GetValueOrDefault(id) : null;
        (PendingDelivery Record, ValueList<Delivery.Action> Actions)? result;
        try { result = await Task.Run(() => desk.Look(seen, retry, error, at)); }
        catch (Exception e) when (Live.IsFileTrouble(e)) { return null; }  // nothing was saved, so nothing starts: the next look tries again
        if (result is not { } look) return null;
        foreach (var action in look.Actions) await Perform(action, look.Record);
        return look.Record;
    }

    private async Task Perform(Delivery.Action action, PendingDelivery r)
    {
        switch (action)
        {
            case Delivery.Action.Push:
                Notifications.SetRun(r.PrID, new(RunLine.Phases.Running, $"Sent to its session · {r.RuleName}"));
                MoveClicked(r, runs: true);
                break;
            case Delivery.Action.Resume resume:
                Notifications.SetRun(r.PrID, new(RunLine.Phases.Starting, $"Resuming its session · {r.RuleName}…"));
                string? error;
                try { (error, _) = await Open(Desk.ResumePlan(r, resume.RunID, RunsDir, Paths.Home(LiveEnvironment), Terminals.IsInstalled)); }
                catch (Exception problem) { error = problem.Message; }  // also a rule file that is busy: the notice says so
                if (error is not null)
                {
                    launchErrors[resume.RunID] = error;
                    followMore = true;
                    break;
                }
                MoveClicked(r, runs: true);
                Notifications.SetRun(r.PrID, new(RunLine.Phases.Running, $"Agent running · {r.RuleName} in {Desk.TargetOf(r, AutomationStore.Load()).Launcher.Title}"));
                break;
            case Delivery.Action.ShowNotice notice:
                if (notice.Notice != Delivery.Notice.Question) MoveClicked(r, runs: false);
                await Show(notice.Notice, r);
                break;
            case Delivery.Action.ClearNotice: DropNote(NoticeID(r)); break;
            case Delivery.Action.Log log: Note(r, log.Text); break;
            case Delivery.Action.Failed failed:
                if (r.RunID is { } over) launchErrors.Remove(over);
                Note(r, Delivery.Reason(failed.Failure), ok: false);
                break;
            case Delivery.Action.Done done:
                DropNote(NoticeID(r));
                if (r.RunID is { } ended) launchErrors.Remove(ended);
                if (done.Outcome == Delivery.Outcome.TookOver) followMore = true;  // what waited behind it goes to whoever is linked now
                break;
            // Ring, Withdraw, Wait, GiveUp: the desk did these, or there is nothing to do.
        }
    }

    // MARK: Sessions

    /// <summary>The open sessions, read off the app's thread.</summary>
    internal Task<ValueList<LiveAgent>> LiveAgents()
    {
        var live = Sessions;
        return Task.Run(live.Agents);
    }

    /// <summary>The linked conversations that are in the middle of a turn: an event for them starts no new one.</summary>
    private ValueSet<string> Working(ValueList<LiveAgent> agents, ValueList<SessionLink> linked)
    {
        var ids = linked.Select(x => x.SessionID).ToValueSet();
        return agents.Where(x => ids.Contains(x.Conversation) && DeliveryDesk.Working(x, LiveEnvironment, Programs)).Select(x => x.Conversation).ToValueSet();
    }

    /// <summary>Every tick: the live folder's leftovers go, and a link takes the name its session has now.</summary>
    internal void LookAtSessions()
    {
        var (live, now) = (Sessions, Clock.Now);
        Later(async () =>
        {
            var names = await Task.Run(() =>
            {
                live.Sweep(now);
                return live.Agents().Where(x => x.Name.Length > 0).ToValueMap(x => x.Conversation, x => x.Name);
            });
            SessionLink Named(SessionLink x) => names.Find(x.SessionID) is { } name ? x with { Name = name } : x;
            if (AutomationFile.Sessions.All(x => x == Named(x))) return;
            Change(file => file.Sessions = file.Sessions.Select(Named).ToValueList());
            Reload();
        });
    }

    /// <summary>News while the first review still runs: one line into its session, when that is connected.</summary>
    internal void SendHeadsUps(IReadOnlyList<AutomationMatcher.Match> matches, IReadOnlyList<LiveAgent> agents)
    {
        var live = Sessions;
        foreach (var m in matches)
        {
            var sent = false;
            if (LinkFor(m.Pr)?.SessionID is { } session && agents.FirstOrDefault(x => x.Conversation == session) is { } agent && live.Connected(agent))
            {
                // Its own id: the same event may start a run when the review is over.
                var id = Delivery.EventIDOf(m.Automation.Id, m.Pr.Id, $"heads-up|{m.Event.Id}", 1);
                try
                {
                    live.Push(new(id, session, m.Pr.Url.Text, Delivery.HeadsUp(m.Event.Kind.Label, m.Event.Actor, m.Pr.Url.Text, m.Pr.HeadOID), "", Clock.Now), agent);
                    sent = true;
                }
                catch (Exception e) when (e is Live.AlreadyDelivered || Live.IsFileTrouble(e)) { }
            }
            Note(m, sent ? "told the session that reviews it: the review is not posted yet" : "arrived while the first review runs; its session has no live connection, so it was not told");
        }
    }

    private void Note(PendingDelivery r, string text, bool? ok = null) =>
        // The activity log says "resume 1a2b…", not "new session".
        Note(Handler with { Id = r.RuleID, Name = r.RuleName, SessionID = r.Conversation }, Tracked.Prs.Find(r.PrID) ?? r.Pull, r.Event?.Kind, text, ok);

    // MARK: Notices

    /// <summary>One per item and session: a later notice replaces it in place. The first 16 bytes of SHA-256, as on the Mac.</summary>
    internal static Guid NoticeID(PendingDelivery r) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{r.PrID}|{r.Conversation}")).AsSpan(0, 16), bigEndian: true);

    private async Task Show(Delivery.Notice kind, PendingDelivery r)
    {
        if (!Settings.NotificationsEnabled) return;
        var desk = Desk;
        var place = await Task.Run(() => desk.Place(r.Conversation));
        // No terminal here can bring an open session's window forward: the notice says where it runs.
        var words = Delivery.TextFor(kind, r, place, canShow: false, Paths.Home(LiveEnvironment));
        var id = NoticeID(r);
        // One that was given up has no delivery behind it any more and stays until dismissed.
        deliveryNotes[id] = kind == Delivery.Notice.GaveUp ? "" : r.Key;
        Notifications.Note(words.Title, $"{words.Session}\n{words.Text}", id,
            words.Buttons.Select(x => new PanelAction(Guid.NewGuid(), x.Raw(), new($"{x}|{r.Id}|{kind}", () => Press(x, r))) { Glyph = GlyphOf(x) }).ToValueList());
    }

    private static string GlyphOf(Delivery.Button button) => button switch
    {
        Delivery.Button.Retry => Glyphs.Refresh,
        Delivery.Button.CopyResumeCommand => Glyphs.Copy,
        Delivery.Button.AnotherSession => Glyphs.Add,
        Delivery.Button.Dismiss => Glyphs.Close,
        _ => Glyphs.Keyboard,
    };

    /// <summary>A button of a delivery's notice.</summary>
    internal void Press(Delivery.Button button, PendingDelivery r)
    {
        switch (button)
        {
            case Delivery.Button.Retry: Retry(r); break;
            case Delivery.Button.ResumeSession: Retry(r, show: true); break;
            case Delivery.Button.CopyResumeCommand: Windows.Copy(r.ResumeCommand); break;
            case Delivery.Button.AnotherSession: HandleWithAnotherSession(r); break;
            case Delivery.Button.Dismiss: DropNote(NoticeID(r)); break;
            // ShowSession is never offered here.
        }
    }

    /// <summary>Routes the event again now. One that PullPing gave up on goes back into the list first, as a new try.</summary>
    private void Retry(PendingDelivery r, bool show = false)
    {
        DropNote(NoticeID(r));
        PendingDelivery Shown(PendingDelivery x) => show ? x with { Focus = OpenFocus.Show } : x;
        var saved = Change(file => file.Deliveries = file.Deliveries.Any(x => x.Key == r.Key)
            ? file.Deliveries.Select(x => x.Key == r.Key ? Shown(x) : x).ToValueList() : file.Deliveries.Add(Shown(r.Reopened(Clock.Now))));
        if (!saved) { RunFailed($"{r.RuleName} didn't run", $"{r.Ref.InWords}: PullPing could not save the run, so it did not start", r.RuleID, r.PrID); return; }
        Later(async () =>
        {
            if (Desk.Current(r) is { } now) await Look(now, retry: true);
            Reload();
            FollowDeliveries();
        });
    }

    /// <summary>A new session with the prompt this run had, under the take-over note. The link stays until the new session sets it itself.</summary>
    private void HandleWithAnotherSession(PendingDelivery r)
    {
        DropNote(NoticeID(r));
        var now = Clock.Now;
        if (Tracked.Prs.Find(r.PrID) is not { } pr || AccountOf(pr.AccountID) is not { } account)
        {
            Notifications.Note(r.Ref.InWords, $"PullPing no longer tracks this {r.Pull.Noun}.", NoticeID(r), []);
            return;
        }
        var reason = (r.Notice ?? Delivery.Notice.NoConnection) switch
        {
            Delivery.Notice.NotResumed => Delivery.Reason(r.Failure),
            Delivery.Notice.NoConnection => "it is open but has no live connection to PullPing",
            Delivery.Notice.NotPickedUp => "it was told and did not read the event",
            _ => $"the event was not delivered in {r.HoursWords}",
        };
        // Before the new session starts, or both would get the event.
        var (ours, why) = (false, "its session has read the event by now, so no other one started");
        try { ours = Desk.Current(r) is null || Desk.TakeOver(r, now); }
        catch (Exception e) when (Live.IsFileTrouble(e)) { why = "PullPing could not save the run, so it did not start"; }
        if (!ours)
        {
            RunFailed($"{r.RuleName} didn't run", $"{r.Ref.InWords}: {why}", r.RuleID, r.PrID);
            return;
        }
        var file = AutomationStore.Load();
        // As it is now, on or off, and past its limit: this is the run that was counted when its event came.
        var rule = (file.Automations.FirstOrDefault(x => x.Id == r.RuleID) ?? file.Handler) with { SessionID = null };
        Begin(new(rule, rule, pr, account.Login, r.Event, ManualID(now), $"another|{r.Key}", file, now)
        {
            Target = r.Target, Replaces = r.Key, Trying = true, PastLimit = true,
            TakeOver = new(file.TakeOverNote, ValueMap.Of<string, string>(("lost_session_name", r.Name ?? ""), ("lost_session_id", r.Conversation), ("lost_agent", r.Agent.Raw()), ("lost_session_dir", r.Cwd),
                ("lost_reason", reason), ("lost_transcript", SessionFinder.TranscriptOf(r.Agent, r.Conversation, LiveEnvironment) ?? "not found"))),
        });
    }

    private void DropNote(Guid id)
    {
        if (deliveryNotes.Remove(id)) Notifications.Dismiss(INotifications.NoteID(id));
    }

    /// <summary>A delivery that ended in another process (`pullping live retry`) takes its notice along; "gave up" stays until dismissed.</summary>
    private void DropOldNotes()
    {
        var keys = AutomationFile.Deliveries.Where(x => x.Notice is not null).Select(x => x.Key).ToValueSet();
        foreach (var (id, key) in deliveryNotes.ToList())
            if (key.Length > 0 && !keys.Contains(key)) DropNote(id);
    }
}
