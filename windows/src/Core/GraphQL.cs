using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>Query text sent to `POST https://api.github.com/graphql`, validated against the live API. The other packages' queries stand in partial classes in their files.</summary>
internal static partial class GraphQL
{
    internal const string Me = "query Me { viewer { login avatarUrl } rateLimit { cost remaining resetAt } }";

    /// <summary>
    /// One search per request, run one after another: GitHub runs aliased searches in sequence within its 10 s query limit,
    /// so five in one query went past 10 s at busy hours (HTTP 502) while each one alone takes about 2 s.
    /// </summary>
    internal const string Discover = """
        query Discover($q: String!) {
          viewer { login }
          search(query: $q, type: ISSUE, first: 100) { issueCount pageInfo { hasNextPage endCursor } nodes { ... on PullRequest { id updatedAt } ... on Issue { id updatedAt } } }
          rateLimit { cost remaining resetAt }
        }
        """;

    internal const string Page = """
        query Page($q: String!, $after: String) {
          search(query: $q, type: ISSUE, first: 100, after: $after) { pageInfo { hasNextPage endCursor } nodes { ... on PullRequest { id updatedAt } ... on Issue { id updatedAt } } }
          rateLimit { cost remaining resetAt }
        }
        """;

    /// <summary>`issueState`: `IssueState` and `PullRequestState` are different enums, so one response key can't hold both.</summary>
    internal const string Stamps = "query Stamps($ids: [ID!]!) { nodes(ids: $ids) { ... on PullRequest { id updatedAt state } ... on Issue { id updatedAt issueState: state } } rateLimit { cost remaining resetAt } }";

    internal const string Refresh = """
        query Refresh($ids: [ID!]!, $since: DateTime, $after: String) {
          nodes(ids: $ids) {
            __typename
            ... on PullRequest {
              id number title url isDraft state merged mergedAt closedAt updatedAt createdAt headRefOid headRefName baseRefName body
              reviewDecision mergeStateStatus isInMergeQueue autoMergeRequest { enabledAt }
              author { __typename login avatarUrl }
              repository { nameWithOwner url isPrivate defaultBranchRef { name } }
              assignees(first: 10) { nodes { login } }
              reviewRequests(first: 20) { nodes { requestedReviewer { __typename ... on User { login } ... on Team { slug name } } } }
              latestReviews(first: 20) { nodes { author { login } state submittedAt url commit { oid } } }
              latestOpinionatedReviews(first: 20) { nodes { fullDatabaseId author { login } state submittedAt commit { oid } } }
              viewerLatestReview { fullDatabaseId author { login } state submittedAt commit { oid } }
              commits(last: 1) { totalCount nodes { commit { oid committedDate author { user { login } name } } } }
              statusCheckRollup { state contexts(first: 100) { totalCount nodes { __typename
                ... on CheckRun { name conclusion status detailsUrl startedAt completedAt checkSuite { status workflowRun { runNumber event workflow { id } } } }
                ... on StatusContext { context state targetUrl createdAt } } } }
              timelineItems(first: 50, since: $since, after: $after, itemTypes: [ISSUE_COMMENT, PULL_REQUEST_REVIEW, READY_FOR_REVIEW_EVENT, CONVERT_TO_DRAFT_EVENT, MERGED_EVENT, CLOSED_EVENT, REOPENED_EVENT, HEAD_REF_FORCE_PUSHED_EVENT, REVIEW_DISMISSED_EVENT, RENAMED_TITLE_EVENT, LABELED_EVENT, UNLABELED_EVENT]) {
                pageInfo { hasNextPage endCursor }
                nodes { __typename
                  ... on IssueComment { id createdAt url body author { __typename login } }
                  ... on PullRequestReview { id submittedAt url body state author { __typename login } comments(first: 1) { totalCount nodes { body path } } }
                  ... on ReadyForReviewEvent { id createdAt actor { __typename login } }
                  ... on ConvertToDraftEvent { id createdAt actor { __typename login } }
                  ... on MergedEvent { id createdAt actor { __typename login } }
                  ... on ClosedEvent { id createdAt actor { __typename login } }
                  ... on ReopenedEvent { id createdAt actor { __typename login } }
                  ... on HeadRefForcePushedEvent { id createdAt actor { __typename login } afterCommit { abbreviatedOid } }
                  ... on ReviewDismissedEvent { id createdAt actor { __typename login } }
                  ... on RenamedTitleEvent { id createdAt actor { __typename login } currentTitle }
                  ... on LabeledEvent { id createdAt actor { __typename login } label { name } }
                  ... on UnlabeledEvent { id createdAt actor { __typename login } label { name } }
                }
              }
            }
            ... on Issue {
              id number title url issueState: state stateReason closedAt updatedAt createdAt body
              author { __typename login avatarUrl }
              repository { nameWithOwner url isPrivate }
              assignees(first: 10) { nodes { login } }
              timelineItems(first: 50, since: $since, after: $after, itemTypes: [ISSUE_COMMENT, CLOSED_EVENT, REOPENED_EVENT, RENAMED_TITLE_EVENT, LABELED_EVENT, UNLABELED_EVENT]) {
                pageInfo { hasNextPage endCursor }
                nodes { __typename
                  ... on IssueComment { id createdAt url body author { __typename login } }
                  ... on ClosedEvent { id createdAt actor { __typename login } stateReason }
                  ... on ReopenedEvent { id createdAt actor { __typename login } }
                  ... on RenamedTitleEvent { id createdAt actor { __typename login } currentTitle }
                  ... on LabeledEvent { id createdAt actor { __typename login } label { name } }
                  ... on UnlabeledEvent { id createdAt actor { __typename login } label { name } }
                }
              }
            }
          }
          rateLimit { cost remaining resetAt }
        }
        """;

    /// <summary>
    /// `refs` by owner, name and number (`$o0 $n0 $k0`, …), aliased `i0`, `i1`, …: a pull request or an issue, or a discussion, for
    /// `SessionCleanup`. A repository or number that isn't there (or not visible to the token) is null with a NOT_FOUND
    /// error beside the data. No rateLimit: the data decodes as one dictionary of aliases.
    /// </summary>
    internal static string Items(IReadOnlyList<PRRef> refs)
    {
        var variables = string.Join(", ", refs.Select((_, i) => $"$o{i}: String!, $n{i}: String!, $k{i}: Int!"));
        var fields = refs.Select((item, i) => $"i{i}: repository(owner: $o{i}, name: $n{i}) {{ " + (item.Discussion == true ? $"discussion(number: $k{i}) {{ closed closedAt }}"
            : $"issueOrPullRequest(number: $k{i}) {{ ... on PullRequest {{ state closedAt mergedAt }} ... on Issue {{ issueState: state closedAt }} }}") + " }");
        return $"query Items({variables}) {{\n{string.Join("\n", fields)}\n}}";
    }
}

internal sealed record RateLimit(int Cost, int Remaining, DateTimeOffset ResetAt)
{
    internal static RateLimit FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("cost", Json.Int), o.Need("remaining", Json.Int), o.Need("resetAt", Json.IsoDate));
    }
}

/// <param name="Path">The field names of the error's path, list indexes dropped (`nodes.commits.nodes`).</param>
internal sealed record GraphQLError(string? Type, string Message, ValueList<string>? Path = null)
{
    internal static GraphQLError FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Read("type", Json.Text), o.Need("message", Json.Text), o.Try("path", x => Json.Array(x).Select(Json.AsText).OfType<string>().ToValueList()));  // only picks a label
    }
}

/// <summary>An answer: `data`, `errors` or both. `data` that does not decode is an error, null is not.</summary>
internal sealed record GraphQLResponse<T>(T? Data, ValueList<GraphQLError>? Errors) where T : class
{
    internal static GraphQLResponse<T> FromJson(JsonNode? node, Func<JsonNode?, T> read)
    {
        var o = Json.Object(node);
        return new(o.Read("data", read), o.Read("errors", x => Json.List(x, GraphQLError.FromJson)));
    }
}

/// <summary>Read on its own from the same answer.</summary>
internal sealed record RateLimitHolder(RateLimit? RateLimit)
{
    internal static RateLimitHolder FromJson(JsonNode? node) => new(Json.Object(node).Read("rateLimit", RateLimit.FromJson));
}

/// <summary>A GraphQL connection; list items are nullable in the schema: `Items` has the ones that are there.</summary>
/// <param name="TotalCount">Where asked for.</param>
internal sealed record Nodes<T>(ValueList<T> Items, int? TotalCount = null) where T : class
{
    internal static Nodes<T> FromJson(JsonNode? node, Func<JsonNode?, T> read)
    {
        var o = Json.Object(node);
        return new(o.Read("nodes", x => GitHubJson.Items(x, read)) ?? [], o.Read("totalCount", Json.Int));
    }
}

internal static class GitHubJson
{
    /// <summary>A list without its nulls.</summary>
    internal static ValueList<T> Items<T>(JsonNode? node, Func<JsonNode?, T> read) => Json.Array(node).Where(x => x is not null).Select(read).ToValueList();
    /// <summary>The same with them: the places count.</summary>
    internal static ValueList<T?> Places<T>(JsonNode? node, Func<JsonNode?, T> read) where T : class => Json.Array(node).Select(x => x is null ? null : read(x)).ToValueList();
}

/// <param name="Typename">"User", "Bot", "Organization"…; asked only where a bot's action matters (`AppSettings.IgnoreBots`), null elsewhere.</param>
internal sealed record Login(string Name, string? Typename = null)
{
    internal bool IsBot => Typename == "Bot";
    internal static Login FromJson(JsonNode? node) => new(Json.Object(node).Need("login", Json.Text), Json.Object(node).Read("__typename", Json.Text));
}

internal sealed record MeData(MeData.ViewerData Viewer)
{
    internal sealed record ViewerData(string Login, Url? AvatarUrl);
    internal static MeData FromJson(JsonNode? node)
    {
        var viewer = Json.Object(node).Need("viewer", Json.Object);
        return new(new ViewerData(viewer.Need("login", Json.Text), viewer.Read("avatarUrl", Json.Url)));
    }
}

internal sealed record PageInfo(bool HasNextPage, string? EndCursor)
{
    internal static PageInfo FromJson(JsonNode? node) => new(Json.Object(node).Need("hasNextPage", Json.Flag), Json.Object(node).Read("endCursor", Json.Text));
}

internal sealed record StampNode(string Id, DateTimeOffset UpdatedAt, string? State, string? IssueState)
{
    internal static StampNode FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("id", Json.Text), o.Need("updatedAt", Json.IsoDate), o.Read("state", Json.Text), o.Read("issueState", Json.Text));
    }
}

internal sealed record SearchResult(int? IssueCount, PageInfo PageInfo, ValueList<StampNode> Items)
{
    internal static SearchResult FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Read("issueCount", Json.Int), o.Need("pageInfo", PageInfo.FromJson), o.Read("nodes", x => GitHubJson.Items(x, StampNode.FromJson)) ?? []);
    }
}

internal sealed record DiscoverData(Login Viewer, SearchResult Search)
{
    internal static DiscoverData FromJson(JsonNode? node) => new(Json.Object(node).Need("viewer", Login.FromJson), Json.Object(node).Need("search", SearchResult.FromJson));
}

internal sealed record PageData(SearchResult Search)
{
    internal static PageData FromJson(JsonNode? node) => new(Json.Object(node).Need("search", SearchResult.FromJson));
}

/// <summary>`nodes(ids:)`: same order as the ids, `null` for a deleted or inaccessible node.</summary>
internal sealed record NodesData<T>(ValueList<T?> Nodes) where T : class
{
    internal static NodesData<T> FromJson(JsonNode? node, Func<JsonNode?, T> read) => new(Json.Object(node).Need("nodes", x => GitHubJson.Places(x, read)));
}

/// <summary>A pull request or an issue as GitHub sends it.</summary>
internal sealed record RawPR
{
    internal sealed record RepoData(string NameWithOwner, string? DefaultBranch);
    internal sealed record ReviewerData(string? Login, string? Slug);
    /// <param name="Commit">Its oid.</param>
    /// <param name="FullDatabaseId">Its number in the REST API; where asked for.</param>
    internal sealed record Review(Login? Author, string State, DateTimeOffset? SubmittedAt, string? Commit, string? FullDatabaseId)
    {
        internal static Review FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("author", PullPing.Login.FromJson), o.Need("state", Json.Text), o.Read("submittedAt", Json.IsoDate),
                o.Read("commit", x => Json.Object(x).Need("oid", Json.Text)), o.Read("fullDatabaseId", Json.Text));
        }
    }
    /// <param name="AuthorLogin">The commit's author as a GitHub user; `AuthorName` is git's.</param>
    /// <param name="HasAuthor">GitHub sent an author at all.</param>
    internal sealed record Commit(string Oid, bool HasAuthor, string? AuthorLogin, string? AuthorName);
    internal sealed record Rollup(string State, Nodes<Context> Contexts);

    /// <param name="Status">Of the check suite; `Run`: GitHub Actions only.</param>
    internal sealed record Suite(string? Status, WorkflowRun? Run);
    internal sealed record WorkflowRun(int RunNumber, string Event, string Workflow);
    /// <summary>A CheckRun (Name … CheckSuite) or a StatusContext (ContextName … CreatedAt). Its rules (`CiState`, `Settle`) are in Refresh.cs.</summary>
    internal sealed record Context(string Typename)
    {
        internal string? Name { get; init; }
        internal string? Conclusion { get; init; }
        internal string? DetailsUrl { get; init; }
        internal DateTimeOffset? StartedAt { get; init; }
        internal DateTimeOffset? CompletedAt { get; init; }
        internal Suite? CheckSuite { get; init; }
        /// <summary>`context`</summary>
        internal string? ContextName { get; init; }
        internal string? State { get; init; }
        internal string? TargetUrl { get; init; }
        internal DateTimeOffset? CreatedAt { get; init; }

        internal static Context FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Need("__typename", Json.Text))
            {
                Name = o.Read("name", Json.Text), Conclusion = o.Read("conclusion", Json.Text), DetailsUrl = o.Read("detailsUrl", Json.Text), StartedAt = o.Read("startedAt", Json.IsoDate),
                CompletedAt = o.Read("completedAt", Json.IsoDate), ContextName = o.Read("context", Json.Text), State = o.Read("state", Json.Text), TargetUrl = o.Read("targetUrl", Json.Text),
                CreatedAt = o.Read("createdAt", Json.IsoDate),
                CheckSuite = o.Read("checkSuite", x => new Suite(Json.Object(x).Read("status", Json.Text), Json.Object(x).Read("workflowRun", y => new WorkflowRun(
                    Json.Object(y).Need("runNumber", Json.Int), Json.Object(y).Need("event", Json.Text), Json.Object(y).Need("workflow", z => Json.Object(z).Need("id", Json.Text)))))),
            };
        }
    }

    internal sealed record TimelineData(PageInfo PageInfo, ValueList<Item> Items);
    internal sealed record CommentsData(int TotalCount, ValueList<(string Body, string? Path)> Items)
    {
        // Timeline reviews only use the first node, which can itself be null.
        internal (string Body, string? Path)? First { get; init; } = Items.Count == 0 ? null : Items[0];

        internal static CommentsData FromJson(JsonNode? node)
        {
            static (string Body, string? Path) ReadComment(JsonNode? node)
            {
                var o = Json.Object(node);
                return (o.Need("body", Json.Text), o.Read("path", Json.Text));
            }
            var o = Json.Object(node);
            var nodes = o.Read("nodes", Json.Array);
            return new(o.Need("totalCount", Json.Int), nodes is null ? [] : GitHubJson.Items(nodes, ReadComment))
            {
                First = nodes is { Count: > 0 } && nodes[0] is { } first ? ReadComment(first) : null,
            };
        }
    }
    internal sealed record Item(string Typename)
    {
        internal string? Id { get; init; }
        internal DateTimeOffset? CreatedAt { get; init; }
        internal DateTimeOffset? SubmittedAt { get; init; }
        internal string? Url { get; init; }
        internal string? Body { get; init; }
        internal string? State { get; init; }
        internal Login? Author { get; init; }
        internal Login? Actor { get; init; }
        internal CommentsData? Comments { get; init; }
        /// <summary>`afterCommit.abbreviatedOid`; null also when GitHub refused the commit.</summary>
        internal string? AfterCommit { get; init; }
        internal string? CurrentTitle { get; init; }
        internal string? Label { get; init; }
        /// <summary>ClosedEvent, issues only</summary>
        internal string? StateReason { get; init; }

        internal static Item FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Need("__typename", Json.Text))
            {
                Id = o.Read("id", Json.Text), CreatedAt = o.Read("createdAt", Json.IsoDate), SubmittedAt = o.Read("submittedAt", Json.IsoDate), Url = o.Read("url", Json.Text),
                Body = o.Read("body", Json.Text), State = o.Read("state", Json.Text), Author = o.Read("author", Login.FromJson), Actor = o.Read("actor", Login.FromJson),
                Comments = o.Read("comments", CommentsData.FromJson),
                AfterCommit = o.Read("afterCommit", x => Json.Object(x).Need("abbreviatedOid", Json.Text)), CurrentTitle = o.Read("currentTitle", Json.Text),
                Label = o.Read("label", x => Json.Object(x).Need("name", Json.Text)), StateReason = o.Read("stateReason", Json.Text),
            };
        }
    }

    /// <summary>"PullRequest" or "Issue"; null so older fixtures without it read as pull requests.</summary>
    internal string? Typename { get; init; }
    internal required string Id { get; init; }
    internal int Number { get; init; }
    internal string Title { get; init; } = "";
    internal required Url Url { get; init; }
    // Pull request only: null on an Issue node.
    internal bool? IsDraft { get; init; }
    internal string? State { get; init; }
    internal bool? Merged { get; init; }
    internal DateTimeOffset? MergedAt { get; init; }
    internal DateTimeOffset? ClosedAt { get; init; }
    internal DateTimeOffset UpdatedAt { get; init; }
    internal string? HeadRefOid { get; init; }
    internal string? HeadRefName { get; init; }
    internal string? BaseRefName { get; init; }
    internal string Body { get; init; } = "";
    internal string? ReviewDecision { get; init; }
    internal string? MergeStateStatus { get; init; }
    internal Login? Author { get; init; }
    internal required RepoData Repository { get; init; }
    internal Nodes<Login> Assignees { get; init; } = new([]);
    /// <summary>Each request's reviewer; null = GitHub did not say who.</summary>
    internal ValueList<ReviewerData?>? ReviewRequests { get; init; }
    internal Nodes<Review>? LatestReviews { get; init; }
    /// <summary>Latest APPROVED / CHANGES_REQUESTED per reviewer: a later comment-only review doesn't replace it, a dismissed one drops out.</summary>
    internal Nodes<Review>? LatestOpinionatedReviews { get; init; }
    internal Review? ViewerLatestReview { get; init; }
    internal bool? IsInMergeQueue { get; init; }
    /// <summary>`autoMergeRequest` is there.</summary>
    internal bool HasAutoMergeRequest { get; init; }
    internal Nodes<Commit>? Commits { get; init; }
    /// <summary>Read from the pull request, not its commit: commits on private repositories need Contents: Read.</summary>
    internal Rollup? StatusCheckRollup { get; init; }
    internal required TimelineData TimelineItems { get; init; }
    // Issue only.
    internal string? IssueState { get; init; }
    internal string? StateReason { get; init; }
    internal DateTimeOffset? CreatedAt { get; init; }

    internal static RawPR FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        Nodes<Review>? Reviews(string key) => o.Read(key, x => Nodes<Review>.FromJson(x, Review.FromJson));
        static ValueList<ReviewerData?> ReadRequests(JsonNode? x)
        {
            var requests = Json.Object(x);
            _ = requests.Read("totalCount", Json.Int);
            return requests.Read("nodes", y => GitHubJson.Items(y, z => Json.Object(z).Read("requestedReviewer", r =>
                new ReviewerData(Json.Object(r).Read("login", Json.Text), Json.Object(r).Read("slug", Json.Text))))) ?? [];
        }

        static bool ReadAutoMerge(JsonNode? x)
        {
            _ = Json.Object(x).Read("enabledAt", Json.IsoDate);
            return true;
        }

        static Commit ReadCommit(JsonNode? x)
        {
            var c = Json.Object(x).Need("commit", Json.Object);
            var author = c.Read("author", Json.Object);
            return new(c.Need("oid", Json.Text), author is not null, author?.Read("user", Login.FromJson)?.Name, author?.Read("name", Json.Text));
        }
        return new()
        {
            Typename = o.Read("__typename", Json.Text), Id = o.Need("id", Json.Text), Number = o.Need("number", Json.Int), Title = o.Need("title", Json.Text), Url = o.Need("url", Json.Url),
            IsDraft = o.Read("isDraft", Json.Flag), State = o.Read("state", Json.Text), Merged = o.Read("merged", Json.Flag), MergedAt = o.Read("mergedAt", Json.IsoDate),
            ClosedAt = o.Read("closedAt", Json.IsoDate), UpdatedAt = o.Need("updatedAt", Json.IsoDate), HeadRefOid = o.Read("headRefOid", Json.Text), HeadRefName = o.Read("headRefName", Json.Text),
            BaseRefName = o.Read("baseRefName", Json.Text), Body = o.Need("body", Json.Text), ReviewDecision = o.Read("reviewDecision", Json.Text),
            MergeStateStatus = o.Read("mergeStateStatus", Json.Text), Author = o.Read("author", Login.FromJson),
            Repository = o.Need("repository", x => new RepoData(Json.Object(x).Need("nameWithOwner", Json.Text), Json.Object(x).Read("defaultBranchRef", y => Json.Object(y).Need("name", Json.Text)))),
            Assignees = o.Need("assignees", x => Nodes<Login>.FromJson(x, Login.FromJson)),
            ReviewRequests = o.Read("reviewRequests", ReadRequests),
            LatestReviews = Reviews("latestReviews"), LatestOpinionatedReviews = Reviews("latestOpinionatedReviews"), ViewerLatestReview = o.Read("viewerLatestReview", Review.FromJson),
            IsInMergeQueue = o.Read("isInMergeQueue", Json.Flag), HasAutoMergeRequest = o.Read("autoMergeRequest", ReadAutoMerge) == true,
            Commits = o.Read("commits", x => Nodes<Commit>.FromJson(x, ReadCommit)),
            StatusCheckRollup = o.Read("statusCheckRollup", x => new Rollup(Json.Object(x).Need("state", Json.Text), Json.Object(x).Need("contexts", y => Nodes<Context>.FromJson(y, Context.FromJson)))),
            TimelineItems = o.Need("timelineItems", x => new TimelineData(Json.Object(x).Need("pageInfo", PageInfo.FromJson), Json.Object(x).Read("nodes", y => GitHubJson.Items(y, Item.FromJson)) ?? [])),
            IssueState = o.Read("issueState", Json.Text), StateReason = o.Read("stateReason", Json.Text), CreatedAt = o.Read("createdAt", Json.IsoDate),
        };
    }
}
