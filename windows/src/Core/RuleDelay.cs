using System.Globalization;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>
/// A rule's "Wait before starting" (`Automation.DelayMinutes`) on a queued run (Swift's `QueuedRun.Delay`). It stays when the run, once due, waits for something
/// else (the cooldown, the per-poll budget), so the same events never wait a second time.
/// </summary>
/// <param name="Since">The first matching event; later ones do not move it.</param>
/// <param name="Rule">For the Activity line and `pullping runs --waiting` once the rule or the item is gone.</param>
internal sealed record RunDelay(DateTimeOffset Since, string Rule, PRRef Item)
{
    /// <summary>What Run Now and Cancel take: whoever removes it from the file has the run.</summary>
    internal Guid Id { get; init; } = Guid.NewGuid();

    internal static RunDelay FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("since", Json.IsoDate), o.Need("rule", Json.Text), o.Need("item", PRRef.FromJson)) { Id = o.Need("id", Json.Guid) };
    }
    internal JsonObject ToJson() => Json.Object(("id", Id.Upper()), ("since", Since.Iso()), ("rule", Rule), ("item", Item.ToJson()));
}

internal sealed partial record Automation
{
    /// <summary>Seconds its automatic runs wait. None for a hook, and none for a rule that asks: its click is by hand.</summary>
    internal double Delay => Mode == RunMode.Auto && !IsHook ? DelayMinutes * 60.0 : 0;
}

/// <summary>
/// A rule that waits before it starts its agent. Its runs wait in `AutomationFile.QueuedRuns` (`QueuedRun.Delay`): one per rule and
/// pull request, with the newest event. Nothing starts before `Due`; then it is checked again and passes every other gate. Pure.
/// </summary>
internal static class RuleDelay
{
    /// <summary>Minutes: up to 7 days.</summary>
    internal static readonly (int Lowest, int Highest) Range = (0, 10_080);

    internal static (int Count, int Unit) Parts(int minutes)
    {
        var unit = minutes == 0 ? 1 : minutes % 1440 == 0 ? 1440 : minutes % 60 == 0 ? 60 : 1;
        return (minutes / unit, unit);
    }

    internal static string Words(int minutes)
    {
        var (count, unit) = Parts(minutes);
        return $"{count} {(unit == 1440 ? "day" : unit == 60 ? "hour" : "minute")}{(count == 1 ? "" : "s")}";
    }

    internal static string Short(int minutes)
    {
        if (minutes == 0) return "0";
        var (count, unit) = Parts(minutes);
        return FormattableString.Invariant($"{count}{(unit == 1440 ? "d" : unit == 60 ? "h" : "m")}");
    }

    internal static int? Parse(string text)
    {
        if (text == "0") return 0;
        if (text.Length < 2) return null;
        var unit = char.ToLowerInvariant(text[^1]) switch { 'm' => 1, 'h' => 60, 'd' => 1440, _ => 0 };
        if (unit == 0 || Text.Int(text[..^1]) is not { } count || count < Range.Lowest || count > Range.Highest / unit) return null;
        return count * unit;
    }

    /// <summary>Swift's `words(startsAt:now:)`.</summary>
    internal static string StartsWords(DateTimeOffset startsAt, DateTimeOffset now)
    {
        if (startsAt <= now) return "Starts at the next check";
        var local = startsAt.ToLocalTime();
        var culture = CultureInfo.CurrentCulture;
        var time = local.ToString("t", culture);
        if (local.Date == now.ToLocalTime().Date) return $"Starts at {time}";
        var pattern = culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal);
        return $"Starts {local.ToString(pattern, culture)}, {time}";
    }

    internal static DateTimeOffset Due(QueuedRun q, Automation a, TrackedPR? pr)
    {
        var due = (q.Delay?.Since ?? q.Event.At).Plus(a.Delay);
        return pr?.SnoozedUntil is { } snooze && snooze > due ? snooze : due;
    }

    internal static DateTimeOffset StartsAt(QueuedRun q, Automation a, TrackedPR? pr)
    {
        var due = Due(q, a, pr);
        return q.Until is { } until && until > due ? until : due;
    }

    internal static ValueSet<string> Unchecked(IReadOnlyList<QueuedRun> queue, IReadOnlyList<Automation> automations, TrackedState state, DateTimeOffset now)
    {
        var uncheckedRuns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var q in queue)
        {
            if (q.Delay is not { } delay || automations.FirstOrDefault(a => a.Id == q.AutomationID) is not { } a ||
                !state.Prs.TryGetValue(q.Event.PrID, out var pr)) continue;
            var at = StartsAt(q, a, pr);
            if (at > now || (state.LastPollAt.TryGetValue(pr.AccountID, out var polled) ? polled : Dates.DistantPast) >= at) continue;
            var seconds = at.Unix().ToString("R", CultureInfo.InvariantCulture).ToLowerInvariant();
            // Swift includes a fractional digit even for whole seconds.
            if (!seconds.Contains('.') && !seconds.Contains('e')) seconds += ".0";
            uncheckedRuns.Add($"{delay.Id.Upper()}|{seconds}");
        }
        return uncheckedRuns.ToValueSet();
    }

    internal static bool Join(PREvent e, Automation a, RunDelay delay, ref ValueList<QueuedRun> queue)
    {
        var i = queue.FindIndex(q => q.AutomationID == a.Id && q.Event.PrID == e.PrID && q.FirstReview is null);
        if (i < 0) return false;
        var q = queue[i];
        queue = queue.SetItem(i, q with { Event = e.At > q.Event.At ? e : q.Event, Delay = q.Delay ?? delay });
        return true;
    }

    internal static (ValueList<QueuedRun> Waiting, ValueList<QueuedRun> Due, ValueList<(AutomationMatcher.Match Match, string Why)> Dropped) Sort(IReadOnlyList<QueuedRun> delayed,
        IReadOnlyList<PREvent> events, IReadOnlyDictionary<string, TrackedPR> prs, IReadOnlyList<Automation> automations, IReadOnlyList<RunRecord> runs, IReadOnlyList<Account> accounts,
        IReadOnlyList<SessionLink> sessions, DateTimeOffset now, Func<Guid, bool> refreshed)
    {
        if (delayed.Count == 0) return ([], [], []);
        var stacks = Stacks.Keys(prs);
        var mine = accounts.Select(x => x.Login.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        List<(QueuedRun Run, Automation Rule, DateTimeOffset At, string? Stack)> all = [];
        foreach (var q in delayed)
        {
            // Cancelled reports a rule that is off or gone.
            if (automations.FirstOrDefault(a => a.Id == q.AutomationID && a.Enabled) is not { } a) continue;
            all.Add((q, a, Due(q, a, prs.Find(q.Event.PrID)), Stacks.Holds(a, q.Event) ? stacks.Find(q.Event.PrID) : null));
        }

        List<QueuedRun> waiting = [], ready = [];
        List<(AutomationMatcher.Match, string)> dropped = [];
        foreach (var (run, a, at, stack) in all)
        {
            var q = run;
            var pr = prs.Find(q.Event.PrID);
            var account = accounts.FirstOrDefault(x => x.Id == pr?.AccountID);
            var joins = stack is not null && all.Any(x => x.Stack == stack && x.At > now && x.At <= at.Plus(a.Seconds(Limit.StackMaxMinutes)));
            if (at > now || joins || (account is { Enabled: true } && !refreshed(account.Id)))
            {
                waiting.Add(q);
                continue;
            }
            if (pr is not null && account is not null)
            {
                // An event of my own during the cooldown may be the last run's work.
                var cooling = AutomationMatcher.Blocked(AutomationMatcher.Unlimited(a), pr.Id, "", runs, now) == AutomationMatcher.CooldownReason(a);
                var newer = events.Where(e => e.PrID == pr.Id && e.At > q.Event.At &&
                    AutomationMatcher.Matches(a, pr, e, account.Login, sessions) &&
                    !(cooling && AutomationMatcher.NotHeld(a, pr, e, runs, mine) is not null)).MaxBy(e => e.At);
                if (newer is not null) q = q with { Event = newer };
            }
            if (Unfit(q, a, pr, account, runs, sessions) is { } why)
                dropped.Add((new(a, pr ?? q.Placeholder, q.Event), why));
            else
                ready.Add(q);
        }
        return (waiting.ToValueList(), ready.ToValueList(), dropped.ToValueList());
    }

    internal static string? Unfit(QueuedRun q, Automation a, TrackedPR? pr, Account? account, IReadOnlyList<RunRecord> runs, IReadOnlyList<SessionLink> sessions)
    {
        if (pr is null) return "PullPing no longer tracks it";
        if (account is not { Enabled: true }) return "its GitHub account is off in PullPing";
        var e = q.Event;
        var noun = pr.Noun;
        if (pr.Muted) return $"the {noun} is muted";
        if (pr.Hidden) return $"the {noun} is dismissed";
        var ended = e.Kind is EventKind.Merged or EventKind.Closed;
        // An event that came on a closed item asked for a run there.
        if (pr.State != PRState.Open && !ended && (pr.ClosedAt ?? Dates.DistantFuture) >= e.At) return $"the {noun} was closed or merged";
        if (pr.State == PRState.Open && ended) return $"the {noun} was reopened";
        switch (e.Kind)
        {
            case EventKind.ReviewRequested:
                if (pr.MyReview?.SubmittedAt is { } at && at >= e.At) return "you reviewed it meanwhile";
                if (!pr.Roles.Contains(Role.ReviewRequested) && !pr.Roles.Contains(Role.TeamReviewRequested)) return "your review is no longer requested";
                break;
            case EventKind.NewCommits when (Stacks.Reviews(a) || a.BackgroundAction == BackgroundAction.Review) &&
                pr.HeadOID.Length > 0 && pr.MyReview?.CommitOID == pr.HeadOID:
                return "your review already covers the newest commit";
            case EventKind.ReadyForReview when pr.IsDraft: return "it is a draft again";
            case EventKind.CiFailed when pr.Ci != CIState.Failure: return "CI no longer fails";
            case EventKind.CiPassed when pr.Ci != CIState.Success: return "CI no longer passes";
        }
        if (!AutomationMatcher.Matches(a, pr, e, account.Login, sessions))
            return a.UsesLinkedSession && !sessions.Any(s => s.Pr.Matches(pr)) ? "it has no linked session any more" : "the rule no longer matches it";

        // A run by hand can cover the event while it waits.
        var since = q.Delay?.Since ?? e.At;
        var ran = runs.Any(r => r.AutomationID == a.Id && r.PrID == pr.Id && r.Ok &&
            (r.At >= e.At || (e.Kind == EventKind.NewCommits && r.At >= since && r.Head == pr.HeadOID)));
        return ran ? $"it ran on this {noun} meanwhile" : null;
    }
    /// <summary>
    /// Takes the run out of the file; null = it started or was cancelled before. Inside `AutomationStore.Mutate`, so exactly one caller gets it. For Cancel only:
    /// Run Now goes through `AutomationStore.Admit` with `Admission.From`.
    /// </summary>
    internal static QueuedRun? Take(Guid id, AutomationFile from)
    {
        var i = from.QueuedRuns.FindIndex(q => q.Delay?.Id == id);
        if (i < 0) return null;
        var q = from.QueuedRuns[i];
        from.QueuedRuns = from.QueuedRuns.RemoveAt(i);
        return q;
    }

    internal static QueuedRun? Cancel(Guid id, AutomationFile file, string? head, DateTimeOffset now)
    {
        if (Take(id, file) is not { } q) return null;
        // Leave this commit alone until a new event asks for a run.
        if (file.Heads is { } heads)
        {
            var oid = string.IsNullOrEmpty(head) ? heads.Find(q.Event.PrID)?.Oid : head;
            if (oid is not null) file.Heads = heads.SetItem(q.Event.PrID, new SeenHead(oid, now, true));
        }
        return q;
    }

    internal static ValueList<(QueuedRun Run, string Why)> Cancelled(AutomationFile file)
    {
        List<(QueuedRun, string)> cancelled = [];
        foreach (var q in file.QueuedRuns.Where(q => q.Delay is not null))
        {
            var a = file.Automations.FirstOrDefault(a => a.Id == q.AutomationID);
            if (a?.Enabled != true) cancelled.Add((q, a is null ? "its rule was removed" : "its rule was turned off"));
        }
        return cancelled.ToValueList();
    }
}
