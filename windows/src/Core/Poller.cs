namespace PullPing;

internal enum PollReason { Timer, Manual, Wake, NetworkBack, AccountAdded }

internal sealed record PollStats
{
    internal string Login { get; init; } = "";
    internal int Involved { get; init; }
    internal int Requested { get; init; }
    internal int Reviewed { get; init; }
    internal int Issues { get; init; }
    internal int Watched { get; init; }
    internal int WatchedPulls { get; init; }
    internal int Pages { get; init; }
    internal int DiscoverCost { get; init; }
    internal int Tracked { get; init; }
    internal int Changed { get; init; }
    internal int New { get; init; }
    internal int Dropped { get; init; }
    internal int Batches { get; init; }
    internal int Refreshed { get; init; }
    internal int RefreshCost { get; init; }
    internal int Held { get; init; }
    internal int Discussions { get; init; }
    internal int DiscussionsRefreshed { get; init; }
    internal int LastWords { get; init; }
    internal int ExtraCost { get; init; }
    internal RateLimit? RateLimit { get; init; }
    internal bool Baseline { get; init; }
}

internal sealed record AccountResult(AccountStatus Status, ValueList<PREvent> Events, PollStats Stats);
internal sealed record PollReport(ValueMap<Guid, AccountResult> Results, ValueList<PREvent> Events, DateTimeOffset StartedAt, DateTimeOffset FinishedAt, bool Offline);

/// <summary>Asks GitHub on a clock, one poll per account at a time, and backs off. Its state is touched on the actor only.</summary>
internal sealed class Poller : Actor
{
    internal const int MinRemaining = 300;
    internal const int MaxFreshWatched = 100;
    /// <summary>Seconds, as below.</summary>
    internal const double MaxBackoff = 30 * 60, ManualGap = 10, HoldLimit = 2 * 3600;

    private readonly HashSet<Guid> busy = [];
    private readonly Dictionary<Guid, int> failures = [];
    // After the hold limit the other events on the pull request must go through without a push author.
    private readonly Dictionary<Guid, ValueMap<string, DateTimeOffset>> heldSince = [];
    private readonly Dictionary<Guid, DateTimeOffset> notBefore = [];
    private readonly Dictionary<Guid, (int Count, DateTimeOffset RetryAt)> discussionFailures = [];
    private DateTimeOffset? lastManual;
    private ValueSet<string> ownLogins = [];
    private ValueSet<Guid> enabledAccounts = [];
    private bool paused, offline;
    private CancellationTokenSource? loop;
    private Func<Task<IReadOnlyList<Account>>>? accountsForLoop;
    private Func<PollReport, Task>? onReportForLoop;

    internal GitHubAccess GitHub { get; }
    internal StateStore State { get; }
    internal Func<AppSettings> Settings { get; }
    internal Func<IReadOnlyList<Automation>> Automations { get; }
    internal IClock Clock { get; }

    internal Poller(GitHubAccess github, StateStore state, Func<AppSettings> settings, Func<IReadOnlyList<Automation>>? automations = null, IClock? clock = null) =>
        (GitHub, State, Settings, Automations, Clock) = (github, state, settings, automations ?? (() => []), clock ?? SystemClock.Shared);
    /// <summary>For tests: tokens that are never renewed.</summary>
    internal Poller(IHttp http, Func<Account, string?> token, StateStore state, Func<AppSettings> settings, Func<IReadOnlyList<Automation>>? automations = null, IClock? clock = null)
        : this(new GitHubAccess(http, token), state, settings, automations, clock) { }

    /// <summary>
    /// Starts the clock. The state is written only after `onReport` is done, so that task ends when the runs that follow are saved. Who calls
    /// `PollAll` itself holds the state in the same way (`StateStore.Hold`).
    /// </summary>
    internal Task Start(Func<Task<IReadOnlyList<Account>>> accounts, Func<PollReport, Task> onReport) => On(() =>
    {
        if (loop is not null) return;
        var stop = new CancellationTokenSource();
        loop = stop;
        accountsForLoop = accounts;
        onReportForLoop = onReport;
        Spawn(() => RunLoop(accounts, onReport, stop));
    });

    internal Task Stop() => On(() =>
    {
        var stop = loop;
        loop = null;
        accountsForLoop = null;
        onReportForLoop = null;
        stop?.Cancel();
    });

    /// <summary>The app pauses on sleep, then resumes and calls `PollAll` with `Wake`.</summary>
    internal Task SetPaused(bool paused) => On(() => { this.paused = paused; });

    internal Task NetworkBack() => On(async () =>
    {
        offline = false;
        if (accountsForLoop is not { } accounts || onReportForLoop is not { } report) return;
        var current = loop;
        var all = await accounts();
        if (loop != current || offline) return;
        var hold = State.Hold();
        var result = await PollAll(all, PollReason.NetworkBack);
        if (loop != current) return;  // stopped: the hold stays, or events nobody handled would be saved as seen
        try { await report(result); }
        finally { hold.Dispose(); }
    });

    internal Task NetworkLost() => On(async () =>
    {
        if (offline) return;
        offline = true;
        var t = Clock.Now;
        if (onReportForLoop is { } report) await report(new([], [], t, t, true));
    });

    private async Task RunLoop(Func<Task<IReadOnlyList<Account>>> accounts, Func<PollReport, Task> onReport, CancellationTokenSource stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (!paused && !offline)
                {
                    var all = await accounts();
                    if (stop.IsCancellationRequested) break;
                    var hold = State.Hold();
                    var report = await PollAll(all, PollReason.Timer);
                    if (stop.IsCancellationRequested) break;  // the hold stays, or events nobody handled would be saved as seen
                    try { await onReport(report); }
                    finally { hold.Dispose(); }
                }
                if (stop.IsCancellationRequested) break;
                // Round the deadline up to coalesce timers within Swift's 10% sleep tolerance.
                var interval = Math.Max(1, Settings().PollIntervalMinutes * 60_000L);
                var tolerance = Math.Max(1, interval / 10);
                var deadline = Environment.TickCount64 + interval;
                var delay = interval + (tolerance - deadline % tolerance) % tolerance;
                await Task.Delay(TimeSpan.FromMilliseconds(delay), stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            if (loop == stop)
            {
                loop = null;
                accountsForLoop = null;
                onReportForLoop = null;
            }
            stop.Dispose();
        }
    }

    internal Task<PollReport> PollAll(IReadOnlyList<Account> accounts, PollReason reason) => On(async () =>
    {
        var start = Clock.Now;
        PollReport report = new([], [], start, start, offline);
        if (reason == PollReason.Manual)
        {
            if (lastManual is { } last && start.Since(last) < ManualGap) return report;
            lastManual = start;
        }
        if (reason == PollReason.Timer && offline) return report;
        var due = accounts.Where(a => a.Enabled &&
            (reason != PollReason.Timer || notBefore.GetValueOrDefault(a.Id, Dates.DistantPast) <= start)).ToArray();
        ownLogins = accounts.Select(a => a.Login.ToLowerInvariant()).ToValueSet();
        enabledAccounts = accounts.Where(a => a.Enabled).Select(a => a.Id).ToValueSet();

        var polls = due.Select(async account => (account.Id, Result: await Poll(account))).ToArray();
        var results = report.Results;
        List<PREvent> events = [];
        await foreach (var poll in Task.WhenEach(polls))
        {
            var (id, result) = await poll;
            if (result is null) continue;
            results = results.SetItem(id, result);
            events.AddRange(result.Events);
        }
        return report with { Results = results, Events = events.ToValueList(), FinishedAt = Clock.Now };
    });

    /// <summary>null = this account is being polled already.</summary>
    internal Task<AccountResult?> Poll(Account account) => On<AccountResult?>(async () =>
    {
        if (!busy.Add(account.Id)) return null;
        try
        {
            var result = await PollOnce(account);
            UpdateBackoff(account.Id, result.Status);
            var s = result.Stats;
            EventLog.Info("poller", FormattableString.Invariant(
                $"poll: status={result.Status.Case.Raw()} changed={s.Changed} refreshed={s.Refreshed} held={s.Held} events={result.Events.Count} cost={s.DiscoverCost + s.RefreshCost + s.ExtraCost} remaining={s.RateLimit?.Remaining ?? -1}"));
            return result;
        }
        finally { busy.Remove(account.Id); }
    });

    internal static double Backoff(int failures, double interval) => Math.Min(interval * Math.Pow(2, failures), MaxBackoff);

    private void UpdateBackoff(Guid id, AccountStatus status)
    {
        switch (status.Case)
        {
            case StatusCase.Failed:
            case StatusCase.RateLimited:
                var count = failures.GetValueOrDefault(id) + 1;
                failures[id] = count;
                var until = Clock.Now.Plus(Backoff(count, Settings().PollIntervalMinutes * 60.0));
                notBefore[id] = status.ResetAt is { } reset && reset > until ? reset : until;
                break;
            case StatusCase.Ok:
            case StatusCase.SsoRequired:
            case StatusCase.MissingScope:
            case StatusCase.MissingPermission:
                failures.Remove(id);
                notBefore.Remove(id);
                break;
        }
    }

    private async Task<AccountResult> PollOnce(Account account)
    {
        PollStats stats = new();
        GitHubClient? client = null;
        try
        {
            var connection = GitHub.Connect(account);
            if (connection.Token.Length == 0) return new(AccountStatus.BadToken, [], stats);
            client = new(connection, connection.Token);
            var s = Settings();
            var trackIssues = s.TrackIssues;
            var found = await client.Discover(issues: trackIssues,
                watched: trackIssues ? IssueWatch.Query(s.WatchOwnedIssues, s.WatchedIssueRepos, s.ExcludedIssueRepos) : null,
                pulls: s.TrackPullRequests ? IssueWatch.Query(s.WatchOwnedIssues, s.WatchedIssueRepos, s.ExcludedIssueRepos, pulls: true) : null);
            var watchList = IssueWatch.Patterns(found.Login, s.WatchOwnedIssues, s.WatchedIssueRepos);
            var patterns = trackIssues ? watchList : [];
            // A repository another of my accounts owns is on the list too, whoever polls it.
            var logins = ownLogins.Add(found.Login.ToLowerInvariant());
            var pullList = watchList.AddRange(logins.SelectMany(login => IssueWatch.Patterns(login, s.WatchOwnedIssues, [])));
            stats = stats with
            {
                Login = found.Login, Involved = found.Involved, Requested = found.Requested, Reviewed = found.Reviewed,
                Issues = found.Issues, Watched = found.Watched, WatchedPulls = found.WatchedPulls, Pages = found.Pages, DiscoverCost = client.Cost,
            };
            var before = State.State;
            var since = before.WatchedSince?.Find(account.Id) ?? [];
            var others = trackIssues ? (before.WatchedSince ?? []).Where(x => x.Key != account.Id).Select(x => x.Value) : [];
            var watchPatterns = patterns.AddRange(others.SelectMany(x => x.Keys).Where(pattern => !patterns.Contains(pattern)));
            var watchSince = EarliestWatches(since, others);
            // Allow for search-index lag and clock skew. Items coming back from the backlog are old.
            var lastPoll = before.LastPollAt.TryGetValue(account.Id, out var polledAt) ? polledAt.Plus(-300) : Dates.DistantPast;
            var stamps = found.Stamps.Filter((id, _) => !before.IgnoredIDs.Contains(id));

            // Stamp tracked items the searches missed, including closed items in retention.
            var tracked = before.Prs.Values.Where(pr => pr.AccountID == account.Id && !pr.IsDiscussion && (trackIssues || !pr.IsIssue)).ToArray();
            stats = stats with { Tracked = tracked.Length };
            var (extra, dropped) = await client.StampsOf(tracked.Select(pr => pr.Id).Where(id => !stamps.ContainsKey(id)).ToArray());
            stamps = stamps.SetItems(extra.Select(stamp => KeyValuePair.Create(stamp.Id, stamp)));
            stats = stats with { Dropped = dropped.Count };

            bool ViaList(string id) => stamps.Find(id) is { } stamp &&
                (stamp.OnlyWatched || (!stamp.InPulls && before.Prs.Find(id)?.IsListOnly == true));

            var enabled = enabledAccounts;
            var slack = 3 * s.PollIntervalMinutes * 60.0;
            bool Polled(Guid other, TrackedState state) => enabled.Contains(other) &&
                state.LastPollAt.GetValueOrDefault(other, Dates.DistantPast) >= state.LastPollAt.GetValueOrDefault(account.Id, Dates.DistantPast).Plus(-slack);

            // Keep the account with a role, or the one that is still checking the list.
            bool Held(TrackedPR old, TrackedState state) => old.IsPullRequest && old.AccountID != account.Id &&
                ViaList(old.Id) && (!old.IsListOnly || Polled(old.AccountID, state));
            bool TakesOver(TrackedPR old, TrackedState state) => old.IsListOnly && old.AccountID != account.Id && !Held(old, state);

            // A busy watched repository might have dozens of pending checks. Only wait for results somebody asked for.
            ValueSet<EventKind> ci = [EventKind.CiPassed, EventKind.CiFailed];
            var updates = s.Updates;
            var pending = before.Prs.Values.Any(pr => pr.IsListOnly && pr.Ci == CIState.Pending);
            // Whether the rule has a linked session is decided when the event arrives.
            var followers = pending ? Automations().Select(rule => rule with { SessionID = null }).ToArray() : [];
            bool WaitsForCI(TrackedPR old) => !old.IsListOnly ||
                (updates.KindsFor(old.Repo).Overlaps(ci) && IssueWatch.Everything(old.Repo, s, logins)) ||
                followers.Any(rule => rule.IsHook ? rule.Pr!.Matches(old) :
                    rule.Kinds.Overlaps(ci) && rule.StartsOn(old) && AutomationMatcher.Fits(rule, old));

            bool Changed(PRStamp stamp)
            {
                if (before.Prs.Find(stamp.Id) is not { } old) return true;
                if (Held(old, before)) return false;
                // CI and mergeability may settle without changing UpdatedAt. Older state may need fields filled once.
                return old.UpdatedAt != stamp.UpdatedAt || old.State != stamp.State ||
                    (old.State == PRState.Open && old.Ci == CIState.Pending && WaitsForCI(old)) ||
                    (old.IsListOnly && stamp.InPulls) || TakesOver(old, before) ||
                    (stamp.InRequested != old.Roles.Contains(Role.TeamReviewRequested) && !old.Roles.Contains(Role.ReviewRequested)) ||
                    (old.State == PRState.Open && old.Roles.Contains(Role.Author) && old.MergeState == "UNKNOWN") ||
                    (old.State == PRState.Open && !old.IsIssue && (old.AutoMerge is null || old.BaseRef is null)) ||
                    (old.State == PRState.Open && !old.IsIssue && old.Ci == CIState.Failure && old.CreatedAt is null) ||
                    (old.State == PRState.Open && old.MyReview is { CommitOID: null, CommitUnknown: null });
            }

            var changed = stamps.Values.Where(Changed).Select(stamp => stamp.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            var fresh = changed.Where(id => before.Prs.Find(id) is not { } old || TakesOver(old, before)).ToArray();
            // Spend this poll's watch-list budget on the newest items, then refresh in id order as usual.
            var backlog = fresh.Where(id => stamps[id].OnlyWatched).OrderBy(id => stamps[id].WatchedRank)
                .ThenBy(id => id, StringComparer.Ordinal).Skip(MaxFreshWatched).ToValueSet();
            fresh = fresh.Where(id => !backlog.Contains(id)).ToArray();
            var known = changed.Where(id => before.Prs.Find(id) is { } old && !TakesOver(old, before));
            stats = stats with { Changed = changed.Length, New = fresh.Length, RateLimit = client.RateLimit };
            if (client.RateLimit is { Remaining: < MinRemaining } limit)
                return new(AccountStatus.RateLimited(limit.ResetAt), [], stats);

            // Known items use their watermark. New items start with a day of history.
            var t = Clock.Now;
            var waiting = heldSince.GetValueOrDefault(account.Id) ?? [];
            client.Overdue = waiting.Where(x => t.Since(x.Value) >= HoldLimit).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
            List<PRSnapshot> snapshots = [];
            foreach (var batch in known.Chunk(GitHubClient.RefreshBatch))
            {
                var watermark = batch.Select(id => before.Prs[id].LastSeenAt).Min().Plus(-60);
                snapshots.AddRange(await client.Refresh(batch, since: watermark, known: before.Prs));
                stats = stats with { Batches = stats.Batches + 1 };
            }
            foreach (var batch in fresh.Chunk(GitHubClient.RefreshBatch))
            {
                snapshots.AddRange(await client.Refresh(batch, since: t.Plus(-86_400)));
                stats = stats with { Batches = stats.Batches + 1 };
            }
            heldSince[account.Id] = client.Held.ToValueMap(id => id, id => waiting.GetValueOrDefault(id, t));
            stats = stats with { Held = client.Held.Count, Refreshed = snapshots.Count, RefreshCost = client.Cost - stats.DiscoverCost, RateLimit = client.RateLimit };

            var retention = Settings().RetentionDays;
            List<PREvent> events = [];
            var baseline = State.Update(state =>
            {
                foreach (var id in dropped) state.Prs = state.Prs.Remove(id);
                foreach (var snapshot in snapshots)
                {
                    if (state.IgnoredIDs.Contains(snapshot.Id)) continue;
                    var stamp = stamps.Find(snapshot.Id);
                    var entry = state.Prs.Find(snapshot.Id);
                    // Another account may have stored the item during a refresh.
                    if (entry is not null && Held(entry, state)) continue;
                    var previous = entry is not null && TakesOver(entry, state) ? entry : null;
                    var list = ViaList(snapshot.Id);
                    var pullsSince = entry is null && list ? IssueWatch.Since(snapshot.Repo, watchList, before.PullsSince?.Find(account.Id) ?? [], t, s.ExcludedIssueRepos) : null;
                    var watchedSince = snapshot.IsIssue ? IssueWatch.Since(snapshot.Repo, watchPatterns, watchSince, t, s.ExcludedIssueRepos) : pullsSince;
                    var (pr, news) = EventEngine.Diff(previous is null ? entry : null, snapshot, found.Login, account.Id,
                        stamp?.InRequested ?? false, stamp?.InReviewed ?? false, now: t,
                        watchedSince: watchedSince is { } opened && opened < lastPoll ? lastPoll : watchedSince,
                        ownLogins: ownLogins, ignoreBots: s.IgnoreBots, foundByList: list);
                    if (previous is not null)
                    {
                        pr = pr.KeepChoices(previous);
                        Attention.EndDismissal(ref pr, by: news, ownLogins);
                    }
                    // A new rule must not run for CI that ended while nobody was waiting. A hook put on the item still hears it.
                    if (pr.IsListOnly && entry is { Ci: CIState.Pending } && entry.HeadOID == pr.HeadOID &&
                        snapshot.CiEndedAt is { } end && end < lastPoll && !followers.Any(rule => rule.IsHook && rule.Pr!.Matches(pr)))
                    {
                        news = news.RemoveAll(e => ci.Contains(e.Kind));
                        pr = pr with { Events = pr.Events.RemoveAll(e => ci.Contains(e.Kind) && e.At == t) };
                    }
                    if (entry is null) RepoMute.Apply(ref pr, state.MutedRepos);
                    state.Prs = state.Prs.SetItem(snapshot.Id, pr);
                    events.AddRange(news);
                }
                foreach (var (id, pr) in state.Prs.Where(x => x.Value.IsIssue && x.Value.AccountID == account.Id))
                {
                    var watched = IssueWatch.Matches(pr.Repo, watchPatterns, s.ExcludedIssueRepos);
                    // Leaving the list drops issues I have no part in, so watching again can bring them back.
                    state.Prs = pr.Watched && !watched && pr.State == PRState.Open && stamps.Find(id)?.InIssues != true
                        ? state.Prs.Remove(id)
                        : state.Prs.SetItem(id, pr with { Watched = watched });
                }
                // Another account's recent search speaks for its own list-only pull requests.
                var current = state with { };
                state.Prs = state.Prs.Filter((id, pr) => !pr.IsListOnly || (s.TrackPullRequests &&
                    (stamps.Find(id)?.WatchedRank is not null || IssueWatch.Matches(pr.Repo, pullList, s.ExcludedIssueRepos) ||
                        (pr.AccountID != account.Id && Polled(pr.AccountID, current)))));
                if (s.TrackPullRequests)
                {
                    var dates = state.PullsSince?.Find(account.Id) ?? [];
                    state.PullsSince = (state.PullsSince ?? []).SetItem(account.Id, watchList.ToValueMap(pattern => pattern, pattern => dates.GetValueOrDefault(pattern, t)));
                }
                else state.PullsSince = null;
                var all = state.WatchedSince ?? [];
                state.WatchedSince = trackIssues
                    ? all.SetItem(account.Id, patterns.ToValueMap(pattern => pattern, pattern => since.GetValueOrDefault(pattern, t)))
                    : all.Remove(account.Id);
                StateStore.Prune(state, retention, t);
                state.LastPollAt = state.LastPollAt.SetItem(account.Id, t);

                // Issues came after accounts were baselined, so their first poll is silent too.
                var issueAccounts = state.BaselinedIssueAccounts ?? [];
                var issueBaseline = trackIssues && !issueAccounts.Contains(account.Id);
                if (trackIssues) issueAccounts = issueAccounts.Add(account.Id);
                else
                {
                    issueAccounts = issueAccounts.Remove(account.Id);
                    state.Prs = state.Prs.Filter((_, pr) => !(pr.IsIssue && pr.AccountID == account.Id));
                }
                state.BaselinedIssueAccounts = issueAccounts;
                if (issueBaseline)
                {
                    foreach (var (id, pr) in state.Prs.Where(x => x.Value.IsIssue && x.Value.AccountID == account.Id))
                        state.Prs = state.Prs.SetItem(id, pr with { LastReadAt = t });
                    events.RemoveAll(e => state.Prs.Find(e.PrID)?.IsIssue == true);
                }
                if (state.BaselinedAccounts.Contains(account.Id)) return false;
                state.BaselinedAccounts = state.BaselinedAccounts.Add(account.Id);
                foreach (var (id, pr) in state.Prs.Where(x => x.Value.AccountID == account.Id))
                    state.Prs = state.Prs.SetItem(id, pr with { LastReadAt = t });
                return true;
            });
            stats = stats with { Baseline = baseline };
            return await Extras(new(client.Warning ?? AccountStatus.Ok, baseline ? [] : events.ToValueList(), stats), account, connection);
        }
        catch (Exception e)
        {
            return new(GitHubClient.StatusOf(e), [], stats with { RateLimit = client?.RateLimit });
        }
    }

    /// <summary>Each account's watch list counts from the earliest date a matching pattern was added.</summary>
    internal static ValueMap<string, DateTimeOffset> EarliestWatches(ValueMap<string, DateTimeOffset> since, IEnumerable<ValueMap<string, DateTimeOffset>> others)
    {
        foreach (var (pattern, date) in others.SelectMany(x => x))
            if (!since.TryGetValue(pattern, out var current) || date < current) since = since.SetItem(pattern, date);
        return since;
    }

    /// <summary>Discussions and issue last words can fail on their own. The main poll's events still go out.</summary>
    private async Task<AccountResult> Extras(AccountResult main, Account account, AccountTransport connection)
    {
        var result = main;
        var client = new GitHubClient(connection, connection.Token);
        var s = Settings();
        var t = Clock.Now;
        var logins = ownLogins.Add(main.Stats.Login.ToLowerInvariant());
        if (!s.TrackDiscussions)
        {
            DiscussionPoll.Forget(account.Id, State);
            discussionFailures.Remove(account.Id);
        }
        else if (!discussionFailures.TryGetValue(account.Id, out var failure) || failure.RetryAt <= t)
        {
            var part = await new DiscussionPoll(account, main.Stats.Login, logins, client, State, s, t).Run();
            result = result with
            {
                Events = result.Events.AddRange(part.Events),
                Stats = result.Stats with { Discussions = part.Found, DiscussionsRefreshed = part.Refreshed },
            };
            bool failed = false;
            switch ((part.Error ?? client.Warning)?.Case)
            {
                case StatusCase.MissingPermission:
                    if (main.Status == AccountStatus.Ok) result = result with { Status = AccountStatus.MissingPermission("Discussions") };
                    break;
                case StatusCase.SsoRequired:
                    if (main.Status == AccountStatus.Ok) result = result with { Status = AccountStatus.SsoRequired };
                    break;
                case { } status:
                    failed = part.Error is not null;
                    EventLog.Error("poller", $"discussions: {status.Raw()}");
                    break;
            }
            // Retry the first failure on the next poll. Permission refusals are reported without backoff.
            if (!failed) discussionFailures.Remove(account.Id);
            else
            {
                var count = failure.Count + 1;
                discussionFailures[account.Id] = (count, t.Plus(count == 1 ? 0 : Backoff(count - 1, s.PollIntervalMinutes * 60.0)));
            }
        }
        State.ApplyLevels(s, logins);
        var lastWords = 0;
        try { lastWords = await client.ReadLastWords(account.Id, logins, s.CountBotIssues, State); }
        catch (Exception) { }  // The next poll asks again.
        return result with
        {
            Stats = result.Stats with { LastWords = lastWords, ExtraCost = client.Cost, RateLimit = client.RateLimit ?? main.Stats.RateLimit },
        };
    }
}
