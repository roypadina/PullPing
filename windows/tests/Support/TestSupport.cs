using System.Text;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>
/// The helpers of the Mac's TestSupport.swift under the same names: `using static PullPing.TestSupport;`. `snap` is `Snap`, `node` is `Node`, `t0` is `T0`.
/// </summary>
internal static class TestSupport
{
    internal const string Me = "dana";
    /// <summary>Whole seconds: survives ISO 8601 round trips.</summary>
    internal static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    internal static string Iso(DateTimeOffset date) => date.Iso();

    private static string Quoted(string? text) => Json.Write(text, JsonStyle.Line);
    private static string Quoted(DateTimeOffset? date) => Quoted(date?.Iso());

    /// <summary>A `Refresh` node; `timeline` is a JSON array body.</summary>
    internal static string PrNode(string id, int number, DateTimeOffset updatedAt, string author = "dana", string state = "OPEN", string head = "aaa1111", string? ci = null,
        IReadOnlyList<string>? requested = null, IReadOnlyList<string>? teams = null, string mergeState = "CLEAN", string timeline = "", string repo = "octo-org/widgets",
        DateTimeOffset? createdAt = null, bool bot = false, string body = "")
    {
        var rollup = ci is null ? "null" : $$"""{ "state": "{{ci}}", "contexts": { "nodes": [] } }""";
        var requests = string.Join(",", (requested ?? []).Select(x => $$"""{ "requestedReviewer": { "__typename": "User", "login": "{{x}}" } }""")
            .Concat((teams ?? []).Select(x => $$"""{ "requestedReviewer": { "__typename": "Team", "slug": "{{x}}" } }""")));
        return $$"""
            { "id": "{{id}}", "number": {{number}}, "title": "PR {{number}}", "url": "https://github.com/{{repo}}/pull/{{number}}",
              "isDraft": false, "state": "{{state}}", "merged": {{(state == "MERGED" ? "true" : "false")}}, "mergedAt": null, "closedAt": {{Quoted(state == "OPEN" ? null : updatedAt)}},
              "updatedAt": {{Quoted(updatedAt)}}, "createdAt": {{Quoted(createdAt)}}, "headRefOid": "{{head}}", "baseRefName": "main", "body": {{Quoted(body)}}, "reviewDecision": null, "mergeStateStatus": "{{mergeState}}",
              "author": { "__typename": "{{(bot ? "Bot" : "User")}}", "login": "{{author}}" }, "repository": { "nameWithOwner": "{{repo}}" },
              "assignees": { "nodes": [] }, "reviewRequests": { "nodes": [{{requests}}] }, "latestReviews": { "nodes": [] },
              "commits": { "nodes": [ { "commit": { "oid": "{{head}}", "author": { "user": { "login": "{{author}}" } } } } ] }, "statusCheckRollup": {{rollup}},
              "timelineItems": { "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [{{timeline}}] } }
            """;
    }

    /// <summary>A `Refresh` Issue node; `timeline` is a JSON array body.</summary>
    internal static string IssueNode(string id, int number, DateTimeOffset updatedAt, string author = "dana", string state = "OPEN", string? stateReason = null, IReadOnlyList<string>? assignees = null,
        string body = "", string timeline = "", string repo = "octo-org/widgets", DateTimeOffset? createdAt = null) => $$"""
            { "__typename": "Issue", "id": "{{id}}", "number": {{number}}, "title": "Issue {{number}}", "url": "https://github.com/{{repo}}/issues/{{number}}",
              "issueState": "{{state}}", "stateReason": {{Quoted(stateReason)}}, "closedAt": {{Quoted(state == "OPEN" ? null : updatedAt)}},
              "updatedAt": {{Quoted(updatedAt)}}, "createdAt": {{Quoted(createdAt)}}, "body": {{Quoted(body)}}, "author": { "login": "{{author}}" },
              "repository": { "nameWithOwner": "{{repo}}" },
              "assignees": { "nodes": [{{string.Join(",", (assignees ?? []).Select(x => $$"""{ "login": "{{x}}" }"""))}}] },
              "timelineItems": { "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [{{timeline}}] } }
            """;

    internal static PRSnapshot Snap(string id = "PR_1", string author = "bob", string head = "aaa1111", CIState ci = CIState.None, IReadOnlyList<string>? requested = null, IReadOnlyList<string>? teams = null,
        IReadOnlyList<string>? assignees = null, IReadOnlyList<TimelineNode>? timeline = null, DateTimeOffset? updatedAt = null, string body = "", PRState state = PRState.Open) => new(id)
        {
            Repo = "octo-org/widgets", Number = 1, Title = "Add widget cache", Url = new("https://github.com/octo-org/widgets/pull/1"), AuthorLogin = author, HeadOID = head, HeadAuthorLogin = author, Ci = ci,
            Reviewers = (requested ?? []).Select(x => new ReviewSummary(x, "", null, true)).ToValueList(), RequestedTeams = (teams ?? []).ToValueList(), Assignees = (assignees ?? []).ToValueList(),
            Timeline = (timeline ?? []).ToValueList(), UpdatedAt = updatedAt ?? T0, Body = body, State = state,
        };

    internal static TimelineNode Node(string id, string by, DateTimeOffset at, string type = "IssueComment", string body = "", string? review = null) => new(id, type, at, by, body, ReviewState: review);
}

/// <summary>Scripted HTTP: `handler` sees every request; `delay` keeps a request in flight.</summary>
internal sealed class FakeTransport(Func<HttpCall, HttpReply> handler, TimeSpan delay = default) : IHttp
{
    private readonly Lock gate = new();
    private readonly List<HttpCall> log = [];

    internal IReadOnlyList<HttpCall> Requests { get { lock (gate) return [.. log]; } }

    public async Task<HttpReply> Send(HttpCall call)
    {
        lock (gate) log.Add(call);
        if (delay > TimeSpan.Zero) await Task.Delay(delay);
        return handler(call);
    }

    internal static HttpReply Reply(int status, string body, params (string Name, string Value)[] headers) => new(status, ValueMap.Of<string, string>(headers), Encoding.UTF8.GetBytes(body));

    /// <summary>GraphQL operation name ("Discover", "Refresh", …) and variables; "REST" for a GET.</summary>
    internal static (string Name, JsonObject Variables) Operation(HttpCall call)
    {
        if (call.Body is null) return ("REST", []);
        var body = Json.Object(Json.Parse(call.Body));
        return (body.Need("query", Json.Text).Split([' ', '(', '{'], StringSplitOptions.RemoveEmptyEntries)[1], body.Read("variables", Json.Object) ?? []);
    }

    internal IReadOnlyList<string> Operations() => [.. Requests.Select(x => Operation(x).Name)];

    /// <summary>The searches of the last `Discover` call (each starts with the involved search).</summary>
    internal IReadOnlyList<string> LastDiscoverQueries()
    {
        var queries = Requests.Select(Operation).Where(x => x.Name == "Discover").Select(x => Json.AsText(x.Variables["q"])).OfType<string>().ToList();
        return queries[Math.Max(queries.LastIndexOf(SearchQueries.Involved), 0)..];
    }

    private const string PullsSearch = "is:pr is:open archived:false sort:";
    /// <summary>The watched-issues search of the last `Discover` call; null = none ran.</summary>
    internal string? LastWatchedQuery() => LastDiscoverQueries().FirstOrDefault(x => !x.StartsWith(PullsSearch, StringComparison.Ordinal) &&
        x is not (SearchQueries.Involved or SearchQueries.Requested or SearchQueries.Reviewed or SearchQueries.Issues));
    /// <summary>The watched pull requests search of the last `Discover` call; null = none ran.</summary>
    internal string? LastPullsQuery() => LastDiscoverQueries().FirstOrDefault(x => x.StartsWith(PullsSearch, StringComparison.Ordinal));

    /// <summary>A GET, or a GraphQL query (not a mutation).</summary>
    internal static bool IsRead(HttpCall call) => call.Method == "GET" || !Encoding.UTF8.GetString(call.Body ?? []).Contains("mutation", StringComparison.Ordinal);
}

/// <summary>
/// A tiny GitHub: open PRs found by the involved/requested searches, open issues by the issues and watched searches (the
/// watched one pages on to `WatchedPage2`), node JSON per id, a rate limit.
/// </summary>
internal sealed class FakeGitHub
{
    internal sealed record PR(DateTimeOffset UpdatedAt, string Node, string State = "OPEN", bool Issue = false);

    internal Dictionary<string, PR> Prs { get; } = new(StringComparer.Ordinal);
    internal List<string> Involved { get; set; } = [];
    internal List<string> Requested { get; set; } = [];
    internal List<string> Issues { get; set; } = [];
    internal List<string> Watched { get; set; } = [];
    internal List<string> WatchedPage2 { get; set; } = [];
    /// <summary>Found by the watched pull requests search.</summary>
    internal List<string> Pulls { get; set; } = [];
    internal string Login { get; set; } = "dana";
    internal int Remaining { get; set; } = 4000;
    internal bool Failing { get; set; }
    internal FakeTransport Transport { get; }

    internal FakeGitHub() => Transport = new(Reply);

    internal HttpReply Reply(HttpCall call)
    {
        if (Failing) return FakeTransport.Reply(500, "oops");
        var (name, variables) = FakeTransport.Operation(call);
        var rate = $$""" "rateLimit": { "cost": 1, "remaining": {{Remaining}}, "resetAt": "{{T0.Plus(3600).Iso()}}" }""";
        string Search(IReadOnlyList<string> found, bool next = false)
        {
            var nodes = found.Where(Prs.ContainsKey).Select(x => $$"""{ "id": "{{x}}", "updatedAt": "{{Prs[x].UpdatedAt.Iso()}}" }""").ToList();
            return $$"""{ "issueCount": {{nodes.Count}}, "pageInfo": { "hasNextPage": {{(next ? "true" : "false")}}, "endCursor": {{(next ? "\"w2\"" : "null")}} }, "nodes": [{{string.Join(",", nodes)}}] }""";
        }
        var ids = variables["ids"] is JsonArray list ? list.Select(Json.Text).ToList() : [];
        string? body = name switch
        {
            "Discover" => $$"""{ "data": { "viewer": { "login": "{{Login}}" }, "search": {{Json.AsText(variables["q"]) switch
            {
                SearchQueries.Involved => Search(Involved),
                SearchQueries.Requested => Search(Requested),
                SearchQueries.Reviewed => Search([]),
                SearchQueries.Issues => Search(Issues),
                { } q when q.StartsWith("is:pr", StringComparison.Ordinal) => Search(Pulls),
                _ => Search(Watched, WatchedPage2.Count > 0),
            }}}, {{rate}} } }""",
            "Page" => $$"""{ "data": { "search": {{Search(WatchedPage2)}}, {{rate}} } }""",
            "Stamps" => $$"""{ "data": { "nodes": [{{string.Join(",", ids.Select(x => Prs.TryGetValue(x, out var pr)
                ? $$"""{ "id": "{{x}}", "updatedAt": "{{pr.UpdatedAt.Iso()}}", "{{(pr.Issue ? "issueState" : "state")}}": "{{pr.State}}" }""" : "null"))}}], {{rate}} } }""",
            "Refresh" => $$"""{ "data": { "nodes": [{{string.Join(",", ids.Select(x => Prs.TryGetValue(x, out var pr) ? pr.Node : "null"))}}], {{rate}} } }""",
            _ => null,
        };
        return body is null ? FakeTransport.Reply(400, "") : FakeTransport.Reply(200, body);
    }

    private static DateTimeOffset T0 => TestSupport.T0;
}
