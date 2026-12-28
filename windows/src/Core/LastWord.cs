using System.Text.Json.Nodes;

namespace PullPing;

internal static partial class GraphQL
{
    internal const string LastWords = """
        query LastWords($ids: [ID!]!) {
          nodes(ids: $ids) { ... on Issue { id createdAt author { __typename login } comments(last: 5) { totalCount nodes { createdAt author { __typename login } } } } }
          rateLimit { cost remaining resetAt }
        }
        """;
}

internal sealed partial record LastWord
{
    internal sealed record Said(string Login, DateTimeOffset At, bool Bot);

    internal static bool Owns(string repo, IReadOnlySet<string> logins)
    {
        var slash = repo.IndexOf('/');
        var owner = slash < 0 ? repo : repo[..slash];
        return logins.Contains(owner.ToLowerInvariant());
    }

    internal static LastWord Of(Said opening, IReadOnlyList<Said> comments, bool older, IReadOnlySet<string> logins, DateTimeOffset seen, bool countBots = false)
    {
        // If older comments were missed and the ones we read are from bots, nobody knows who spoke last.
        var person = comments.Where(x => !x.Bot).MaxBy(x => x.At) ?? (older || opening.Bot ? null : opening);
        var botOnly = person is null && !older;
        return new(person?.Login ?? "", person?.At ?? (botOnly ? opening.At : seen),
            person is not null ? !logins.Contains(person.Login.ToLowerInvariant()) : botOnly && countBots, seen, botOnly);
    }

    internal static LastWord? Of(PRSnapshot s, IReadOnlySet<string> logins)
    {
        if (s.State != PRState.Open || !Owns(s.Repo, logins)) return null;
        var comments = s.Timeline.Where(x => x.Type == "IssueComment").Select(x => new Said(x.Actor, x.At, x.ActorIsBot)).ToArray();
        return Of(new(s.AuthorLogin, s.CreatedAt ?? s.UpdatedAt, s.AuthorIsBot), comments, s.HasOlderComments, logins, s.UpdatedAt);
    }
}

internal static class LastWords
{
    /// <summary>Swift's `StateStore.countBotIssues`.</summary>
    internal static void CountBotIssues(this StateStore store, bool on)
    {
        bool Differs(TrackedPR pr) => pr.IsIssue && pr.LastWord is { BotOnly: true } word && word.Waits != on;
        if (!store.State.Prs.Values.Any(Differs)) return;
        store.Update(state =>
        {
            foreach (var (id, pr) in state.Prs)
                if (Differs(pr)) state.Prs = state.Prs.SetItem(id, pr with { LastWord = pr.LastWord! with { Waits = on } });
        });
    }
}

internal sealed partial class GitHubClient
{
    internal const int MaxLastWords = 100;
    internal async Task<int> ReadLastWords(Guid account, IReadOnlySet<string> logins, bool countBots, StateStore store)
    {
        store.CountBotIssues(countBots);
        var due = store.State.Prs.Values.Where(pr => pr.IsIssue && pr.State == PRState.Open && pr.AccountID == account
            && LastWord.Owns(pr.Repo, logins) && pr.LastWord?.Seen != pr.UpdatedAt)
            .OrderByDescending(pr => pr.UpdatedAt).ThenByDescending(pr => pr.Id, StringComparer.Ordinal).Take(MaxLastWords).ToArray();
        if (due.Length == 0) return 0;

        var data = await Run(GraphQL.LastWords, x => NodesData<RawLastWords>.FromJson(x, RawLastWords.FromJson), Json.Object(("ids", Json.Array(due.Select(pr => pr.Id)))));
        var seen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var pr in due) seen.TryAdd(pr.Id, pr.UpdatedAt);
        var read = data.Nodes.OfType<RawLastWords>().ToArray();
        store.Update(state =>
        {
            foreach (var raw in read)
            {
                if (!seen.TryGetValue(raw.Id, out var at) || !state.Prs.TryGetValue(raw.Id, out var pr)) continue;
                var word = LastWord.Of(raw.Opening, raw.Comments, raw.TotalCount > raw.Comments.Count, logins, at, countBots);
                state.Prs = state.Prs.SetItem(raw.Id, pr with { LastWord = word });
            }
        });
        return read.Length;
    }
}

internal sealed record RawLastWords(string Id, LastWord.Said Opening, int TotalCount, ValueList<LastWord.Said> Comments)
{
    internal static RawLastWords FromJson(JsonNode? node)
    {
        static LastWord.Said SaidOf(JsonNode? node)
        {
            var o = Json.Object(node);
            var author = o.Read("author", Login.FromJson);
            return new(author?.Name ?? "ghost", o.Need("createdAt", Json.IsoDate), author?.IsBot ?? false);
        }

        var o = Json.Object(node);
        var comments = o.Need("comments", Json.Object);
        return new(o.Need("id", Json.Text), SaidOf(node), comments.Need("totalCount", Json.Int), comments.Read("nodes", x => GitHubJson.Items(x, SaidOf)) ?? []);
    }
}
