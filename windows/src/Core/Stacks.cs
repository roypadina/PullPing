namespace PullPing;

/// <summary>
/// A push to a stack of pull requests moves all of them at once: their automatic review runs are held until the pushes go quiet,
/// then become one run. A stack is read from branches alone: one pull request's base is another's head.
/// </summary>
internal static class Stacks
{
    internal static ValueMap<string, string> Keys(IReadOnlyDictionary<string, TrackedPR> prs)
    {
        static string Branch(TrackedPR pr, string name) => $"{pr.Repo.ToLowerInvariant()}\n{pr.AuthorLogin.ToLowerInvariant()}\n{Text.Canonical(name)}";
        var open = prs.Values.Where(pr => pr.State == PRState.Open && pr.IsPullRequest && !pr.IsListOnly)
            .OrderBy(pr => pr.Id, StringComparer.Ordinal).ToArray();
        var heads = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pr in open)
            if (pr.HeadRef is { } head) heads.TryAdd(Branch(pr, head), pr.Id);

        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        string Root(string id)
        {
            while (parent.TryGetValue(id, out var next)) id = next;
            return id;
        }

        foreach (var pr in open)
        {
            // The default branch would join unrelated pull requests based on it.
            if (pr.BaseRef is not { } branch || Text.Same(branch, pr.DefaultBranch) || !heads.TryGetValue(Branch(pr, branch), out var below)) continue;
            var a = Root(pr.Id);
            var b = Root(below);
            var order = StringComparer.Ordinal.Compare(a, b);
            if (order < 0) parent[b] = a;
            if (order > 0) parent[a] = b;
        }

        return open.Select(pr => pr.Id).GroupBy(Root, StringComparer.Ordinal).Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(id => KeyValuePair.Create(id, group.Key))).ToValueMap();
    }

    /// <summary>A rule or hook that reviews in a session: it runs on new commits or review requests. (A background review ends in a draft.)</summary>
    internal static bool Reviews(Automation a) => a.BackgroundAction is null && (a.Kinds.Contains(EventKind.NewCommits) || a.Kinds.Contains(EventKind.ReviewRequested));

    /// <summary>An automatic run a stack holds: a review rule's, on new commits or a review request.</summary>
    internal static bool Holds(Automation a, PREvent e) => Reviews(a) && e.Kind is EventKind.NewCommits or EventKind.ReviewRequested or EventKind.ReadyForReview;

    internal static ValueList<WaitingRun> Adding(WaitingRun run, IReadOnlyList<WaitingRun> to)
    {
        var old = to.FirstOrDefault(w => w.AutomationID == run.AutomationID && w.Event.PrID == run.Event.PrID);
        return WaitingRun.Adding(old is null ? run : run with { Since = old.Since }, to);
    }

    internal static int Depth(TrackedPR pr, IReadOnlyDictionary<string, TrackedPR> prs)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { pr.Id };
        var at = pr;
        while (at.BaseRef is { } branch && !Text.Same(branch, at.DefaultBranch) &&
            prs.Values.FirstOrDefault(x => x.Repo == at.Repo && x.AuthorLogin == at.AuthorLogin &&
                Text.Same(x.HeadRef, branch) && x.State == PRState.Open) is { } below && seen.Add(below.Id))
            at = below;
        return seen.Count - 1;
    }

    internal static (ValueList<AutomationMatcher.Match> Start, ValueList<WaitingRun> Keep, ValueList<(WaitingRun Run, string Why)> Dropped) Release(IReadOnlyList<WaitingRun> held,
        IReadOnlyDictionary<string, TrackedPR> prs, IReadOnlyList<Automation> automations, IReadOnlyList<RunRecord> runs, bool settingsEnabled, bool paused, IReadOnlyList<Account> accounts,
        DateTimeOffset now, IReadOnlyList<SessionLink> sessions, int count)
    {
        if (!settingsEnabled || paused) return ([], held.ToValueList(), []);
        List<AutomationMatcher.Match> start = [];
        List<WaitingRun> keep = [];
        List<(WaitingRun, string)> dropped = [];
        List<(WaitingRun Run, AutomationMatcher.Match Match)> live = [];
        foreach (var w in held)
        {
            if (AutomationMatcher.Overdue(w, automations, now) is { } overdue)
            {
                dropped.Add((w, overdue));
                continue;
            }
            if (!prs.TryGetValue(w.Event.PrID, out var pr) || accounts.FirstOrDefault(x => x.Id == pr.AccountID) is not { Enabled: true } account ||
                pr.Muted || pr.Hidden || (pr.SnoozedUntil ?? Dates.DistantPast) > now ||
                AutomationMatcher.Current(w.AutomationID, automations, now) is not { } a ||
                !AutomationMatcher.Matches(a, pr, w.Event, account.Login, sessions))
            {
                dropped.Add((w, "no longer matches or may not run (rule off, pull request muted or gone)"));
                continue;
            }
            if (AutomationMatcher.Blocked(a, pr.Id, w.Event.Id, runs, now, manual: true) is { } why)
            {
                dropped.Add((w, why));
                continue;
            }
            var mine = runs.Where(r => r.AutomationID == a.Id && r.PrID == pr.Id).ToArray();
            if (AutomationMatcher.Exhausted(mine, a, pr.HeadOID))
            {
                dropped.Add((w, AutomationMatcher.FailureReason(a)));
                continue;
            }
            live.Add((w, new(a, pr, w.Event)));
        }

        var stacks = Keys(prs);
        var groups = live.GroupBy(x => stacks.Find(x.Match.Pr.Id) ?? x.Match.Pr.Id, StringComparer.Ordinal);
        foreach (var group in groups.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var pushed = group.Max(x => x.Match.Event.At);
            var since = group.Min(x => x.Run.Since);
            double Longest(Limit limit) => group.Max(x => x.Match.Automation.Seconds(limit));
            var settled = now.Since(pushed) >= Longest(Limit.StackQuietMinutes) || now.Since(since) >= Longest(Limit.StackMaxMinutes);
            // A push during the cooldown waits its turn.
            var cooling = group.Any(x => runs.Any(r => r.AutomationID == x.Run.AutomationID && r.PrID == x.Match.Pr.Id &&
                now.Since(r.At) < x.Match.Automation.Seconds(Limit.MinutesBetweenRuns)));
            if (!settled || cooling || start.Count >= Math.Max(1, count))
            {
                var why = (cooling ? WaitReason.Cooldown : WaitReason.Stack).Raw();
                keep.AddRange(group.Select(x => x.Run with { Why = why }));
                continue;
            }

            // One newest event per pull request, bottom of the stack first.
            var members = group.GroupBy(x => x.Match.Pr.Id, StringComparer.Ordinal).Select(x => x.MaxBy(item => item.Match.Event.At).Match)
                .OrderBy(m => Depth(m.Pr, prs)).ThenBy(m => m.Pr.Number).ToArray();
            SessionLink? Link(AutomationMatcher.Match m) => sessions.FirstOrDefault(s => s.Pr.Matches(m.Pr));
            var chosen = members.Select(Link).OfType<SessionLink>().GroupBy(s => s.SessionID, StringComparer.Ordinal)
                .OrderByDescending(x => x.Count()).ThenByDescending(x => x.Max(s => s.SetAt))
                .ThenByDescending(x => x.Key, StringComparer.Ordinal).FirstOrDefault()?.Key;
            var primary = members.FirstOrDefault(m => Link(m)?.SessionID == chosen) ?? members[0];
            foreach (var item in group)
                if (!members.Any(m => m.Pr.Id == item.Match.Pr.Id && m.Automation.Id == item.Run.AutomationID))
                    dropped.Add((item.Run, "the stack's run covers this pull request with another rule"));
            start.Add(primary with { Also = members.Where(m => m.Pr.Id != primary.Pr.Id).ToValueList() });
        }
        return (start.ToValueList(), keep.ToValueList(), dropped.ToValueList());
    }

    internal static string PromptText(IReadOnlyList<(string Url, string Head)> pulls)
    {
        var list = pulls.Select(p => p.Head.Length == 0 ? $"- {p.Url}" : $"- {p.Url} (head {Text.Prefix(p.Head, 12)})");
        return $"PullPing (stack): this one run covers {pulls.Count} pull requests of a stack that moved together. Do the task below for each of them, in this order (bottom of the stack first), not only for the one it names. Before posting on one, check that the user's account has not already reviewed its head commit.\n" +
            string.Join("\n", list);
    }
}
