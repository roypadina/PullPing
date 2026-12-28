using System.Text.Json.Nodes;

namespace PullPing;

internal static partial class GraphQL
{
    internal const string DiscoverDiscussions = """
        query DiscoverDiscussions($q: String!, $after: String) {
          search(query: $q, type: DISCUSSION, first: 100, after: $after) { discussionCount pageInfo { hasNextPage endCursor } nodes { ... on Discussion { id updatedAt closed isAnswered } } }
          rateLimit { cost remaining resetAt }
        }
        """;

    internal const string DiscussionStamps = "query DiscussionStamps($ids: [ID!]!) { nodes(ids: $ids) { ... on Discussion { id updatedAt closed isAnswered } } rateLimit { cost remaining resetAt } }";

    internal const string RefreshDiscussions = """
        query RefreshDiscussions($ids: [ID!]!) {
          nodes(ids: $ids) {
            ... on Discussion {
              id number title body createdAt updatedAt closed closedAt stateReason viewerCanClose viewerCanReopen
              author { __typename login }
              category { name isAnswerable }
              repository { nameWithOwner }
              isAnswered answerChosenAt answerChosenBy { __typename login } answer { id url }
              comments(last: 20) { totalCount nodes { id url createdAt body author { __typename login }
                replies(last: 10) { totalCount nodes { id url createdAt body author { __typename login } } } } }
            }
          }
          rateLimit { cost remaining resetAt }
        }
        """;
}

internal sealed record DiscussionStamp(string Id, DateTimeOffset UpdatedAt, bool Closed, bool? IsAnswered)
{
    internal static DiscussionStamp FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("id", Json.Text), o.Need("updatedAt", Json.IsoDate), o.Need("closed", Json.Flag), o.Read("isAnswered", Json.Flag));
    }
    /// <summary>Swift's `differs(from:)`.</summary>
    internal bool Differs(TrackedPR from) => from.UpdatedAt != UpdatedAt || (from.State != PRState.Open) != Closed
        || (from.Answered is { } answered && answered != (IsAnswered ?? false));
}

internal sealed record DiscoverDiscussionsData(int DiscussionCount, PageInfo PageInfo, ValueList<DiscussionStamp> Stamps)
{
    internal static DiscoverDiscussionsData FromJson(JsonNode? node)
    {
        var search = Json.Object(node).Need("search", Json.Object);
        return new(search.Need("discussionCount", Json.Int), search.Need("pageInfo", PageInfo.FromJson),
            search.Read("nodes", x => GitHubJson.Items(x, DiscussionStamp.FromJson)) ?? []);
    }
}

internal sealed record RawDiscussion(string Id, int Number, string Title, string Body, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    bool Closed, DateTimeOffset? ClosedAt, string? StateReason, bool ViewerCanClose, bool ViewerCanReopen, Login? Author,
    string Category, bool IsAnswerable, string Repo, bool? IsAnswered, DateTimeOffset? AnswerChosenAt, Login? AnswerChosenBy,
    RawDiscussion.AnswerData? Answer, RawDiscussion.CommentsData Comments)
{
    internal sealed record AnswerData(string Id, string Url);

    internal sealed record CommentsData(int TotalCount, ValueList<Comment> Items)
    {
        internal bool HasOlder => TotalCount > Items.Count;

        internal static CommentsData FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Need("totalCount", Json.Int), o.Read("nodes", x => GitHubJson.Items(x, Comment.FromJson)) ?? []);
        }
    }

    internal sealed record Comment(string Id, string Url, DateTimeOffset CreatedAt, string Body, Login? Author, CommentsData? Replies)
    {
        internal static Comment FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Need("id", Json.Text), o.Need("url", Json.Text), o.Need("createdAt", Json.IsoDate), o.Need("body", Json.Text),
                o.Read("author", Login.FromJson), o.Read("replies", CommentsData.FromJson));
        }
    }

    internal static RawDiscussion FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        var category = o.Need("category", Json.Object);
        return new(o.Need("id", Json.Text), o.Need("number", Json.Int), o.Need("title", Json.Text), o.Need("body", Json.Text),
            o.Need("createdAt", Json.IsoDate), o.Need("updatedAt", Json.IsoDate), o.Need("closed", Json.Flag), o.Read("closedAt", Json.IsoDate),
            o.Read("stateReason", Json.Text), o.Need("viewerCanClose", Json.Flag), o.Need("viewerCanReopen", Json.Flag), o.Read("author", Login.FromJson),
            category.Need("name", Json.Text), category.Need("isAnswerable", Json.Flag), o.Need("repository", x => Json.Object(x).Need("nameWithOwner", Json.Text)),
            o.Read("isAnswered", Json.Flag), o.Read("answerChosenAt", Json.IsoDate), o.Read("answerChosenBy", Login.FromJson),
            o.Read("answer", x => new AnswerData(Json.Object(x).Need("id", Json.Text), Json.Object(x).Need("url", Json.Text))), o.Need("comments", CommentsData.FromJson));
    }
}

internal sealed partial class GitHubClient
{
    internal async Task<(ValueList<DiscussionStamp> Stamps, int Count)> DiscoverDiscussions(string query)
    {
        var stamps = new List<DiscussionStamp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var data = await Run(GraphQL.DiscoverDiscussions, DiscoverDiscussionsData.FromJson, new JsonObject { ["q"] = query, ["after"] = after });
            count = data.DiscussionCount;
            // One that moved while paging comes twice.
            stamps.AddRange(data.Stamps.Where(x => !seen.Contains(x.Id)));
            seen.UnionWith(data.Stamps.Select(x => x.Id));
            if (!data.PageInfo.HasNextPage || data.PageInfo.EndCursor is not { } cursor) break;
            after = cursor;
        }
        return (stamps.ToValueList(), count);
    }

    /// <summary>Swift's `discussionStamps(_:)`.</summary>
    internal async Task<(ValueList<DiscussionStamp> Stamps, ValueList<string> Missing)> DiscussionStampsOf(IReadOnlyList<string> ids)
    {
        var stamps = new List<DiscussionStamp>();
        var missing = new List<string>();
        foreach (var batch in ids.Chunk(100))
        {
            var data = await Run(GraphQL.DiscussionStamps, x => NodesData<DiscussionStamp>.FromJson(x, DiscussionStamp.FromJson), Json.Object(("ids", Json.Array(batch))));
            foreach (var (id, node) in batch.Zip(data.Nodes))
            {
                if (node is null) missing.Add(id);
                else stamps.Add(node);
            }
        }
        return (stamps.ToValueList(), missing.ToValueList());
    }

    internal async Task<ValueList<PRSnapshot>> RefreshDiscussions(IReadOnlyList<string> ids)
    {
        var data = await Run(GraphQL.RefreshDiscussions, x => NodesData<RawDiscussion>.FromJson(x, RawDiscussion.FromJson), Json.Object(("ids", Json.Array(ids))));
        return data.Nodes.OfType<RawDiscussion>().Select(SnapshotOf).ToValueList();
    }

    internal static PRSnapshot SnapshotOf(RawDiscussion raw)
    {
        var timeline = new List<TimelineNode>();
        foreach (var comment in raw.Comments.Items)
        {
            timeline.Add(NodeOf(comment, comment.Id));
            timeline.AddRange((comment.Replies?.Items ?? []).Select(x => NodeOf(x, "reply:" + x.Id)));
        }
        if (raw.Answer is { } answer && raw.AnswerChosenAt is { } at)
            timeline.Add(new("answered:" + answer.Id, "Answered", at, raw.AnswerChosenBy?.Name ?? "ghost", Url: Url.Parse(answer.Url))
                { ActorIsBot = raw.AnswerChosenBy?.IsBot ?? false });

        return new(raw.Id)
        {
            IsDiscussion = true, Repo = raw.Repo, Number = raw.Number, Title = raw.Title, Body = raw.Body,
            // The repository URL redirects to GitHub's organization URL and keeps the repository available to links and commands.
            Url = Url.Parse(GitHubServer.Web(FormattableString.Invariant($"/{raw.Repo}/discussions/{raw.Number}"))) ?? TrackedPR.NoUrl,
            AuthorLogin = raw.Author?.Name ?? "ghost", AuthorIsBot = raw.Author?.IsBot ?? false, Category = raw.Category,
            Answered = raw.IsAnswerable ? raw.IsAnswered ?? false : null, State = raw.Closed ? PRState.Closed : PRState.Open,
            StateReason = raw.StateReason, CreatedAt = raw.CreatedAt, UpdatedAt = raw.UpdatedAt, ClosedAt = raw.ClosedAt,
            ViewerMayClose = raw.ViewerCanClose || raw.ViewerCanReopen,
            HasOlderComments = raw.Comments.HasOlder || raw.Comments.Items.Any(x => x.Replies?.HasOlder == true), Timeline = timeline.ToValueList(),
        };
    }

    private static TimelineNode NodeOf(RawDiscussion.Comment comment, string id) => new(id, "IssueComment", comment.CreatedAt,
        comment.Author?.Name ?? "ghost", comment.Body, Url.Parse(comment.Url)) { ActorIsBot = comment.Author?.IsBot ?? false };
}
