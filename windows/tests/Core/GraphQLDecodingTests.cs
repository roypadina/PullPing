using System.Globalization;
using static PullPing.FakeTransport;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class GraphQLDecodingTests
{
    private static (GitHubClient Client, FakeTransport Transport) Client(Dictionary<string, byte[]> replies)
    {
        var transport = new FakeTransport(request => request.Body is null ? Reply(404, "{}") : new(200, [], replies[Operation(request).Name]));
        return (new(transport, "test-token"), transport);
    }

    private static DateTimeOffset Date(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

    [Fact]
    public async Task TestDiscoverMergesSearchesAndPages()
    {
        static HttpReply Single(int count, string id, string updatedAt)
        {
            var node = count == 0 ? "" : $$"""{ "id": "{{id}}", "updatedAt": "{{updatedAt}}" }""";
            return Reply(200, $$"""{ "data": { "viewer": { "login": "dana" }, "search": { "issueCount": {{count}}, "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [{{node}}] } } }""");
        }
        var replies = new Dictionary<string, HttpReply>
        {
            [SearchQueries.Involved] = new(200, [], Fixture.Read("discover")),
            [SearchQueries.Requested] = Single(1, "PR_3", "2026-10-29T08:00:00Z"),
            [SearchQueries.Reviewed] = Single(1, "PR_2", "2026-10-29T09:00:00Z"),
            [SearchQueries.Issues] = Single(0, "", ""),
        };
        var transport = new FakeTransport(request =>
        {
            var (name, variables) = Operation(request);
            return name == "Page" ? new(200, [], Fixture.Read("page")) : replies[Json.Text(variables["q"])];
        });
        var client = new GitHubClient(transport, "test-token");
        var found = await client.Discover();
        Assert.Equal("dana", found.Login);
        Assert.Equal(new HashSet<string> { "PR_1", "PR_2", "PR_3", "PR_4" }, found.Stamps.Keys.ToHashSet());
        Assert.True(found.Stamps.GetValueOrDefault("PR_3")?.InRequested);
        Assert.True(found.Stamps.GetValueOrDefault("PR_2")?.InReviewed);
        Assert.Equal(false, found.Stamps.GetValueOrDefault("PR_1")?.InReviewed);
        Assert.Equal(Date("2026-10-29T10:00:00Z"), found.Stamps.GetValueOrDefault("PR_1")?.UpdatedAt);
        Assert.Equal([3, 1, 1, 5], new[] { found.Involved, found.Requested, found.Reviewed, found.Pages });
        Assert.Equal(2, client.Cost);
        Assert.Equal(4989, client.RateLimit?.Remaining);
        Assert.Equal([SearchQueries.Involved, SearchQueries.Involved, SearchQueries.Requested, SearchQueries.Reviewed, SearchQueries.Issues],
            transport.Requests.Select(x => Json.AsText(Operation(x).Variables["q"])));
        var page = Operation(transport.Requests[1]).Variables;
        Assert.Equal(SearchQueries.Involved, Json.AsText(page["q"]));
        Assert.Equal("cursor-1", Json.AsText(page["after"]));
        Assert.Equal("bearer test-token", transport.Requests[0].Header("Authorization"));
    }

    [Fact]
    public async Task TestStampsDropNullNodesAndIgnoreNotFound()
    {
        var (client, _) = Client(new() { ["Stamps"] = Fixture.Read("stamps") });
        var (stamps, dropped) = await client.StampsOf(["PR_5", "PR_6"]);
        Assert.Equal(["PR_5"], stamps.Select(x => x.Id));
        Assert.Equal(PRState.Merged, stamps.FirstOrDefault()?.State);
        Assert.Equal(["PR_6"], dropped);
        Assert.Null(client.Warning);
    }

    [Fact]
    public async Task TestCIWithoutAccessToTheCommit()
    {
        var node = PrNode("PR_1", 1, T0, ci: "FAILURE").Replace("\"contexts\": { \"nodes\": [] }",
            "\"contexts\": { \"nodes\": [ { \"__typename\": \"CheckRun\", \"name\": \"build\", \"conclusion\": \"FAILURE\" } ] }", StringComparison.Ordinal);
        var pr = Json.Object(Json.Parse(node));
        pr["commits"] = Json.Parse("""{"nodes":[null]}""");
        var reply = $$"""{"data":{"nodes":[{{Json.Write(pr, JsonStyle.Line)}}]},"errors":[{"type":"FORBIDDEN","path":["nodes",0,"commits","nodes",0,"commit"],"message":"Resource not accessible by integration"}]}""";
        var client = new GitHubClient(new FakeTransport(_ => Reply(200, reply)), "test-token");
        var s = (await client.Refresh(["PR_1"], since: null)).First();
        Assert.Equal(CIState.Failure, s.Ci);
        Assert.Equal(["build"], s.Checks.Select(x => x.Name));
        Assert.Null(s.HeadAuthorLogin);
        Assert.Null(client.Warning);
    }

    [Fact]
    public void TestRefreshReadsCIFromThePullRequest()
    {
        Assert.Contains("commits(last: 1) { totalCount nodes { commit { oid committedDate author { user { login } name } } } }\n",
            GraphQL.Refresh.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Contains("statusCheckRollup {", GraphQL.Refresh);
    }

    [Fact]
    public async Task TestRefreshDecodesAllUnionCasesAndUsesPartialData()
    {
        var (client, transport) = Client(new() { ["Refresh"] = Fixture.Read("refresh") });
        var snapshots = await client.Refresh(["PR_1", "PR_X"], T0);
        Assert.Equal("2027-01-15T08:00:00Z", Json.AsText(Operation(transport.Requests[0]).Variables["since"]));
        Assert.Equal(AccountStatus.SsoRequired, client.Warning);
        var s = Assert.Single(snapshots);
        Assert.Equal("octo-org/widgets", s.Repo);
        Assert.Equal(1, s.Number);
        Assert.Equal("dana", s.AuthorLogin);
        Assert.Equal(PRState.Open, s.State);
        Assert.Equal("CHANGES_REQUESTED", s.ReviewDecision);
        Assert.Equal("BLOCKED", s.MergeState);
        Assert.Equal("abc1234def5678", s.HeadOID);
        Assert.Equal("feature/cache", s.HeadRef);
        Assert.Equal("dana", s.HeadAuthorLogin);
        Assert.Equal(CIState.Failure, s.Ci);
        Assert.Equal(["build", "lint", "docs", "ci/legacy"], s.Checks.Select(x => x.Name));
        Assert.Equal([CIState.Success, CIState.Pending, CIState.Success, CIState.Failure], s.Checks.Select(x => x.State));
        Assert.Equal(["dana"], s.Assignees);
        Assert.Equal(["core"], s.RequestedTeams);
        Assert.Equal(["alice", "bob", "carol"], s.Reviewers.Select(x => x.Login));
        Assert.Equal(["APPROVED", "CHANGES_REQUESTED", ""], s.Reviewers.Select(x => x.State));
        Assert.Equal([false, false, true], s.Reviewers.Select(x => x.Requested));
        Assert.Equal([null, null, null], s.Reviewers.Select(x => x.CommitOID));
        Assert.Null(s.MyReview);
        Assert.False(s.AutoMerge);
        Assert.Equal(["IssueComment", "PullRequestReview", "PullRequestReview", "ReadyForReviewEvent", "ConvertToDraftEvent", "MergedEvent",
            "ClosedEvent", "ReopenedEvent", "HeadRefForcePushedEvent", "ReviewDismissedEvent", "RenamedTitleEvent"], s.Timeline.Select(x => x.Type));
        var review = s.Timeline[2];
        Assert.Equal(["Sources/Cache.swift", "Rename this\nplease", "COMMENTED"], new[] { review.CommentPath, review.CommentBody, review.ReviewState });
        Assert.Equal(3, review.CommentCount);
        Assert.Equal("ghost", s.Timeline[8].Actor);
        Assert.Equal("abc1234", s.Timeline[8].Detail);
        Assert.Equal("Add widget cache", s.Timeline[10].Detail);
    }

    [Fact]
    public async Task TestRefreshDecodesReviewTurnFields()
    {
        var (client, _) = Client(new() { ["Refresh"] = Fixture.Read("refresh-070") });
        var s = await client.Refresh(["PR_7", "PR_8", "PR_9", "PR_10"], since: null);
        Assert.Equal(["PR_7", "PR_8", "PR_9", "PR_10"], s.Select(x => x.Id));
        // Comment-only reviews leave an earlier change request visible.
        Assert.Equal(new MyReview("CHANGES_REQUESTED", "aaa1111", Date("2026-11-12T10:00:00Z")), s[0].MyReview);
        Assert.Equal(["alice", "dana", "erin", "carol"], s[0].Reviewers.Select(x => x.Login));
        Assert.Equal(["CHANGES_REQUESTED", "CHANGES_REQUESTED", "COMMENTED", ""], s[0].Reviewers.Select(x => x.State));
        Assert.Equal(["aaa1111", "aaa1111", null, null], s[0].Reviewers.Select(x => x.CommitOID));
        Assert.True(s[0].AutoMerge);

        Assert.Null(s[1].MyReview);
        Assert.True(s[1].AutoMerge);
        Assert.Equal(["APPROVED"], s[1].Reviewers.Select(x => x.State));
        Assert.Null(s[1].Reviewers.FirstOrDefault()?.CommitOID);

        Assert.Equal(new MyReview("DISMISSED", "bbb2222", Date("2026-11-12T08:00:00Z")), s[2].MyReview);
        Assert.False(s[2].AutoMerge);
        Assert.Equal("UNKNOWN", s[2].MergeState);
        Assert.Null(s[3].MyReview);
    }

    [Fact]
    public async Task TestRefreshFollowsTimelinePages()
    {
        var second = Fixture.Text("refresh");
        var first = second.Replace("\"hasNextPage\": false, \"endCursor\": \"t-1\"",
            "\"hasNextPage\": true, \"endCursor\": \"t-1\"", StringComparison.Ordinal);
        var transport = new FakeTransport(request => Reply(200, Json.AsText(Operation(request).Variables["after"]) == "t-1" ? second : first));
        var snapshots = await new GitHubClient(transport, "t").Refresh(["PR_1"], since: null);
        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal(["PR_1"], Json.Array(Operation(transport.Requests[1]).Variables["ids"]).Select(Json.Text));
        Assert.Equal(22, snapshots.FirstOrDefault()?.Timeline.Count);
    }

    [Fact]
    public async Task TestDiscoverIssuesAliasFollowsTheSwitch()
    {
        var github = new FakeGitHub { Involved = ["PR_1"], Issues = ["I_1"] };
        github.Prs["PR_1"] = new(T0, "");
        github.Prs["I_1"] = new(T0, "", Issue: true);
        var client = new GitHubClient(github.Transport, "t");
        var on = await client.Discover(issues: true);
        Assert.Equal(new HashSet<string> { "PR_1", "I_1" }, on.Stamps.Keys.ToHashSet());
        Assert.Equal(1, on.Issues);
        var off = await client.Discover(issues: false);
        Assert.Equal(new HashSet<string> { "PR_1" }, off.Stamps.Keys.ToHashSet());
        Assert.Equal(0, off.Issues);
        var queries = github.Transport.Requests.Select(x => Json.AsText(Operation(x).Variables["q"]));
        Assert.Equal([SearchQueries.Involved, SearchQueries.Requested, SearchQueries.Reviewed, SearchQueries.Issues,
            SearchQueries.Involved, SearchQueries.Requested, SearchQueries.Reviewed], queries);
    }

    [Fact]
    public async Task TestDiscoverWatchedSearch()
    {
        var github = new FakeGitHub { Issues = ["I_1"], Watched = ["I_1", "I_2"], WatchedPage2 = ["I_3"] };
        foreach (var id in new[] { "I_1", "I_2", "I_3" }) github.Prs[id] = new(T0, "", Issue: true);
        var client = new GitHubClient(github.Transport, "t");
        const string query = "is:issue is:open archived:false sort:created-desc user:@me";
        var on = await client.Discover(issues: true, watched: query);
        Assert.Equal(new HashSet<string> { "I_1", "I_2", "I_3" }, on.Stamps.Keys.ToHashSet());
        Assert.Equal([true, false, false], new[] { on.Stamps.GetValueOrDefault("I_1")?.InIssues, on.Stamps.GetValueOrDefault("I_2")?.InIssues, on.Stamps.GetValueOrDefault("I_3")?.InIssues });
        Assert.Equal(2, on.Watched);
        var none = await client.Discover(issues: true);
        Assert.Equal(new HashSet<string> { "I_1" }, none.Stamps.Keys.ToHashSet());
        Assert.Equal(0, none.Watched);
        await client.Discover(issues: false, watched: query);
        var operations = github.Transport.Requests.Select(Operation).ToArray();
        Assert.Single(operations, x => x.Name == "Discover" && Json.AsText(x.Variables["q"]) == query);
        Assert.Equal([query], operations.Where(x => x.Name == "Page").Select(x => Json.AsText(x.Variables["q"])));
    }

    [Fact]
    public async Task TestIssueCreatedAt()
    {
        var github = new FakeGitHub();
        github.Prs["I_1"] = new(T0, IssueNode("I_1", 7, T0, createdAt: T0.Plus(-60)), Issue: true);
        github.Prs["I_2"] = new(T0, IssueNode("I_2", 8, T0), Issue: true);
        github.Prs["PR_1"] = new(T0, PrNode("PR_1", 1, T0));
        var snapshots = await new GitHubClient(github.Transport, "t").Refresh(["I_1", "I_2", "PR_1"], since: null);
        Assert.Equal([T0.Plus(-60), null, null], snapshots.Select(x => x.CreatedAt));
        Assert.Contains("issueState: state stateReason closedAt updatedAt createdAt body", GraphQL.Refresh);
    }

    [Fact]
    public async Task TestIssueStampsAndMixedRefresh()
    {
        var github = new FakeGitHub();
        var timeline = string.Join(",", new[]
        {
            $$"""{ "__typename": "LabeledEvent", "id": "LE_1", "createdAt": "{{Iso(T0)}}", "actor": { "login": "alice" }, "label": { "name": "bug" } }""",
            $$"""{ "__typename": "UnlabeledEvent", "id": "UNLE_1", "createdAt": "{{Iso(T0)}}", "actor": { "login": "bot" }, "label": { "name": "needs-triage" } }""",
            $$"""{ "__typename": "ClosedEvent", "id": "CE_1", "createdAt": "{{Iso(T0)}}", "actor": { "login": "alice" }, "stateReason": "NOT_PLANNED" }""",
        });
        github.Prs["I_1"] = new(T0, IssueNode("I_1", 7, T0, state: "CLOSED", stateReason: "NOT_PLANNED", assignees: [Me], timeline: timeline), "CLOSED", Issue: true);
        github.Prs["PR_1"] = new(T0, PrNode("PR_1", 1, T0));
        var client = new GitHubClient(github.Transport, "t");
        var (stamps, _) = await client.StampsOf(["I_1", "PR_1"]);
        Assert.Equal([PRState.Closed, PRState.Open], stamps.Select(x => x.State));

        var snapshots = await client.Refresh(["I_1", "PR_1"], since: null);
        var issue = snapshots.First();
        Assert.True(issue.IsIssue);
        Assert.Equal(PRState.Closed, issue.State);
        Assert.Equal("NOT_PLANNED", issue.StateReason);
        Assert.Equal(T0, issue.ClosedAt);
        Assert.Equal([Me], issue.Assignees);
        Assert.Equal(["", ""], new[] { issue.HeadOID, issue.MergeState });
        Assert.Null(issue.HeadRef);
        Assert.Equal(CIState.None, issue.Ci);
        Assert.Equal(["LabeledEvent", "UnlabeledEvent", "ClosedEvent"], issue.Timeline.Select(x => x.Type));
        Assert.Equal(["bug", "needs-triage", "not planned"], issue.Timeline.Select(x => x.Detail));
        Assert.False(snapshots[1].IsIssue);
        Assert.Null(snapshots[1].StateReason);
    }

    [Fact]
    public void TestCINormalization()
    {
        Assert.Equal(CIState.None, CIState.FromRollup(null));
        Assert.Equal(CIState.Success, CIState.FromRollup("SUCCESS"));
        Assert.Equal(CIState.Failure, CIState.FromRollup("FAILURE"));
        Assert.Equal(CIState.Failure, CIState.FromRollup("ERROR"));
        Assert.Equal(CIState.Pending, CIState.FromRollup("PENDING"));
        Assert.Equal(CIState.Pending, CIState.FromRollup("EXPECTED"));
        foreach (var failed in new[] { "FAILURE", "TIMED_OUT", "CANCELLED", "ACTION_REQUIRED", "STARTUP_FAILURE" })
            Assert.Equal(CIState.Failure, CIState.FromConclusion(failed));
        foreach (var passed in new[] { "SUCCESS", "NEUTRAL", "SKIPPED" })
            Assert.Equal(CIState.Success, CIState.FromConclusion(passed));
        Assert.Equal(CIState.Pending, CIState.FromConclusion(null));
        Assert.Equal(CIState.Pending, CIState.FromConclusion("STALE"));
    }

    [Fact]
    public void TestBotAuthorTypename()
    {
        var bot = RawPR.Item.FromJson(Json.Parse("""{ "__typename": "IssueComment", "id": "IC_1", "createdAt": "2026-10-29T10:00:00Z", "body": "hi", "author": { "__typename": "Bot", "login": "claude" } }"""));
        Assert.True(GitHubClient.NodeOf(bot)?.ActorIsBot);
        var person = RawPR.Item.FromJson(Json.Parse("""{ "__typename": "IssueComment", "id": "IC_2", "createdAt": "2026-10-29T10:00:00Z", "author": { "login": "alice" } }"""));
        Assert.Equal(false, GitHubClient.NodeOf(person)?.ActorIsBot);
    }
}
