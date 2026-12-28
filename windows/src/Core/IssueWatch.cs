using System.Globalization;

namespace PullPing;

/// <summary>The watch list: which repositories' issues, pull requests and discussions are tracked without a role of mine. Pure but for `ApplyLevels`.</summary>
internal static class IssueWatch
{
    internal const int MaxRepos = 20;

    internal static (ValueList<string> Patterns, ValueList<string> Rejected) Parse(string text, bool wildcards = true)
    {
        var patterns = new List<string>();
        var rejected = new List<string>();
        var start = 0;
        for (var end = 0; end < text.Length;)
        {
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(end));
            if (char.IsWhiteSpace(text[end]) || (length == 1 && text[end] == ','))
            {
                if (start < end) Add(text[start..end]);
                start = end + length;
            }
            end += length;
        }
        if (start < text.Length) Add(text[start..]);
        return (patterns.ToValueList(), rejected.ToValueList());

        void Add(string entry)
        {
            var pattern = entry.ToLowerInvariant();
            if (patterns.Contains(pattern)) return;
            var valid = IsWildcard(pattern) ? wildcards && LaunchPlanner.IsValidRepo(pattern[..^1] + "x") : LaunchPlanner.IsValidRepo(pattern);
            if (valid && patterns.Count < MaxRepos) patterns.Add(pattern);
            else rejected.Add(entry);
        }
    }

    internal static string? Query(bool owned, IReadOnlyList<string> extra, IReadOnlyList<string>? excluded = null, bool pulls = false)
    {
        var scopes = new List<string>();
        if (owned) scopes.Add("user:@me");
        scopes.AddRange(extra.Where(repo => !IsExcluded(repo, excluded)).Select(repo => IsWildcard(repo) ? "user:" + repo[..^2] : "repo:" + repo));
        // Negatives alone would search all of GitHub.
        if (scopes.Count == 0) return null;
        scopes.AddRange((excluded ?? []).Select(repo => "-repo:" + repo));
        return $"is:{(pulls ? "pr" : "issue")} is:open archived:false sort:created-desc " + string.Join(" ", scopes);
    }

    internal static ValueList<string> Patterns(string login, bool owned, IReadOnlyList<string> extra)
    {
        var patterns = owned ? extra.Prepend(login + "/*") : extra;
        return patterns.Select(pattern => pattern.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToValueList();
    }

    internal static bool Matches(string repo, IReadOnlyList<string> patterns, IReadOnlyList<string>? excluded = null) =>
        !IsExcluded(repo, excluded) && patterns.Any(pattern => AutomationMatcher.RepoMatches(pattern, repo));

    internal static DateTimeOffset? Since(string repo, IReadOnlyList<string> patterns, IReadOnlyDictionary<string, DateTimeOffset> since, DateTimeOffset now, IReadOnlyList<string>? excluded = null) =>
        IsExcluded(repo, excluded) ? null : patterns.Where(pattern => AutomationMatcher.RepoMatches(pattern, repo))
            .Min(pattern => (DateTimeOffset?)since.GetValueOrDefault(pattern, now));

    internal static bool Everything(string repo, AppSettings s, IEnumerable<string> logins)
    {
        if (IsExcluded(repo, s.ExcludedIssueRepos)) return false;
        var entries = s.WatchedIssueRepos.Where(pattern => AutomationMatcher.RepoMatches(pattern, repo)).ToArray();
        var entry = entries.FirstOrDefault(pattern => !IsWildcard(pattern)) ?? entries.FirstOrDefault();
        return entry is not null ? s.EverythingRepos.Contains(entry)
            : s.WatchOwnedIssues && s.EverythingInMine && logins.Any(login => AutomationMatcher.RepoMatches(login + "/*", repo));
    }

    private static bool IsExcluded(string repo, IReadOnlyList<string>? excluded) => excluded?.Any(pattern => RepoFilter.Matches(repo, pattern)) == true;

    private static bool IsWildcard(string pattern) => pattern.EndsWith("/*", StringComparison.Ordinal);

    /// <summary>Swift's `StateStore.applyLevels`.</summary>
    internal static void ApplyLevels(this StateStore store, AppSettings settings, IEnumerable<string> logins)
    {
        var accounts = logins.ToArray();
        if (!store.State.Prs.Values.Any(pr => pr.Everything != Everything(pr.Repo, settings, accounts))) return;
        store.Update(state =>
        {
            foreach (var (id, pr) in state.Prs)
            {
                var everything = Everything(pr.Repo, settings, accounts);
                if (pr.Everything != everything)
                    state.Prs = state.Prs.SetItem(id, pr with { Everything = everything });
            }
        });
    }
}
