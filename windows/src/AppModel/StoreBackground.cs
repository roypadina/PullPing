using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>Background runs and their drafts: Swift's `Store` 1833 to 2070.</summary>
internal sealed partial class Store
{
    /// <summary>The runs whose agent this app started, by run id.</summary>
    private readonly Dictionary<string, BackgroundJob> backgroundJobs = new(StringComparer.Ordinal);

    /// <summary>Background Runs in Settings, Automations, under Run Automations.</summary>
    internal bool BackgroundOn => AutomationFile.Enabled && AutomationFile.Background.Enabled;
    /// <summary>The item's latest background run (the detail column's Agent Draft section, Cancel in the menus). (Swift's `backgroundRun(for:)`.)</summary>
    internal RunRecord? BackgroundRunOf(TrackedPR pr) => AutomationFile.Runs.LastOrDefault(x => x.PrID == pr.Id && x.Background is not null);
    /// <summary>A run's draft while it exists (7 days, until discarded or posted).</summary>
    internal BackgroundDraft? DraftOf(string runID)
    {
        BackgroundDraft? draft = null;
        if (RunsFolder is { } folder) Tried("draft not read", () => draft = BackgroundDraft.Load(runID, folder));
        return draft;
    }
    /// <summary>`runs` beside the rule file; null for a memory store.</summary>
    internal string? RunsFolder => AutomationStore.RunsDirectory;

    /// <summary>At launch: runs that were running when PullPing ended stay interrupted; the queue goes on.</summary>
    private void RecoverBackground()
    {
        AutomationStore.Mutate(file =>
        {
            var runs = file.Runs;
            BackgroundQueue.Recover(ref runs, file.LimitOf(Limit.BackgroundStartMinutes), Clock.Now);
            file.Runs = runs;
        });
        mustRecover = false;
        Reload();
    }
    /// <summary>Until it is done nothing starts in the background: the runs of the last time would hold the slots.</summary>
    private bool mustRecover;

    /// <summary>
    /// Review in Background or Summarize (a menu, `rule`'s background action; `auto`: a rule on its own): admits and queues the run, starts it when a slot is free. A
    /// refusal is logged; a click also gets a note.
    /// </summary>
    internal void StartBackground(BackgroundAction action, string prID, PREvent? e, Automation? rule = null, bool auto = false) =>
        StartBackground(action, prID, e, rule, auto, pastLimit: false, trying: false, new());

    /// <summary>`Run` with a background rule. `way.From` is taken in the same change that queues the run, or goes when the run is refused.</summary>
    private void StartBackground(BackgroundAction action, string prID, PREvent? e, Automation? rule, bool auto, bool pastLimit, bool trying, RunWay way)
    {
        if (Tracked.Prs.Find(prID) is not { } pr || AccountOf(pr.AccountID) is not { } account) return;
        var (t, title) = (Clock.Now, rule?.Name ?? action.TitleFor(pr.IsDiscussion));
        var start = new Admission
        {
            Automation = rule, Trying = trying, Pr = pr, Event = e, EventID = way.EventID ?? e?.Id ?? ManualID(t), Auto = auto, PastCooldown = way.PastCooldown, PastLimit = pastLimit,
            From = way.From, Background = action, Now = t,
        };
        var admitted = AutomationStore.Admit(start);
        // The rule was saved again since it was read: as it is now, once.
        if (admitted.Result == AdmissionResult.Stale && AutomationMatcher.Current(rule!.Id, admitted.File!.Automations, t) is { } now && now.BackgroundAction == action)
            admitted = AutomationStore.Admit(start with { Automation = now });
        Reload();
        if (admitted.Result == AdmissionResult.Failed && auto && rule is not null && e is not null && way.From.Count == 0) { Keep([new(rule.Id, e)]); return; }
        if (!admitted.Go)
        {
            EventLog.Info("background", $"run not started: {admitted.Reason}");
            Record([ActivityEntry.OfBackground(title, ActivityEntry.Stages.Refused, pr, account.Login, null, t, admitted.Reason)]);
            if (!auto) RunFailed($"{title} didn't start", $"{pr.Ref.InWords}: {admitted.Reason}", Automation.BackgroundID, prID, admitted.Reason);
            // Not saved for now, or everything is switched off: what waited goes on waiting.
            if (admitted.File is { Enabled: true }) Leave(way.From);
            return;
        }
        PumpBackground();
        Notifications.SetRun(prID, new(RunLine.Phases.Running, $"{(backgroundJobs.ContainsKey(admitted.RunID) ? "Agent running" : "Queued")} in the background · {title}"));
    }

    /// <summary>Starts queued runs into free slots, and stops a running one the command line cancelled. After every queue change and on the clock.</summary>
    internal void PumpBackground()
    {
        if (!Persist || stopped || mustRecover && !Tried("background runs not recovered", RecoverBackground)) return;
        foreach (var job in backgroundJobs.Values)
            if (AutomationFile.Runs.LastOrDefault(x => x.RunID == job.RunID)?.Status == BackgroundStatus.Cancelled) job.Stop(BackgroundStatus.Cancelled);
        foreach (var runID in BackgroundQueue.Next(StartableRuns, backgroundJobs.Count, AutomationFile.LimitOf(Limit.BackgroundAtOnce))) BeginBackground(runID);
    }

    /// <summary>
    /// The runs without those that wait for the connection: a read-only sign-in may have to be renewed first, and right after the PC wakes up there is often no
    /// network yet. The clock looks again.
    /// </summary>
    internal ValueList<RunRecord> StartableRuns => !Offline ? AutomationFile.Runs
        : AutomationFile.Runs.RemoveAll(run => Tracked.Prs.Find(run.PrID) is { } pr && AccountOf(pr.AccountID)?.IsReadOnly == true);

    private void BeginBackground(string runID)
    {
        if (backgroundJobs.ContainsKey(runID) || AutomationFile.Runs.LastOrDefault(x => x.RunID == runID)?.Background is not { } action) return;
        // Marked as running under the lock: cancelled, switched off or taken meanwhile, it does not start.
        if (AutomationStore.AdmitQueued(runID) is not var (run, file)) return;
        var job = new BackgroundJob(runID);
        backgroundJobs[runID] = job;
        Reload();
        if (Tracked.Prs.Find(run.PrID) is not { } pr || AccountOf(pr.AccountID) is not { } account)
        {
            FinishBackground(runID, new(BackgroundStatus.Failed, "The pull request is no longer tracked"));
            return;
        }
        var rule = file.Automations.FirstOrDefault(x => x.Id == run.AutomationID);
        Record([ActivityEntry.OfBackground(rule?.Name ?? action.TitleFor(pr.IsDiscussion), ActivityEntry.Stages.Started, pr, account.Login, runID, Clock.Now)]);
        Later(async () =>
        {
            BackgroundRunner.Outcome outcome;
            try
            {
                var connection = GitHub.Connect(account);
                var input = new BackgroundRunner.Input(runID, action, pr, account.Login, connection.Token, file, rule, IndexOf(file.RepoFolders), RunsDir, connection) { Environment = LiveEnvironment, Clock = Clock };
                outcome = await Task.Run(() => BackgroundRunner.Run(input, job));
            }
            catch (Exception e)
            {
                EventLog.Error("background", $"run {runID} broke off", e);
                outcome = new(BackgroundStatus.Failed, e.Message);
            }
            FinishBackground(runID, outcome);
        });
    }

    /// <summary>Records the result (a command-line cancel stays cancelled), logs it, shows the pop-up, starts the next.</summary>
    private void FinishBackground(string runID, BackgroundRunner.Outcome outcome)
    {
        if (stopped) return;  // `InterruptBackground` wrote it down
        RunRecord? saved = null;
        var written = Change(file =>
        {
            var i = file.Runs.FindLastIndex(x => x.RunID == runID);
            if (i < 0) return;
            var run = file.Runs[i];
            var status = run.Status == BackgroundStatus.Cancelled ? BackgroundStatus.Cancelled : outcome.Status;
            saved = run with
            {
                Status = status, Ok = status == BackgroundStatus.Done, SessionID = outcome.SessionID, Head = outcome.Head ?? run.Head,
                Detail = status == BackgroundStatus.Done ? $"{BackgroundRunner.Capitalized(outcome.Draft?.Result ?? "draft")} ready" : outcome.Error ?? BackgroundRunner.Capitalized(status.Word),
                Draft = outcome.Draft is null ? null : BackgroundDraft.PathOf(runID, RunsDir),
            };
            file.Runs = file.Runs.SetItem(i, saved);
        });
        if (!written)
        {
            // Unsaved it would stay "Running" and hold its slot until the next start of PullPing.
            Later(async () =>
            {
                await Task.Delay(TickEvery);
                FinishBackground(runID, outcome);
            });
            return;
        }
        backgroundJobs.Remove(runID);
        Reload();
        if (saved is { Background: { } action } && Tracked.Prs.Find(saved.PrID) is { } pr)
        {
            var title = saved.Label.Length == 0 ? action.Title : saved.Label.Split(" · ")[0];
            Record([ActivityEntry.OfBackground(title, saved.Ok ? ActivityEntry.Stages.Ready : ActivityEntry.Stages.Failed, pr, AccountOf(pr.AccountID)?.Login ?? "", runID, Clock.Now, saved.Ok ? null : saved.Detail)]);
            if (Settings.NotificationsEnabled && !IsPaused && saved.Status != BackgroundStatus.Cancelled) ShowBackground(saved, runID, outcome.Draft, pr, title);
        }
        PumpBackground();
    }

    /// <summary>
    /// The result's pop-up (it stays): a review or triage draft (Review Draft…, Open Session, Discard), a summary (Open Session, Copy), or a failure. The agent's
    /// summary is shown as cleaned plain text.
    /// </summary>
    private void ShowBackground(RunRecord run, string runID, BackgroundDraft? draft, TrackedPR pr, string title)
    {
        var id = Guid.TryParse(runID, out var own) ? own : Automation.BackgroundID;
        var place = $"{pr.Ref.InWords} · {PromptTemplate.Clean(pr.Title, 120)}";
        ValueList<PanelAction> open = run.SessionID is null ? [] : [new(id, "Open Session", new($"session|{runID}", () => OpenBackgroundSession(runID))) { Glyph = Glyphs.Terminal }];
        if (draft is null) Notifications.Note($"{title} failed", $"{place}\n{run.Detail}", id, open);
        else if (draft.Action == BackgroundAction.Summarize)
            Notifications.Note("Summary ready", $"{place}\n{draft.Summary}", id, [.. open, new(id, "Copy", new($"copy|{runID}", () => Windows.Copy(draft.SummaryText))) { Glyph = Glyphs.Copy }]);
        else
        {
            var triage = draft.Action == BackgroundAction.Triage;
            Notifications.Note(!triage ? "Review draft ready" : draft.IsDiscussion ? "Reply draft ready" : "Triage draft ready",
                triage ? $"{place}\n{draft.Summary}" : $"{place}\nSuggests: {draft.Verdict.Phrase}. {draft.Summary}", id,
                [
                    new(id, "Review Draft…", new($"draft|{runID}", () => Windows.ShowDraft(runID))) { Glyph = Glyphs.Text }, .. open,
                    new(id, "Discard", new($"discard|{runID}", () => DiscardDraft(runID))) { Glyph = Glyphs.Delete },
                ]);
        }
    }

    /// <summary>A running run's program is stopped (its result says "cancelled"); a queued one never starts.</summary>
    internal void CancelBackground(string runID)
    {
        if (backgroundJobs.TryGetValue(runID, out var job)) { job.Stop(BackgroundStatus.Cancelled); return; }
        RunRecord? cancelled = null;
        if (!Change(file =>
        {
            var i = file.Runs.FindLastIndex(x => x.RunID == runID);
            if (i < 0 || file.Runs[i].Status != BackgroundStatus.Queued) return;
            cancelled = file.Runs[i] with { Status = BackgroundStatus.Cancelled, Ok = false, Detail = "Cancelled" };
            file.Runs = file.Runs.SetItem(i, cancelled);
        }))
        {
            Windows.Beep();  // not saved: it still waits, and its Cancel stays there
            return;
        }
        Reload();
        if (cancelled is not null && Tracked.Prs.Find(cancelled.PrID) is { } pr)
            Record([ActivityEntry.OfBackground(cancelled.Background?.TitleFor(pr.IsDiscussion) ?? "", ActivityEntry.Stages.Failed, pr, AccountOf(pr.AccountID)?.Login ?? "", runID, Clock.Now, "Cancelled")]);
    }

    /// <summary>At quit: running runs stop and stay interrupted, never started again.</summary>
    internal void InterruptBackground()
    {
        if (backgroundJobs.Count == 0) return;
        foreach (var job in backgroundJobs.Values) job.Stop(BackgroundStatus.Interrupted);
        Change(file => file.Runs = file.Runs.Select(x => x is { Status: BackgroundStatus.Running, RunID: { } id } && backgroundJobs.ContainsKey(id)
            ? x with { Status = BackgroundStatus.Interrupted, Ok = false, Detail = "Interrupted: PullPing quit" } : x).ToValueList());
    }

    /// <summary>Deletes a draft (the pop-up's Discard, the draft window's) and closes its window; its run stays in Recent Runs.</summary>
    internal void DiscardDraft(string runID)
    {
        var gone = DraftOf(runID);
        DropDraft(runID, x => x with { Draft = null });
        if (gone is not null)
            Record([ActivityEntry.OfBackground(gone.Action.TitleFor(gone.IsDiscussion), ActivityEntry.Stages.Discarded, Tracked.Prs.Find(gone.PrID) ?? gone.Pr, gone.Login, runID, Clock.Now)]);
        Windows.CloseDraft(runID);
    }

    /// <summary>Its file, its place in the run's record and its pop-up go. Never throws: a posted draft must not look like one that failed.</summary>
    private void DropDraft(string runID, Func<RunRecord, RunRecord> record)
    {
        Change(file =>
        {
            var i = file.Runs.FindLastIndex(x => x.RunID == runID);
            if (i >= 0) file.Runs = file.Runs.SetItem(i, record(file.Runs[i]));
        });
        if (RunsFolder is { } folder && BackgroundDraft.PathOf(runID, folder) is { } path) Tried("draft not deleted", () => Files.Delete(path));
        Reload();
        if (Guid.TryParse(runID, out var id)) Notifications.Dismiss(INotifications.NoteID(id));
    }

    /// <summary>
    /// Open Session: the run's session, resumed in a terminal with the default Open With target and no prompt (the user's own permissions apply there). Recorded as a
    /// Handle with Agent run.
    /// </summary>
    internal void OpenBackgroundSession(string runID)
    {
        const string title = "Open Session didn't run";
        var file = LoadRules() ?? AutomationFile;
        if (file.Runs.LastOrDefault(x => x.RunID == runID) is not { SessionID: { } session } run || Tracked.Prs.Find(run.PrID) is not { } pr || AccountOf(pr.AccountID) is not { } account)
        {
            RunFailed(title, "The session or its pull request is gone.", Automation.BackgroundID);
            return;
        }
        if (!file.Enabled) { RunFailed(title, "Turn on Run Automations in Settings → Automations.", Automation.BackgroundID); return; }
        var draft = DraftOf(runID);
        var rule = file.Automations.FirstOrDefault(x => x.Id == run.AutomationID);
        var agent = draft?.Agent ?? (rule ?? file.Handler).Agent;
        var a = file.Handler with
        {
            Agent = agent, AgentCommand = agent == file.Handler.Agent ? file.Handler.AgentCommand : rule?.Agent == agent ? rule.AgentCommand : "",
            SessionID = session, WorkingDirectory = draft?.Cwd ?? Path.Combine(RunsDir, runID),
            AppliesTo = RawValue.All<AutomationTarget>().ToValueSet(),  // the run was about this item already
        };
        var t = Clock.Now;
        // `Trying`, `PastLimit`: as on the Mac it needs neither Handle with Agent on nor a run left on this item.
        Begin(new(a, a, pr, account.Login, null, ManualID(t), $"background|{runID}", file, t) { Prompt = false, Trying = true, PastLimit = true });
    }

    // MARK: Posting

    /// <summary>The drafts that are being posted or were: a second click or a second window posts nothing.</summary>
    private readonly HashSet<string> posts = new(StringComparer.Ordinal);

    private IEnumerable<string> PostedLogins => (Prefs?.Get(DefaultsKey.PostConfirmedLogins) as JsonArray ?? []).Select(Json.AsText).OfType<string>();

    /// <summary>Has PullPing posted as `login` before (the one-time question was answered)?</summary>
    internal bool PostConfirmed(string login)
    {
        var known = false;
        Tried("logins not read", () => known = PostedLogins.Contains(login.ToLowerInvariant()));  // unreadable: it asks again
        return known;
    }

    private void ConfirmPosting(string login)
    {
        if (Persist && !PostConfirmed(login))
            Tried("login not saved", () => Prefs?.Locked(() => Prefs.Set(DefaultsKey.PostConfirmedLogins, Json.Array(PostedLogins.Append(login.ToLowerInvariant())))));
    }

    /// <summary>
    /// The draft window's Post, the only path that writes to GitHub: one review with the account that tracks the item (`DraftPost.AccountFor`), the edited body and the
    /// chosen event, pinned to the draft's commit (`DraftPost.Refusal`, checked again against a fresh head right before); a triage draft posts one comment, nothing else.
    /// null = posted (the draft is used up); else why not, and the draft stays.
    /// </summary>
    /// <param name="askedNow">The user just answered the one-time "Post as @login?" question; it is remembered only once the post went through.</param>
    internal async Task<string?> PostDraft(BackgroundDraft draft, string body, DraftPost.Event e, bool askedNow = false)
    {
        if (!Persist) return "Not in the demo.";
        if (draft.Action == BackgroundAction.Summarize) return "Only a review or triage draft can be posted.";
        var triage = draft.Action == BackgroundAction.Triage;
        if (triage) e = DraftPost.Event.Comment;
        if (!askedNow && !PostConfirmed(draft.Login)) return $"PullPing has not posted as @{draft.Login} before: confirm it first.";
        body = BackgroundPlanner.Clean(body);  // what the window showed: draft.json may have been edited since
        if (DraftPost.AccountFor(draft.AccountID, Accounts) is not { } account) return $"@{draft.Login} is no longer an account in PullPing.";
        if (account.IsReadOnly) return DraftPost.ReadOnlyRefusal(account.Login);
        var pr = Tracked.Prs.Find(draft.PrID);
        if (DraftPost.Refusal(e, body, draft.Head, pr?.HeadOID ?? draft.Head, (pr?.State ?? PRState.Open) == PRState.Open, triage) is { } reason) return reason;
        if (DraftOf(draft.RunID) is null) return DraftText.Gone;
        if (!posts.Add(draft.RunID)) return "This draft was posted already, or is being posted.";
        var posted = false;
        try
        {
            var connection = GitHub.Connect(account);
            var client = new GitHubClient(connection, connection.Token);
            if (!await client.IsPosted(draft, e, body))
            {
                if (!triage)
                {
                    var (head, open) = await client.PullRequestHead(draft.PrID);
                    if (DraftPost.Refusal(e, body, draft.Head, head, open) is { } moved) return moved;
                }
                if (DraftOf(draft.RunID) is null) return DraftText.Gone;  // discarded while GitHub was asked
                await client.Post(draft, e, body);
            }
            posted = true;
        }
        catch (DraftPost.UnansweredException problem) { return problem.Message; }
        catch (Exception problem) { return $"GitHub didn't take it: {BackgroundRunner.Why(problem)}"; }
        finally { if (!posted) posts.Remove(draft.RunID); }
        ConfirmPosting(draft.Login);
        var what = $"{e.Title} as @{account.Login}";
        DropDraft(draft.RunID, x => x with { Draft = null, Detail = $"Posted: {what}" });
        Record([ActivityEntry.OfBackground($"{(!triage ? "Review" : draft.IsDiscussion ? "Reply" : "Triage")}: {what}", ActivityEntry.Stages.Posted, pr ?? draft.Pr, account.Login, draft.RunID, Clock.Now)]);
        EventLog.Info("background", $"posted a {(triage ? "comment" : "review")} ({e.Raw()}) on {draft.Repo} #{LaunchPlanner.Number(draft.Number)}");
        return null;
    }
}
