using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>The newest commit of an open pull request, and whether a missed review of it may still be caught up (`AutomationFile.Heads`).</summary>
/// <param name="Since">When it was first seen, or a run for the pull request last waited: the catch-up counts from here.</param>
/// <param name="Done">Reviewed, caught up once, or nothing to catch up: it was there before PullPing watched the pull request, or no rule fitted it in time.</param>
internal sealed record SeenHead(string Oid, DateTimeOffset Since, bool Done)
{
    internal static SeenHead FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("oid", Json.Text), o.Need("since", Json.IsoDate), o.Need("done", Json.Flag));
    }
    internal JsonObject ToJson() => Json.Object(("oid", Oid), ("since", Since.Iso()), ("done", Done));
}

/// <summary>
/// Runs an automatic review rule missed. A rule starts on an event, and an event comes once; this looks at the state instead: a rule
/// that fits the pull request as it is now, and a commit nobody reviewed. Pure.
/// </summary>
internal static class CatchUp
{
    internal static readonly ValueSet<EventKind> Asks = [EventKind.NewCommits, EventKind.ReviewRequested, EventKind.ReadyForReview];

    /// <param name="minutes">null = the built-in `Limit.CatchUpMinutes`.</param>
    internal static ValueList<QueuedRun> Missed(ref ValueMap<string, SeenHead>? heads, IReadOnlyDictionary<string, TrackedPR> prs, IReadOnlyList<Automation> automations, IReadOnlyList<RunRecord> runs,
        IReadOnlySet<string> busy, IReadOnlyList<PREvent> events, IReadOnlyList<Account> accounts, IReadOnlyList<SessionLink> sessions, DateTimeOffset now, bool paused = false, int? minutes = null)
    {
        var known = heads;
        var reviews = automations.Where(Stacks.Reviews).Select(a => a.Id).Append(Automation.HandlerID).ToHashSet();
        // A push that starts nothing (mine, my agent's, a quiet bot's) is no missed run.
        var own = events.Where(e => e.IsOwn && e.Seeded != true && e.Kind == EventKind.NewCommits).Select(e => e.PrID).ToHashSet(StringComparer.Ordinal);
        var news = events.Where(e => !e.IsOwn && Asks.Contains(e.Kind)).Select(e => e.PrID).ToHashSet(StringComparer.Ordinal);
        var next = new Dictionary<string, SeenHead>(StringComparer.Ordinal);
        List<QueuedRun> missed = [];
        var wait = (minutes ?? Limit.CatchUpMinutes.BuiltIn) * 60.0;

        foreach (var pr in prs.Values.OrderBy(pr => pr.Id, StringComparer.Ordinal))
        {
            if (pr.State != PRState.Open || !pr.IsPullRequest || pr.HeadOID.Length == 0 || pr.Roles.Contains(Role.Author) || pr.IsListOnly) continue;
            var previous = known?.Find(pr.Id);
            var head = previous?.Oid == pr.HeadOID ? previous : new SeenHead(pr.HeadOID, now, previous is null);
            try
            {
                // A new request can restart the clock on an older commit.
                if (known is not null && news.Contains(pr.Id))
                {
                    head = head with { Since = now, Done = false };
                    continue;
                }
                if (own.Contains(pr.Id) && previous?.Oid != pr.HeadOID) head = head with { Done = true };
                if (head.Done) continue;
                if (pr.MyReview?.CommitOID == pr.HeadOID ||
                    runs.Any(r => r.Ok && r.PrID == pr.Id && r.Head == pr.HeadOID && reviews.Contains(r.AutomationID)))
                {
                    head = head with { Done = true };
                    continue;
                }

                var first = FirstReview.RunOn(pr, automations, runs, now);
                var reviewing = first is not null &&
                    now.Since(first.At) < (automations.FirstOrDefault(a => a.Id == first.AutomationID)?.Seconds(Limit.FirstReviewMinutes) ?? 0);
                if (busy.Contains(pr.Id) || reviewing)
                {
                    head = head with { Since = now };
                    continue;
                }
                if (paused || now.Since(head.Since) < wait) continue;
                head = head with { Done = true };
                if (pr.IsDraft || pr.Muted || pr.Hidden || (pr.SnoozedUntil ?? Dates.DistantPast) > now ||
                    accounts.FirstOrDefault(a => a.Id == pr.AccountID) is not { Enabled: true } account) continue;

                // There is no known actor for the missed event, so leave out rules with an actor filter.
                foreach (var a in automations)
                {
                    if (a.Mode != RunMode.Auto || a.IsHook || a.Actors.Count != 0 || !Stacks.Reviews(a) || (a.ExpiresAt ?? Dates.DistantFuture) <= now) continue;
                    if (EventFor(a, pr, now) is not { } e || !AutomationMatcher.Matches(a, pr, e, account.Login, sessions)) continue;
                    missed.Add(new(a.Id, e));
                    break;
                }
            }
            finally
            {
                next[pr.Id] = head;
            }
        }
        heads = next.ToValueMap();
        return missed.ToValueList();
    }

    /// <summary>Swift's `event(for:pr:now:)`.</summary>
    internal static PREvent? EventFor(Automation a, TrackedPR pr, DateTimeOffset now)
    {
        var moved = Attention.MovedSinceMyReview(pr);
        var requested = pr.Roles.Contains(Role.ReviewRequested) || pr.Roles.Contains(Role.TeamReviewRequested);
        EventKind? kind = null;
        if (moved && a.Kinds.Contains(EventKind.NewCommits)) kind = EventKind.NewCommits;
        else if (requested && a.Kinds.Contains(EventKind.ReviewRequested)) kind = EventKind.ReviewRequested;
        else if (requested && a.Kinds.Contains(EventKind.ReadyForReview)) kind = EventKind.ReadyForReview;
        return kind is { } found ? new($"missed:{pr.HeadOID}", pr.Id, found, pr.AuthorLogin, now, "missed earlier", pr.Url, false) : null;
    }
}
