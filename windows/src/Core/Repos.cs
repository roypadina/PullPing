namespace PullPing;

/// <summary>Muting a repository, and the list's repository filter.</summary>
internal static class RepoMute
{
    internal static bool IsMuted(string repo, IReadOnlySet<string>? muted) => muted?.Contains(repo.ToLowerInvariant()) ?? false;

    internal static void Apply(ref TrackedPR pr, IReadOnlySet<string>? muted)
    {
        if (!pr.Muted && IsMuted(pr.Repo, muted))
            pr = pr with { Muted = true, MutedByRepo = true };
    }

    internal static ValueSet<string> Mute(IReadOnlySet<string> repos, TrackedState state, IReadOnlySet<string>? only = null)
    {
        var lower = repos.Select(repo => repo.ToLowerInvariant()).ToValueSet();
        state.MutedRepos = (state.MutedRepos ?? []).Union(lower);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, pr) in state.Prs)
        {
            if (pr.Muted || !IsMuted(pr.Repo, lower) || only?.Contains(id) == false) continue;
            state.Prs = state.Prs.SetItem(id, pr with { Muted = true, MutedByRepo = true });
            changed.Add(id);
        }
        return changed.ToValueSet();
    }

    internal static ValueSet<string> Unmute(IReadOnlySet<string> repos, TrackedState state)
    {
        var lower = repos.Select(repo => repo.ToLowerInvariant()).ToValueSet();
        state.MutedRepos = state.MutedRepos?.Except(lower);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, pr) in state.Prs)
        {
            if (!pr.MutedByRepo || !IsMuted(pr.Repo, lower)) continue;
            state.Prs = state.Prs.SetItem(id, pr with { Muted = false, MutedByRepo = false });
            if (pr.Muted) changed.Add(id);
        }
        return changed.ToValueSet();
    }

    internal static string Title(IReadOnlyList<string> repos, bool muted)
    {
        var verb = muted ? "Unmute" : "Mute";
        return repos.Count switch
        {
            0 => "Mute Repository",
            1 => $"{verb} {repos[0]}",
            _ => $"{verb} {repos.Count} Repositories",
        };
    }
}

internal static class RepoFilter
{
    internal static ValueList<string> Repos(IEnumerable<TrackedPR> prs) =>
        prs.Select(pr => pr.Repo).Where(repo => repo.Length > 0)
            .DistinctBy(repo => repo.ToLowerInvariant(), StringComparer.Ordinal)
            .OrderBy(repo => repo.ToLowerInvariant(), StringComparer.Ordinal).ToValueList();

    internal static string? Active(string stored, IReadOnlyList<string> repos) =>
        stored.Length == 0 ? null : repos.FirstOrDefault(repo => Matches(repo, stored));

    internal static bool Matches(string repo, string? filter) =>
        filter is null || string.Equals(Text.Canonical(repo), Text.Canonical(filter), StringComparison.OrdinalIgnoreCase);
}
