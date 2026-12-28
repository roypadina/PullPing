using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>Which automations a poll's events start (auto) or offer (ask), and the ledger caps against loops. Pure.</summary>
internal static class AutomationMatcher
{
    /// <summary>Default auto launches per poll report (setting `autoRunsPerPoll`); further auto matches queue for a later poll.</summary>
    internal const int AutoBudget = 3;
    /// <summary>My own events that may still trigger (when they happened after tracking began): "when I merge it, …".</summary>
    internal static readonly ValueSet<EventKind> OwnKinds = [EventKind.Merged, EventKind.Closed, EventKind.Reopened, EventKind.ReadyForReview, EventKind.ConvertedToDraft];

    internal sealed record Match(Automation Automation, TrackedPR Pr, PREvent Event)
    {
        /// <summary>The other pull requests of its stack that this one run covers (`Stacks.Release`).</summary>
        internal ValueList<Match> Also { get; init; } = [];
    }

    /// <summary>Own events (mine, or a new pull request's seeded history) never trigger, except `OwnKinds` by me after tracking began.</summary>
    internal static bool Eligible(PREvent e, TrackedPR pr, string me) => !e.IsOwn ||
        (OwnKinds.Contains(e.Kind) && string.Equals(e.Actor.ToLowerInvariant(), me.ToLowerInvariant(), StringComparison.Ordinal) && e.At >= pr.FirstTrackedAt);

    /// <summary>"owner/name" exactly or "owner/*", case-insensitive.</summary>
    internal static bool RepoMatches(string pattern, string repo)
    {
        pattern = Text.TrimSpaces(pattern).ToLowerInvariant();
        repo = repo.ToLowerInvariant();
        return pattern.EndsWith("/*", StringComparison.Ordinal) ? repo.StartsWith(pattern[..^1], StringComparison.Ordinal) : pattern == repo;
    }

    /// <summary>
    /// Hooks: their pull request (repo + number). Rules: the kind of item (`Automation.Covers`), scope and repositories: any plain pattern (none = every repository) and
    /// no `!pattern` (`!owner/*` leaves those out). Kinds and actors aside. A linked-session automation fits only pull requests
    /// with a link in `sessions`.
    /// </summary>
    internal static bool Fits(Automation a, TrackedPR pr, IReadOnlyList<SessionLink>? sessions = null)
    {
        if (a.UsesLinkedSession && !a.StartsNewWithoutLink && !(sessions ?? []).Any(x => x.Pr.Matches(pr))) return false;
        if (a.Pr is { } own) return own.Matches(pr);
        if (!a.Covers(pr)) return false;
        if (a.Scope != AutomationScope.Any && (a.Scope == AutomationScope.Mine) != pr.Roles.Contains(Role.Author)) return false;
        var excluded = a.Repos.Where(x => x.StartsWith('!'));
        var included = a.Repos.Where(x => !x.StartsWith('!')).ToList();
        return !excluded.Any(x => RepoMatches(x[1..], pr.Repo)) && (included.Count == 0 || included.Any(x => RepoMatches(x, pr.Repo)));
    }

    /// <summary>The pull request's Run Automation menu: enabled rules that fit it plus its hooks.</summary>
    internal static ValueList<Automation> Applicable(IReadOnlyList<Automation> automations, TrackedPR pr, IReadOnlyList<SessionLink>? sessions = null) =>
        automations.Where(x => x.Enabled && Fits(x, pr, sessions)).ToValueList();

    /// <summary>
    /// `MyReview`: a trigger condition only, so the Run menu (`Applicable`) still lists the rule. The same goes for a pull request that
    /// is tracked only because of the watch list (`IsListOnly`): an event there starts or offers only a hook of its own, and a rule
    /// that says so (`Automation.StartsOn`).
    /// </summary>
    internal static bool Matches(Automation a, TrackedPR pr, PREvent e, string me, IReadOnlyList<SessionLink>? sessions = null) =>
        a.Enabled && a.Kinds.Contains(e.Kind) && a.StartsOn(pr) && Fits(a, pr, sessions) && Eligible(e, pr, me)
        && (a.Actors.Count == 0 || a.Actors.Any(x => string.Equals(x.ToLowerInvariant(), e.Actor.ToLowerInvariant(), StringComparison.Ordinal)))
        && (a.MyReview is not { } condition || condition.Takes(e, pr));

    /// <summary>Why this run may not start, or null. `manual` (Run menu, Run button, Try) skips the cooldown and the failure cap, never the duplicate check.</summary>
    internal static string? Blocked(Automation a, string prID, string eventID, IReadOnlyList<RunRecord> runs, DateTimeOffset now, bool manual = false, string head = "")
    {
        var mine = runs.Where(x => x.AutomationID == a.Id && x.PrID == prID).ToList();
        // A failed run does not use up its event (a waiting run must still start); a manual id stays blocked: the same-second double-run guard.
        if (mine.Any(x => x.EventID == eventID && (x.Ok || eventID.StartsWith("manual:", StringComparison.Ordinal)))) return "Already ran for this event";
        if (mine.Count(x => x.Ok) >= a.LimitOf(Limit.MaxRunsPerPR)) return LimitReason(a);
        if (!manual && Exhausted(mine, a, head)) return FailureReason(a);
        if (!manual && mine.Count > 0 && now.Since(mine.Max(x => x.At)) < a.Seconds(Limit.MinutesBetweenRuns)) return CooldownReason(a);
        return null;
    }

    internal static string FailureReason(Automation a) =>
        $"Failed {Times(a.LimitOf(Limit.FailedStarts))} on this {a.ItemNoun} ({Limit.FailedStarts.Title()}: {a.SourceOf(Limit.FailedStarts)})";

    /// <summary>
    /// The failed starts `a` may have (`Limit.FailedStarts`) among its runs on a pull request (`mine`), the last one at this head commit. A later commit
    /// starts a fresh set: the cause is often gone by then (the app was not running, the account was paused).
    /// </summary>
    internal static bool Exhausted(IReadOnlyList<RunRecord> mine, Automation a, string head)
    {
        var cap = a.LimitOf(Limit.FailedStarts);
        var (count, last) = (0, "");
        foreach (var run in mine.Where(x => !x.Ok && x.Status?.IsActive != true))
        {
            if (count >= cap && (run.Head ?? "") != last) count = 0;
            (count, last) = (count + 1, run.Head ?? "");
        }
        return count >= cap && last == head;
    }

    internal static string CooldownReason(Automation a) => $"Ran less than {Gap(a)} ago";
    internal static string Gap(Automation a) => Limit.MinutesBetweenRuns.Words(a.LimitOf(Limit.MinutesBetweenRuns));

    internal static string LimitReason(Automation a) =>
        $"Already ran {Times(a.LimitOf(Limit.MaxRunsPerPR))} on this {a.ItemNoun} ({Limit.MaxRunsPerPR.Title(a.ItemNoun)}: {a.SourceOf(Limit.MaxRunsPerPR)})";

    private static string Times(int n) => $"{n} {(n == 1 ? "time" : "times")}";

    /// <summary>Runs per pull request aside (the limit notice's Run Anyway): every other reason of `Blocked` still counts.</summary>
    internal static Automation Unlimited(Automation a) => a with { MaxRunsPerPR = Limits.None };

    /// <summary>
    /// The automation as saved now, if it may still run. Offers and automatic runs launch this, not the copy they captured,
    /// so turning a rule off, removing it or a hook expiring reaches a panel that is still open.
    /// </summary>
    internal static Automation? Current(Guid id, IReadOnlyList<Automation> automations, DateTimeOffset now) =>
        automations.FirstOrDefault(x => x.Id == id && x.Enabled && (x.ExpiresAt ?? Dates.DistantFuture) > now);

    internal static string? NotHeld(Automation a, TrackedPR pr, PREvent e, IReadOnlyList<RunRecord> runs, IReadOnlySet<string> mine)
    {
        var aboutHead = e.Kind is (EventKind.NewCommits or EventKind.ReviewRequested or EventKind.ReadyForReview) && pr.HeadOID.Length > 0;
        if (e.IsOwn || (!aboutHead && mine.Contains(e.Actor.ToLowerInvariant()))) return $"your own change within {Gap(a)} of a run";
        if (pr.State != PRState.Open && e.Kind is not (EventKind.Merged or EventKind.Closed)) return $"the {a.ItemNoun} was closed or merged";
        var covered = runs.Any(r => r.AutomationID == a.Id && r.PrID == pr.Id && r.Ok && (aboutHead ? r.Head == pr.HeadOID : r.At >= e.At));
        return covered ? $"a run already covered {(aboutHead ? "this commit" : "it")}" : null;
    }

    internal static ValueList<Match> Limited(IReadOnlyList<(WaitingRun Run, string Why)> dropped, IReadOnlyDictionary<string, TrackedPR> prs, IReadOnlyList<Automation> automations)
    {
        List<Match> limited = [];
        foreach (var (w, why) in dropped)
            if (prs.TryGetValue(w.Event.PrID, out var pr) && automations.FirstOrDefault(a => a.Id == w.AutomationID) is { IsHook: false } a &&
                why == LimitReason(a)) limited.Add(new(a, pr, w.Event));
        return limited.ToValueList();
    }

    internal static ValueList<Match> Failed(IReadOnlyList<(WaitingRun Run, string Why)> dropped, IReadOnlyDictionary<string, TrackedPR> prs, IReadOnlyList<Automation> automations)
    {
        List<Match> failed = [];
        foreach (var (w, why) in dropped)
            if (prs.TryGetValue(w.Event.PrID, out var pr) && automations.FirstOrDefault(a => a.Id == w.AutomationID) is { } a &&
                why == FailureReason(a)) failed.Add(new(a, pr, w.Event));
        return failed.ToValueList();
    }

    /// <summary>
    /// What `Plan` returns. `Queued` is the new queue without the runs that start now; keep those in the file until `AutomationStore.Admit` takes them
    /// (`Admission.From`).
    /// </summary>
    internal sealed record Planned(ValueList<Match> Auto, ValueList<Match> Offers, ValueList<QueuedRun> Queued, ValueList<Match> Limited, ValueList<(Match Match, string Why)> Skipped,
        ValueList<Match> Failed, ValueList<Match> HeadsUp);

    /// <param name="sessions">null = none, as every optional list here.</param>
    /// <param name="working">By session id; null = none works.</param>
    /// <param name="refreshed">null = every account was read.</param>
    internal static Planned Plan(IReadOnlyList<PREvent> events, IReadOnlyDictionary<string, TrackedPR> prs, IReadOnlyList<Automation> automations, IReadOnlyList<RunRecord> runs,
        bool settingsEnabled, bool paused, IReadOnlyList<Account> accounts, DateTimeOffset now, IReadOnlyList<SessionLink>? sessions = null, bool background = false,
        IReadOnlyList<QueuedRun>? queue = null, int budget = AutoBudget, IReadOnlyList<Match>? started = null, IReadOnlySet<string>? stacked = null,
        Func<string, bool>? working = null, Func<Guid, bool>? refreshed = null)
    {
        queue ??= [];
        if (!settingsEnabled || paused) return new([], [], queue.ToValueList(), [], [], [], []);
        sessions ??= [];
        stacked ??= ValueSet<string>.Empty;
        refreshed ??= _ => true;
        budget = Math.Max(1, budget);
        List<Match> auto = [], offers = [], limited = [], failed = [], headsUp = [];
        var counted = 0;
        // A rule that already resumed on this pull request takes no second run on this check.
        var claimed = (started ?? []).Select(m => (m.Automation.Id, m.Pr.Id)).ToHashSet();
        var mine = accounts.Select(x => x.Login.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

        (TrackedPR Pr, Account Account)? Live(string prID)
        {
            if (!prs.TryGetValue(prID, out var pr) || accounts.FirstOrDefault(x => x.Id == pr.AccountID) is not { Enabled: true } account ||
                pr.Muted || pr.Hidden || (pr.SnoozedUntil ?? Dates.DistantPast) > now) return null;
            return (pr, account);
        }

        // A push that dismissed my approval may belong to a first review instead of a re-review.
        bool Reviewing(Automation a, TrackedPR pr, PREvent e, string login) =>
            a.MyReview?.DismissedByPush(e, pr) == true &&
            (FirstReview.RunOn(pr, automations, runs, now) is not null ||
                automations.Any(x => x.Mode == RunMode.Auto && x.MyReview == MyReviewCondition.NotReviewed && Stacks.Reviews(x) &&
                    Matches(x, pr, e, login, sessions)));

        var delayed = RuleDelay.Sort(queue.Where(q => q.Delay is not null).ToArray(), events, prs, automations, runs, accounts, sessions, now, refreshed);
        var queued = delayed.Waiting;
        var skipped = delayed.Dropped.ToList();
        // This check's events were part of the delayed runs that were dropped.
        claimed.UnionWith(delayed.Dropped.Select(x => (x.Match.Automation.Id, x.Match.Pr.Id)));

        // Queued runs go first and only consider their own rule.
        List<(PREvent Event, IReadOnlyList<Automation> Candidates, DateTimeOffset? Until, RunDelay? Waited)> earlier = [];
        foreach (var q in queue.Where(q => q.FirstReview is null && q.Delay is null).Concat(delayed.Due))
            earlier.Add((q.Event, automations.Where(a => a.Id == q.AutomationID).ToArray(), q.Until, q.Delay));

        List<(QueuedRun Run, TrackedPR Pr, FirstReview.End End)> ends = [];
        foreach (var q in queue.Where(q => q.FirstReview is not null))
            if (Live(q.Event.PrID) is { } live)
                ends.Add((q, live.Pr, FirstReview.EndOf(q, live.Pr, automations, runs, now, live.Account.Login, sessions)));
        var stacks = ends.Count == 0 ? ValueMap<string, string>.Empty : Stacks.Keys(prs);
        var unfinished = ends.Where(x => x.End is FirstReview.End.Wait).Select(x => stacks.Find(x.Pr.Id)).OfType<string>().ToHashSet(StringComparer.Ordinal);

        foreach (var (q, pr, end) in ends)
        {
            switch (end)
            {
                case FirstReview.End.Wait wait:
                    queued = queued.Add(wait.Queued);
                    break;
                case FirstReview.End.Drop drop:
                    if (automations.FirstOrDefault(a => a.Id == q.AutomationID) is { } a) skipped.Add((new(a, pr, q.Event), drop.Why));
                    break;
                case FirstReview.End.Run run:
                    if (stacks.Find(pr.Id) is { } key && unfinished.Contains(key)) queued = queued.Add(q);
                    else earlier.Add((run.Event, new[] { run.Automation }, null, null));
                    break;
            }
        }

        var fresh = events.OrderByDescending(e => e.At).ToArray();
        var candidatesByEvent = earlier.Concat(fresh.Select(e => (e, automations, (DateTimeOffset?)null, (RunDelay?)null)));
        foreach (var (e, candidates, until, waited) in candidatesByEvent)
        {
            if (Live(e.PrID) is not { } live) continue;
            var (pr, account) = live;
            foreach (var a in candidates)
            {
                if (!Matches(a, pr, e, account.Login, sessions) || (a.ExpiresAt ?? Dates.DistantFuture) <= now || Reviewing(a, pr, e, account.Login)) continue;
                var match = new Match(a, pr, e);
                if (a.BackgroundAction is { } action)
                {
                    var done = action != BackgroundAction.Summarize && BackgroundQueue.Handled(action, pr.Id, pr.HeadOID, runs);
                    var refusal = !background ? "Background Runs are off" : BackgroundQueue.Eligible(action, pr) ?? (done ? "already done in the background" : null);
                    if (refusal is not null)
                    {
                        if (a.Mode == RunMode.Auto) skipped.Add((match, refusal));
                        continue;
                    }
                }

                // A push on my pull request after a successful run here may be that agent's work.
                var agentPush = e.Kind == EventKind.NewCommits && pr.Roles.Contains(Role.Author) &&
                    runs.Any(r => r.AutomationID == a.Id && r.PrID == pr.Id && r.Ok);
                var isAuto = a.Mode == RunMode.Auto && !agentPush;
                var key = (a.Id, pr.Id);
                if (claimed.Contains(key)) continue;

                // Stack runs wait out their cooldown in Stacks.Release. Run caps count when a run starts.
                var inStack = stacked.Contains(pr.Id) && Stacks.Holds(a, e);
                var manual = !isAuto || inStack;
                var unlimited = Unlimited(a);
                var cooldown = CooldownReason(a);
                var cooling = Blocked(unlimited, pr.Id, e.Id, runs, now, manual, pr.HeadOID) == cooldown;
                if ((until is not null || cooling) && NotHeld(a, pr, e, runs, mine) is { } notHeld)
                {
                    skipped.Add((match, notHeld));
                    continue;
                }

                var delay = waited;
                if (isAuto && waited is null && a.Delay > 0)
                {
                    var block = Blocked(a, pr.Id, e.Id, runs, now, head: pr.HeadOID);
                    if (block is null || block == cooldown)
                    {
                        // The clock starts at the first of this check's matching events.
                        var first = events.Where(x => x.PrID == pr.Id && Matches(a, pr, x, account.Login, sessions)).Min(x => (DateTimeOffset?)x.At) ?? now;
                        var since = new[] { now, e.At, first }.Min();
                        var pending = new RunDelay(since, a.Name, pr.Ref);
                        if (RuleDelay.Join(e, a, pending, ref queued)) continue;
                        if (since.Plus(a.Delay) > now)
                        {
                            queued = queued.Add(new(a.Id, e, until, Delay: pending));
                            continue;
                        }
                        delay = pending;
                    }
                }

                var session = a.UsesLinkedSession ? sessions.FirstOrDefault(s => s.Pr.Matches(pr))?.SessionID : a.SessionID;
                var atOnce = cooling && session is not null && working?.Invoke(session) == true;
                if (cooling && !atOnce)
                {
                    var last = runs.Where(r => r.AutomationID == a.Id && r.PrID == pr.Id).Max(r => (DateTimeOffset?)r.At) ?? now;
                    var run = new QueuedRun(a.Id, e, last.Plus(a.Seconds(Limit.MinutesBetweenRuns)), Delay: delay);
                    var i = queued.FindIndex(q => q.AutomationID == a.Id && q.Event.PrID == pr.Id && q.FirstReview is null);
                    if (i < 0) queued = queued.Add(run);
                    else if (e.At > queued[i].Event.At) queued = queued.SetItem(i, run);
                    continue;
                }

                var skips = manual || atOnce;
                if (Blocked(a, pr.Id, e.Id, runs, now, skips, pr.HeadOID) is { } why)
                {
                    if (isAuto && !a.IsHook && Blocked(unlimited, pr.Id, e.Id, runs, now, skips, pr.HeadOID) is null)
                    {
                        claimed.Add(key);
                        limited.Add(match);
                    }
                    else if (why == FailureReason(a))
                    {
                        claimed.Add(key);
                        failed.Add(match);
                    }
                    continue;
                }

                claimed.Add(key);
                // Stack runs become one later and use none of this budget.
                if (!isAuto) offers.Add(match);
                else if (inStack) auto.Add(match);
                else if (counted < budget)
                {
                    auto.Add(match);
                    counted++;
                }
                else queued = queued.Add(new(a.Id, e, until, Delay: delay));
            }
        }

        // Report an otherwise matching rule whose session link is missing.
        foreach (var e in fresh)
        {
            if (Live(e.PrID) is not { } live || sessions.Any(s => s.Pr.Matches(live.Pr))) continue;
            var (pr, account) = live;
            foreach (var a in automations)
                if (a.Mode == RunMode.Auto && a.UsesLinkedSession && !a.StartsNewWithoutLink && (a.ExpiresAt ?? Dates.DistantFuture) > now &&
                    Matches(a with { SessionID = null }, pr, e, account.Login))
                    skipped.Add((new(a, pr, e), "no session is linked to it"));
        }

        foreach (var e in fresh)
        {
            var push = e.Kind == EventKind.NewCommits;
            if (Live(e.PrID) is not { } live) continue;
            var (pr, account) = live;
            var first = FirstReview.RunOn(pr, automations, runs, now);
            if (first is null || (push && first.Head == pr.HeadOID) || claimed.Contains((first.AutomationID, pr.Id)) ||
                automations.FirstOrDefault(a => a.Id == first.AutomationID) is not { } rule) continue;
            var again = FirstReview.ReReviews(automations, pr, e, account.Login, sessions);
            // A rule that takes this event anyway already has it.
            if (again.Count == 0 || automations.Any(a => a.Mode == RunMode.Auto && (!push || Stacks.Reviews(a)) &&
                !Reviewing(a, pr, e, account.Login) && Matches(a, pr, e, account.Login, sessions))) continue;
            var match = new Match(rule, pr, e);
            if (FirstReview.Unfit(pr) is { } why)
            {
                if (push) skipped.Add((match, why));
                continue;
            }
            // A rule that waits sends no heads-up.
            if (again.Any(a => a.Delay == 0)) headsUp.Add(match);
            if (!push) continue;
            var i = queued.FindIndex(q => q.Event.PrID == pr.Id && q.FirstReview is not null);
            if (i < 0) queued = queued.Add(new(rule.Id, e, FirstReview: first.At));
            else if (e.At > queued[i].Event.At) queued = queued.SetItem(i, queued[i] with { Event = e });
        }

        // The first review's wait starts over with each heads-up.
        for (var i = 0; i < queued.Count; i++)
        {
            var q = queued[i];
            if (q.FirstReview is not null && headsUp.Any(m => m.Pr.Id == q.Event.PrID))
                queued = queued.SetItem(i, q with { HeadsUp = now });
        }
        return new(auto.ToValueList(), offers.ToValueList(), queued, limited.ToValueList(), skipped.ToValueList(), failed.ToValueList(), headsUp.ToValueList());
    }

    internal static string? Overdue(WaitingRun w, IReadOnlyList<Automation> automations, DateTimeOffset now)
    {
        var a = automations.FirstOrDefault(x => x.Id == w.AutomationID) ?? new Automation("", [], "");
        return now.Since(w.Since) < a.LongestWait ? null : $"its session was not free for {a.LongestWaitWords}";
    }

    internal static (ValueList<Match> Start, ValueList<WaitingRun> Keep, ValueList<(WaitingRun Run, string Why)> Dropped) Resume(IReadOnlyList<WaitingRun> waiting,
        IReadOnlyDictionary<string, TrackedPR> prs, IReadOnlyList<Automation> automations, IReadOnlyList<RunRecord> runs, bool settingsEnabled, bool paused,
        IReadOnlyList<Account> accounts, DateTimeOffset now, IReadOnlyList<SessionLink>? sessions = null)
    {
        if (!settingsEnabled || paused) return ([], waiting.ToValueList(), []);
        sessions ??= [];
        List<Match> start = [];
        List<WaitingRun> keep = [];
        List<(WaitingRun, string)> dropped = [];
        foreach (var w in waiting)
        {
            if (Overdue(w, automations, now) is { } overdue)
            {
                dropped.Add((w, overdue));
                continue;
            }
            if (!prs.TryGetValue(w.Event.PrID, out var pr) || accounts.FirstOrDefault(x => x.Id == pr.AccountID) is not { Enabled: true } account ||
                pr.Muted || pr.Hidden || (pr.SnoozedUntil ?? Dates.DistantPast) > now || Current(w.AutomationID, automations, now) is not { } a)
            {
                dropped.Add((w, "no longer matches or may not run (rule off, pull request muted or gone)"));
                continue;
            }
            if (!Matches(a, pr, w.Event, account.Login, sessions))
            {
                var unlinked = a.UsesLinkedSession && !sessions.Any(s => s.Pr.Matches(pr));
                dropped.Add((w, unlinked ? "the pull request has no linked session any more" : "the rule no longer matches it"));
                continue;
            }
            var mine = runs.Where(r => r.AutomationID == a.Id && r.PrID == pr.Id).ToArray();
            if (mine.Any(r => r.Ok && r.At >= w.Since))
            {
                dropped.Add((w, "it ran on this pull request since"));
                continue;
            }
            if (Blocked(a, pr.Id, w.Event.Id, runs, now, manual: true) is { } why)
            {
                dropped.Add((w, why));
                continue;
            }
            if (Exhausted(mine, a, pr.HeadOID))
            {
                dropped.Add((w, FailureReason(a)));
                continue;
            }
            if (mine.Max(r => (DateTimeOffset?)r.At) is { } last && now.Since(last) < a.Seconds(Limit.MinutesBetweenRuns))
            {
                keep.Add(w with { Why = WaitReason.Cooldown.Raw() });
                continue;
            }
            start.Add(new(a, pr, w.Event));
        }
        return (start.ToValueList(), keep.ToValueList(), dropped.ToValueList());
    }
}

/// <summary>Why an automatic run has not started yet (`WaitingRun.Why`).</summary>
internal enum WaitReason { Cooldown, Stack, Unknown }

internal static class WaitReasonText
{
    extension(WaitReason reason)
    {
        /// <summary>(Swift's `words`.)</summary>
        internal string InWords => reason switch
        {
            WaitReason.Cooldown => "it ran on this pull request a short time ago",
            WaitReason.Stack => "waiting for the pushes to its stack to go quiet",
            _ => "it starts at the next check",
        };
    }
}

/// <summary>An automatic run held for its linked session, saved in `AutomationFile.WaitingRuns`: it starts once (`AutomationMatcher.Resume`).</summary>
/// <param name="Why">`WaitReason` of the last look; null in a file from before it was saved.</param>
internal sealed record WaitingRun(Guid AutomationID, PREvent Event, string SessionID, DateTimeOffset Since, string? Why = null)
{
    internal WaitReason Reason => RawValue.Parse<WaitReason>(Why) ?? WaitReason.Unknown;

    /// <summary>Adds `run`, replacing an older one for the same automation and pull request (the newest event waits).</summary>
    internal static ValueList<WaitingRun> Adding(WaitingRun run, IEnumerable<WaitingRun> to) =>
        to.Where(x => !(x.AutomationID == run.AutomationID && x.Event.PrID == run.Event.PrID)).Append(run).ToValueList();

    internal static WaitingRun FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("automationID", Json.Guid), o.Need("event", PREvent.FromJson), o.Need("sessionID", Json.Text), o.Need("since", Json.IsoDate), o.Read("why", Json.Text));
    }
    internal JsonObject ToJson() => Json.Object(("automationID", AutomationID.Upper()), ("event", Event.ToJson()), ("sessionID", SessionID), ("since", Since.Iso()), ("why", Why));
}

/// <summary>An automatic run held back by the per-poll budget, the cooldown, a first review or its rule's delay (`AutomationMatcher.Plan`), saved in `AutomationFile.QueuedRuns`.</summary>
/// <param name="Until">When the cooldown that held it ends; null = only ever over the budget.</param>
/// <param name="FirstReview">When the first review this push waits for started (`FirstReview`; `AutomationID` is that review's rule); null = no such wait.</param>
/// <param name="Delay">Its rule waits before starting (`RuleDelay`); null = no such wait.</param>
internal sealed record QueuedRun(Guid AutomationID, PREvent Event, DateTimeOffset? Until = null, DateTimeOffset? FirstReview = null, RunDelay? Delay = null)
{
    /// <summary>The last event of this pull request told to that review's session as a heads-up.</summary>
    internal DateTimeOffset? HeadsUp { get; init; }

    /// <summary>Stands in for an item PullPing no longer tracks, in an Activity line.</summary>
    internal TrackedPR Placeholder
    {
        get
        {
            var pr = new TrackedPR(Event.PrID, Guid.NewGuid(), Event.At);
            return Delay?.Item is { } item ? pr with { Repo = item.Repo, Number = item.Number, IsDiscussion = item.Discussion == true } : pr;
        }
    }

    internal static QueuedRun FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("automationID", Json.Guid), o.Need("event", PREvent.FromJson), o.Read("until", Json.IsoDate), o.Read("firstReview", Json.IsoDate), o.Read("delay", RunDelay.FromJson))
        { HeadsUp = o.Read("headsUp", Json.IsoDate) };
    }
    internal JsonObject ToJson() => Json.Object(("automationID", AutomationID.Upper()), ("event", Event.ToJson()), ("until", Until?.Iso()), ("firstReview", FirstReview?.Iso()),
        ("headsUp", HeadsUp?.Iso()), ("delay", Delay?.ToJson()));
}
