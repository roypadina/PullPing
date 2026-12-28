namespace PullPing;

/// <summary>What `PlanRuns` decided for one report.</summary>
/// <param name="Start">Automatic runs that start now. They stay in the file's queues until `AutomationStore.Admit` takes them.</param>
/// <param name="Offers">Ask-mode automations: Run buttons on the pop-ups.</param>
/// <param name="Replay">Events of queued runs that came back as offers and are not in this report: their pop-up is shown again with the button.</param>
/// <param name="HeadsUp">News while a first review still runs: told to its session.</param>
/// <param name="Agents">The open sessions, looked at once per report.</param>
/// <param name="Stacks">Items whose runs wait for their stack to go quiet.</param>
internal sealed record RunPlan(ValueList<AutomationMatcher.Match> Start, ValueList<AutomationMatcher.Match> Offers, ValueList<PREvent> Replay, ValueList<AutomationMatcher.Match> HeadsUp,
    ValueList<LiveAgent> Agents, ValueSet<string> Stacks)
{
    internal static readonly RunPlan Nothing = new([], [], [], [], [], []);

    /// <summary>"RULE|item" of a run in `Start`: the entries of `QueuedRuns` it waited as. One that is not here comes from this report.</summary>
    internal ValueMap<string, ValueList<QueueEntry>> From { get; init; } = [];
    /// <summary>"RULE|item" of the runs that start inside the cooldown, because their session works right now.</summary>
    internal ValueSet<string> PastCooldown { get; init; } = [];

    internal static string Key(AutomationMatcher.Match m) => $"{m.Automation.Id.Upper()}|{m.Pr.Id}";
}

/// <summary>
/// Automatic runs, buttons and the handler: Swift's `Store` 584 to 880 and 1476 to 1830. Every start goes through `AutomationStore.Admit` (`Begin`,
/// `StartAgain`): the run is saved before anything starts, and what it waited as stays in the file until then, so a crash loses nothing and starts nothing twice.
/// </summary>
internal sealed partial class Store
{
    // MARK: Steps of Handle(report), in this order

    /// <summary>Starts each waiting run that still may, once; logs the ones dropped. Returns the runs it started, so this report's plan gives their automation and item no second run.</summary>
    private ValueList<AutomationMatcher.Match> ResumeWaiting()
    {
        // A waiting run on a stacked item joins its stack's run instead of starting on its own.
        var stacks = Stacks.Keys(Tracked.Prs);
        bool Joins(WaitingRun w) => stacks.ContainsKey(w.Event.PrID) && AutomationFile.Automations.Any(x => x.Id == w.AutomationID && Stacks.Holds(x, w.Event));
        var joining = AutomationFile.WaitingRuns.Where(Joins).ToValueList();
        if (joining.Count > 0) Change(file =>
        {
            foreach (var w in joining.Where(file.WaitingRuns.Contains)) file.StackRuns = Stacks.Adding(w, file.StackRuns);
            file.WaitingRuns = file.WaitingRuns.RemoveAll(joining.Contains);
        });
        var waiting = AutomationFile.WaitingRuns.RemoveAll(joining.Contains);
        if (waiting.Count == 0) return [];
        var (start, keep, dropped) = AutomationMatcher.Resume(waiting, Tracked.Prs, AutomationFile.Automations, AutomationFile.Runs, AutomationFile.Enabled, IsPaused, Accounts, Clock.Now, AutomationFile.Sessions);
        Change(file => file.WaitingRuns = After(file.WaitingRuns, keep, dropped));
        NoteDropped(dropped, "waiting run dropped");
        foreach (var match in start) Deliver(match, WaitsOf(match), false);
        return start;
    }

    /// <summary>The list after a look at it: without the dropped ones, the kept ones with what they wait for now. The ones that start stay until `Admit` takes them.</summary>
    private static ValueList<WaitingRun> After(ValueList<WaitingRun> list, ValueList<WaitingRun> keep, ValueList<(WaitingRun Run, string Why)> dropped) =>
        list.RemoveAll(x => dropped.Any(d => QueueEntry.Of(d.Run).Is(x))).Select(x => keep.FirstOrDefault(QueueEntry.Of(x).Is) is { } kept ? x with { Why = kept.Why } : x).ToValueList();

    private void NoteDropped(ValueList<(WaitingRun Run, string Why)> dropped, string what)
    {
        foreach (var (w, why) in dropped)
            if (Tracked.Prs.Find(w.Event.PrID) is { } pr && RuleOf(w.AutomationID) is { } rule) Note(rule, pr, w.Event.Kind, $"{what}: {why}");
        NoticeLimit(AutomationMatcher.Limited(dropped, Tracked.Prs, AutomationFile.Automations));
        NoticeFailed(AutomationMatcher.Failed(dropped, Tracked.Prs, AutomationFile.Automations));
    }

    /// <summary>
    /// Runs an automatic review rule missed (`CatchUp`), for this check's queue. Saved together with the mark that this commit was caught up, so a crash
    /// neither loses one nor brings it twice. (Swift's `catchUp`, which keeps them in memory.)
    /// </summary>
    private ValueList<QueuedRun> CatchUpRuns(IReadOnlyList<PREvent> events, IReadOnlyList<AutomationMatcher.Match> started)
    {
        var now = AutomationFile;
        if (!now.Enabled)
        {
            if (now.Heads is not null) Change(file => file.Heads = null);  // turned on again: what arrived meanwhile is no backlog
            return [];
        }
        var busy = now.QueuedRuns.Concat(kept).Select(x => x.Event.PrID).Concat(now.Deliveries.Select(x => x.PrID)).Concat(now.WaitingRuns.Concat(now.StackRuns).Select(x => x.Event.PrID))
            .Concat(started.Select(x => x.Pr.Id)).ToValueSet();
        var heads = now.Heads;
        var missed = CatchUp.Missed(ref heads, Tracked.Prs, now.Automations, now.Runs, busy, events, Accounts, now.Sessions, Now, IsPaused, now.LimitOf(Limit.CatchUpMinutes));
        if (heads == now.Heads && missed.Count == 0) return [];
        // Not saved: nothing starts, and the next check finds them again.
        return Change(file => { file.Heads = heads; file.QueuedRuns = file.QueuedRuns.AddRange(missed); }) ? missed : [];
    }

    /// <summary>
    /// `AutomationMatcher.Plan` on the fresh state; saves the queue; logs what joined, left, was skipped, limited or failed; shows the limit and failure notices.
    /// Starts nothing.
    /// </summary>
    private async Task<RunPlan> PlanRuns(PollReport report, ValueList<AutomationMatcher.Match> resumed, ValueList<QueuedRun> missed)
    {
        report = report with { Events = report.Events.Select(AsItWas).ToValueList() };
        var stacks = Stacks.Keys(Tracked.Prs).Keys.ToValueSet();
        var agents = await LiveAgents();
        var working = Working(agents, AutomationFile.Sessions);
        var (file, tracked) = (AutomationFile, Tracked);
        var plan = AutomationMatcher.Plan(report.Events, tracked.Prs, file.Automations, file.Runs, file.Enabled, IsPaused, Accounts, Now, file.Sessions, file.Background.Enabled, file.QueuedRuns,
            Settings.AutoRunsPerPoll, resumed, stacks, working.Contains, id => (tracked.LastPollAt.TryGetValue(id, out var at) ? at : Dates.DistantPast) >= report.StartedAt);
        var old = file.QueuedRuns.RemoveAll(missed.Contains);
        var from = plan.Auto.ToValueMap(RunPlan.Key, m => file.QueuedRuns.Where(q => !plan.Queued.Any(QueueEntry.Of(q).Is) && q.Event.PrID == m.Pr.Id &&
            // A push that waited for a first review goes on under the rule that fits then.
            (q.FirstReview is null ? q.AutomationID == m.Automation.Id : q.Event.Id == m.Event.Id)).Select(QueueEntry.Of).ToValueList());
        var start = SaveQueue(plan, old, missed, from);

        var going = start.Select(x => x.Event).Concat(plan.Queued.Where(x => x.Delay is null).Select(x => x.Event)).Select(EventKey).ToValueSet();
        foreach (var q in missed.Where(x => going.Contains(EventKey(x.Event))))
            if (tracked.Prs.Find(q.Event.PrID) is { } pr && RuleOf(q.AutomationID) is { } rule) Note(rule, pr, q.Event.Kind, "missed earlier, starting now");
        foreach (var (m, why) in plan.Skipped) Note(m, $"not started: {why}");
        foreach (var m in plan.Limited) Note(m, $"not started: {LimitWords(m)} ({Limit.MaxRunsPerPR.Title(m.Automation.ItemNoun)}: {m.Automation.SourceOf(Limit.MaxRunsPerPR)})");
        NoticeLimit(plan.Limited);
        foreach (var m in plan.Failed) Note(m, $"not started: {m.Automation.LimitOf(Limit.FailedStarts)} starts failed here, the last with: {LastError(m)}. A new commit gets new tries");
        NoticeFailed(plan.Failed);

        // A queued run that comes back as an offer has no event in this report: its pop-up is shown again with the button.
        var seen = report.Events.Select(EventKey).ToHashSet(StringComparer.Ordinal);
        var queued = old.Select(x => EventKey(x.Event)).ToValueSet();
        var replay = plan.Offers.Select(x => x.Event).Where(x => queued.Contains(EventKey(x)) && seen.Add(EventKey(x))).ToValueList();
        var past = start.Where(m =>
            AutomationMatcher.Blocked(AutomationMatcher.Unlimited(m.Automation), m.Pr.Id, m.Event.Id, file.Runs, Now, head: m.Pr.HeadOID) == AutomationMatcher.CooldownReason(m.Automation));
        return new(start, plan.Offers, replay, plan.HeadsUp, agents, stacks) { From = from, PastCooldown = past.Select(RunPlan.Key).ToValueSet() };
    }

    /// <summary>"item|id" that `AsItWas` gave out (two items asked for in one check share the id): each once, or a new request of a later day would count as the old one.</summary>
    private readonly HashSet<string> cameBack = new(StringComparer.Ordinal);
    /// <summary>"rr:dana:TIME" and "assign:dana:TIME" carry the time of the check. Seen again after an end before the state was saved, it is the event the run was started for.</summary>
    private PREvent AsItWas(PREvent e)
    {
        if (Stem(e.Id) is not { } stem) return e;
        var (old, account) = (atLaunch.Prs.Find(e.PrID), Tracked.Prs.Find(e.PrID)?.AccountID ?? default);
        var from = atLaunch.LastPollAt.TryGetValue(account, out var at) ? at : Dates.DistantPast;
        return AutomationFile.Runs.LastOrDefault(r => r.PrID == e.PrID && r.At >= from && Earlier(r) && Stem(r.EventID) == stem && old?.SeenEventIDs.Contains(r.EventID) != true) is { } run && cameBack.Add(RunKey(run))
            ? e with { Id = run.EventID } : e;
    }

    private static string RunKey(RunRecord r) => $"{r.PrID}|{r.EventID}";
    /// <summary>Of a request from before this launch: started then, or waiting then and started since.</summary>
    private bool Earlier(RunRecord r) => r.At < launchedAt || waitedAtLaunch.Contains(RunKey(r));
    private static string? Stem(string id) => id.Length > 21 && (id.StartsWith("rr:", StringComparison.Ordinal) || id.StartsWith("assign:", StringComparison.Ordinal)) ? id[..^21] : null;

    /// <summary>
    /// After each check: a request whose run is older than this launch, on an item that was read since and does not ask any more, was withdrawn. The next one is a new
    /// one. Not for teams: GitHub's search names those late. A request withdrawn and made again before the first check cannot be told from the old one, and an item the saved state
    /// did not know yet is not read any more once its request is gone: there the next request is still taken for the old one, once.
    /// </summary>
    private void ForgetWithdrawn()
    {
        foreach (var run in AutomationFile.Runs.Where(x => Earlier(x) && !cameBack.Contains(RunKey(x))))
        {
            if (Stem(run.EventID) is not { } stem || stem.StartsWith("rr:team/", StringComparison.Ordinal) || Tracked.Prs.Find(run.PrID) is not { } pr) continue;
            if (atLaunch.Prs.Find(run.PrID) is { } old && pr.UpdatedAt <= old.UpdatedAt) continue;  // not read since
            var login = stem[(stem.IndexOf(':') + 1)..];
            bool Me(string x) => string.Equals(x, login, StringComparison.OrdinalIgnoreCase);
            if (!(stem.StartsWith("rr:", StringComparison.Ordinal) ? pr.Reviewers.Any(x => x.Requested && Me(x.Login)) : pr.Assignees.Any(Me))) cameBack.Add(RunKey(run));
        }
    }

    private static string EventKey(PREvent e) => $"{e.PrID}|{e.Id}";

    /// <summary>
    /// Saves the run queue before anything starts and logs each run that joins it, and each that leaves it without starting. A run that starts now stays in the
    /// file (`Admit` takes it). Returns the runs to start: without those that `pullping run now|cancel` or another copy took meanwhile.
    /// </summary>
    /// <param name="old">The queue before, without `missed`.</param>
    private ValueList<AutomationMatcher.Match> SaveQueue(AutomationMatcher.Planned plan, ValueList<QueuedRun> old, ValueList<QueuedRun> missed, ValueMap<string, ValueList<QueueEntry>> from)
    {
        if (plan.Queued == old && missed.Count == 0) return plan.Auto;
        var all = old.AddRange(missed);
        var starting = from.Values.SelectMany(x => x).ToValueList();
        ValueList<QueuedRun> gone = [];
        bool Gone(QueuedRun q) => gone.Any(x => QueueEntry.Of(x).Is(q));
        var saved = Change(file =>
        {
            var disk = file.QueuedRuns;
            gone = all.RemoveAll(x => disk.Any(QueueEntry.Of(x).Is));
            var others = disk.Where(x => !all.Any(q => QueueEntry.Of(q).Is(x)) && !plan.Queued.Any(q => Same(q, x)));  // another copy's
            file.QueuedRuns = [.. plan.Queued.Where(x => !Gone(x)), .. disk.Where(x => starting.Any(entry => entry.Is(x))), .. others];
        });
        if (!saved)
        {
            // What waited before still does. The rest is known here only.
            foreach (var m in plan.Auto.Where(x => from[RunPlan.Key(x)].Count > 0)) Note(m, NotSaved);
            Keep([.. plan.Auto.Where(x => from[RunPlan.Key(x)].Count == 0).Select(x => new QueuedRun(x.Automation.Id, x.Event)), .. plan.Queued.Where(x => !all.Any(QueueEntry.Of(x).Is))]);
            return [];
        }

        var (queue, now) = (plan.Queued.RemoveAll(Gone), Clock.Now);
        ValueList<AutomationMatcher.Match> logged = [.. plan.Auto, .. plan.Offers, .. plan.Limited, .. plan.Failed, .. plan.Skipped.Select(x => x.Match)];
        bool Replaced(QueuedRun q) => queue.Any(x => Same(x, q));
        bool GoesOn(QueuedRun q) => q.FirstReview is not null && queue.Select(x => x.Event).Concat(logged.Select(x => x.Event)).Any(e => EventKey(e) == EventKey(q.Event));
        // A delayed run may have started with a newer event.
        bool Told(QueuedRun q) => Gone(q) || logged.Any(m => m.Automation.Id == q.AutomationID && m.Pr.Id == q.Event.PrID && (q.Delay is not null || m.Event.Id == q.Event.Id));
        // A delayed run says it once, not for each event that joins it.
        static bool Known(QueuedRun was, QueuedRun q) => (q.Delay is not null ? was.Delay?.Id == q.Delay.Id : was.AutomationID == q.AutomationID && EventKey(was.Event) == EventKey(q.Event)) &&
            was.Until is null == q.Until is null && was.FirstReview is null == q.FirstReview is null;
        string Joined(QueuedRun q, Automation a)
        {
            if (q.Delay is not null && RuleDelay.Due(q, a, Tracked.Prs.Find(q.Event.PrID)) is var at && at > now)
                return $"{RuleDelay.StartsWords(at, now)}: this rule waits {RuleDelay.Words(a.DelayMinutes)} before it starts";
            if (q.FirstReview is not null) return $"waits for the first review here to end, {a.LongestWaitWords} at most";
            return q.Until is { } until ? $"waits until {Ages.Time(until)}: this rule ran here less than {AutomationMatcher.Gap(a)} ago"
                : $"queued: over {Math.Max(1, Settings.AutoRunsPerPoll)} automatic runs this poll (setting autoRunsPerPoll); starts on a later poll";
        }
        foreach (var q in queue.Where(q => !old.Any(was => Known(was, q))))
            if (Tracked.Prs.Find(q.Event.PrID) is { } pr && RuleOf(q.AutomationID) is { } rule) Note(rule, pr, q.Event.Kind, Joined(q, rule));
        foreach (var q in old.Where(q => !Replaced(q) && !GoesOn(q) && !Told(q)))
            if (Tracked.Prs.Find(q.Event.PrID) is { } pr && RuleOf(q.AutomationID) is { } rule)
                Note(rule, pr, q.Event.Kind, "queued run dropped: no longer matches or may not run (rule off, already ran, pull request muted or gone)");
        return plan.Auto.RemoveAll(m => gone.Any(q => q.AutomationID == m.Automation.Id && q.Event.PrID == m.Pr.Id) || from[RunPlan.Key(m)].Any(entry => gone.Any(entry.Is)));
    }

    /// <summary>The same wait of the same rule: a newer event may have replaced the one that waited.</summary>
    private static bool Same(QueuedRun a, QueuedRun b) => a.AutomationID == b.AutomationID && a.Event.PrID == b.Event.PrID && a.FirstReview is null == b.FirstReview is null;

    // MARK: Runs that could not be saved

    private const string NotSaved = "waits: PullPing could not save its run queue and tries again in a moment";
    /// <summary>How long the state is held back for them. After that a rule file nobody can write must not cost the rest of the state too.</summary>
    private const double KeepLimit = 600;

    /// <summary>
    /// Automatic runs that no file knows, because another program held the rule file. `SaveKept` puts them into its queue, and the next plan decides about them as
    /// about any queued run. Until then the state is held back (`StateStore.Hold`): when PullPing ends first, the next start finds their events again.
    /// </summary>
    private readonly List<QueuedRun> kept = [];
    private IDisposable? keptHold;
    private DateTimeOffset keptSince;

    private void Keep(ValueList<QueuedRun> runs)
    {
        if (runs.Count == 0) return;
        foreach (var q in runs)
            if (Tracked.Prs.Find(q.Event.PrID) is { } pr && RuleOf(q.AutomationID) is { } rule) Note(rule, pr, q.Event.Kind, NotSaved);
        if (kept.Count == 0) (keptHold, keptSince) = (State.Hold(), Clock.Now);
        kept.AddRange(runs);
    }

    /// <summary>On the clock, before a check is handled, and on Quit. True: there were some and they are in the file now.</summary>
    private bool SaveKept()
    {
        if (kept.Count == 0) return false;
        var saved = Change(file =>
        {
            foreach (var q in kept)
            {
                if (file.QueuedRuns.Any(x => Same(x, q) && x.Event.At > q.Event.At)) continue;
                file.QueuedRuns = file.QueuedRuns.RemoveAll(x => Same(x, q)).Add(q);
            }
        });
        if (saved) kept.Clear();
        if (saved || Clock.Now.Since(keptSince) > KeepLimit)
        {
            keptHold?.Dispose();
            keptHold = null;
        }
        return saved;
    }

    /// <summary>Heads-ups, then the stacks' runs aside (`HoldStacks`), `StartAutomatic` for the rest, `ReleaseStacks`.</summary>
    private void StartPlanned(RunPlan plan)
    {
        SendHeadsUps(plan.HeadsUp, plan.Agents);
        ValueList<QueueEntry> From(AutomationMatcher.Match m) => plan.From.Find(RunPlan.Key(m)) ?? [];
        bool Stacked(AutomationMatcher.Match m) => plan.Stacks.Contains(m.Pr.Id) && Stacks.Holds(m.Automation, m.Event);
        HoldStacks(plan.Start.Where(Stacked).ToValueList(), null, From);
        StartAutomatic(plan.Start.RemoveAll(Stacked), From, m => plan.PastCooldown.Contains(RunPlan.Key(m)));
        ReleaseStacks();
    }

    // MARK: Notices about runs that did not start

    private static string LimitWords(AutomationMatcher.Match m)
    {
        var n = m.Automation.LimitOf(Limit.MaxRunsPerPR);
        return $"it already ran {n} {(n == 1 ? "time" : "times")} on this {m.Automation.ItemNoun}";
    }

    private string LastError(AutomationMatcher.Match m) => AutomationFile.Runs.LastOrDefault(x => x.AutomationID == m.Automation.Id && x.PrID == m.Pr.Id && !x.Ok)?.Detail ?? "unknown error";

    /// <summary>
    /// Automatic runs that only their rule's runs per pull request stopped: one notice per rule and item (`AutomationFile.NoteLimit`), whose Run Anyway goes
    /// past the limit once.
    /// </summary>
    private void NoticeLimit(ValueList<AutomationMatcher.Match> stopped)
    {
        foreach (var m in News(stopped, (file, m) => file.NoteLimit(m.Automation, m.Pr.Id)))
        {
            var a = m.Automation;
            var own = a.Own(Limit.MaxRunsPerPR) is not null;
            Notice(m, $"{a.Name} reached its limit", $"{m.Pr.Ref.InWords}: {LimitWords(m)}, {(own ? $"the limit of {a.SourceOf(Limit.MaxRunsPerPR)}" : "the default for all rules")}. "
                + $"Change {Limit.MaxRunsPerPR.Title(a.ItemNoun)} in Settings › {(own ? SettingsPages.Rules : SettingsPages.Automations)}.", pastLimit: true, shared: !own);
        }
    }

    /// <summary>Automatic runs stopped by failed starts: one notice per rule and item, and one for an error that hits several (`AutomationFile.NoteFailure`).</summary>
    private void NoticeFailed(ValueList<AutomationMatcher.Match> stopped)
    {
        var now = Clock.Now;
        foreach (var m in News(stopped, (file, m) => file.NoteFailure(m.Automation, m.Pr.Id, LastError(m), now)))
            Notice(m, $"{m.Automation.Name} can't start", $"{m.Pr.Ref.InWords}: {m.Automation.LimitOf(Limit.FailedStarts)} starts failed, the last with: {LastError(m)}. "
                + "It tries again after the next commit. The same error on other pull requests is only listed in Activity.", pastLimit: false, shared: false);
    }

    /// <summary>The ones the user was not told yet. `isNew` marks it in the file.</summary>
    private ValueList<AutomationMatcher.Match> News(ValueList<AutomationMatcher.Match> stopped, Func<AutomationFile, AutomationMatcher.Match, bool> isNew)
    {
        ValueList<AutomationMatcher.Match> found = [];
        if (Settings.NotificationsEnabled && stopped.Count > 0) Change(file => found = stopped.Where(m => isNew(file, m)).ToValueList());
        return found;
    }

    /// <param name="shared">Its number is the default of all rules, in Automations.</param>
    private void Notice(AutomationMatcher.Match m, string title, string text, bool pastLimit, bool shared)
    {
        var a = m.Automation;
        Notifications.Note(title, text, Guid.NewGuid(),
        [
            new(a.Id, "Run Anyway", new($"anyway|{a.Id}|{m.Pr.Id}|{m.Event.Id}", () => Run(a, m.Pr.Id, m.Event, pastLimit: pastLimit))) { Glyph = Glyphs.Run },
            new(Automation.BackgroundID, "Open Settings", new($"limits|{a.Id}|{shared}", () =>
            {
                if (shared) Windows.ShowSettings(SettingsPages.Automations, "Limits");
                else ShowAutomation(a, limits: pastLimit);
            })),
        ]);
    }

    // MARK: Steps of Start, Tick and Reload

    /// <summary>At launch: the notices of deliveries went with the last PullPing, so the first look shows what still waits; and `ConfirmStarts`.</summary>
    private void RecoverRuns()
    {
        if (!Change(file => file.Deliveries = file.Deliveries.Select(x => x with { Notice = null }).ToValueList())) unsaved.Add(RecoverRuns);
        ConfirmStarts();
    }

    /// <summary>What a run is called whose window opened and whose agent never came up in it (`AgentRun`): not started again by itself.</summary>
    private const string NeverSeen = "Not confirmed: its window opened, but the agent was not seen";

    /// <summary>
    /// Starts that nobody saw succeed `Delivery.StartLimit` seconds later become "Not confirmed", each with a notice and Retry: the ones whose outcome never came
    /// (`AutomationStore.Unconfirmed`), and the ones whose window opened without an agent in it. They stay counted, so nothing starts again by itself.
    /// </summary>
    private void ConfirmStarts()
    {
        var now = Clock.Now;
        bool Late(RunRecord x) => now.Since(x.At) >= Delivery.StartLimit;
        // The files of a run are kept for 7 days; what is a day old is no news.
        bool Unseen(RunRecord x) => x is { Ok: true, Background: null, IsStarting: false, RunID: { } id } && x.Detail is not (RunRecord.NotConfirmed or NeverSeen) && Late(x) &&
            now.Since(x.At) < 86_400 && RunsFolder is { } folder && AgentRun.IsValidID(id) && File.Exists(AgentRun.RecordPath(folder, id)) && !File.Exists(AgentRun.StartedPath(folder, id));
        bool DidNotStart(RunRecord x)
        {
            try { return DeliveryDesk.ReadExit(AgentRun.ExitPath(RunsFolder!, x.RunID!))?.Code == AgentRun.NotStarted; }
            catch (Exception e) when (Live.IsFileTrouble(e)) { return false; }
        }
        // `agent-run` wrote down that the agent could not start: known, so the run failed, and nothing is asked.
        foreach (var run in AutomationFile.Runs.Where(x => Unseen(x) && DidNotStart(x)).DistinctBy(x => x.RunID).ToValueList())
        {
            const string why = "the agent could not start; its window says why";
            try { AutomationStore.Finish(run.RunID!, why); }
            catch (Exception e) when (Live.IsFileTrouble(e)) { return; }  // logged by the store; the clock comes again
            AutomationFile = AutomationStore.Load();
            var (name, item) = Named(run);
            Note(RuleOf(run.AutomationID) ?? Stand(run.AutomationID, name), Tracked.Prs.Find(run.PrID) ?? new(run.PrID, Guid.Empty, run.At) { Title = item }, null, why, false);
            RunFailed($"{name} didn't run", $"{item}: {why}", run.AutomationID, run.PrID, why);
            Touch();
        }
        var unseen = AutomationFile.Runs.Where(Unseen).Select(x => x.RunID).ToValueSet();
        var starting = AutomationFile.Runs.Any(x => x.IsStarting && Late(x));
        if (!starting && unseen.Count == 0) return;
        ValueList<RunRecord> late = [];
        try { if (starting) late = AutomationStore.Unconfirmed(now); }
        catch (Exception e) when (Live.IsFileTrouble(e)) { return; }  // logged by the store; the clock comes again
        if (unseen.Count > 0) Change(file =>
        {
            late = late.AddRange(file.Runs.Where(x => unseen.Contains(x.RunID)));
            file.Runs = file.Runs.Select(x => unseen.Contains(x.RunID) ? x with { Detail = NeverSeen } : x).ToValueList();
        });
        AutomationFile = AutomationStore.Load();
        // The other pull requests of a stack have the same run id: one notice, about the first.
        foreach (var run in late.DistinctBy(x => x.RunID))
        {
            var never = unseen.Contains(run.RunID);
            var (name, item) = Named(run);
            Note(RuleOf(run.AutomationID) ?? Stand(run.AutomationID, name), Tracked.Prs.Find(run.PrID) ?? new(run.PrID, Guid.Empty, run.At) { Title = item }, null,
                never ? "not confirmed: its window opened, but the agent was not seen" : "not confirmed: PullPing ended while it started");
            if (!Settings.NotificationsEnabled) continue;
            var id = new Guid(run.RunID!);
            Notifications.Note($"{name}: not confirmed", $"{item}: {(never ? "its window opened, but the agent was not seen in it" : "PullPing ended while it started, so it is not known whether the agent runs")}. "
                + "It is not started again by itself.", id, [new(run.AutomationID, "Retry", new($"again|{run.RunID}", () => StartAgain(run))) { Glyph = Glyphs.Refresh }]);
        }
        Touch();
    }

    /// <summary>"Fix CI · octo-org/widgets #12".</summary>
    private static (string Name, string Item) Named(RunRecord run) => run.Label.LastIndexOf(" · ", StringComparison.Ordinal) is >= 0 and var i ? (run.Label[..i], run.Label[(i + 3)..]) : (run.Label, "");

    /// <summary>
    /// Retry of a start that was not confirmed: a click, so it starts whatever the run counts say. When its files are there, the very same run is opened under a
    /// new id, and the old id is taken first: a window that comes up late then starts nothing beside it.
    /// </summary>
    private void StartAgain(RunRecord run)
    {
        Notifications.Dismiss(INotifications.NoteID(new Guid(run.RunID!)));
        var (name, item) = Named(run);
        if (Tracked.Prs.Find(run.PrID) is not { } pr) { RunFailed($"{name} didn't run", $"PullPing no longer tracks {item}.", run.AutomationID); return; }
        var e = pr.Events.FirstOrDefault(x => x.Id == run.EventID);
        LaunchPlan? plan = null;
        try
        {
            if (RunsFolder is { } folder && AgentRun.IsValidID(run.RunID!) && Files.Read(AgentRun.RecordPath(folder, run.RunID!)) is { } record)
            {
                var mine = Files.Claim(AgentRun.ClaimedPath(folder, run.RunID!));
                if (AgentRun.AgentOf(folder, run.RunID!) is not null)
                {
                    Notifications.SetRun(pr.Id, new(RunLine.Phases.Running, $"Agent running · {name}"));
                    Change(x => x.Runs = x.Runs.Select(y => y.RunID == run.RunID ? y with { Detail = "Started late" } : y).ToValueList());
                    return;
                }
                if (!mine && !File.Exists(AgentRun.ExitPath(folder, run.RunID!)))
                {
                    RunFailed($"{name} didn't run", $"{item}: its window is open, or it ended without a word. Look there first, then start it from the menu.", run.AutomationID, pr.Id);
                    return;
                }
                if (run.SessionID is { } session && Desk.IsOpen(session, (RuleOf(run.AutomationID) ?? Handler).Agent)) { RunFailed($"{name} didn't run", $"{item}: this session is open already", run.AutomationID, pr.Id); return; }
                plan = PlanAgain(folder, run.RunID!, record);
            }
        }
        catch (Exception problem) when (problem is DecodeException || Live.IsFileTrouble(problem))
        {
            // Its window may still come up, so nothing else is started beside it.
            RunFailed($"{name} didn't run", $"{item}: its run files can't be read: {problem.Message}", run.AutomationID, pr.Id);
            return;
        }
        if (plan is null)
        {
            // Nothing was written yet, so no window can come either: a run by hand, for the same event.
            if (run.AutomationID == Automation.HandlerID) RunHandler(pr.Id, run.Label.Contains("(new session", StringComparison.Ordinal) ? HandlerMode.New : HandlerMode.Handle, e);
            else if (RuleOf(run.AutomationID) is { } rule) Run(rule, pr.Id, e, false, OpenFocus.Show, [], true, false, new() { EventID = ManualID(Clock.Now) });
            else RunFailed($"{name} didn't run", "It was turned off, removed or expired.", run.AutomationID, pr.Id);
            return;
        }
        var saved = RuleOf(run.AutomationID);
        // As on the screen: a hook that did its one run is gone by now, and its limit was counted for the run that did not come.
        var admitted = AutomationStore.Admit(new()
        {
            Automation = saved, Trying = true, PastLimit = true, Pr = pr, Event = e, EventID = ManualID(Clock.Now), Name = name, RunID = plan.RunID, Conversation = run.SessionID, Now = Clock.Now,
            Check = (now, _) => RunCLI.ComingUp(run.SessionID, now, RunsDir, Programs, Clock.Now),
        });
        if (!admitted.Go) { RunFailed($"{name} didn't run", admitted.Reason, run.AutomationID, pr.Id); return; }
        var stand = saved ?? Stand(run.AutomationID, name);
        Notifications.SetRun(pr.Id, new(RunLine.Phases.Starting, $"Starting {name}…"));
        Later(async () =>
        {
            var (error, note) = await Open(plan);
            Finish(plan.RunID, error, plan.Launcher.Title + note);
            Note(stand, pr, e?.Kind, error ?? "started again with Retry", error is null);
            if (error is not null) RunFailed($"Couldn't start {name}", $"{pr.Ref.InWords}: {error}", run.AutomationID, pr.Id, error);
            else Notifications.SetRun(pr.Id, new(RunLine.Phases.Running, $"Agent running · {name} in {plan.Launcher.Title}"));
            Reload();
        });
    }

    /// <summary>The saved plan of a run (`record`) under a new id.</summary>
    private static LaunchPlan PlanAgain(string folder, string old, byte[] record)
    {
        var plan = LaunchPlan.FromJson(Json.Parse(record));
        var id = Guid.NewGuid().Lower();
        // The user's own line names the id, and the prompt file that is named after it.
        plan = plan with { RunID = id, CustomLine = plan.CustomLine.Select(x => x.Replace(old, id, StringComparison.Ordinal)).ToValueList() };
        if (plan.PromptPath.Length == 0) return plan;
        var prompt = Files.Read(AgentRun.PromptPath(folder, old)) ?? throw new DecodeException("the prompt file is missing");
        return plan with { PromptPath = AgentRun.PromptPath(folder, id), PromptText = System.Text.Encoding.UTF8.GetString(prompt) };
    }

    /// <summary>`Tick` calls it once a day, with Clean up session links on: links of items merged or closed `SessionCleanupDays` ago go (`SessionCleanup`), off the app's thread; each goes to the activity log.</summary>
    private void CleanUpSessions()
    {
        var (at, state, accounts, days, github) = (Clock.Now, Tracked, Accounts, Settings.SessionCleanupDays, GitHub);
        Later(async () =>
        {
            var outcome = await Task.Run(() => SessionCleanup.Run(AutomationStore, state, SessionCleanup.Readers(accounts, state, github), days, at, false, Http, SessionCleanup.OpenNow));
            if (SessionCleanup.Entries(outcome, at) is not { Count: > 0 } entries) return;
            Record(entries);
            Reload();
        });
    }

    /// <summary>`pullping background on` from a shell: one note and an activity line, so it never goes unseen.</summary>
    private void NoticeCLIBackground()
    {
        if (!Persist || AutomationFile.Background.TurnedOnBy is not { } by || !Change(file => file.Background = file.Background with { TurnedOnBy = null }) || !AutomationFile.Background.Enabled) return;
        var who = Shortened(by);
        Record([ActivityEntry.OfSetting("Background Runs", "Turned on", who, Clock.Now)]);
        Notifications.Note("Background Runs are on", $"Turned on from the command line{(who.Length == 0 ? "" : $" (by {who})")}. Review in Background and Summarize can now start your agent without a terminal; "
            + "rules with a background action run too. It posts nothing by itself.", Automation.BackgroundID,
            [new(Automation.BackgroundID, "Open Settings", new("settings|automations", () => Windows.ShowSettings(SettingsPages.Automations)))]);
    }

    private static string Shortened(string by) => Text.Count(by) > 12 ? Text.Prefix(by, 12) + "…" : by;

    /// <summary>One alert per automation the command line made automatic (`AutoNoticeAt` null), stamped in the file so it shows once.</summary>
    private void NoticeCLIAutomations()
    {
        static bool Due(Automation a) => a is { Source: "cli", Mode: RunMode.Auto, Enabled: true, AutoNoticeAt: null };
        if (!Persist || !AutomationFile.Automations.Any(Due)) return;
        var now = Clock.Now;
        ValueList<Automation> stamped = [];
        Change(file =>
        {
            stamped = file.Automations.Where(Due).ToValueList();
            file.Automations = file.Automations.Select(x => Due(x) ? x with { AutoNoticeAt = now } : x).ToValueList();
        });
        foreach (var a in stamped)
        {
            var kinds = string.Join(" or ", RawValue.All<EventKind>().Where(a.Kinds.Contains).Select(x => x.Label));
            // "pull requests" for the default targets, as before there was a choice.
            var items = a.AppliesTo == Automation.DefaultTargets ? "pull requests" : string.Join(" and ", RawValue.All<AutomationTarget>().Where(a.AppliesTo.Contains).Select(x => x.InWords));
            var scope = a.Scope switch { AutomationScope.Mine => $"your {items}", AutomationScope.Others => $"others' {items}", _ => items };
            var place = a.Pr?.InWords ?? scope + (a.Repos.Count == 0 ? "" : $" in {string.Join(", ", a.Repos)}");
            var by = a.By.Length == 0 ? "" : $" (by {Shortened(a.By)})";
            var wait = a.Delay > 0 ? $" {RuleDelay.Words(a.DelayMinutes)} after" : " when";
            var does = a.BackgroundAction is { } action ? $"drafts a {action switch { BackgroundAction.Review => "review", BackgroundAction.Triage => "triage reply", _ => "summary" }} in the background (it posts nothing)"
                : a.UsesLinkedSession ? "resumes the pull request's linked session" : $"starts {AutomationCLI.AgentWord(a)} in {a.Launcher.Title}";
            Notifications.Note($"{a.Name} runs automatically", $"Added from the command line{by}. PullPing {does} without asking{wait} {kinds} arrives on {place}. {RuleText.EveryComputer}", a.Id,
                [new(a.Id, "Open Settings", new($"settings|{a.Id}", () => ShowAutomation(a)))]);
        }
    }

    // MARK: Stacks and automatic runs (internal for tests)

    /// <summary>Puts a stack's runs aside until it goes quiet. Saved before anything starts, so a restart keeps them. (Swift's `hold`.)</summary>
    internal void HoldStacks(IReadOnlyList<AutomationMatcher.Match> matches, DateTimeOffset? at = null) => HoldStacks(matches, at, _ => []);
    private void HoldStacks(IReadOnlyList<AutomationMatcher.Match> matches, DateTimeOffset? at, Func<AutomationMatcher.Match, ValueList<QueueEntry>> from)
    {
        if (matches.Count == 0) return;
        var since = at ?? Clock.Now;
        var saved = Change(file =>
        {
            foreach (var m in matches)
            {
                file.StackRuns = Stacks.Adding(new(m.Automation.Id, m.Event, "", since, WaitReason.Stack.Raw()), file.StackRuns);
                file.QueuedRuns = file.QueuedRuns.RemoveAll(x => from(m).Any(entry => entry.Is(x)));
            }
        });
        if (!saved) Keep(matches.Where(x => from(x).Count == 0).Select(x => new QueuedRun(x.Automation.Id, x.Event)).ToValueList());
    }

    /// <summary>Starts one run for each held stack that went quiet (`Stacks.Release`).</summary>
    internal void ReleaseStacks(DateTimeOffset? now = null)
    {
        var held = AutomationFile.StackRuns;
        if (held.Count == 0) return;
        var (start, keep, dropped) = Stacks.Release(held, Tracked.Prs, AutomationFile.Automations, AutomationFile.Runs, AutomationFile.Enabled, IsPaused, Accounts, now ?? Clock.Now, AutomationFile.Sessions,
            Settings.AutoRunsPerPoll);
        Change(file => file.StackRuns = After(file.StackRuns, keep, dropped));
        NoteDropped(dropped, "stack run dropped");
        foreach (var match in start)
            Deliver(match, held.Where(w => match.Also.Prepend(match).Any(m => m.Automation.Id == w.AutomationID && m.Pr.Id == w.Event.PrID)).Select(QueueEntry.Of).ToValueList(), false);
    }

    private ValueList<QueueEntry> WaitsOf(AutomationMatcher.Match m) =>
        AutomationFile.WaitingRuns.Where(x => x.AutomationID == m.Automation.Id && x.Event.PrID == m.Pr.Id).Select(QueueEntry.Of).ToValueList();

    /// <summary>A run for a linked conversation, a stack or an event.</summary>
    private void Deliver(AutomationMatcher.Match m, ValueList<QueueEntry> from, bool pastCooldown) =>
        Run(m.Automation, m.Pr.Id, m.Event, true, OpenFocus.Show, m.Also, false, false, new() { From = from, PastCooldown = pastCooldown });

    /// <summary>Starts a report's automatic runs. Two rules on one event and one session: it hears of the item once.</summary>
    internal void StartAutomatic(IReadOnlyList<AutomationMatcher.Match> matches) => StartAutomatic(matches, _ => [], _ => false);
    private void StartAutomatic(IReadOnlyList<AutomationMatcher.Match> matches, Func<AutomationMatcher.Match, ValueList<QueueEntry>> queued, Func<AutomationMatcher.Match, bool> pastCooldown)
    {
        var started = new HashSet<(string Session, string PrID)>();
        foreach (var m in matches)
        {
            // What a starting run covers no longer waits.
            ValueList<QueueEntry> from = [.. queued(m), .. WaitsOf(m)];
            var a = m.Automation;
            var id = a.BackgroundAction is not null ? null : a.UsesLinkedSession ? LinkFor(m.Pr)?.SessionID : a.SessionID;
            if (!string.IsNullOrEmpty(id) && !started.Add((id, m.Pr.Id)))
            {
                Note(m, "the run just started on this pull request covers it");
                Leave(from);
                continue;
            }
            Deliver(m, from, pastCooldown(m));
            // Not planned or not admitted: it covers nothing.
            if (!string.IsNullOrEmpty(id) && AutomationFile.Runs.LastOrDefault(x => x.AutomationID == a.Id && x.PrID == m.Pr.Id && x.EventID == m.Event.Id)?.Ok != true) started.Remove((id, m.Pr.Id));
        }
    }

    /// <summary>These no longer wait, and nothing starts for them.</summary>
    private void Leave(ValueList<QueueEntry> entries)
    {
        if (entries.Count == 0) return;
        Change(file =>
        {
            file.QueuedRuns = file.QueuedRuns.RemoveAll(x => entries.Any(entry => entry.Is(x)));
            file.WaitingRuns = file.WaitingRuns.RemoveAll(x => entries.Any(entry => entry.Is(x)));
            file.StackRuns = file.StackRuns.RemoveAll(x => entries.Any(entry => entry.Is(x)));
        });
    }

    // MARK: Buttons of a pop-up

    /// <summary>
    /// An item's pop-up buttons (rule offers, then Handle with Agent) and what an automatic run on it still waits for. A reminder has no rule match of its own, so it
    /// offers the waiting run's button, without keeping the pop-up open.
    /// </summary>
    internal (ValueList<PanelAction> Actions, string? Waiting) AgentButtons(TrackedPR pr, IReadOnlyList<PREvent> events, IReadOnlyList<AutomationMatcher.Match> offers, DateTimeOffset now)
    {
        var undelivered = AutomationFile.Deliveries.FirstOrDefault(x => x.State is PendingDelivery.States.Waiting && x.PrID == pr.Id && x.TookOverAt is null);
        var waits = AutomationFile.WaitingRuns.Concat(AutomationFile.StackRuns).Where(x => x.Event.PrID == pr.Id)
            .Select(x => (Rule: AutomationMatcher.Current(x.AutomationID, AutomationFile.Automations, now), Wait: x)).Where(x => x.Rule is not null).Select(x => (Rule: x.Rule!, x.Wait)).ToValueList();
        var again = events.Any(x => x.Kind == EventKind.ReviewReminder)
            ? waits.Where(x => x.Wait.Reason != WaitReason.Stack && !offers.Any(o => o.Automation.Id == x.Rule.Id)).Select(x => new AutomationMatcher.Match(x.Rule, pr, x.Wait.Event)).ToValueList() : [];
        var handled = Handler.HandlerEvent(events, pr) is { } e ? HandlerActions(pr, e, Scenario.Derive(events, pr)) : [];
        return ([.. OfferActions(pr, offers), .. OfferActions(pr, again).Select(x => x with { KeepsOpen = false }), .. handled],
            waits.Count > 0 ? $"Waiting to run {waits[0].Rule.Name}: {waits[0].Wait.Reason.InWords}" : undelivered is null ? null : $"{undelivered.RuleName} waits for its session");
    }

    /// <summary>An item's ask-mode offers as pop-up buttons, each with its Open Without Showing twin where there can be one.</summary>
    internal ValueList<PanelAction> OfferActions(TrackedPR pr, IReadOnlyList<AutomationMatcher.Match> offers) => offers.Where(x => x.Pr.Id == pr.Id).Select(m =>
    {
        var a = m.Automation;
        var target = AutomationFile.TargetFor(a).Target;
        Act Start(OpenFocus focus) => new($"offer|{a.Id}|{m.Pr.Id}|{m.Event.Id}|{focus}", () => Run(a, m.Pr.Id, m.Event, focus: focus));
        var title = a.BackgroundAction?.TitleFor(pr.IsDiscussion) ?? $"Run {a.Name}";
        return new PanelAction(a.Id, title, Start(OpenFocus.Show))
        {
            // Open Without Showing: not for a background run or a custom command.
            Quiet = CanHide(a) ? Start(OpenFocus.Keep) : null,
            Help = a.BackgroundAction is null ? $"{title}: {(a.UsesLinkedSession && LinkFor(pr) is not null ? "resume the linked" : "start a new")} {a.Agent.Title} session, in {target.Name}" : null,
        };
    }).ToValueList();

    private bool CanHide(Automation a) => a.BackgroundAction is null && OpenFocus.Supported(AutomationFile.TargetFor(a).Target.Launcher);

    /// <summary>
    /// Handle with Agent on a pop-up: one button, or Resume Session and New Session when the item has a linked session, all on the default target; then a chevron
    /// with every choice (`Menus.Handler`) when there is more than the buttons hold.
    /// </summary>
    /// <param name="scenario">From the pop-up's events (null: the handler's event and the item).</param>
    internal ValueList<PanelAction> HandlerActions(TrackedPR pr, PREvent? e, Scenario? scenario)
    {
        if (!HandlerShownFor(pr)) return [];
        var (id, linked, target) = (pr.Id, LinkFor(pr) is not null, AutomationFile.DefaultTarget);
        ValueList<PanelAction> more = linked || AutomationFile.Targets.Count > 1 || BackgroundOn
            ? [new(Automation.HandlerMenuActionID, "More agent options", new("none", () => { })) { Menu = new($"handler|{id}|{e?.Id}|{scenario}", () => Menus.Handler(this, pr, e, scenario)) }] : [];
        var main = AgentStepOf(pr) is { State: AgentStep.States.Offer } step ? step.Help : null;
        // Each button's run, and its Open Without Showing twin (none when the default target can't).
        PanelAction Button(Guid action, string title, Action<OpenFocus> start, string? help = null)
        {
            Act Start(OpenFocus focus) => new($"{title}|{id}|{e?.Id}|{scenario}|{focus}", () => start(focus));
            return new(action, title, Start(OpenFocus.Show))
            {
                Quiet = OpenFocus.Supported(target.Launcher) ? Start(OpenFocus.Keep) : null,
                Help = help ?? (title == "New Session" ? $"Start a new {Handler.Agent.Title} session instead, in {target.Name}" : main),
            };
        }
        PanelAction New(string? help = null) => Button(Automation.HandlerID, "New Session", focus => RunHandler(id, HandlerMode.New, e, scenario: scenario, focus: focus), help);
        if (linked) return [Button(Automation.HandlerResumeActionID, "Resume Session", focus => RunHandler(id, HandlerMode.Resume, e, scenario: scenario, focus: focus)), New(), .. more];
        if (FoundSession(pr) is { } found)
        {
            if (!found.IsWeak) return [Button(Automation.HandlerResumeActionID, "Resume Earlier", focus => ResumeFound(found, id, e, scenario: scenario, focus: focus)), New(), .. more];
            var resume = new PanelAction(Automation.HandlerResumeActionID, $"Resume {found.ShownName}", new($"weak|{found.SessionID}|{id}|{e?.Id}", () => ResumeFound(found, id, e, scenario: scenario)))
            { Glyph = Glyphs.Undo, Help = $"Resume {found.ShownName} ({Ages.RelativeAge(found.ModifiedAt, Now)}), in {target.Name}: it only mentions this one" };
            return [New(main), resume, .. more];
        }
        FindSession(id, e);
        return [Button(Automation.HandlerID, "Handle with Agent", focus => RunHandler(id, HandlerMode.Handle, e, scenario: scenario, focus: focus)), .. more];
    }

    /// <summary>The Run Automation menu's Open Without Showing section: the rules that open a session in a terminal that can.</summary>
    internal ValueList<Automation> Keepable(IReadOnlyList<Automation> automations) => automations.Where(CanHide).ToValueList();

    // MARK: Handle with Agent

    /// <summary>`Handle`: resume the linked session when there is one, else a new session.</summary>
    internal enum HandlerMode { Handle, Resume, New }

    /// <summary>Handle with Agent's choices for an item, by target (`HandlerMenuModel`); then In Background, with Background Runs on.</summary>
    internal ValueList<HandlerMenuSection> HandlerSections(TrackedPR pr)
    {
        var found = FoundSession(pr);
        var weak = found?.IsWeak == true;
        var which = found is null ? null : $"{Text.Prefix(found.SessionID, 4)}…, {Ages.RelativeAge(found.ModifiedAt, Now)}";
        var earlier = found is { Title.Length: > 0, IsWeak: true } ? $"{found.ShownName} ({which})" : which;
        return
        [
            .. HandlerShownFor(pr) ? HandlerMenuModel.Sections(AutomationFile.Targets, LinkFor(pr)?.SessionID, earlier, weak) : [],
            .. BackgroundOn ? HandlerMenuModel.Background(BackgroundActions(pr), BackgroundRunOf(pr) is { Status.IsActive: true } run ? run.Background : null, pr.IsDiscussion) : [],
        ];
    }

    private static ValueList<BackgroundAction> BackgroundActions(TrackedPR pr) => RawValue.All<BackgroundAction>().RemoveAll(x => BackgroundQueue.Eligible(x, pr) is not null);

    /// <summary>The Handle with Agent menus show: the handler on (and for this kind of item), or Background Runs (on a discussion only when an action allows it).</summary>
    internal bool AgentMenuShown(TrackedPR pr) => HandlerShownFor(pr) || (BackgroundOn && (!pr.IsDiscussion || BackgroundActions(pr).Count > 0));

    /// <summary>A menu choice on an item.</summary>
    internal void Perform(HandlerChoice choice, string prID, PREvent? e, Scenario? scenario = null, OpenFocus focus = OpenFocus.Show)
    {
        var pr = Tracked.Prs.Find(prID);
        switch (choice)
        {
            case HandlerChoice.Handle x: RunHandler(prID, HandlerMode.Handle, e, target: x.Target, scenario: scenario, focus: focus); break;
            case HandlerChoice.Resume x: RunHandler(prID, HandlerMode.Resume, e, target: x.Target, prompt: x.Prompt, scenario: scenario, focus: focus); break;
            case HandlerChoice.New x: RunHandler(prID, HandlerMode.New, e, target: x.Target, scenario: scenario, focus: focus); break;
            case HandlerChoice.ResumeEarlier x:
                if (pr is not null && FoundSession(pr) is { } found) ResumeFound(found, prID, e, x.Target, scenario, focus);
                break;
            case HandlerChoice.FindEarlier: FindEarlierSession(prID); break;
            case HandlerChoice.Background x: StartBackground(x.Action, prID, e); break;
            case HandlerChoice.CancelBackground:
                if (pr is not null && BackgroundRunOf(pr)?.RunID is { } id) CancelBackground(id);
                break;
        }
    }

    /// <summary>
    /// A click on Handle with Agent, Resume Session or New Session. Needs Run Automations and the handler on; no caps but a double-click guard and its own runs
    /// per item, if it was given a number.
    /// </summary>
    /// <param name="edited">The editor's Try, unsaved.</param>
    /// <param name="target">An Open With choice (null: the default).</param>
    /// <param name="prompt">false: Resume Without Prompt.</param>
    /// <param name="scenario">null: from `e` and the item.</param>
    internal void RunHandler(string prID, HandlerMode mode, PREvent? e, Automation? edited = null, string? target = null, bool prompt = true, Scenario? scenario = null,
        OpenFocus focus = OpenFocus.Show) => RunHandler(prID, mode, e, edited, target, prompt, scenario, focus, again: false);

    private void RunHandler(string prID, HandlerMode mode, PREvent? e, Automation? edited, string? target, bool prompt, Scenario? scenario, OpenFocus focus, bool again)
    {
        const string title = "Handle with Agent didn't run";
        var now = Clock.Now;
        if (Tracked.Prs.Find(prID) is not { } pr || AccountOf(pr.AccountID) is not { } account) return;
        var file = AutomationStore.Load();
        if (!file.Enabled || (edited is null && !file.Handler.Enabled))
        {
            EventLog.Info("agent", "handler skipped: Handle with Agent or Run Automations is off");
            RunFailed(title, "Turn on Run Automations and Handle with Agent in Settings → Automations.", Automation.HandlerID, prID);
            return;
        }
        if (edited is null && AlreadyClicked(prID, e: e, @new: mode == HandlerMode.New, show: focus == OpenFocus.Show)) return;
        var saved = edited is null ? file.Handler : edited with { Defaults = file.Limits ?? [] };
        if ((saved.Refusal(pr) ?? AutomationMatcher.Blocked(saved, prID, "manual:", file.Runs, now, manual: true)) is { } reason) { RunFailed(title, reason, Automation.HandlerID, prID); return; }
        var resume = mode == HandlerMode.Resume || (mode == HandlerMode.Handle && file.LinkFor(pr.Ref) is not null);
        Begin(new(saved, saved with { SessionID = resume ? Automation.LinkedSession : null, Prompt = mode == HandlerMode.New ? Automation.PromptForNewSession(saved.Prompt) : saved.Prompt },
            pr, account.Login, e, ManualID(now), $"handler|{prID}", file, now)
        {
            Target = target, Prompt = prompt || !resume, Scenario = scenario, Focus = focus, Trying = edited is not null,
            Again = again ? null : () => RunHandler(prID, mode, e, edited, target, prompt, scenario, focus, again: true),
        });
    }

    // MARK: Runs

    private static string ManualID(DateTimeOffset now) => $"manual:{now.Iso()}";

    /// <summary>What `Run` is told beside Swift's parameters.</summary>
    private sealed record RunWay
    {
        /// <summary>What it waited as: `Admit` takes it.</summary>
        internal ValueList<QueueEntry> From { get; init; } = [];
        internal bool PastCooldown { get; init; }
        /// <summary>null: the event's, or a new one for a run by hand.</summary>
        internal string? EventID { get; init; }
        /// <summary>The rule changed while the run was planned, and this is the second try.</summary>
        internal bool Again { get; init; }
    }

    /// <summary>
    /// Admits, launches and records one run. Every run checks the duplicate and max-runs caps. Every run but Try launches the automation as saved now,
    /// and not at all once it is off, removed or expired.
    /// </summary>
    /// <param name="e">null = by hand (Run menu, Try).</param>
    /// <param name="auto">Started on its own; it shows its session as its settings say (`AutomationFile.FocusFor`). A click: `focus`.</param>
    /// <param name="also">The other items of a stack that this run covers.</param>
    /// <param name="pastLimit">The limit notice's Run Anyway, one run past the max-runs cap.</param>
    /// <param name="trying">The rule editor's Try, perhaps with a new prompt.</param>
    internal void Run(Automation automation, string prID, PREvent? e, bool auto = false, OpenFocus focus = OpenFocus.Show, IReadOnlyList<AutomationMatcher.Match>? also = null,
        bool pastLimit = false, bool trying = false) => Run(automation, prID, e, auto, focus, (also ?? []).ToValueList(), pastLimit, trying, new());

    private void Run(Automation automation, string prID, PREvent? e, bool auto, OpenFocus focus, ValueList<AutomationMatcher.Match> also, bool pastLimit, bool trying, RunWay way)
    {
        var now = Clock.Now;
        if (Tracked.Prs.Find(prID) is not { } pr || AccountOf(pr.AccountID) is not { } account) return;
        var file = AutomationStore.Load();
        if (!file.Enabled) return;
        // One that started by itself has nobody to see why it did not, but for the note: the activity log says it too, and it waits no longer.
        void Refuse(string reason)
        {
            EventLog.Info("agent", $"run skipped: {reason}");
            RunFailed($"{automation.Name} didn't run", reason, automation.Id, prID);
            if (!auto) return;
            Note(automation, pr, e?.Kind, $"not started: {reason}");
            Leave(way.From);
        }
        var current = trying ? automation with { Defaults = file.Limits ?? [] } : AutomationMatcher.Current(automation.Id, file.Automations, now);
        if (current is null) { Refuse("It was turned off, removed or expired."); return; }
        if (current.Refusal(pr) is { } refusal) { Refuse(refusal); return; }
        var eventID = way.EventID ?? e?.Id ?? ManualID(now);
        var key = $"{current.Id.Upper()}|{prID}|{eventID}";
        if (Launching.Contains(key) || (!auto && !trying && AlreadyClicked(prID, current.Id, e, show: focus == OpenFocus.Show))) return;
        if (AutomationMatcher.Blocked(pastLimit ? AutomationMatcher.Unlimited(current) : current, prID, eventID, file.Runs, now, manual: true) is { } blocked) { Refuse(blocked); return; }
        // A background rule ends in a draft: no terminal, no target, session or prompt of its own. It is admitted there, with what it waited as.
        if (current.BackgroundAction is { } action) { StartBackground(action, prID, e, current, auto, pastLimit, trying, way); return; }
        Begin(new(current, current, pr, account.Login, e, eventID, key, file, now)
        {
            Auto = auto, Focus = auto ? null : focus, Also = also, From = way.From, PastCooldown = way.PastCooldown, PastLimit = pastLimit, Trying = trying,
            Again = way.Again ? null : () => Run(automation, prID, e, auto, focus, also, pastLimit, trying, way with { Again = true }),
        });
    }

    /// <summary>One start, ready to be planned.</summary>
    /// <param name="Saved">As it is in the file (or on the editor's screen, with `Trying`): what `Admit` compares.</param>
    /// <param name="Automation">As it is to run: another session or prompt than the saved one.</param>
    /// <param name="Key">`Launching`.</param>
    private sealed record RunStart(Automation Saved, Automation Automation, TrackedPR Pr, string Login, PREvent? Event, string EventID, string Key, AutomationFile File, DateTimeOffset At)
    {
        internal bool Auto { get; init; }
        internal string? Target { get; init; }
        internal bool Prompt { get; init; } = true;
        /// <summary>null: from the event and the item.</summary>
        internal Scenario? Scenario { get; init; }
        /// <summary>null: what the run's session, rule or Settings say (`AutomationFile.FocusFor`, automatic runs).</summary>
        internal OpenFocus? Focus { get; init; } = OpenFocus.Show;
        internal TakeOver? TakeOver { get; init; }
        /// <summary>The delivery (`PendingDelivery.Key`) this run takes over.</summary>
        internal string? Replaces { get; init; }
        internal ValueList<AutomationMatcher.Match> Also { get; init; } = [];
        internal ValueList<QueueEntry> From { get; init; } = [];
        internal bool PastCooldown { get; init; }
        internal bool PastLimit { get; init; }
        internal bool Trying { get; init; }
        /// <summary>Reads, plans and asks once more; null: this was the second time.</summary>
        internal Action? Again { get; init; }
    }

    /// <summary>
    /// Resolves a linked session and the target, plans, admits, launches and records one run. A new Claude session starts with an id PullPing picks and, once
    /// launched, is the item's linked session. A run that can't be planned is admitted too: it is recorded and counts as a failed start.
    /// </summary>
    private void Begin(RunStart s)
    {
        if (Launching.Contains(s.Key)) return;
        var (pr, file, a, e) = (s.Pr, s.File, s.Automation, s.Event);
        if (a.UsesLinkedSession && !a.StartsNewWithoutLink && file.LinkFor(pr.Ref) is null)
        {
            var none = LaunchError.NoLinkedSession().Message;
            EventLog.Info("agent", $"run skipped: {none}");
            RunFailed($"{a.Name} didn't run", $"{pr.Ref.InWords}: {none}", a.Id, pr.Id, none);
            if (!s.Auto) return;
            Note(a, pr, e?.Kind, $"not started: {none}");
            Leave(s.From);
            return;
        }
        Launching.Add(s.Key);
        var click = $"{a.Id.Upper()}|{pr.Id}|{s.EventID}";
        if (!s.Auto)
        {
            var place = file.Targets.FirstOrDefault(x => x.Id == (s.Target ?? a.Target)) ?? file.DefaultTarget;
            ClickedRuns = ClickedRuns.SetItem(pr.Id, new(a.Name, place.Name, place.Launcher, a.Id, e?.Id, click, a.Agent, null, s.At));
        }
        var scenario = s.Scenario ?? Scenario.Derive(e is null ? [] : [e], pr);
        var (note, conversation) = ("", (string?)null);
        string? newID = null, error = null;
        LaunchPlan? plan = null;
        PendingDelivery? delivery = null;
        var runID = Guid.NewGuid().Lower();
        try
        {
            var index = IndexOf(file.RepoFolders);
            (a, var relinked, note, var opens) = file.Resolved(a, pr.Ref, LiveEnvironment, s.Target, pr.HeadRef, index);
            if (relinked is not null) Change(x => x.SetLink(relinked));
            newID = LaunchPlanner.NewSessionID(a);
            // Where the item's code is: its linked session's folder, else that of a found session that worked on it (`RepoLocator` hints).
            var found = this.Found.TryGetValue(pr.Id, out var entry) && entry.Candidate is { IsWeak: false } candidate ? candidate : null;
            plan = LaunchPlanner.Plan(a, pr, e, s.Login, runID, RunsDir, Paths.Home(LiveEnvironment), new()
            {
                NewSessionID = newID, Folders = file.RepoFolders, Index = index, Hints = new[] { file.LinkFor(pr.Ref)?.Cwd, found?.WorkDir, found?.LaunchDir }.OfType<string>().ToValueList(),
                Installed = Terminals.IsInstalled, Target = opens, Prompt = s.Prompt, Scenario = scenario, Task = file.TaskText(scenario), ResumeNote = file.ResumeNote, SessionLife = file.SessionLifeNote,
                TakeOver = s.TakeOver, Focus = s.Focus ?? file.FocusFor(a, pr.Ref), ByHand = !s.Auto,
                // With the real terminals only: where the agent's program is looked for, so that a missing one is said at once.
                Env = Terminals is TerminalLauncher && OperatingSystem.IsWindows() ? AgentRun.UserEnvironment() : null,
            });
            if (s.Also.Count > 0) plan = plan with { PromptText = Stacks.PromptText([(pr.Url.Text, pr.HeadOID), .. s.Also.Select(x => (x.Pr.Url.Text, x.Pr.HeadOID))]) + "\n\n" + plan.PromptText };
            conversation = string.IsNullOrEmpty(a.SessionID) ? null : a.SessionID;
            if (conversation is not null && s.Prompt)
                delivery = new()
                {
                    RuleID = a.Id, RuleName = a.Name, PrID = pr.Id, Url = pr.Url.Text, Repo = pr.Repo, Number = pr.Number, EventID = s.EventID, Label = e?.Kind.Label ?? "Manual run", Actor = e?.Actor ?? s.Login,
                    Head = pr.HeadOID, Conversation = conversation, Agent = a.Agent, Cwd = plan.Cwd, Prompt = plan.PromptText, CreatedAt = s.At,
                    Name = file.LinkFor(pr.Ref) is { } known && known.SessionID == conversation ? known.Name : null, AgentCommand = a.AgentCommand.Length == 0 ? null : a.AgentCommand,
                    Target = opens.Id, Focus = plan.Focus, Event = e, Hours = a.LimitOf(Limit.HoursWaiting),
                };
            // Resume Without Prompt has nothing to deliver, and a second copy of an open conversation damages it.
            else if (conversation is not null && Desk.IsOpen(conversation, a.Agent, s.At)) error = $"This session is open already{(Desk.Place(conversation) is { } where ? $" ({where})" : "")}";
        }
        catch (Exception problem) when (problem is LaunchError || Live.IsFileTrouble(problem)) { error = problem.Message; }
        if (error is not null) EventLog.Error("agent", $"run not planned: {error}");
        var name = AutomationCLI.RunName(a, scenario, s.Prompt);

        var alone = delivery is null && error is null ? conversation : null;
        var admitted = AutomationStore.Admit(new()
        {
            Automation = s.Saved, Trying = s.Trying, Pr = pr, Event = e, EventID = s.EventID, Auto = s.Auto, PastCooldown = s.PastCooldown, PastLimit = s.PastLimit, From = s.From,
            Conversation = alone, Delivery = delivery, Detail = a.Launcher.Title + note, Also = s.Also, Name = name, RunID = runID, Now = s.At,
            Check = (now, _) => RunCLI.ComingUp(alone, now, RunsDir, Programs, s.At),
        });
        if (!admitted.Go)
        {
            NotAdmitted(s, admitted, click);
            return;
        }
        AutomationFile = admitted.File! with { };  // what waited is gone from it: nobody may see it as waiting while the window opens
        // A stack's resumed session is linked to all it covers. One that takes over links itself, once the old one is out of reach for good.
        var linkID = s.TakeOver is not null ? null : newID ?? (s.Also.Count == 0 ? null : a.SessionID);
        var link = linkID is null || plan is null ? null : new SessionLink(pr.Ref, a.Agent, linkID, plan.Cwd, s.At, "app", "");
        void Links(AutomationFile x)
        {
            if (link is null || x.LinkFor(pr.Ref)?.SetAt > link.SetAt) return;  // saved late: a newer one stays
            x.SetLink(link);
            foreach (var other in s.Also) x.SetLink(link with { Pr = other.Pr.Ref });
        }
        var session = delivery?.Conversation ?? link?.SessionID ?? newID ?? conversation;
        if (delivery is not null)
        {
            Notifications.SetRun(pr.Id, new(RunLine.Phases.Starting, $"Starting {name}…"));
            if (link is not null) Change(Links);
            Started(s, a, click, scenario, null, session, delivery);
        }
        else if (error is not null) Ended(error, "");
        else
        {
            Notifications.SetRun(pr.Id, new(RunLine.Phases.Starting, $"Starting {name}…"));
            Later(async () =>
            {
                var (failed, more) = await Open(plan!);
                Ended(failed, more);
            });
        }

        void Ended(string? why, string more)
        {
            Finish(runID, why, a.Launcher.Title + note + more, x =>
            {
                if (why is null) { Links(x); if (newID is not null) x.Runs = x.Runs.Select(y => y.RunID == runID ? y with { SessionID = newID } : y).ToValueList(); }
                // The session that was to take over did not start: the event is the old one's again.
                else if (s.Replaces is { } replaced) GiveBack(x, replaced, s.At);
            });
            Started(s, a, click, scenario, why, session, null);
        }
    }

    /// <param name="at">When the session that did not start was to take over. A later take-over stays.</param>
    private static void GiveBack(AutomationFile file, string key, DateTimeOffset at) =>
        file.Deliveries = file.Deliveries.Select(x => x.Key == key && x.TookOverAt <= at ? x with { TookOverAt = null } : x).ToValueList();
    private void GiveBack(string key, DateTimeOffset at)
    {
        if (!Change(x => GiveBack(x, key, at))) unsaved.Add(() => GiveBack(key, at));
    }

    /// <summary>Opens the window of an admitted run. Whatever goes wrong is its error: the run must not stay "Starting".</summary>
    private async Task<(string? Error, string Note)> Open(LaunchPlan plan)
    {
        try { return await Terminals.Launch(plan); }
        catch (Exception e) { return (e.Message, ""); }
    }

    /// <summary>`AutomationStore.Finish`. When it can't be saved the run stays "Starting", and `ConfirmStarts` asks about it.</summary>
    private void Finish(string runID, string? error, string detail, Action<AutomationFile>? then = null)
    {
        try { AutomationStore.Finish(runID, error, detail, then); }
        catch (Exception e) when (Live.IsFileTrouble(e)) { EventLog.Error("agent", "the outcome of a run was not saved", e); unsaved.Add(() => Finish(runID, error, detail, then)); }
    }

    /// <summary>An admitted run started (or did not: `error`): the activity log, its pop-up's line, the clicked run, and the look at its delivery.</summary>
    /// <param name="a">As resolved.</param>
    private void Started(RunStart s, Automation a, string click, Scenario scenario, string? error, string? session, PendingDelivery? delivery)
    {
        var pr = s.Pr;
        var name = AutomationCLI.RunName(a, scenario, s.Prompt);
        Record([ActivityEntry.OfRun(a, pr, s.Login, s.Event?.Kind, error, s.At, scenario, s.Prompt)]);
        if (error is not null) RunFailed($"Couldn't start {name}", $"{pr.Ref.InWords}: {error}", a.Id, pr.Id, error);
        else if (delivery is null) Notifications.SetRun(pr.Id, new(RunLine.Phases.Running, $"Agent running · {name} in {a.Launcher.Title}"));
        Launching.Remove(s.Key);
        if (!s.Auto && delivery is not null) ClickedDeliveries = ClickedDeliveries.Add(delivery.Key);
        if (!s.Auto && ClickedRuns.Find(pr.Id) is { } run && run.Key == click)
        {
            run = run with { Agent = a.Agent, Session = session };
            // The notice says why it did not start.
            ClickedRuns = error is not null ? ClickedRuns.Remove(pr.Id) : ClickedRuns.SetItem(pr.Id, delivery is null ? run.RunsAt(Clock.Now) : run);
            FollowClicked();
        }
        Reload();
        if (delivery is not null || s.Replaces is not null) FollowDeliveries();
    }

    /// <summary>Outcomes that could not be saved while another program held the rule file: the clock tries them again, and Quit once.</summary>
    private readonly List<Action> unsaved = [];
    private void SaveUnsaved()
    {
        var again = unsaved.ToArray();
        unsaved.Clear();
        foreach (var work in again)
        {
            // Quit does not wait a second for each of them.
            if (stopped && unsaved.Count > 0) return;
            Tried("not saved a second time", work);
        }
    }

    /// <summary>Nothing was saved, so nothing starts.</summary>
    private void NotAdmitted(RunStart s, Admitted no, string click)
    {
        Launching.Remove(s.Key);
        if (!s.Auto && ClickedRuns.Find(s.Pr.Id)?.Key == click) ClickedRuns = ClickedRuns.Remove(s.Pr.Id);
        if (no.Result == AdmissionResult.Stale && s.Again is { } again)
        {
            again();
            return;
        }
        if (no.Result == AdmissionResult.Failed && s is { Auto: true, From.Count: 0, Event: { } e }) { Keep([new(s.Saved.Id, e)]); return; }
        if (s.Replaces is { } replaced) GiveBack(replaced, s.At);
        // Started or cancelled by the command line or another copy a moment ago: that one says what happened. Switched off: it waits.
        var taken = no.File is { } file && s.From.Any(entry => !file.QueuedRuns.Any(entry.Is) && !file.WaitingRuns.Any(entry.Is) && !file.StackRuns.Any(entry.Is));
        if (!taken && no.File?.Enabled != false)
        {
            EventLog.Info("agent", $"run not admitted: {no.Reason}");
            // Not saved for now: what waited goes on waiting, and each try would beep.
            if (s.Auto && no.Result == AdmissionResult.Failed) { Note(s.Automation, s.Pr, s.Event?.Kind, NotSaved); Reload(); return; }
            RunFailed($"{s.Automation.Name} didn't run", $"{s.Pr.Ref.InWords}: {no.Reason}", s.Automation.Id, s.Pr.Id, no.Reason);
            if (s.Auto) Note(s.Automation, s.Pr, s.Event?.Kind, $"not started: {no.Reason}");
            if (no.Result != AdmissionResult.Failed) Leave(s.From);
        }
        Reload();
    }

    /// <summary>
    /// A run that didn't start: a beep alone went unnoticed, so the item's pop-up (`prID`) says why in place of its buttons, or a note when it has none on
    /// screen (Recent Runs and the log keep it too).
    /// </summary>
    /// <param name="reason">The line's words on the item's own pop-up (no "owner/repo #n:" there), first so a cut keeps it.</param>
    private void RunFailed(string title, string message, Guid id, string? prID = null, string? reason = null)
    {
        Windows.Beep();
        if (prID is not null && Notifications.SetRun(prID, new(RunLine.Phases.Failed, $"{reason ?? message} · {title}"))) return;
        Notifications.Note(title, message, id, []);
    }
    /// <summary>Runs being launched, by automation, item and event (handler: "handler|item"): a double click starts one. The lasting guard is `Admit`.</summary>
    internal HashSet<string> Launching { get; } = new(StringComparer.Ordinal);

    private string RunsDir => RunsFolder ?? Path.Combine(Path.GetTempPath(), "runs");  // a memory store only names files there, it writes none

    // MARK: Helpers of this part

    private Automation? RuleOf(Guid id) => id == Automation.HandlerID ? Handler : AutomationFile.Automations.FirstOrDefault(x => x.Id == id);
    /// <summary>For an activity line about a rule that is gone.</summary>
    private static Automation Stand(Guid id, string name) => new(name, [], "", "", id);

    /// <summary>A line in the activity log about a run that did not start, waits or goes on.</summary>
    private void Note(Automation a, TrackedPR pr, EventKind? e, string text, bool? ok = null) =>
        Record([ActivityEntry.OfRun(a, pr, AccountOf(pr.AccountID)?.Login ?? "", e, null, Clock.Now) with { Ok = ok, Error = text }]);
    private void Note(AutomationMatcher.Match m, string text) => Note(m.Automation, m.Pr, m.Event.Kind, text);

    /// <summary>
    /// Changes the rule file and reads it again. False: another program held it or the disk refused, and nothing changed. The store logged it; what a
    /// caller can't do without it, it must not do.
    /// </summary>
    private bool Change(Action<AutomationFile> body)
    {
        try { AutomationStore.Mutate(body); }
        catch (Exception e) when (Live.IsFileTrouble(e)) { return false; }
        AutomationFile = AutomationStore.Load();
        return true;
    }

    /// <summary>Work that goes on beside the app's thread and comes back to it. An error ends that work, never the app.</summary>
    private static async void Later(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) { EventLog.Error("agent", "a step was not finished", e); }
    }

    // MARK: Earlier sessions

    /// <summary>Earlier sessions found per item, misses too; kept 10 minutes.</summary>
    internal Dictionary<string, (SessionCandidate? Candidate, int Scanned, DateTimeOffset At)> Found { get; } = new(StringComparer.Ordinal);
    private readonly HashSet<string> finding = new(StringComparer.Ordinal);
    private Task search = Task.CompletedTask;

    /// <summary>The earlier session found for an item without a link. (Swift's `foundSession(for:)`.)</summary>
    internal SessionCandidate? FoundSession(TrackedPR pr) => LinkFor(pr) is null && Found.TryGetValue(pr.Id, out var entry) && Clock.Now.Since(entry.At) < 600 ? entry.Candidate : null;

    /// <summary>
    /// Looks for the session that last worked on an item without a link, in the background, one search at a time, when Look for earlier sessions is on and nothing is
    /// known yet. A found one turns an open pop-up's Handle with Agent into Resume Earlier and New Session. Screens call it when an item is opened.
    /// </summary>
    internal void FindSession(string prID, PREvent? e = null)
    {
        if (!AutomationFile.FindSessions || finding.Contains(prID) || (Found.TryGetValue(prID, out var entry) && Clock.Now.Since(entry.At) < 600)) return;
        Later(() => Search(prID, e));
    }

    /// <summary>null: the item is gone or has a link.</summary>
    private async Task<(SessionCandidate? Candidate, int Scanned)?> Search(string prID, PREvent? e)
    {
        if (Tracked.Prs.Find(prID) is not { } pr || LinkFor(pr) is not null) return null;
        finding.Add(prID);
        var (previous, env, now) = (search, LiveEnvironment, Clock.Now);
        var mine = Find();
        search = mine;
        try
        {
            var result = await mine;
            var candidate = result.Candidates.FirstOrDefault();
            Found[prID] = (candidate, result.Scanned, Clock.Now);
            Touch();
            if (candidate is not null && Tracked.Prs.Find(prID) is { } still) Notifications.ReplaceHandlerActions(prID, HandlerActions(still, e, null));
            return (candidate, result.Scanned);
        }
        finally { finding.Remove(prID); }

        async Task<SessionFinder.Found> Find()
        {
            try { await previous; } catch (Exception) { }  // its own caller has it
            return await Task.Run(() => SessionFinder.Find(pr.Url, pr.Repo, pr.Number, pr.IsPullRequest ? pr.HeadRef : null, env, null, now, pr.CreatedAt));
        }
    }

    /// <summary>Find Earlier Session…: searches now, whatever the setting, and says what it found in a note with Resume and New Session.</summary>
    internal void FindEarlierSession(string prID) => Later(async () =>
    {
        if (await Search(prID, null) is not var (candidate, scanned) || Tracked.Prs.Find(prID) is not { } pr) return;
        var title = $"Earlier session · {pr.Ref.InWords}";
        if (candidate is not { } c) { Notifications.Note(title, $"No earlier session found (searched {scanned} transcripts).", Automation.HandlerID, []); return; }
        var name = c.Title.Length == 0 ? "" : $" — \u201C{c.Title}\u201D";
        var resume = new PanelAction(Automation.HandlerResumeActionID, "Resume", new($"found|{c.SessionID}|{prID}", () => ResumeFound(c, prID, null)));
        var start = new PanelAction(Automation.HandlerID, "New Session", new($"new|{prID}", () => RunHandler(prID, HandlerMode.New, null)));
        Notifications.Note(title, $"{(c.IsWeak ? "Only mentioned in " : "Found ")}{c.Agent.Raw()} {Text.Prefix(c.SessionID, 8)}… {Ages.RelativeAge(c.ModifiedAt, Clock.Now)}{name} in {Tilde(c.LaunchDir)}"
            + (c.MayBeOpen ? ". It may be open in another terminal." : ""), Automation.HandlerID, c.IsWeak ? [start, resume] : [resume, start]);
    });

    private string Tilde(string path) => Paths.Home(LiveEnvironment) is var home && Paths.Inside(path, home) ? "~" + path[Math.Min(path.Length, Path.TrimEndingDirectorySeparator(home).Length)..] : path;

    /// <summary>Resume Earlier Session: links the found one, then Resume Session. Nothing is linked without this click.</summary>
    internal void ResumeFound(SessionCandidate found, string prID, PREvent? e, string? target = null, Scenario? scenario = null, OpenFocus focus = OpenFocus.Show)
    {
        if (Tracked.Prs.Find(prID) is not { } pr) return;
        if (found.Link(pr.Ref, Clock.Now, "") is not { } link) { Notifications.Note($"Earlier session · {pr.Ref.InWords}", "Not resumed: its folders are gone.", Automation.HandlerID, []); return; }
        MutateAutomationFile(file => file.SetLink(link));
        RunHandler(prID, HandlerMode.Resume, e, target: target, scenario: scenario, focus: focus);
    }
}
