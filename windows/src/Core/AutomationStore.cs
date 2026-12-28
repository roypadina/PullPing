namespace PullPing;

/// <summary>Names one entry of `QueuedRuns`, `WaitingRuns` or `StackRuns`, as long as it is the same wait: an event joined later does not change it.</summary>
/// <param name="EventID">Not compared when there is a `Delay`: that one names the wait.</param>
internal sealed record QueueEntry(Guid AutomationID, string PrID, string EventID, Guid? Delay = null)
{
    internal static QueueEntry Of(QueuedRun run) => new(run.AutomationID, run.Event.PrID, run.Event.Id, run.Delay?.Id);
    internal static QueueEntry Of(WaitingRun run) => new(run.AutomationID, run.Event.PrID, run.Event.Id);

    internal bool Is(QueuedRun run) => Delay is { } id ? run.Delay?.Id == id : run.Delay is null && this == Of(run);
    internal bool Is(WaitingRun run) => Delay is null && this == Of(run);
}

/// <summary>What is to start. `AutomationStore.Admit` decides whether it does.</summary>
internal sealed record Admission
{
    /// <summary>
    /// The rule, the hook or the handler as the caller read it from the file, before any change of its own for this run (`Resolved`, New Session's
    /// prompt). null = a background run from a menu or the command line. When the file holds another one by now, the answer is `Stale`.
    /// </summary>
    internal Automation? Automation { get; init; }
    /// <summary>The editor's Try: `Automation` is what is on the screen, saved or not, on or off.</summary>
    internal bool Trying { get; init; }
    internal required TrackedPR Pr { get; init; }
    /// <summary>null = by hand, not about an event.</summary>
    internal PREvent? Event { get; init; }
    /// <summary>`Event.Id`, or "manual:&lt;ISO date&gt;": a second one in the same second is refused.</summary>
    internal required string EventID { get; init; }
    /// <summary>Started by itself. A click skips the cooldown and the failed starts.</summary>
    internal bool Auto { get; init; }
    /// <summary>An automatic run the plan let through inside the cooldown (its session works right now, or its stack waited it out).</summary>
    internal bool PastCooldown { get; init; }
    /// <summary>The limit notice's Run Anyway: past the runs per pull request, every other check stays.</summary>
    internal bool PastLimit { get; init; }
    /// <summary>
    /// The entries this run was waiting as. All of them must still be there: gone means started or cancelled by somebody else. They stay in the
    /// file until `Admit` takes them, so a crash before the start loses nothing.
    /// </summary>
    internal ValueList<QueueEntry> From { get; init; } = [];
    /// <summary>The session this start resumes; refused while another start of it is under way. Not for a start that goes through `Delivery`.</summary>
    internal string? Conversation { get; init; }
    /// <summary>The event goes to a conversation that exists: saved with the run (`Delivery.Add`), and `DeliveryDesk` takes it from there. The run counts as started, with `Detail`; no `Finish`.</summary>
    internal PendingDelivery? Delivery { get; init; }
    /// <summary>With `Delivery`: the record's detail (the target's title and a note).</summary>
    internal string Detail { get; init; } = "";
    /// <summary>A background run: it is queued, and `AdmitQueued` starts it.</summary>
    internal BackgroundAction? Background { get; init; }
    /// <summary>The other pull requests of a stack that this one run covers: each gets its record.</summary>
    internal ValueList<AutomationMatcher.Match> Also { get; init; } = [];
    /// <summary>`AutomationCLI.RunName`: the record's label starts with it.</summary>
    internal string Name { get; init; } = "";
    /// <summary>New for every start: the prompt file and the run's folder are named after it.</summary>
    internal string RunID { get; init; } = Guid.NewGuid().Lower();
    internal required DateTimeOffset Now { get; init; }
    /// <summary>The caller's own last check on the fresh file and the automation as it is in it; a text refuses. Runs under the lock: no slow work.</summary>
    internal Func<AutomationFile, Automation?, string?>? Check { get; init; }
}

internal enum AdmissionResult
{
    /// <summary>Saved. Start it now, then call `Finish`.</summary>
    Go,
    /// <summary>`Reason` says why. Nothing was written.</summary>
    Refused,
    /// <summary>The automation changed since the caller read it: read, plan and ask again. Nothing was written.</summary>
    Stale,
    /// <summary>The lock or the save failed: nothing starts. `Reason` says so.</summary>
    Failed,
}

/// <param name="Reason">For people; "" with `Go`.</param>
/// <param name="File">The file as saved (`Go`) or as read; null with `Failed`.</param>
internal sealed record Admitted(AdmissionResult Result, string Reason, string RunID, AutomationFile? File)
{
    internal bool Go => Result == AdmissionResult.Go;
}

/// <summary>
/// `automations.json`, shared by the app and the `pullping` command. Every change holds `automations.lock` and replaces the whole file. Not
/// cached: callers `Load()` when they need it. A lock or a save that fails throws (`TimeoutException`, `IOException`), sets `Failure`, and
/// nothing changed.
///
/// <para><b>Starting anything: `Admit`, new against the Mac.</b> The Mac app checks, starts and then writes down that it started, and what keeps
/// two starts apart lives in the app's memory. Here the app and the command line can start the same thing at the same moment, and a crash
/// between start and record would start it again. So there is one way in, for rules, hooks, buttons, the handler, Resume, Run Now, `pullping run`
/// and background runs:</para>
/// <para>1. Read the file, resolve and plan (slow work, no lock).</para>
/// <para>2. `Admit`: under the lock it reads again and checks on that file: Run Automations on; the automation on, not expired, not changed since 1;
/// the item covered; not run for this event before; runs per pull request, failed starts, cooldown; every queue entry still there; no other start of the
/// conversation under way; for a background run its own caps; the caller's `Check`. Then it writes the run's record (`RunRecord.Starting`), removes the
/// queue entries, saves, and only then answers `Go`.</para>
/// <para>3. Start it. 4. `Finish(runID, error, detail)`, also when it could not start: a failed start does not use up its event.</para>
/// <para>A crash after 2 leaves the record "Starting": it counts as a run, so the same event starts nothing again; `Unconfirmed` turns it into
/// "Not confirmed" for the user to retry. A background run goes in as queued, and `AdmitQueued` gives each queued one out once.
/// A resume by `Delivery` has the same guarantee through `Mutate`: `Delivery.Follow` moves the record to `Launched` with a new run id inside it, and
/// the action is carried out only after `Mutate` came back.</para>
/// </summary>
internal sealed class AutomationStore
{
    /// <summary>How long a change waits for the lock. Tests make it shorter; so does a hook (it has 2 seconds in all).</summary>
    internal TimeSpan LockWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>`PULLPING_AUTOMATIONS=&lt;path&gt;` points the app and the CLI at another file (tests, scratch runs).</summary>
    internal static string DefaultPath => Paths.Data(Paths.Environment, "PULLPING_AUTOMATIONS", "automations.json");

    private readonly Lock gate = new();
    private readonly bool repair;
    private AutomationFile memory = new();

    /// <summary>null = memory only (tests, demo).</summary>
    internal string? File { get; }
    /// <summary>The first unreadable file (`repair` false), failed lock or failed save; the CLI reports it and exits 1.</summary>
    internal string? Failure { get; private set; }
    /// <summary>The file was written.</summary>
    internal bool Saved { get; private set; }

    /// <param name="repair">false (the CLI): an unreadable file is never moved aside; it reads as empty, nothing is written and `Failure` says so.</param>
    internal AutomationStore(string? file, bool repair = true) => (File, this.repair) = (file is null ? null : Path.GetFullPath(file), repair);

    /// <summary>`runs` beside the file: prompts, run files and background run folders (kept 7 days); null for a memory store.</summary>
    internal string? RunsDirectory => File is null ? null : Path.Combine(Path.GetDirectoryName(File)!, "runs");

    internal static byte[] Encode(AutomationFile file) => Json.Bytes(file.ToJson(), JsonStyle.Pretties);
    internal static AutomationFile Decode(byte[] data) => AutomationFile.FromJson(Json.Parse(data));

    /// <summary>A copy. Reads without the lock: a write replaces the whole file, so this is always one that was saved.</summary>
    internal AutomationFile Load()
    {
        if (File is null) { lock (gate) return memory with { }; }
        try { return Files.Read(File) is { } data ? Decode(data) : new(); }
        catch (DecodeException) { return Locked(() => Read()); }
    }

    /// <summary>
    /// Lock, read, `body` on a copy, save (only when it changed), unlock. Returns what `body` returns. When `body` throws, nothing changed.
    /// Never call the store again inside `body`.
    /// </summary>
    internal T Mutate<T>(Func<AutomationFile, T> body)
    {
        if (File is null)
        {
            lock (gate)
            {
                var copy = memory with { };
                var made = body(copy);
                copy.MirrorTargets();  // every save mirrors the targets' apps onto the automations (`Automation.Launcher`)
                memory = copy with { };
                return made;
            }
        }
        return Locked(() =>
        {
            var before = Read();
            var file = before with { };
            var result = body(file);
            file.MirrorTargets();
            if (file != before && (repair || Failure is null)) Write(file);
            return result;
        });
    }

    internal void Mutate(Action<AutomationFile> body) => Mutate(file => { body(file); return true; });

    /// <summary>Puts a whole other file in its place: Swift's `mutate { $0 = file }`.</summary>
    internal void Replace(AutomationFile file)
    {
        file = file with { };
        file.MirrorTargets();
        if (File is null) { lock (gate) memory = file; }
        else Locked(() => { Write(file); return true; });
    }

    /// <summary>See the head of this class. Never throws for a lock or a save: that is `Failed`.</summary>
    internal Admitted Admit(Admission start)
    {
        try
        {
            return Mutate(file =>
            {
                if (Failure is { } broken) return new Admitted(AdmissionResult.Failed, broken, start.RunID, null);
                if (Refused(start, file, out var automation) is { } no) return no with { File = file with { } };
                Write(start, automation, file);
                return new Admitted(AdmissionResult.Go, "", start.RunID, file);
            });
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return new(AdmissionResult.Failed, "PullPing could not save the run, so it did not start", start.RunID, null);
        }
    }

    private static Admitted? Refused(Admission start, AutomationFile file, out Automation? automation)
    {
        automation = start.Automation;
        Admitted No(string reason, AdmissionResult result = AdmissionResult.Refused) => new(result, reason, start.RunID, null);
        if (!file.Enabled) return No("Run Automations is off");
        if (file.Runs.Any(x => x.RunID == start.RunID)) return No("This run started already");
        foreach (var entry in start.From)
            if (!file.QueuedRuns.Any(entry.Is) && !file.WaitingRuns.Any(entry.Is) && !file.StackRuns.Any(entry.Is))
                return No("That run started or was cancelled a moment ago");

        if (automation is not null && start.Trying) automation = automation with { Defaults = file.Limits ?? [] };  // perhaps a rule that was never saved
        else if (automation is not null)
        {
            var id = automation.Id;
            var handler = id == Automation.HandlerID;
            var now = handler ? file.Handler : file.Automations.FirstOrDefault(x => x.Id == id);
            if (now is null || !now.Enabled || (now.ExpiresAt ?? Dates.DistantFuture) <= start.Now)
                return No(handler ? "Handle with Agent is off" : "It was turned off, removed or expired");
            // Another prompt, folder or agent than the one that was planned must not start under this rule's name.
            if (now with { AutoNoticeAt = null } != automation with { AutoNoticeAt = null }) return No("It was changed a moment ago", AdmissionResult.Stale);
            automation = now;
        }
        if (automation?.Refusal(start.Pr) is { } refusal) return No(refusal);
        if (automation is not null && AutomationMatcher.Blocked(start.PastLimit ? AutomationMatcher.Unlimited(automation) : automation, start.Pr.Id, start.EventID, file.Runs, start.Now,
                manual: !start.Auto || start.PastCooldown, head: start.Pr.HeadOID) is { } blocked) return No(blocked);
        // `Blocked` with `manual` also skips the failed starts; past the cooldown they still count.
        if (automation is not null && start is { Auto: true, PastCooldown: true } &&
            AutomationMatcher.Exhausted(file.Runs.RemoveAll(x => x.AutomationID != start.Automation!.Id || x.PrID != start.Pr.Id), automation, start.Pr.HeadOID)) return No(AutomationMatcher.FailureReason(automation));
        if (start.Background is { } action && (BackgroundPlanner.Unsupported((automation ?? file.Handler).Agent) ?? BackgroundQueue.Eligible(action, start.Pr)
            ?? BackgroundQueue.Admit(action, start.Pr, file.Background, file.Runs, start.Now, start.Auto, file.LimitOf(Limit.BackgroundWaiting))) is { } full) return No(full);
        if (start.Conversation is { Length: > 0 } session && file.StartUnderWay(session, start.Now)) return No("This session is being resumed already");
        if (start.Delivery is { } r && file.Deliveries.Any(x => x.RuleID == r.RuleID && x.PrID == r.PrID && x.EventID == r.EventID)) return No("This run is under way already");
        return start.Check?.Invoke(file, automation) is { } why ? No(why) : null;
    }

    private static void Write(Admission start, Automation? automation, AutomationFile file)
    {
        var record = start.Background is { } action ? RunRecord.InBackground(action, start.Pr, automation, start.EventID, start.RunID, start.Now)
            : new RunRecord(automation?.Id ?? Automation.HandlerID, start.Pr.Id, start.EventID, start.Now, true, start.Delivery is null ? RunRecord.Starting : start.Detail,
                $"{(start.Name.Length > 0 ? start.Name : automation?.Name ?? "")} · {start.Pr.Ref.InWords}", start.Pr.HeadOID)
            { RunID = start.RunID, SessionID = start.Conversation ?? start.Delivery?.Conversation };
        file.Runs = file.Runs.Add(record);
        // A stack's run counts against every pull request it covers.
        foreach (var other in start.Also)
            file.Runs = file.Runs.Add(record with { AutomationID = other.Automation.Id, PrID = other.Pr.Id, EventID = other.Event.Id, Label = $"{start.Name} · {other.Pr.Ref.InWords}", Head = other.Pr.HeadOID });
        file.QueuedRuns = file.QueuedRuns.RemoveAll(x => start.From.Any(entry => entry.Is(x)));
        file.WaitingRuns = file.WaitingRuns.RemoveAll(x => start.From.Any(entry => entry.Is(x)));
        file.StackRuns = file.StackRuns.RemoveAll(x => start.From.Any(entry => entry.Is(x)));
        if (start.Delivery is { } delivery) file.Deliveries = file.Deliveries.Add(delivery);
    }

    /// <summary>
    /// The outcome of an admitted start: `error` null = it started, and `detail` says where. `then` is part of the same change (the session link, a
    /// take-over that ended). The records of a stack's other pull requests say which run covers them. False: there is no such run any more.
    /// </summary>
    internal bool Finish(string runID, string? error, string detail = "", Action<AutomationFile>? then = null) => Mutate(file =>
    {
        var first = file.Runs.FindIndex(x => x.RunID == runID);
        if (first < 0) return false;
        // "Fix CI · octo-org/widgets #12": what the others point to.
        var item = file.Runs[first].Label.Split(" · ")[^1];
        file.Runs = file.Runs.Select((x, i) => x.RunID != runID ? x
            : x with { Ok = error is null, Detail = error ?? (i == first ? detail : $"one run for the stack with #{item[(item.LastIndexOf('#') + 1)..]}") }).ToValueList();
        then?.Invoke(file);
        return true;
    });

    /// <summary>
    /// Gives a queued background run out to be started, once: not when it was cancelled, is running already, when Background Runs or Run Automations are off, or when
    /// `atOnce` others run. null = not now.
    /// </summary>
    internal (RunRecord Run, AutomationFile File)? AdmitQueued(string runID, int? atOnce = null)
    {
        try
        {
            return Mutate<(RunRecord, AutomationFile)?>(file =>
            {
                var i = file.Runs.FindLastIndex(x => x.RunID == runID);
                if (Failure is not null || i < 0 || file.Runs[i].Status != BackgroundStatus.Queued || !file.Enabled || !file.Background.Enabled ||
                    file.Runs.Count(x => x.Status == BackgroundStatus.Running) >= (atOnce ?? file.LimitOf(Limit.BackgroundAtOnce))) return null;
                file.Runs = file.Runs.SetItem(i, file.Runs[i] with { Status = BackgroundStatus.Running, Detail = "Running" });
                return (file.Runs[i], file);
            });
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// At launch, and on the clock: interactive starts whose outcome never came within `Delivery.StartLimit` become "Not confirmed". They stay
    /// counted, so nothing starts again by itself. Returns them.
    /// </summary>
    internal ValueList<RunRecord> Unconfirmed(DateTimeOffset now) => Mutate(file =>
    {
        bool Late(RunRecord x) => x.IsStarting && Math.Abs(now.Since(x.At)) >= Delivery.StartLimit;  // or the clock was ahead
        var late = file.Runs.Where(Late).ToValueList();
        if (late.Count > 0) file.Runs = file.Runs.Select(x => Late(x) ? x with { Detail = RunRecord.NotConfirmed } : x).ToValueList();
        return late;
    });

    /// <summary>
    /// Drops expired hooks, hooks whose successful runs reached MaxRunsPerPR, runs past the cap and links older than
    /// `SessionLink.MaxAge`. Rules stay. `open`: the open tracked items; their successful runs stay past the cap, or a busy week
    /// would reset their runs per pull request.
    /// </summary>
    internal static void Prune(AutomationFile file, DateTimeOffset now, IReadOnlySet<string>? open = null)
    {
        open ??= ValueSet<string>.Empty;
        var runs = file.Runs;
        file.Automations = file.Automations.RemoveAll(a => a.IsHook && (a.ExpiresAt <= now || runs.Count(x => x.AutomationID == a.Id && x.Ok) >= a.LimitOf(Limit.MaxRunsPerPR)));
        var old = runs.Count - AutomationFile.RunCap;
        if (old > 0) file.Runs = runs.Where((x, i) => i >= old || (x.Ok && open.Contains(x.PrID))).ToValueList();
        file.LimitNotices = file.LimitNotices.Filter((key, _) => open.Contains(key[(key.IndexOf('|') + 1)..]));
        file.FailureNotices = file.FailureNotices.Filter((_, at) => now.Since(at) < SessionLink.MaxAge);
        file.Sessions = file.Sessions.RemoveAll(x => now.Since(x.SetAt) > SessionLink.MaxAge);
    }

    private T Locked<T>(Func<T> body)
    {
        try
        {
            using var held = Files.Lock(Path.Combine(Path.GetDirectoryName(File)!, "automations.lock"), LockWait);
            // The app goes on after a lock that was held or a save that failed once; the command line ends with the error.
            if (repair) Failure = null;
            return body();
        }
        catch (TimeoutException e)
        {
            EventLog.Error("automation", "automations.lock is held", e);
            Failure ??= $"could not lock {File}: another PullPing program holds it";
            throw;
        }
    }

    /// <summary>
    /// Under the lock. Missing = empty. Unreadable = renamed (`Files.SetAside`), empty (like `StateStore`); without `repair`, left alone.
    /// One that is there but cannot be opened throws: empty would be saved over it.
    /// </summary>
    private AutomationFile Read()
    {
        if (Files.Read(File!) is not { } data) return new();
        try { return Decode(data); }
        catch (DecodeException) when (!repair)
        {
            Failure ??= $"{File} is unreadable; nothing was changed (fix the file or move it aside)";
            return new();
        }
        catch (DecodeException e)
        {
            EventLog.Error("automation", $"automations file unreadable, moved to {Files.SetAside(File!, "automations")}", e);
            return new();
        }
    }

    private void Write(AutomationFile file)
    {
        try
        {
            Files.Write(File!, Encode(file));
            Saved = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            EventLog.Error("automation", "automations save failed", e);
            Failure ??= $"could not save {File}: {e.Message}";
            throw;
        }
    }
}

internal sealed partial record AutomationFile
{
    /// <summary>Somebody starts this conversation right now: a resume that was launched, or a run that is starting, both younger than `Delivery.StartLimit`.</summary>
    internal bool StartUnderWay(string conversation, DateTimeOffset now) =>
        Deliveries.Any(x => x.Conversation == conversation && x.State is PendingDelivery.States.Launched launched && now.Since(launched.At) < Delivery.StartLimit) ||
        Runs.Any(x => x.SessionID == conversation && x.IsStarting && now.Since(x.At) < Delivery.StartLimit);
}
