namespace PullPing;

internal static class DiscussionWatch
{
    /// <summary>Use the issue watch list's scope so a search without a positive scope never runs.</summary>
    internal static string? Query(bool owned, IReadOnlyList<string> extra, IReadOnlyList<string>? excluded = null)
    {
        var issues = IssueWatch.Query(owned, extra, excluded);
        if (issues is null) return null;
        var scope = issues.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(term =>
            term.StartsWith("user:", StringComparison.Ordinal) || term.StartsWith("repo:", StringComparison.Ordinal) ||
            term.StartsWith("-repo:", StringComparison.Ordinal));
        return "is:open sort:updated-desc " + string.Join(" ", scope);
    }
}

/// <summary>One account's look at the discussions; apart from the main poll, since it can fail alone.</summary>
internal sealed record DiscussionPoll(Account Account, string Login, ValueSet<string> Logins, GitHubClient Client, StateStore Store, AppSettings Settings, DateTimeOffset Now)
{
    internal sealed record Result
    {
        internal ValueList<PREvent> Events { get; init; } = [];
        internal int Found { get; init; }
        internal int Refreshed { get; init; }
        internal AccountStatus? Error { get; init; }
    }

    /// <summary>Turning tracking back on starts with a silent first sync.</summary>
    internal static void Forget(Guid id, StateStore store)
    {
        var before = store.State;
        if (before.BaselinedDiscussionAccounts?.Contains(id) != true && !before.Prs.Values.Any(pr => pr.IsDiscussion && pr.AccountID == id)) return;
        store.Update(state =>
        {
            state.Prs = state.Prs.Filter((_, pr) => !(pr.IsDiscussion && pr.AccountID == id));
            state.BaselinedDiscussionAccounts = state.BaselinedDiscussionAccounts?.Remove(id);
            state.DiscussionsSince = state.DiscussionsSince?.Remove(id);
            state.DiscussionsPolledAt = state.DiscussionsPolledAt?.Remove(id);
        });
    }

    internal async Task<Result> Run()
    {
        Result result = new();
        try
        {
            var excluded = Settings.ExcludedIssueRepos;
            var before = Store.State;
            var id = Account.Id;
            var patterns = IssueWatch.Patterns(Login, Settings.WatchOwnedIssues, Settings.WatchedIssueRepos);
            var since = before.DiscussionsSince?.Find(id) ?? [];
            // Every account's patterns count. Only discussions opened since the last poll are new.
            var others = (before.DiscussionsSince ?? []).Where(x => x.Key != id).Select(x => x.Value);
            var watchPatterns = patterns.AddRange(others.SelectMany(x => x.Keys).Where(pattern => !patterns.Contains(pattern)));
            var watchSince = Poller.EarliestWatches(since, others);
            var lastPoll = before.DiscussionsPolledAt?.GetValueOrDefault(id, Dates.DistantPast).Plus(-300) ?? Dates.DistantPast;

            ValueList<DiscussionStamp> stamps = [];
            if (DiscussionWatch.Query(Settings.WatchOwnedIssues, Settings.WatchedIssueRepos, excluded) is { } query)
            {
                (stamps, var count) = await Client.DiscoverDiscussions(query);
                result = result with { Found = count };
                // A permission refusal must leave the first sync for when the data can actually be read.
                if (stamps.Count == 0 && Client.Warning is { } warning) return result with { Error = warning };
            }
            var found = stamps.Select(stamp => stamp.Id).ToValueSet();
            var tracked = before.Prs.Values.Where(pr => pr.IsDiscussion && pr.AccountID == id && !found.Contains(pr.Id))
                .Select(pr => pr.Id).OrderBy(pr => pr, StringComparer.Ordinal).ToArray();
            var (extra, missing) = await Client.DiscussionStampsOf(tracked);
            // Null after a permission refusal doesn't mean the discussion was deleted.
            var gone = Client.Warning is null ? missing : [];
            var all = stamps.Concat(extra).Where(stamp => !before.IgnoredIDs.Contains(stamp.Id));
            var known = all.Where(stamp => before.Prs.Find(stamp.Id) is { } pr && stamp.Differs(pr));
            var fresh = all.Where(stamp => !before.Prs.ContainsKey(stamp.Id)).Take(Poller.MaxFreshWatched);
            if (Client.RateLimit is { Remaining: < Poller.MinRemaining }) return result;

            // Keep the batches that succeeded. Two failed batches end this part of the poll.
            List<PRSnapshot> snapshots = [];
            List<Exception> failures = [];
            foreach (var batch in known.Concat(fresh).Select(stamp => stamp.Id).Chunk(GitHubClient.RefreshBatch))
            {
                try { snapshots.AddRange(await Client.RefreshDiscussions(batch)); }
                catch (Exception e)
                {
                    failures.Add(e);
                    if (failures.Count == 2) break;
                }
            }
            result = result with { Refreshed = snapshots.Count };
            var events = Store.Update(state =>
            {
                List<PREvent> news = [];
                foreach (var goneId in gone)
                    if (state.Prs.Find(goneId)?.IsDiscussion == true) state.Prs = state.Prs.Remove(goneId);
                var baselined = state.BaselinedDiscussionAccounts ?? [];
                var first = !baselined.Contains(id);
                state.BaselinedDiscussionAccounts = baselined.Add(id);
                foreach (var snapshot in snapshots)
                {
                    if (state.IgnoredIDs.Contains(snapshot.Id)) continue;
                    var old = state.Prs.Find(snapshot.Id);
                    var watchedSince = IssueWatch.Since(snapshot.Repo, watchPatterns, watchSince, Now, excluded);
                    var (pr, changes) = EventEngine.Diff(old, snapshot, Login, id, inRequestedSearch: false, inReviewedSearch: false, now: Now,
                        watchedSince: watchedSince is { } opened && opened < lastPoll ? lastPoll : watchedSince,
                        ownLogins: Logins, ignoreBots: Settings.IgnoreBots);
                    if (old is null)
                    {
                        RepoMute.Apply(ref pr, state.MutedRepos);
                        if (first) pr = pr with { LastReadAt = Now };
                    }
                    state.Prs = state.Prs.SetItem(snapshot.Id, pr with { LastWord = LastWord.Of(snapshot, Logins) });
                    if (old is not null || !first) news.AddRange(changes);
                }
                foreach (var (prId, pr) in state.Prs.Where(x => x.Value.IsDiscussion))
                {
                    var watched = IssueWatch.Matches(pr.Repo, watchPatterns, excluded);
                    state.Prs = watched || pr.Roles.Count != 0
                        ? state.Prs.SetItem(prId, pr with { Watched = watched })
                        : state.Prs.Remove(prId);
                }
                state.DiscussionsSince = (state.DiscussionsSince ?? []).SetItem(id, patterns.ToValueMap(pattern => pattern, pattern => since.GetValueOrDefault(pattern, Now)));
                // After a failed batch, items opened since the old watermark are still new when the next poll finds them.
                if (first || failures.Count == 0)
                    state.DiscussionsPolledAt = (state.DiscussionsPolledAt ?? []).SetItem(id, Now);
                return news.Where(e => state.Prs.ContainsKey(e.PrID)).ToValueList();
            });
            return result with { Events = events, Error = failures.Count == 0 ? null : GitHubClient.StatusOf(failures[0]) };
        }
        catch (Exception e) { return result with { Error = GitHubClient.StatusOf(e) }; }
    }
}
